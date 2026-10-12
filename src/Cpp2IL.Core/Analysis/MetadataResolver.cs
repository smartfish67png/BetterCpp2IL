using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.Il2CppApiFunctions;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using LibCpp2IL;
using LibCpp2IL.BinaryStructures;

namespace Cpp2IL.Core.Analysis;

public static class MetadataResolver
{
    public static void ResolveAll(MethodAnalysisContext method)
    {
        ResolveCalls(method);
        ResolveGetter(method);
        ResolveMetadataUsages(method);
        ResolveRgctxUsages(method);
    }

    /// <summary>
    /// Resolves <c>Move local, [absoluteAddress]</c> loads of IL2CPP metadata-usage globals into a
    /// strongly-typed operand: a string literal, a <see cref="TypeAnalysisContext"/> (an Il2CppType*/
    /// Il2CppClass* usage) or, for a MethodInfo* usage, a <see cref="RuntimeMethodInfoAnalysisContext"/>
    /// naming the method it refers to (also used to type the local - see <see cref="LocalVariables"/>).
    /// </summary>
    private static void ResolveMetadataUsages(MethodAnalysisContext method)
    {
        var libContext = method.AppContext.LibCpp2IlContext;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move)
                continue;

            // Only an absolute-address load [addr] (no base/index/scale) can be a metadata-usage global.
            if (instruction.Operands[0] is not LocalVariable
                || instruction.Operands[1] is not MemoryOperand { Base: null, Index: null, Scale: 0 } memory)
                continue;

            var address = (ulong)memory.Addend;

            // String literal.
            var stringLiteral = libContext.GetLiteralByAddress(address);
            if (stringLiteral != null)
            {
                instruction.Operands[1] = stringLiteral;
                continue;
            }

            // Type metadata usage (Il2CppType* / Il2CppClass*).
            if (method.DeclaringType is { } declaringType)
            {
                var typeContext = libContext.GetTypeGlobalByAddress(address)?.ToContext(declaringType.AppContext);
                if (typeContext != null)
                {
                    instruction.Operands[1] = typeContext;
                    continue;
                }
            }

