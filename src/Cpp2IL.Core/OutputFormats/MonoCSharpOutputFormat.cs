#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Mono;

namespace Cpp2IL.Core.OutputFormats;

/// <summary>
/// Output format for Mono (managed / JIT) Unity games. Produces a readable C# structural
/// dump (namespaces, types, fields, properties, events and methods) with the original IL
/// embedded as comments inside each method body. The assemblies themselves can be fed to a
/// mature decompiler (e.g. ILSpy) via the <c>mono_assemblies</c> output format.
/// </summary>
public class MonoCSharpOutputFormat : Cpp2IlOutputFormat
{
    public override string OutputFormatId => "mono_csharp";
    public override string OutputFormatName => "Mono C# Structural Dump";

    private static readonly HashSet<char> InvalidPathChars = new(Path.GetInvalidFileNameChars());

    public override void DoOutput(ApplicationAnalysisContext context, string outputRoot)
    {
        var mono = MonoGameContext.Current ?? throw new InvalidOperationException("No Mono game context loaded.");
        outputRoot = Path.Combine(outputRoot, "MonoCSharp");

        var numAssemblies = mono.Assemblies.Count;
        var i = 1;
        foreach (var assemblyInfo in mono.Assemblies)
        {
            Logger.InfoNewline($"Processing Mono assembly {i++} of {numAssemblies}: {assemblyInfo.Assembly.Name}", "MonoCSharp");

            var assemblyClean = Sanitize((string)assemblyInfo.Assembly.Name ?? Path.GetFileNameWithoutExtension(assemblyInfo.OriginalPath));

            foreach (var type in assemblyInfo.AllTypes)
            {
                var ns = type.Namespace?.ToString() ?? "";
                var typeName = type.Name.ToString();
                if (string.IsNullOrEmpty(ns) && (typeName == "<Module>" || typeName.StartsWith("<")))
                    continue;

                try
                {
                    var sb = new StringBuilder();
                    EmitType(type, sb, 0);

                    var dir = Path.Combine(new[] { outputRoot, assemblyClean }.Concat(ns.Split('.').Where(s => s.Length > 0)).ToArray());
                    Directory.CreateDirectory(dir);

                    var fileName = Sanitize(typeName) + ".cs";
                    File.WriteAllText(Path.Combine(dir, fileName), sb.ToString());
                }
                catch (Exception e)
                {
                    Logger.WarnNewline($"  Failed to emit type {type.FullName}: {e.Message}", "MonoCSharp");
                }
            }
        }
    }

    private static void EmitType(TypeDefinition type, StringBuilder sb, int indent)
    {
        if (type.IsEnum)
        {
            EmitEnum(type, sb, indent);
            return;
        }

        if (IsDelegate(type))
        {
            EmitDelegate(type, sb, indent);
            return;
        }

        var isInterface = type.IsInterface;
        var isStruct = type.IsValueType && !isInterface;

        sb.AppendIndent(indent).Append(GetTypeVisibility(type));
        if (type.IsAbstract && !isInterface) sb.Append(" abstract");
        if (type.IsSealed && !isInterface) sb.Append(" sealed");
        if (type.IsSealed && type.IsAbstract) sb.Append(" static");

        sb.Append(' ');
        if (isInterface) sb.Append("interface ");
        else if (isStruct) sb.Append("struct ");
        else sb.Append("class ");

        sb.Append(type.Name.ToString().WithoutGenericArity());

        EmitGenericParameters(type.GenericParameters, sb);

        var baseAndInterfaces = new List<string>();
        if (!isInterface && !isStruct && type.BaseType != null)
        {
            var baseName = type.BaseType.Name.ToString();
            //Don't bother listing System.Object as a base.
            if (!(baseName == "Object" && (type.BaseType.Namespace?.ToString() ?? "") == "System"))
                baseAndInterfaces.Add(type.BaseType.ToCSharpType());
        }

        foreach (var iface in type.Interfaces)
            baseAndInterfaces.Add(iface.Interface.ToCSharpType());

        if (baseAndInterfaces.Count > 0)
            sb.Append(" : ").Append(string.Join(", ", baseAndInterfaces));

        sb.AppendLine();
        sb.AppendIndent(indent).AppendLine("{");

        foreach (var field in type.Fields)
            EmitField(field, sb, indent + 1);

        if (type.Fields.Count > 0 && type.Properties.Count + type.Events.Count + type.Methods.Count > 0)
            sb.AppendLine();

        var skipMethods = new HashSet<MethodDefinition>();
        foreach (var property in type.Properties)
        {
            EmitProperty(property, sb, indent + 1);
            if (property.GetMethod != null) skipMethods.Add(property.GetMethod);
            if (property.SetMethod != null) skipMethods.Add(property.SetMethod);
        }

        foreach (var evt in type.Events)
        {
            EmitEvent(evt, sb, indent + 1);
            if (evt.AddMethod != null) skipMethods.Add(evt.AddMethod);
            if (evt.RemoveMethod != null) skipMethods.Add(evt.RemoveMethod);
        }

        foreach (var method in type.Methods)
        {
            if (method.IsSpecialName) continue; //operator overloads omitted from method list to keep output clean
            if (skipMethods.Contains(method)) continue;
            EmitMethod(method, sb, indent + 1);
        }

        foreach (var nested in type.NestedTypes)
        {
            sb.AppendLine();
            EmitType(nested, sb, indent + 1);
        }

        sb.AppendIndent(indent).AppendLine("}");
    }

