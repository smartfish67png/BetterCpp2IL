using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.OutputFormats;

/// <summary>
/// Builds a CSharp AST from ISIL instruction streams.
/// </summary>
public class CSharpAstBuilder
{
    private readonly MethodAnalysisContext _method;
    private readonly HashSet<Block> _visitedBlocks = new();

    public CSharpAstBuilder(MethodAnalysisContext method)
    {
        _method = method;
    }

    public MethodBody Build()
    {
        var body = new MethodBody();
        if (_method.ControlFlowGraph == null)
            return body;

        BuildBlock(body.TopLevel, _method.ControlFlowGraph.EntryBlock);
        return body;
    }

    private void BuildBlock(CsBlock block, Block ilBlock)
    {
        if (!_visitedBlocks.Add(ilBlock))
            return;

        foreach (var instr in ilBlock.Instructions)
        {
            var stmt = BuildStatement(instr);
            if (stmt != null)
                block.Statements.Add(stmt);
        }

        // Handle control flow
        var lastInstr = ilBlock.Instructions.LastOrDefault();
        if (lastInstr?.OpCode == OpCode.ConditionalJump && ilBlock.Successors.Count >= 2)
        {
            var condition = FindConditionExpression(ilBlock);
            if (condition != null)
            {
                var trueBlock = ilBlock.Successors.Count > 1 ? ilBlock.Successors[1] : ilBlock.Successors[0];
                var falseBlock = ilBlock.Successors[0];

                var thenBlock = new CsBlock();
                BuildBlock(thenBlock, trueBlock);

                CsBlock? elseBlock = null;
                if (!_visitedBlocks.Contains(falseBlock))
                {
                    elseBlock = new CsBlock();
                    BuildBlock(elseBlock, falseBlock);
                }

                block.Statements.Add(new IfStatement(condition, thenBlock, elseBlock));
                return;
            }
        }

        // Follow successors
        foreach (var successor in ilBlock.Successors)
        {
            if (successor != _method.ControlFlowGraph!.ExitBlock && !_visitedBlocks.Contains(successor))
                BuildBlock(block, successor);
        }
    }

    private CsStatement? BuildStatement(Instruction instr)
    {
        switch (instr.OpCode)
        {
            case OpCode.Nop:
            case OpCode.Invalid:
            case OpCode.NotImplemented:
            case OpCode.ShiftStack:
            case OpCode.Jump:
            case OpCode.ConditionalJump:
                return null;

            case OpCode.Move when instr.Operands.Count >= 2:
                return BuildMove(instr);

            case OpCode.Call:
            case OpCode.CallVoid:
                return BuildCall(instr);

            case OpCode.Return:
                return BuildReturn(instr);

            case OpCode.Newobj:
                return BuildNewobj(instr);

            case OpCode.Add:
            case OpCode.Subtract:
            case OpCode.Multiply:
            case OpCode.Divide:
            case OpCode.ShiftLeft:
            case OpCode.ShiftRight:
            case OpCode.And:
            case OpCode.Or:
            case OpCode.Xor:
                return BuildBinaryOp(instr);

            case OpCode.Not:
            case OpCode.Negate:
                return BuildUnaryOp(instr);

            case OpCode.CheckEqual:
            case OpCode.CheckNotEqual:
            case OpCode.CheckGreater:
            case OpCode.CheckLess:
            case OpCode.CheckGreaterOrEqual:
            case OpCode.CheckLessOrEqual:
                return BuildComparison(instr);

            default:
                return null;
        }
    }

    private CsStatement BuildMove(Instruction instr)
    {
        var dest = BuildExpression(instr.Operands[0]);
        var src = BuildExpression(instr.Operands[1]);
        return new ExpressionStatement(new AssignmentExpression(dest, src));
    }

    private CsStatement BuildCall(Instruction instr)
    {
        if (instr.Operands.Count < 2)
            return new ExpressionStatement(new LiteralExpression("/* unknown call */"));

        CsExpression? target = null;
        string methodName;
        var args = new List<CsExpression>();

        if (instr.Operands[1] is MethodAnalysisContext method)
        {
            methodName = method.Name;
            var typeName = method.DeclaringType?.Name ?? "unknown";

            if (method.Name == ".ctor")
            {
                var dest = BuildExpression(instr.Operands[0]);
                for (var i = 2; i < instr.Operands.Count; i++)
                    args.Add(BuildExpression(instr.Operands[i]));

                return new ExpressionStatement(new AssignmentExpression(dest,
                    new MethodCallExpression(null, typeName, args, false, true, typeName)));
            }

            // Determine if static or instance call
            if (instr.Operands.Count > 2 && instr.Operands[2] is LocalVariable firstArg)
            {
                var firstArgExpr = BuildExpression(firstArg);
                // Check if first arg is the receiver (instance method)
                if (firstArg != method.ParameterLocals.FirstOrDefault())
                {
                    target = firstArgExpr;
                    args.Add(firstArgExpr);
                }
            }

            for (var i = 2; i < instr.Operands.Count; i++)
                args.Add(BuildExpression(instr.Operands[i]));

            var call = new MethodCallExpression(target, methodName, args, target == null,
                false, typeName);

            if (instr.OpCode == OpCode.Call && instr.Operands[0] is LocalVariable destLocal)
            {
                var dest = BuildExpression(destLocal);
                return new ExpressionStatement(new AssignmentExpression(dest, call));
            }

            return new ExpressionStatement(call);
        }

        return new ExpressionStatement(new LiteralExpression("/* extern call */"));
    }

