using System;
using System.Collections.Generic;
using System.Linq;

namespace Cpp2IL.Core.OutputFormats;

/// <summary>
/// Applies simplification passes to a CSharp AST to improve readability.
/// </summary>
public static class CSharpAstSimplifier
{
    public static void Simplify(MethodBody body)
    {
        var maxIterations = 10;
        for (var i = 0; i < maxIterations; i++)
        {
            var changed = false;
            changed |= InlineReturnValues(body.TopLevel);
            changed |= FlattenGuardChecks(body.TopLevel);
            changed |= RemoveEmptyIfBodies(body.TopLevel);
            changed |= InlineSingleUseVariables(body.TopLevel);
            changed |= SimplifySelfAccessPatterns(body.TopLevel);
            if (!changed) break;
        }
    }

    /// <summary>
    /// Converts "returnValue = expr; return returnValue;" to "return expr;"
    /// </summary>
    private static bool InlineReturnValues(CsBlock block)
    {
        var changed = false;
        for (var i = 0; i < block.Statements.Count - 1; i++)
        {
            if (block.Statements[i] is ExpressionStatement { Expression: AssignmentExpression assign }
                && block.Statements[i + 1] is ReturnStatement ret
                && ret.Value is LocalVariableExpression retLocal
                && assign.Target is LocalVariableExpression assignLocal
                && assignLocal.Variable == retLocal.Variable)
            {
                block.Statements[i + 1] = new ReturnStatement(assign.Value);
                block.Statements.RemoveAt(i);
                changed = true;
                i--;
            }
        }

        // Recurse into sub-blocks
        foreach (var stmt in block.Statements)
        {
            if (stmt is IfStatement ifStmt)
            {
                changed |= InlineReturnValues(ifStmt.ThenBlock);
                if (ifStmt.ElseBlock != null)
                    changed |= InlineReturnValues(ifStmt.ElseBlock);
            }
        }

        return changed;
    }

    /// <summary>
    /// Flattens nested null checks: if (a != null) { if (b != null) { ... } }
    /// becomes: if (a != null && b != null) { ... }
    /// Also converts "if (x == null) {} else { body; }" to "if (x != null) { body; }"
    /// </summary>
    private static bool FlattenGuardChecks(CsBlock block)
    {
        var changed = false;

        // Convert empty-true-branch patterns: if (x == null) {} else { body; } -> if (x != null) { body; }
        for (var i = 0; i < block.Statements.Count; i++)
        {
            if (block.Statements[i] is IfStatement ifStmt
                && ifStmt.ThenBlock.Statements.Count == 0
                && ifStmt.ElseBlock != null
                && ifStmt.ElseBlock.Statements.Count > 0)
            {
                // Negate the condition
                var negatedCondition = NegateExpression(ifStmt.Condition);
                block.Statements[i] = new IfStatement(negatedCondition, ifStmt.ElseBlock);
                changed = true;
            }
        }

        // Flatten nested guard checks
        for (var i = 0; i < block.Statements.Count; i++)
        {
            if (block.Statements[i] is IfStatement ifStmt
                && ifStmt.ElseBlock == null
                && ifStmt.ThenBlock.Statements.Count == 1
                && ifStmt.ThenBlock.Statements[0] is IfStatement innerIf
                && innerIf.ElseBlock == null)
            {
                // Combine conditions: if (a) { if (b) { ... } } -> if (a && b) { ... }
                var combined = new BinaryExpression(
                    AddParensIfNeeded(ifStmt.Condition),
                    "&&",
                    AddParensIfNeeded(innerIf.Condition));
                block.Statements[i] = new IfStatement(combined, innerIf.ThenBlock);
                changed = true;
            }
        }

        // Recurse into sub-blocks
        foreach (var stmt in block.Statements)
        {
            if (stmt is IfStatement ifStmt2)
            {
                changed |= FlattenGuardChecks(ifStmt2.ThenBlock);
                if (ifStmt2.ElseBlock != null)
                    changed |= FlattenGuardChecks(ifStmt2.ElseBlock);
            }
        }

        return changed;
    }

