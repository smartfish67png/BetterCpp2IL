using System.Collections.Generic;
using System.CodeDom.Compiler;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.OutputFormats;

/// <summary>
/// Lightweight AST for C# source reconstruction.
/// Used as an intermediate representation between ISIL instructions and text output,
/// enabling simplification passes that improve readability.
/// </summary>
public abstract class CsExpression
{
    public abstract string Emit();

    public override string ToString() => Emit();
}

public class LiteralExpression : CsExpression
{
    public string Value { get; }
    public LiteralExpression(string value) { Value = value; }
    public override string Emit() => Value;
}

public class LocalVariableExpression : CsExpression
{
    public LocalVariable Variable { get; }
    public LocalVariableExpression(LocalVariable variable) { Variable = variable; }
    public override string Emit() => Variable.Name;
}

public class FieldAccessExpression : CsExpression
{
    public CsExpression Target { get; }
    public string FieldName { get; }
    public FieldAccessExpression(CsExpression target, string fieldName)
    {
        Target = target;
        FieldName = fieldName;
    }
    public override string Emit() => $"{Target.Emit()}.{FieldName}";
}

public class MethodCallExpression : CsExpression
{
    public CsExpression? Target { get; }
    public string MethodName { get; }
    public List<CsExpression> Arguments { get; }
    public bool IsStatic { get; }
    public bool IsConstructor { get; }
    public string? TypeName { get; }

    public MethodCallExpression(CsExpression? target, string methodName, List<CsExpression> arguments,
        bool isStatic = false, bool isConstructor = false, string? typeName = null)
    {
        Target = target;
        MethodName = methodName;
        Arguments = arguments;
        IsStatic = isStatic;
        IsConstructor = isConstructor;
        TypeName = typeName;
    }

    public override string Emit()
    {
        if (IsConstructor)
        {
            var args = string.Join(", ", Arguments.ConvertAll(a => a.Emit()));
            return $"new {TypeName ?? MethodName}({args})";
        }

        var targetStr = Target?.Emit();
        var argsStr = string.Join(", ", Arguments.ConvertAll(a => a.Emit()));

        if (IsStatic)
            return $"{TypeName ?? "unknown"}.{MethodName}({argsStr})";

        if (targetStr != null)
            return $"{targetStr}.{MethodName}({argsStr})";

        return $"{MethodName}({argsStr})";
    }
}

public class BinaryExpression : CsExpression
{
    public CsExpression Left { get; }
    public string Operator { get; }
    public CsExpression Right { get; }

    public BinaryExpression(CsExpression left, string @operator, CsExpression right)
    {
        Left = left;
        Operator = @operator;
        Right = right;
    }

    public override string Emit() => $"{Left.Emit()} {Operator} {Right.Emit()}";
}

public class UnaryExpression : CsExpression
{
    public string Operator { get; }
    public CsExpression Operand { get; }
    public bool IsPrefix { get; }

    public UnaryExpression(string @operator, CsExpression operand, bool isPrefix = true)
    {
        Operator = @operator;
        Operand = operand;
        IsPrefix = isPrefix;
    }

    public override string Emit() => IsPrefix
        ? $"{Operator}{Operand.Emit()}"
        : $"{Operand.Emit()}{Operator}";
}

public class NullConditionalExpression : CsExpression
{
    public CsExpression Target { get; }
    public string MemberName { get; }
    public List<CsExpression>? Arguments { get; }

    public NullConditionalExpression(CsExpression target, string memberName, List<CsExpression>? arguments = null)
    {
        Target = target;
        MemberName = memberName;
        Arguments = arguments;
    }

    public override string Emit()
    {
        var argsStr = Arguments != null
            ? $"({string.Join(", ", Arguments.ConvertAll(a => a.Emit()))})"
            : "";
        return $"{Target.Emit()}?.{MemberName}{argsStr}";
    }
}

public class NullCheckExpression : CsExpression
{
    public CsExpression Operand { get; }
    public bool IsNullCheck { get; }

    public NullCheckExpression(CsExpression operand, bool isNullCheck)
    {
        Operand = operand;
        IsNullCheck = isNullCheck;
    }

    public override string Emit() => IsNullCheck
        ? $"{Operand.Emit()} == null"
        : $"{Operand.Emit()} != null";
}

public class AssignmentExpression : CsExpression
{
    public CsExpression Target { get; }
    public CsExpression Value { get; }

    public AssignmentExpression(CsExpression target, CsExpression value)
    {
        Target = target;
        Value = value;
    }

    public override string Emit() => $"{Target.Emit()} = {Value.Emit()}";
}

public class ParenthesizedExpression : CsExpression
{
    public CsExpression Inner { get; }
    public ParenthesizedExpression(CsExpression inner) { Inner = inner; }
    public override string Emit() => $"({Inner.Emit()})";
}

public class IndexerAccessExpression : CsExpression
{
    public CsExpression Target { get; }
    public CsExpression Index { get; }

    public IndexerAccessExpression(CsExpression target, CsExpression index)
    {
        Target = target;
        Index = index;
    }