    private CsStatement BuildReturn(Instruction instr)
    {
        if (instr.Operands.Count == 0)
            return new ReturnStatement(null);

        var value = BuildExpression(instr.Operands[0]);
        return new ReturnStatement(value);
    }

    private CsStatement BuildNewobj(Instruction instr)
    {
        if (instr.Operands.Count < 2)
            return new ExpressionStatement(new LiteralExpression("/* unknown newobj */"));

        var dest = BuildExpression(instr.Operands[0]);
        var typeName = FormatTypeOperand(instr.Operands[1]);
        var args = new List<CsExpression>();

        for (var i = 2; i < instr.Operands.Count; i++)
            args.Add(BuildExpression(instr.Operands[i]));

        return new ExpressionStatement(new AssignmentExpression(dest,
            new MethodCallExpression(null, typeName, args, false, true, typeName)));
    }

    private CsStatement BuildBinaryOp(Instruction instr)
    {
        if (instr.Operands.Count < 3)
            return new ExpressionStatement(new LiteralExpression("/* unknown binary op */"));

        var dest = BuildExpression(instr.Operands[0]);
        var left = BuildExpression(instr.Operands[1]);
        var right = BuildExpression(instr.Operands[2]);

        var op = instr.OpCode switch
        {
            OpCode.Add => "+",
            OpCode.Subtract => "-",
            OpCode.Multiply => "*",
            OpCode.Divide => "/",
            OpCode.ShiftLeft => "<<",
            OpCode.ShiftRight => ">>",
            OpCode.And => "&",
            OpCode.Or => "|",
            OpCode.Xor => "^",
            _ => "?"
        };

        return new ExpressionStatement(new AssignmentExpression(dest,
            new BinaryExpression(left, op, right)));
    }

    private CsStatement BuildUnaryOp(Instruction instr)
    {
        if (instr.Operands.Count < 2)
            return new ExpressionStatement(new LiteralExpression("/* unknown unary op */"));

        var dest = BuildExpression(instr.Operands[0]);
        var src = BuildExpression(instr.Operands[1]);

        var op = instr.OpCode switch
        {
            OpCode.Not => "~",
            OpCode.Negate => "-",
            _ => "?"
        };

        return new ExpressionStatement(new AssignmentExpression(dest,
            new UnaryExpression(op, src)));
    }

    private CsStatement BuildComparison(Instruction instr)
    {
        if (instr.Operands.Count < 3)
            return new ExpressionStatement(new LiteralExpression("/* unknown comparison */"));

        var dest = BuildExpression(instr.Operands[0]);
        var left = BuildExpression(instr.Operands[1]);
        var right = BuildExpression(instr.Operands[2]);

        var op = instr.OpCode switch
        {
            OpCode.CheckEqual => "==",
            OpCode.CheckNotEqual => "!=",
            OpCode.CheckGreater => ">",
            OpCode.CheckLess => "<",
            OpCode.CheckGreaterOrEqual => ">=",
            OpCode.CheckLessOrEqual => "<=",
            _ => "?"
        };

        return new ExpressionStatement(new AssignmentExpression(dest,
            new BinaryExpression(left, op, right)));
    }

    private CsExpression FindConditionExpression(Block block)
    {
        for (var i = block.Instructions.Count - 1; i >= 0; i--)
        {
            var instr = block.Instructions[i];
            if (instr.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual
                or OpCode.CheckGreater or OpCode.CheckLess
                or OpCode.CheckGreaterOrEqual or OpCode.CheckLessOrEqual))
                continue;

            if (instr.Operands.Count < 3)
                continue;

            // Boolean field pattern: field == 0 -> !field
            if (instr.OpCode is OpCode.CheckEqual or OpCode.CheckNotEqual
                && IsBooleanType(instr.Operands[1]) && IsBooleanZero(instr.Operands[2]))
            {
                var boolVal = GetBooleanZeroValue(instr.Operands[2]);
                var fieldExpr = BuildExpression(instr.Operands[1]);

                if (instr.OpCode == OpCode.CheckEqual)
                    return boolVal ? fieldExpr : new UnaryExpression("!", fieldExpr);
                else
                    return boolVal ? new UnaryExpression("!", fieldExpr) : fieldExpr;
            }

            var left = BuildExpression(instr.Operands[1]);
            var right = BuildExpression(instr.Operands[2]);

            // Null check for reference types
            if (IsZeroComparison(instr.Operands[2]) && IsLikelyReferenceType(instr.Operands[1]))
                right = new LiteralExpression("null");
            else if (IsZeroComparison(instr.Operands[1]) && IsLikelyReferenceType(instr.Operands[2]))
                left = new LiteralExpression("null");

            var op = instr.OpCode switch
            {
                OpCode.CheckEqual => "==",
                OpCode.CheckNotEqual => "!=",
                OpCode.CheckGreater => ">",
                OpCode.CheckLess => "<",
                OpCode.CheckGreaterOrEqual => ">=",
                OpCode.CheckLessOrEqual => "<=",
                _ => "?"
            };

            return new BinaryExpression(left, op, right);
        }