    /// <summary>
    /// Removes empty if bodies when there's an else block.
    /// Converts "if (cond) {} else { body; }" to "if (!cond) { body; }"
    /// </summary>
    private static bool RemoveEmptyIfBodies(CsBlock block)
    {
        var changed = false;
        for (var i = 0; i < block.Statements.Count; i++)
        {
            if (block.Statements[i] is IfStatement ifStmt
                && ifStmt.ThenBlock.Statements.Count == 0
                && ifStmt.ElseBlock != null
                && ifStmt.ElseBlock.Statements.Count > 0)
            {
                var negatedCondition = NegateExpression(ifStmt.Condition);
                block.Statements[i] = new IfStatement(negatedCondition, ifStmt.ElseBlock);
                changed = true;
            }
        }

        foreach (var stmt in block.Statements)
        {
            if (stmt is IfStatement ifStmt)
            {
                changed |= RemoveEmptyIfBodies(ifStmt.ThenBlock);
                if (ifStmt.ElseBlock != null)
                    changed |= RemoveEmptyIfBodies(ifStmt.ElseBlock);
            }
        }

        return changed;
    }

    /// <summary>
    /// Inlines variables that are assigned once and used once immediately after.
    /// Pattern: x = expr; y = foo(x); -> y = foo(expr);
    /// </summary>
    private static bool InlineSingleUseVariables(CsBlock block)
    {
        var changed = false;

        // Build usage map for the block
        var assignments = new Dictionary<string, CsExpression>();
        var assignmentIndices = new Dictionary<string, int>();
        var usageCounts = new Dictionary<string, int>();

        for (var i = 0; i < block.Statements.Count; i++)
        {
            if (block.Statements[i] is ExpressionStatement { Expression: AssignmentExpression assign }
                && assign.Target is LocalVariableExpression assignLocal)
            {
                var name = assignLocal.Variable.Name;
                assignments[name] = assign.Value;
                assignmentIndices[name] = i;
                usageCounts.TryGetValue(name, out var count);
                usageCounts[name] = count;
            }
            else
            {
                // Count usages in this statement
                CountVariableUsages(block.Statements[i], usageCounts);
            }
        }

        // Inline variables that are assigned once and used once
        foreach (var kvp in assignments)
        {
            if (usageCounts.TryGetValue(kvp.Key, out var count) && count == 1
                && assignmentIndices.TryGetValue(kvp.Key, out var assignIdx))
            {
                // Find the usage and replace it
                var replaced = false;
                for (var i = assignIdx + 1; i < block.Statements.Count && !replaced; i++)
                {
                    replaced = ReplaceVariableInStatement(block.Statements[i], kvp.Key, kvp.Value);
                }

                if (replaced)
                {
                    block.Statements.RemoveAt(assignIdx);
                    changed = true;
                    break; // Restart after modification
                }
            }
        }

        return changed;
    }

    /// <summary>
    /// Simplifies self-access patterns like "x.Method(x)" to "x.Method()"
    /// and collapses property getters/setters, indexers, and operator overloads.
    /// </summary>
    private static bool SimplifySelfAccessPatterns(CsBlock block)
    {
        var changed = false;
        for (var i = 0; i < block.Statements.Count; i++)
        {
            var stmt = block.Statements[i];
            if (stmt is ExpressionStatement exprStmt)
            {
                var newExpr = SimplifyExpression(exprStmt.Expression);
                if (newExpr != exprStmt.Expression)
                {
                    exprStmt.Expression = newExpr;
                    changed = true;
                }
            }
            else if (stmt is IfStatement ifStmt)
            {
                var newCond = SimplifyExpression(ifStmt.Condition);
                if (newCond != ifStmt.Condition)
                {
                    block.Statements[i] = new IfStatement(newCond, ifStmt.ThenBlock, ifStmt.ElseBlock);
                    changed = true;
                }
                changed |= SimplifySelfAccessPatterns(ifStmt.ThenBlock);
                if (ifStmt.ElseBlock != null)
                    changed |= SimplifySelfAccessPatterns(ifStmt.ElseBlock);
            }
            else if (stmt is WhileStatement whileStmt)
            {
                changed |= SimplifySelfAccessPatterns(whileStmt.Body);
            }
            else if (stmt is DoWhileStatement doWhileStmt)
            {
                changed |= SimplifySelfAccessPatterns(doWhileStmt.Body);
            }
            else if (stmt is ForStatement forStmt)
            {
                changed |= SimplifySelfAccessPatterns(forStmt.Body);
            }
            else if (stmt is SwitchStatement switchStmt)
            {
                foreach (var c in switchStmt.Cases)
                    changed |= SimplifySelfAccessPatterns(c.Body);
            }
        }
        return changed;
    }