    private static void EmitEnum(TypeDefinition type, StringBuilder sb, int indent)
    {
        var underlying = type.GetEnumUnderlyingType()?.ToCSharpType() ?? "int";
        sb.AppendIndent(indent).Append(GetTypeVisibility(type)).Append(" enum ").Append(type.Name.ToString().WithoutGenericArity());
        if (underlying != "int")
            sb.Append(" : ").Append(underlying);
        sb.AppendLine();
        sb.AppendIndent(indent).AppendLine("{");
        foreach (var field in type.Fields)
        {
            if (field.IsStatic && field.Constant != null)
            {
                var valStr = FormatConstantValue(field.Constant.Value);
                sb.AppendIndent(indent + 1).Append(field.Name.ToString()).Append(" = ").Append(valStr).AppendLine(",");
            }
        }
        sb.AppendIndent(indent).AppendLine("}");
    }

    private static void EmitDelegate(TypeDefinition type, StringBuilder sb, int indent)
    {
        var invoke = type.Methods.FirstOrDefault(m => m.Name.ToString() == "Invoke");
        sb.AppendIndent(indent).Append(GetTypeVisibility(type)).Append(" delegate ");
        if (invoke != null && invoke.Signature != null)
        {
            sb.Append(invoke.Signature.ReturnType.ToCSharpType()).Append(' ');
            sb.Append(type.Name.ToString().WithoutGenericArity());
            EmitGenericParameters(type.GenericParameters, sb);
            EmitParameters(invoke, sb);
        }
        else
        {
            sb.Append("void ").Append(type.Name.ToString().WithoutGenericArity()).Append("()");
        }
        sb.AppendLine(";");
    }

    private static void EmitField(FieldDefinition field, StringBuilder sb, int indent)
    {
        sb.AppendIndent(indent).Append(GetFieldVisibility(field)).Append(' ');
        if (field.IsStatic) sb.Append("static ");
        if (field.IsInitOnly) sb.Append("readonly ");
        if (field.IsLiteral) sb.Append("const ");

        if (field.Signature != null)
            sb.Append(field.Signature.FieldType.ToCSharpType());
        else
            sb.Append("object");

        sb.Append(' ').Append(field.Name.ToString());

        if (field.IsLiteral && field.Constant != null)
            sb.Append(" = ").Append(FormatConstantValue(field.Constant.Value));

        sb.AppendLine(";");
    }

    private static void EmitProperty(PropertyDefinition property, StringBuilder sb, int indent)
    {
        sb.AppendIndent(indent).Append(GetMethodVisibility(property.GetMethod ?? property.SetMethod)).Append(' ');

        var returnType = property.Signature?.ReturnType;
        sb.Append(returnType?.ToCSharpType() ?? "object").Append(' ').Append(property.Name.ToString()).Append(" { ");

        if (property.GetMethod != null) sb.Append(property.GetMethod.IsPublic ? "get; " : "private get; ");
        if (property.SetMethod != null) sb.Append(property.SetMethod.IsPublic ? "set; " : "private set; ");

        sb.AppendLine("}");
    }

    private static void EmitEvent(EventDefinition evt, StringBuilder sb, int indent)
    {
        sb.AppendIndent(indent).Append(GetMethodVisibility(evt.AddMethod ?? evt.RemoveMethod)).Append(" event ");
        sb.Append(evt.EventType.ToCSharpType()).Append(' ').Append(evt.Name.ToString()).AppendLine(";");
    }