        return new LiteralExpression("true");
    }

    private CsExpression BuildExpression(object operand)
    {
        return operand switch
        {
            LocalVariable local => new LocalVariableExpression(local),
            FieldReference field => new FieldAccessExpression(
                BuildExpression(field.Local), field.Field.Name),
            string s => new LiteralExpression($"\"{EscapeString(s)}\""),
            int i => new LiteralExpression(i.ToString()),
            uint ui => new LiteralExpression(ui.ToString()),
            long l => new LiteralExpression(l.ToString()),
            ulong ul => new LiteralExpression(FormatULongOperand(ul)),
            float f => new LiteralExpression(FormatFloat(f)),
            double d => new LiteralExpression(d.ToString(CultureInfo.InvariantCulture)),
            bool b => new LiteralExpression(b ? "true" : "false"),
            TypeAnalysisContext type => new LiteralExpression(CsFileUtils.GetTypeName(type)),
            MethodAnalysisContext method => new LiteralExpression(
                $"{method.DeclaringType?.Name}.{method.Name}"),
            MemoryOperand mem => new LiteralExpression(FormatMemoryOperand(mem)),
            Instruction instr => new LiteralExpression($"@{instr.Index}"),
            Block block => new LiteralExpression($"Block_{block.ID}"),
            _ => new LiteralExpression($"/* {operand} */")
        };
    }

    // Utility methods
    private static string FormatFloat(float f)
    {
        if (float.IsNaN(f)) return "float.NaN";
        if (float.IsInfinity(f)) return f > 0 ? "float.PositiveInfinity" : "float.NegativeInfinity";
        return f.ToString("G", CultureInfo.InvariantCulture) + "f";
    }

    private static string FormatULongOperand(ulong ul)
    {
        return ul switch
        {
            0 => "0",
            1 => "1",
            0xFFFFFFFF => "-1",
            0xFFFFFF => "-1",
            _ => $"0x{ul:X}"
        };
    }

    private static string FormatMemoryOperand(MemoryOperand mem)
    {
        if (mem.Base is LocalVariable local && local.Type != null && mem.Addend > 0)
        {
            var field = local.Type.Fields.FirstOrDefault(f => f.BackingData?.FieldOffset == mem.Addend);
            if (field != null)
                return $"{local.Name}.{field.Name}";
        }

        var parts = new List<string>();
        if (mem.Base != null)
            parts.Add(mem.Base.ToString() ?? "?");
        if (mem.Addend != 0)
            parts.Add($"0x{mem.Addend:X}");
        return parts.Count > 0 ? $"/* [{string.Join(" + ", parts)}] */" : "/* [?] */";
    }

    private string FormatTypeOperand(object operand)
    {
        return operand switch
        {
            RuntimeClassTypeAnalysisContext classType => CsFileUtils.GetTypeName(classType.RepresentedType),
            TypeAnalysisContext type => CsFileUtils.GetTypeName(type),
            LocalVariable local => local.Type != null ? CsFileUtils.GetTypeName(local.Type) : "object",
            _ => "object"
        };
    }

    private static string EscapeString(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static bool IsZeroComparison(object operand) => operand switch
    {
        ulong ul => ul == 0,
        uint ui => ui == 0,
        int i => i == 0,
        long l => l == 0,
        _ => false
    };

    private static bool IsBooleanType(object operand) => operand is LocalVariable local
        && local.Type != null && local.Type.Name == "Boolean";

    private static bool IsBooleanZero(object operand) => operand switch
    {
        ulong ul => ul == 0 || ul == 1,
        uint ui => ui == 0 || ui == 1,
        int i => i == 0 || i == 1,
        long l => l == 0 || l == 1,
        _ => false
    };

    private static bool GetBooleanZeroValue(object operand) => operand switch
    {
        ulong ul => ul != 0,
        uint ui => ui != 0,
        int i => i != 0,
        long l => l != 0,
        _ => false
    };

    private static bool IsLikelyReferenceType(object operand)
    {
        if (operand is not LocalVariable local || local.Type == null)
            return false;
        var name = local.Type.Name;
        return name is not ("Int32" or "UInt32" or "Int64" or "UInt64"
            or "Int16" or "UInt16" or "SByte" or "Byte"
            or "Single" or "Double" or "Boolean" or "Char"
            or "IntPtr" or "UIntPtr" or "Decimal");
    }
}