    private static CsExpression SimplifyExpression(CsExpression expr)
    {
        if (expr is MethodCallExpression call)
        {
            // Simplify arguments first
            for (var i = 0; i < call.Arguments.Count; i++)
                call.Arguments[i] = SimplifyExpression(call.Arguments[i]);

            // Indexer getter: obj.get_Item(index) -> obj[index]
            if (call.MethodName == "get_Item" && call.Arguments.Count == 1 && call.Target != null)
            {
                return new IndexerAccessExpression(call.Target, call.Arguments[0]);
            }

            // Indexer setter: obj.set_Item(index, value) -> obj[index] = value
            if (call.MethodName == "set_Item" && call.Arguments.Count == 2 && call.Target != null)
            {
                return new AssignmentExpression(new IndexerAccessExpression(call.Target, call.Arguments[0]), call.Arguments[1]);
            }

            // Property getter: obj.get_Property() -> obj.Property
            if (call.MethodName.StartsWith("get_") && call.Arguments.Count == 0 && call.Target != null)
            {
                var propName = call.MethodName.Substring(4);
                return new PropertyAccessExpression(call.Target, propName);
            }

            // Property setter: obj.set_Property(val) -> obj.Property = val
            if (call.MethodName.StartsWith("set_") && call.Arguments.Count == 1 && call.Target != null)
            {
                var propName = call.MethodName.Substring(4);
                return new AssignmentExpression(new PropertyAccessExpression(call.Target, propName), call.Arguments[0]);
            }

            // Binary Operator Overloads: Type.op_Addition(a, b) -> a + b
            if (call.IsStatic && call.Arguments.Count == 2 && call.MethodName.StartsWith("op_"))
            {
                var op = call.MethodName switch
                {
                    "op_Addition" => "+",
                    "op_Subtraction" => "-",
                    "op_Multiply" => "*",
                    "op_Division" => "/",
                    "op_Modulus" => "%",
                    "op_Equality" => "==",
                    "op_Inequality" => "!=",
                    "op_GreaterThan" => ">",
                    "op_LessThan" => "<",
                    "op_GreaterThanOrEqual" => ">=",
                    "op_LessThanOrEqual" => "<=",
                    "op_BitwiseAnd" => "&",
                    "op_BitwiseOr" => "|",
                    "op_ExclusiveOr" => "^",
                    _ => null
                };
                if (op != null)
                    return new BinaryExpression(call.Arguments[0], op, call.Arguments[1]);
            }

            // Unary Operator Overloads: Type.op_UnaryNegation(a) -> -a
            if (call.IsStatic && call.Arguments.Count == 1 && call.MethodName.StartsWith("op_"))
            {
                var op = call.MethodName switch
                {
                    "op_UnaryNegation" => "-",
                    "op_LogicalNot" => "!",
                    "op_OnesComplement" => "~",
                    "op_Increment" => "++",
                    "op_Decrement" => "--",
                    _ => null
                };
                if (op != null)
                    return new UnaryExpression(op, call.Arguments[0]);
            }

            // Remove self-referencing arguments: foo(x, x) -> foo(x)
            if (call.Target != null && call.Arguments.Count > 0 && call.Arguments[0] is LocalVariableExpression firstArg
                && call.Target is LocalVariableExpression target
                && firstArg.Variable == target.Variable)
            {
                call.Arguments.RemoveAt(0);
                return call;
            }
        }
        else if (expr is AssignmentExpression assign)
        {
            return new AssignmentExpression(SimplifyExpression(assign.Target), SimplifyExpression(assign.Value));
        }
        else if (expr is BinaryExpression binary)
        {
            return new BinaryExpression(SimplifyExpression(binary.Left), binary.Operator, SimplifyExpression(binary.Right));
        }

        return expr;
    }