    private static void EmitMethod(MethodDefinition method, StringBuilder sb, int indent)
    {
        sb.AppendIndent(indent).Append(GetMethodVisibility(method)).Append(' ');
        if (method.IsStatic) sb.Append("static ");
        if (method.IsAbstract) sb.Append("abstract ");
        else if (method.IsVirtual && method.IsFinal) sb.Append("sealed override ");
        else if (method.IsVirtual) sb.Append("virtual ");

        if (method.Signature != null)
            sb.Append(method.Signature.ReturnType.ToCSharpType());
        else
            sb.Append("void");
        sb.Append(' ').Append(method.Name.ToString().WithoutGenericArity());

        EmitGenericParameters(method.GenericParameters, sb);
        EmitParameters(method, sb);

        if (method.IsAbstract)
        {
            sb.AppendLine(";");
            return;
        }

        sb.AppendLine();
        sb.AppendIndent(indent).AppendLine("{");

        if (method.CilMethodBody != null)
        {
            var body = method.CilMethodBody;
            sb.AppendIndent(indent + 1).AppendLine("// IL disassembly:");
            foreach (var instruction in body.Instructions)
                sb.AppendIndent(indent + 1).AppendLine($"// IL_{instruction.Offset:X4}: {instruction}");
        }
        else
        {
            sb.AppendIndent(indent + 1).AppendLine("// (no body)");
        }

        sb.AppendIndent(indent + 1).AppendLine("throw new global::System.NotImplementedException();");
        sb.AppendIndent(indent).AppendLine("}");
    }

    private static void EmitParameters(MethodDefinition method, StringBuilder sb)
    {
        sb.Append('(');
        var first = true;
        foreach (var param in method.Parameters)
        {
            if (param.Index < 0) continue; //return-type pseudo-parameter
            if (!first) sb.Append(", ");
            first = false;

            var isByRef = param.ParameterType is ByReferenceTypeSignature;
            var paramSig = isByRef ? ((ByReferenceTypeSignature)param.ParameterType).BaseType : param.ParameterType;
            if (isByRef) sb.Append("ref ");
            sb.Append(paramSig.ToCSharpType()).Append(' ').Append(param.Name?.ToString() ?? $"param{param.Index}");
        }
        sb.Append(')');
    }

    private static void EmitGenericParameters(IEnumerable<GenericParameter> generics, StringBuilder sb)
    {
        var list = generics as IList<GenericParameter> ?? generics.ToList();
        if (list.Count == 0) return;

        sb.Append('<').Append(string.Join(", ", list.Select(g => g.Name.ToString()))).Append('>');
    }

    private static string FormatConstantValue(object value)
    {
        switch (value)
        {
            case null:
                return "";
            case DataBlobSignature blob when blob.Data != null && blob.Data.Length > 0:
                //Enum / primitive constants are stored as raw little-endian blobs.
                var data = blob.Data;
                return blob.Data.Length switch
                {
                    <= 1 => data[0].ToString(),
                    <= 2 => BitConverter.ToUInt16(data, 0).ToString(),
                    <= 4 => BitConverter.ToUInt32(data, 0).ToString(),
                    _ => BitConverter.ToUInt64(data, 0).ToString(),
                };
            default:
                return value.ToString();
        }
    }

    private static bool IsDelegate(TypeDefinition type)
    {
        if (type.BaseType == null) return false;
        var name = type.BaseType.Name.ToString();
        return name is "MulticastDelegate" or "Delegate";
    }

    private static string GetTypeVisibility(TypeDefinition type)
    {
        if (type.IsPublic || type.IsNestedPublic) return "public";
        if (type.IsNotPublic || type.IsNestedPrivate) return "internal";
        if (type.IsNestedFamily) return "protected";
        if (type.IsNestedAssembly) return "internal";
        if (type.IsNestedFamilyOrAssembly) return "protected internal";
        return "internal";
    }

    private static string GetFieldVisibility(FieldDefinition field)
    {
        if (field.IsPublic) return "public";
        if (field.IsPrivate) return "private";
        if (field.IsFamily) return "protected";
        if (field.IsAssembly) return "internal";
        if (field.IsFamilyOrAssembly) return "protected internal";
        return "private";
    }

    private static string GetMethodVisibility(MethodDefinition method)
    {
        if (method == null) return "public";
        if (method.IsPublic) return "public";
        if (method.IsPrivate) return "private";
        if (method.IsFamily) return "protected";
        if (method.IsAssembly) return "internal";
        if (method.IsFamilyOrAssembly) return "protected internal";
        return "private";
    }

    private static string Sanitize(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var c in input)
            sb.Append(InvalidPathChars.Contains(c) ? '_' : c);
        return sb.ToString();
    }
}

internal static class MonoNameExtensions
{
    public static string WithoutGenericArity(this string name)
    {
        var idx = name.IndexOf('`');
        return idx >= 0 ? name.Substring(0, idx) : name;
    }

    public static StringBuilder AppendIndent(this StringBuilder sb, int indent)
    {
        for (var i = 0; i < indent * 4; i++)
            sb.Append(' ');
        return sb;
    }
}