            // Method metadata usage (MethodInfo*). On metadata v27+ GetMethodGlobalByAddress can return
            // any global, so confirm it is actually a method before resolving - the resolver's switch
            // throws on other usage kinds.
            var methodUsage = libContext.GetMethodGlobalByAddress(address);
            if (methodUsage?.Type is MetadataUsageType.MethodDef or MetadataUsageType.MethodRef
                && method.AppContext.ResolveContextForMethod(methodUsage) is { DeclaringType: { } methodDeclaringType } methodContext)
                instruction.Operands[1] = new RuntimeMethodInfoAnalysisContext(methodContext, methodDeclaringType.DeclaringAssembly);
        }
    }

    /// <summary>
    /// Replaces every <c>[base + addend]</c> memory operand whose base is a typed local with a
    /// <see cref="FieldReference"/> to the field at that offset. Returns whether any operand was
    /// resolved this pass, so the type/field fixpoint can detect convergence: as more bases become
    /// typed (a field load types its result, which is the base of the next load), more offsets
    /// resolve, so this is re-run until it stops finding new fields.
    /// </summary>
    public static bool ResolveFieldOffsets(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                var operand = instruction.Operands[i];

                if (operand is not MemoryOperand memory)
                    continue;

                // Has to be [base (local) + addend (field offset)]
                if (memory.Index != null || memory.Scale != 0)
                    continue;

                if (memory.Base is not LocalVariable local || local?.Type == null)
                    continue;

                var field = FindFieldByOffset(local.Type, memory.Addend);

                if (field != null)
                {
                    instruction.Operands[i] = new FieldReference(field, local, (int)memory.Addend);
                    changed = true;
                    continue;
                }

                // Nested field resolution: check if the offset falls within a reference-type field's range.
                // E.g. [base + 12] where base is Outer and Outer.inner is at offset 8 → inner has a field at offset 4.
                FieldReference? nestedField = TryResolveNestedField(local, memory.Addend, local.Type);
                if (nestedField == null)
                    continue;

                instruction.Operands[i] = nestedField;
                changed = true;
            }
        }

        return changed;
    }

    private static void ResolveCalls(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            if (block.BlockType != BlockType.Call && block.BlockType != BlockType.TailCall)
                continue;

            var callInstruction = block.Instructions[^1];
            var dest = callInstruction.Operands[0];

            if (!dest.IsNumeric())
                continue;

            var target = (ulong)dest;

            var keyFunctionAddresses = method.AppContext.GetOrCreateKeyFunctionAddresses();

            if (keyFunctionAddresses.IsKeyFunctionAddress(target))
            {
                HandleKeyFunction(method.AppContext, callInstruction, target, keyFunctionAddresses);
                continue;
            }

            //Non-key function call. Try to find a single match
            if (!method.AppContext.MethodsByAddress.TryGetValue(target, out var targetMethods))
                continue;

            // Duplicated/Shared method bodies are resolved later in ResolveCallsViaMethodInfo/ResolveAmbiguousCalls.
            if (targetMethods is not [{ } singleTargetMethod])
                continue;

            callInstruction.Operands[0] = singleTargetMethod;
        }

        method.ControlFlowGraph.MergeCallBlocks();
    }

    /// <summary>
    /// Resolves calls whose address maps to more than one method by matching the receiver's known
    /// type against the candidates' declaring types. Runs inside the type/field fixpoint and so
    /// re-fires as receivers become typed - a resolved call types its return value, which can type
    /// the receiver of a further call. Returns whether any call was resolved this pass.
    ///
    /// Conservative by design: it commits only when exactly one non-static candidate's declaring
    /// type matches the receiver's type. Anything still untyped or ambiguous is left for a later
    /// pass, or left unresolved - it never guesses.
    /// </summary>
    public static bool ResolveAmbiguousCalls(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (!instruction.IsCall)
                continue;

            var target = instruction.Operands[0];

            // A resolved call's target is a method/key-function name; only unresolved ones are still numeric.
            if (!target.IsNumeric())
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue((ulong)target, out var candidates) || candidates.Count < 2)
                continue;

            if (GetReceiver(instruction) is not { Type: { } receiverType })
                continue;

            MethodAnalysisContext? match = null;
            var ambiguous = false;

            foreach (var candidate in candidates)
            {
                if (candidate.IsStatic || !ReferenceEquals(candidate.DeclaringType, receiverType))
                    continue;

                if (match != null)
                {
                    ambiguous = true;
                    break;
                }

                match = candidate;
            }

            if (ambiguous || match == null)
                continue;

            instruction.Operands[0] = match;
            changed = true;
        }

        return changed;
    }

    // The receiver ('this') of a call is the first integer-slot argument: operand 1 for CallVoid
    // (after the target), operand 2 for Call (after the target and the return value).
    private static LocalVariable? GetReceiver(Instruction call)
    {
        var index = call.OpCode == OpCode.CallVoid ? 1 : 2;
        return index < call.Operands.Count ? call.Operands[index] as LocalVariable : null;
    }

    /// <summary>
    /// Resolves any Call (theoretically should always be a CallVoid) target directly after a Newobj to a constructor call.
    /// </summary>
    public static bool ResolveConstructorCalls(MethodAnalysisContext method)
    {
        var definitions = new Dictionary<LocalVariable, Instruction>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
            if (instruction.Destination is LocalVariable definition)
                definitions[definition] = instruction;

        var changed = false;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (!instruction.IsCall || !instruction.Operands[0].IsNumeric())
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue((ulong)instruction.Operands[0], out var candidates))
                continue;

            if (GetReceiver(instruction) is not { } receiver || AllocatedType(receiver, definitions) is not { } allocatedType)
                continue;

            // The call targets the base type's constructor, not the allocated type's own .ctor, so a
            // candidate's DeclaringType rarely equals allocatedType. Prefer a .ctor whose declaring type
            // is the allocated type itself or one of its base types; IL2CPP frequently shares the
            // underlying base-ctor code across sibling types, so fall back to any .ctor otherwise.
            var ctors = candidates.Where(c => !c.IsStatic && c.Name == ".ctor").ToList();
            if (ctors.Count == 0)
                continue;

            var constructor = ctors.FirstOrDefault(c => ReferenceEquals(c.DeclaringType, allocatedType))
                            ?? ctors.FirstOrDefault(c => IsInBaseChain(allocatedType, c.DeclaringType))
                            ?? ctors[0];

            instruction.Operands[0] = constructor;
            changed = true;
        }

        return changed;
    }

    // Returns true if candidate is type itself or appears somewhere in type's base-type chain.
    private static bool IsInBaseChain(TypeAnalysisContext type, TypeAnalysisContext? candidate)
    {
        for (var current = type.BaseType; current != null; current = current.BaseType)
        {
            if (ReferenceEquals(current, candidate))
                return true;
            if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                break;
        }
        return false;
    }

    // Follow SSA copies from a local back to the Newobj that produced the value
    private static TypeAnalysisContext? AllocatedType(LocalVariable local, Dictionary<LocalVariable, Instruction> definitions)
    {
        var visited = new HashSet<LocalVariable>();

        while (visited.Add(local) && definitions.TryGetValue(local, out var definition))
        {
            switch (definition.OpCode)
            {
                case OpCode.Newobj:
                    return (definition.Operands[0] as LocalVariable)?.Type;
                case OpCode.Move when definition.Operands[1] is LocalVariable source:
                    local = source;
                    continue;
            }

            break;
        }

        return null;
    }

    /// <summary>
    /// Resolves calls whose address maps to more than one method by reading the runtime
    /// <c>MethodInfo*</c> the caller passes in, if there is one.
    /// </summary>
    public static bool ResolveCallsViaMethodInfo(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (!instruction.IsCall)
                continue;

            var target = instruction.Operands[0];

            if (!target.IsNumeric())
                //Already resolved
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue((ulong)target, out var candidates) || candidates.Count < 2)
                //Not a managed method at all
                continue;

            if (GetMethodInfoArgument(instruction) is not { RepresentedMethod: { } representedMethod })
                //No MethodInfo to work with
                continue;

            //Try to actually match on the method name so we don't just replace a call with something else.
            var representedBase = BaseMethodOf(representedMethod);
            if (!candidates.Any(candidate => ReferenceEquals(BaseMethodOf(candidate), representedBase)))
                continue;

            instruction.Operands[0] = representedMethod;
            changed = true;
        }

        return changed;
    }

    private static MethodAnalysisContext BaseMethodOf(MethodAnalysisContext method) =>
        method is ConcreteGenericMethodAnalysisContext { BaseMethodContext: { } baseMethod } ? baseMethod : method;

    private static RuntimeMethodInfoAnalysisContext? GetMethodInfoArgument(Instruction call)
    {
        var firstArg = call.OpCode == OpCode.CallVoid ? 1 : 2;

        for (var i = call.Operands.Count - 1; i >= firstArg; i--)
        {
            switch (call.Operands[i])
            {
                case RuntimeMethodInfoAnalysisContext methodInfo:
                    return methodInfo;
                case LocalVariable { Type: RuntimeMethodInfoAnalysisContext methodInfoLocal }:
                    return methodInfoLocal;
            }
        }

        return null;
    }

    private static void HandleKeyFunction(ApplicationAnalysisContext appContext, Instruction instruction, ulong target, BaseKeyFunctionAddresses kFA)
    {
        var method = "";
        if (target == kFA.il2cpp_codegen_initialize_method || target == kFA.il2cpp_codegen_initialize_runtime_metadata)
        {
            if (appContext.MetadataVersion < 27)
            {
                method = nameof(kFA.il2cpp_codegen_initialize_method);
            }
            else
            {
                method = nameof(kFA.il2cpp_codegen_initialize_runtime_metadata);
            }
        }
        else
        {
            var pairs = kFA.Pairs.ToList();
            var key = pairs.FirstOrDefault(pair => pair.Value == target).Key;
            if (key == null)
                return;
            method = key;
        }

        if (method != "")
        {
            instruction.Operands[0] = method;
        }
    }

    /// <summary>
    /// Attempts to resolve a field access as a nested field path: [base + offset] where offset is not
    /// a direct field of base's type, but falls within a reference-type field's allocation range.
    /// E.g. base.type = Outer, Outer.inner @ offset 8, Inner.x @ offset 4 → [base + 12] = inner.x.
    /// Supports arbitrary nesting depth by walking the field tree recursively.
    /// </summary>
    private static FieldReference? TryResolveNestedField(LocalVariable baseLocal, long targetOffset, TypeAnalysisContext containingType, int maxDepth = 4)
    {
        if (maxDepth <= 0 || containingType == null)
            return null;

        foreach (var field in containingType.Fields)
        {
            if (field.IsStatic || field.BackingData == null)
                continue;

            var fieldOffset = field.BackingData.FieldOffset;
            var fieldType = field.FieldType;

            // Skip value types that don't match exactly (they'd be inline, not a nested object ref)
            if (fieldType.IsValueType && !fieldType.IsEnumType)
                continue;

            // The target must be within this field's allocation (assuming reference fields are pointer-sized)
            // For class fields: offset > fieldOffset means the target is past this field's start.
            // We don't know the exact size of the referenced object, so we use the field's type's
            // smallest field offset as a heuristic lower bound for size.
            if (targetOffset <= fieldOffset)
                continue;

            // Try to find a direct child field of the referenced type at offset (targetOffset - fieldOffset)
            var nestedOffset = (int)(targetOffset - fieldOffset);
            var childField = fieldType.Fields.FirstOrDefault(f => f.BackingData?.FieldOffset == nestedOffset);

            if (childField != null)
                return new FieldReference(childField, baseLocal, (int)targetOffset);

            // Recurse deeper into the nested type
            var deeper = TryResolveNestedField(baseLocal, nestedOffset, fieldType, maxDepth - 1);
            if (deeper != null)
                return deeper;
        }

        return null;
    }

    // Because of il2cpp fields (like cctor_finished_or_no_cctor) [local @ reg+offset] sometimes can't be resolved, but this works for now
    private static void ResolveGetter(MethodAnalysisContext method)
    {
        if (!method.Name.StartsWith("get_"))
            return;

        // Default get: Return [this @ reg+offset]
        var instructions = method.ControlFlowGraph!.Instructions;
        if (instructions.Count == 1)
        {
            var instr = instructions[0];

            if (instr.OpCode != OpCode.Return
                || instr.Operands.Count < 1
                || instr.Operands[0] is not MemoryOperand memory
                || memory.Index != null || memory.Scale != 0
                || memory.Base is not LocalVariable local)
                return;

            var fieldName = $"<{method.Name[4..]}>k__BackingField";

            var field = method.DeclaringType!.Fields.Find(f => f.Name == fieldName);
            if (field == null)
                return;

            instr.Operands[0] = new FieldReference(field, local, (int)memory.Addend);
        }
    }

    /// <summary>
    /// Finds the field at an IL2CPP layout offset, walking up the base-type hierarchy so that
    /// accesses into inherited members resolve (their offset is relative to the full object layout,
    /// not just the most-derived type).
    /// </summary>
    private static FieldAnalysisContext? FindFieldByOffset(TypeAnalysisContext? type, long offset)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            var field = current.Fields.FirstOrDefault(f => f.BackingData?.FieldOffset == offset);
            if (field != null)
                return field;

            if (current.Namespace == "System" && current.Name is "Object" or "ValueType")
                break;
        }
        return null;
    }

    /// <summary>
    /// Resolves loads from the runtime RGCTX (Runtime Generic Context) table for generic methods and types
    /// into concrete <see cref="TypeAnalysisContext"/> or <see cref="RuntimeMethodInfoAnalysisContext"/> operands.
    /// </summary>
    public static bool ResolveRgctxUsages(MethodAnalysisContext method)
    {
        var methodRgctx = method.RgctXs;
        var typeRgctx = method.DeclaringType?.RgctXs ?? [];

        if (methodRgctx.Length == 0 && typeRgctx.Length == 0)
            return false;

        var ptrSize = method.AppContext.Binary.is32Bit ? 4 : 8;
        var methodInfoRgctxOffset = ptrSize * 7; // offset of rgctx_data in MethodInfo: 56 on 64-bit, 28 on 32-bit
        var classRgctxOffset = ptrSize * 10;     // offset of rgctx_data in Il2CppClass: 80 on 64-bit, 40 on 32-bit

        // 1. Identify which locals hold the method's or type's rgctx_data pointer.
        var methodRgctxLocals = new HashSet<LocalVariable>();
        var typeRgctxLocals = new HashSet<LocalVariable>();

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[0] is not LocalVariable dest)
                continue;

            if (instruction.Operands[1] is MemoryOperand mem && mem.Base is LocalVariable baseLocal)
            {
                // From MethodInfo* -> rgctx_data
                if ((baseLocal.IsMethodInfo || baseLocal.Name == "methodInfo") && mem.Addend == methodInfoRgctxOffset)
                {
                    methodRgctxLocals.Add(dest);
                }
                // From class* -> rgctx_data
                else if (mem.Addend == classRgctxOffset)
                {
                    typeRgctxLocals.Add(dest);
                }
            }
            // Propagate through moves
            else if (instruction.Operands[1] is LocalVariable srcLocal)
            {
                if (methodRgctxLocals.Contains(srcLocal))
                    methodRgctxLocals.Add(dest);
                else if (typeRgctxLocals.Contains(srcLocal))
                    typeRgctxLocals.Add(dest);
            }
        }

        var changed = false;

        // 2. Resolve [rgctxLocal + (slot * ptrSize)] loads.
        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[1] is not MemoryOperand memory || memory.Base is not LocalVariable baseLocal)
                continue;

            if (memory.Index != null || memory.Scale != 0 || memory.Addend < 0)
                continue;

            var isMethodRgctx = methodRgctxLocals.Contains(baseLocal);
            var isTypeRgctx = typeRgctxLocals.Contains(baseLocal);

            if (!isMethodRgctx && !isTypeRgctx)
            {
                // Heuristic fallback: if baseLocal is named "rgctx" or has methodInfo base and slot fits
                if (baseLocal.Name.ToLowerInvariant().Contains("rgctx"))
                {
                    if (methodRgctx.Length > 0)
                        isMethodRgctx = true;
                    else if (typeRgctx.Length > 0)
                        isTypeRgctx = true;
                }
            }

            if (!isMethodRgctx && !isTypeRgctx)
                continue;

            var slotIndex = (int)(memory.Addend / ptrSize);

            Il2CppRGCTXDefinition? rgctxDef = null;
            if (isMethodRgctx && slotIndex < methodRgctx.Length)
                rgctxDef = methodRgctx[slotIndex];
            else if (isTypeRgctx && slotIndex < typeRgctx.Length)
                rgctxDef = typeRgctx[slotIndex];
            else if (slotIndex < methodRgctx.Length)
                rgctxDef = methodRgctx[slotIndex];
            else if (slotIndex < typeRgctx.Length)
                rgctxDef = typeRgctx[slotIndex];

            if (rgctxDef == null)
                continue;

            switch (rgctxDef.type)
            {
                case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_TYPE:
                case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_CLASS:
                case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_ARRAY:
                {
                    var resolvedType = rgctxDef.Type?.ToContext(method.AppContext);
                    if (resolvedType != null)
                    {
                        instruction.Operands[1] = resolvedType;
                        if (instruction.Operands[0] is LocalVariable destLocal)
                            destLocal.Type = resolvedType;
                        changed = true;
                    }
                    break;
                }
                case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_METHOD:
                case Il2CppRGCTXDataType.IL2CPP_RGCTX_DATA_CONSTRAINED:
                {
                    var methodSpec = rgctxDef.MethodSpec;
                    if (methodSpec?.MethodDefinition != null)
                    {
                        var resolvedMethod = method.AppContext.ResolveContextForMethod(methodSpec.MethodDefinition);
                        if (resolvedMethod != null)
                        {
                            var rmi = new RuntimeMethodInfoAnalysisContext(resolvedMethod, resolvedMethod.DeclaringType?.DeclaringAssembly ?? method.DeclaringType?.DeclaringAssembly!);
                            instruction.Operands[1] = rmi;
                            if (instruction.Operands[0] is LocalVariable destLocal)
                                destLocal.Type = rmi;
                            changed = true;
                        }
                    }
                    break;
                }
            }
        }

        return changed;
    }
}