    private static CsExpression NegateExpression(CsExpression expr)
    {
        if (expr is NullCheckExpression nullCheck)
            return new NullCheckExpression(nullCheck.Operand, !nullCheck.IsNullCheck);

        if (expr is UnaryExpression unary && unary.Operator == "!")
            return unary.Operand;

        if (expr is BinaryExpression binary)
        {
            var negatedOp = binary.Operator switch
            {
                "==" => "!=",
                "!=" => "==",
                ">" => "<=",
                "<" => ">=",
                ">=" => "<",
                "<=" => ">",
                _ => null
            };

            if (negatedOp != null)
                return new BinaryExpression(binary.Left, negatedOp, binary.Right);
        }

        return new UnaryExpression("!", AddParensIfNeeded(expr));
    }

    private static CsExpression AddParensIfNeeded(CsExpression expr)
    {
        if (expr is BinaryExpression || expr is UnaryExpression)
            return new ParenthesizedExpression(expr);
        return expr;
    }

    private static void CountVariableUsages(CsStatement stmt, Dictionary<string, int> counts)
    {
        switch (stmt)
        {
            case ExpressionStatement exprStmt:
                CountInExpression(exprStmt.Expression, counts);
                break;
            case ReturnStatement retStmt:
                if (retStmt.Value != null) CountInExpression(retStmt.Value, counts);
                break;
            case IfStatement ifStmt:
                CountInExpression(ifStmt.Condition, counts);
                foreach (var s in ifStmt.ThenBlock.Statements) CountVariableUsages(s, counts);
                if (ifStmt.ElseBlock != null)
                    foreach (var s in ifStmt.ElseBlock.Statements) CountVariableUsages(s, counts);
                break;
        }
    }

    private static void CountInExpression(CsExpression expr, Dictionary<string, int> counts)
    {
        switch (expr)
        {
            case LocalVariableExpression local:
                counts.TryGetValue(local.Variable.Name, out var count);
                counts[local.Variable.Name] = count + 1;
                break;
            case AssignmentExpression assign:
                CountInExpression(assign.Target, counts);
                CountInExpression(assign.Value, counts);
                break;
            case BinaryExpression binary:
                CountInExpression(binary.Left, counts);
                CountInExpression(binary.Right, counts);
                break;
            case UnaryExpression unary:
                CountInExpression(unary.Operand, counts);
                break;
            case MethodCallExpression call:
                if (call.Target != null) CountInExpression(call.Target, counts);
                foreach (var arg in call.Arguments) CountInExpression(arg, counts);
                break;
            case FieldAccessExpression fieldAccess:
                CountInExpression(fieldAccess.Target, counts);
                break;
        }
    }

    private static bool ReplaceVariableInStatement(CsStatement stmt, string varName, CsExpression replacement)
    {
        switch (stmt)
        {
            case ExpressionStatement exprStmt:
                return ReplaceInExpression(exprStmt.Expression, varName, replacement);
            case ReturnStatement retStmt:
                if (retStmt.Value != null) return ReplaceInExpression(retStmt.Value, varName, replacement);
                break;
            case IfStatement ifStmt:
                return ReplaceInExpression(ifStmt.Condition, varName, replacement);
        }
        return false;
    }

    private static bool ReplaceInExpression(CsExpression expr, string varName, CsExpression replacement)
    {
        if (expr is AssignmentExpression assign)
        {
            var changed = ReplaceInExpression(assign.Value, varName, replacement);
            if (changed) return true;
        }
        else if (expr is MethodCallExpression call)
        {
            for (var i = 0; i < call.Arguments.Count; i++)
            {
                if (call.Arguments[i] is LocalVariableExpression local
                    && local.Variable.Name == varName)
                {
                    call.Arguments[i] = replacement;
                    return true;
                }
            }
        }
        else if (expr is BinaryExpression binary)
        {
            if (ReplaceInExpression(binary.Left, varName, replacement)) return true;
            if (ReplaceInExpression(binary.Right, varName, replacement)) return true;
        }

        return false;
    }
}
