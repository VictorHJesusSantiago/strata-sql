using System;
using Strata.Core.Catalog;
using Strata.Core.Sql;

namespace Strata.Core.Optimizer;

/// <summary>
/// Passos de otimização lógica sobre expressões e consultas SQL:
/// dobra de constantes (constant folding) e eliminação de identidades booleanas.
/// </summary>
public static class LogicalOptimizerPasses
{
    public static SelectStmt OptimizeSelect(SelectStmt stmt)
    {
        ArgumentNullException.ThrowIfNull(stmt);
        SqlExpr? optimizedWhere = stmt.WhereClause is null ? null : FoldExpression(stmt.WhereClause);
        return stmt with { WhereClause = optimizedWhere };
    }

    public static SqlExpr FoldExpression(SqlExpr expr)
    {
        if (expr is not BinaryExpr bin)
        {
            return expr;
        }

        SqlExpr left = FoldExpression(bin.Left);
        SqlExpr right = FoldExpression(bin.Right);

        if (left is LiteralExpr { Type: ColumnType.Int, Value: long lv } &&
            right is LiteralExpr { Type: ColumnType.Int, Value: long rv })
        {
            switch (bin.Operator)
            {
                case "+": return new LiteralExpr(lv + rv, ColumnType.Int);
                case "-": return new LiteralExpr(lv - rv, ColumnType.Int);
                case "*": return new LiteralExpr(lv * rv, ColumnType.Int);
                case "/" when rv != 0: return new LiteralExpr(lv / rv, ColumnType.Int);
                case "=": return new LiteralExpr(lv == rv, ColumnType.Bool);
                case "!=" or "<>": return new LiteralExpr(lv != rv, ColumnType.Bool);
                case "<": return new LiteralExpr(lv < rv, ColumnType.Bool);
                case "<=": return new LiteralExpr(lv <= rv, ColumnType.Bool);
                case ">": return new LiteralExpr(lv > rv, ColumnType.Bool);
                case ">=": return new LiteralExpr(lv >= rv, ColumnType.Bool);
            }
        }

        if (bin.Operator == "AND")
        {
            if (left is LiteralExpr { Type: ColumnType.Bool, Value: true }) return right;
            if (right is LiteralExpr { Type: ColumnType.Bool, Value: true }) return left;
            if (left is LiteralExpr { Type: ColumnType.Bool, Value: false } ||
                right is LiteralExpr { Type: ColumnType.Bool, Value: false })
            {
                return new LiteralExpr(false, ColumnType.Bool);
            }
        }

        if (bin.Operator == "OR")
        {
            if (left is LiteralExpr { Type: ColumnType.Bool, Value: false }) return right;
            if (right is LiteralExpr { Type: ColumnType.Bool, Value: false }) return left;
            if (left is LiteralExpr { Type: ColumnType.Bool, Value: true } ||
                right is LiteralExpr { Type: ColumnType.Bool, Value: true })
            {
                return new LiteralExpr(true, ColumnType.Bool);
            }
        }

        if (bin.Operator == "+")
        {
            if (left is LiteralExpr { Type: ColumnType.Int, Value: 0L }) return right;
            if (right is LiteralExpr { Type: ColumnType.Int, Value: 0L }) return left;
        }

        if (bin.Operator == "*")
        {
            if (left is LiteralExpr { Type: ColumnType.Int, Value: 0L } ||
                right is LiteralExpr { Type: ColumnType.Int, Value: 0L })
            {
                return new LiteralExpr(0L, ColumnType.Int);
            }
            if (left is LiteralExpr { Type: ColumnType.Int, Value: 1L }) return right;
            if (right is LiteralExpr { Type: ColumnType.Int, Value: 1L }) return left;
        }

        if (bin.Operator == "-" && right is LiteralExpr { Type: ColumnType.Int, Value: 0L })
        {
            return left;
        }

        if (bin.Operator == "/" && right is LiteralExpr { Type: ColumnType.Int, Value: 1L })
        {
            return left;
        }

        return new BinaryExpr(left, bin.Operator, right);
    }

    public static bool IsAlwaysFalsePredicate(SqlExpr? where)
    {
        if (where is null)
        {
            return false;
        }
        SqlExpr folded = FoldExpression(where);
        return folded is LiteralExpr { Type: ColumnType.Bool, Value: false };
    }

    public static bool IsAlwaysTruePredicate(SqlExpr? where)
    {
        if (where is null)
        {
            return true;
        }
        SqlExpr folded = FoldExpression(where);
        return folded is LiteralExpr { Type: ColumnType.Bool, Value: true };
    }
}