    public override string Emit() => $"{Target.Emit()}[{Index.Emit()}]";
}

public class PropertyAccessExpression : CsExpression
{
    public CsExpression Target { get; }
    public string PropertyName { get; }

    public PropertyAccessExpression(CsExpression target, string propertyName)
    {
        Target = target;
        PropertyName = propertyName;
    }

    public override string Emit() => $"{Target.Emit()}.{PropertyName}";
}

// Statements
public abstract class CsStatement
{
    public abstract void Emit(IndentedTextWriter writer, int indent);
}

public class BreakStatement : CsStatement
{
    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine("break;");
    }
}

public class ContinueStatement : CsStatement
{
    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine("continue;");
    }
}

public class WhileStatement : CsStatement
{
    public CsExpression Condition { get; }
    public CsBlock Body { get; }

    public WhileStatement(CsExpression condition, CsBlock body)
    {
        Condition = condition;
        Body = body;
    }

    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine($"while ({Condition.Emit()})");
        Body.Emit(writer, indent);
    }
}

public class DoWhileStatement : CsStatement
{
    public CsExpression Condition { get; }
    public CsBlock Body { get; }

    public DoWhileStatement(CsExpression condition, CsBlock body)
    {
        Condition = condition;
        Body = body;
    }

    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine("do");
        Body.Emit(writer, indent);
        writer.Write(indentStr);
        writer.WriteLine($"while ({Condition.Emit()});");
    }
}

public class ForStatement : CsStatement
{
    public CsStatement? Initializer { get; }
    public CsExpression? Condition { get; }
    public CsExpression? Increment { get; }
    public CsBlock Body { get; }

    public ForStatement(CsStatement? initializer, CsExpression? condition, CsExpression? increment, CsBlock body)
    {
        Initializer = initializer;
        Condition = condition;
        Increment = increment;
        Body = body;
    }

    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        var initStr = Initializer is ExpressionStatement exprStmt ? exprStmt.Expression.Emit() : "";
        var condStr = Condition?.Emit() ?? "";
        var incStr = Increment?.Emit() ?? "";
        writer.WriteLine($"for ({initStr}; {condStr}; {incStr})");
        Body.Emit(writer, indent);
    }
}

public class SwitchCase
{
    public List<CsExpression> CaseValues { get; } = new(); // Empty = default case
    public CsBlock Body { get; } = new();
}

public class SwitchStatement : CsStatement
{
    public CsExpression Expression { get; }
    public List<SwitchCase> Cases { get; } = new();

    public SwitchStatement(CsExpression expression, List<SwitchCase> cases)
    {
        Expression = expression;
        Cases = cases;
    }

    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine($"switch ({Expression.Emit()})");
        writer.Write(indentStr);
        writer.WriteLine("{");
        foreach (var c in Cases)
        {
            if (c.CaseValues.Count == 0)
            {
                writer.Write(new string('\t', indent + 1));
                writer.WriteLine("default:");
            }
            else
            {
                foreach (var val in c.CaseValues)
                {
                    writer.Write(new string('\t', indent + 1));
                    writer.WriteLine($"case {val.Emit()}:");
                }
            }
            c.Body.Emit(writer, indent + 2);
            writer.Write(new string('\t', indent + 2));
            writer.WriteLine("break;");
        }
        writer.Write(indentStr);
        writer.WriteLine("}");
    }
}

public class ExpressionStatement : CsStatement
{
    public CsExpression Expression { get; set; }
    public ExpressionStatement(CsExpression expression) { Expression = expression; }
    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine($"{Expression.Emit()};");
    }
}

public class ReturnStatement : CsStatement
{
    public CsExpression? Value { get; }
    public ReturnStatement(CsExpression? value) { Value = value; }
    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine(Value != null ? $"return {Value.Emit()};" : "return;");
    }
}

public class IfStatement : CsStatement
{
    public CsExpression Condition { get; }
    public CsBlock ThenBlock { get; }
    public CsBlock? ElseBlock { get; }

    public IfStatement(CsExpression condition, CsBlock thenBlock, CsBlock? elseBlock = null)
    {
        Condition = condition;
        ThenBlock = thenBlock;
        ElseBlock = elseBlock;
    }

    public override void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine($"if ({Condition.Emit()})");
        ThenBlock.Emit(writer, indent);

        if (ElseBlock != null && ElseBlock.Statements.Count > 0)
        {
            writer.Write(indentStr);
            writer.WriteLine("else");
            ElseBlock.Emit(writer, indent);
        }
    }
}

public class CsBlock
{
    public List<CsStatement> Statements { get; } = new();

    public void Emit(IndentedTextWriter writer, int indent)
    {
        var indentStr = new string('\t', indent);
        writer.Write(indentStr);
        writer.WriteLine("{");
        foreach (var stmt in Statements)
            stmt.Emit(writer, indent + 1);
        writer.Write(indentStr);
        writer.WriteLine("}");
    }
}

public class MethodBody
{
    public CsBlock TopLevel { get; } = new();

    public void Emit(IndentedTextWriter writer, int indent)
    {
        TopLevel.Emit(writer, indent);
    }
}
