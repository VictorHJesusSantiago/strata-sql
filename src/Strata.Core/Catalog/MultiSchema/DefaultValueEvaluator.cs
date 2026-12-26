using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.MultiSchema;

public sealed record DefaultColumnSpec(
    string TableName,
    string ColumnName,
    ColumnType ExpectedType,
    string Expression,
    bool IsNullable);

public sealed record DefaultEvaluationContext(
    string CurrentUser = "dbo",
    DateTimeOffset? UtcNow = null,
    SequenceGeneratorEngine? Sequences = null,
    Func<Guid>? GuidFactory = null);

/// <summary>
/// Avaliador de expressões DEFAULT de colunas SQL com validação estática de tipos,
/// funções contextuais (CURRENT_TIMESTAMP, UUID, NEXTVAL) e materialização de linhas.
/// </summary>
public sealed class DefaultValueEvaluator
{
    private enum ExprTokenKind { Word, StringLiteral, Number, Operator, LParen, RParen, Comma, Eof }
    private readonly record struct ExprToken(ExprTokenKind Kind, string Lexeme);

    private readonly Dictionary<string, Dictionary<string, DefaultColumnSpec>> _defaults = new(StringComparer.OrdinalIgnoreCase);

    public DefaultColumnSpec RegisterDefault(string tableName, ColumnDefinition column, string expression)
    {
        ArgumentNullException.ThrowIfNull(column);
        string tbl = NormalizeRequired(tableName, "nome de tabela");
        string col = NormalizeRequired(column.Name, "nome de coluna");
        string expr = NormalizeRequired(expression, "expressão DEFAULT");

        EvaluateInternal(expr, column.Type, column.IsNullable, new DefaultEvaluationContext(), dryRun: true);
        if (!_defaults.TryGetValue(tbl, out Dictionary<string, DefaultColumnSpec>? bucket))
        {
            bucket = new Dictionary<string, DefaultColumnSpec>(StringComparer.OrdinalIgnoreCase);
            _defaults[tbl] = bucket;
        }
        DefaultColumnSpec spec = new(tbl, col, column.Type, expr, column.IsNullable);
        bucket[col] = spec;
        return spec;
    }

    public bool UnregisterTableDefaults(string tableName)
    {
        return !string.IsNullOrWhiteSpace(tableName) && _defaults.Remove(tableName.Trim());
    }

    public bool TryGetDefault(string tableName, string columnName, [NotNullWhen(true)] out DefaultColumnSpec? spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }
        return _defaults.TryGetValue(tableName.Trim(), out Dictionary<string, DefaultColumnSpec>? bucket) &&
               bucket.TryGetValue(columnName.Trim(), out spec);
    }

    public DbValue EvaluateExpression(
        string expression,
        ColumnType targetType,
        bool isNullable,
        DefaultEvaluationContext? context = null)
    {
        string expr = NormalizeRequired(expression, "expressão DEFAULT");
        return EvaluateInternal(expr, targetType, isNullable, context ?? new DefaultEvaluationContext(), dryRun: false);
    }

    public DbValue EvaluateColumnDefault(string tableName, string columnName, DefaultEvaluationContext? context = null)
    {
        if (!TryGetDefault(tableName, columnName, out DefaultColumnSpec? spec))
        {
            throw new StrataStorageException("ST2040", $"DEFAULT não registrado para '{tableName}.{columnName}'.");
        }
        return EvaluateInternal(spec.Expression, spec.ExpectedType, spec.IsNullable, context ?? new DefaultEvaluationContext(), dryRun: false);
    }

    public IReadOnlyList<DbValue> MaterializeRowDefaults(
        string tableName,
        IReadOnlyList<ColumnDefinition> columns,
        IReadOnlyDictionary<string, DbValue>? explicitValues,
        DefaultEvaluationContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(columns);
        string tbl = NormalizeRequired(tableName, "nome de tabela");
        DefaultEvaluationContext ctx = context ?? new DefaultEvaluationContext();
        DbValue[] row = new DbValue[columns.Count];
        bool[] assigned = new bool[columns.Count];
        DefaultColumnSpec?[] pendingDefaults = new DefaultColumnSpec?[columns.Count];

        // Valida valores explícitos e obrigatoriedade NOT NULL antes de acionar efeitos colaterais (NEXTVAL/UUID).
        for (int i = 0; i < columns.Count; i++)
        {
            ColumnDefinition col = columns[i];
            if (TryGetExplicitValue(explicitValues, col.Name, out DbValue? provided))
            {
                row[i] = CoerceToColumn(provided, col.Type, col.IsNullable, col.Name);
                assigned[i] = true;
            }
            else if (TryGetDefault(tbl, col.Name, out DefaultColumnSpec? spec))
            {
                pendingDefaults[i] = spec;
            }
            else if (!col.IsNullable)
            {
                throw new StrataStorageException(
                    "ST2044",
                    $"Coluna NOT NULL '{tbl}.{col.Name}' não recebeu valor explícito nem possui expressão DEFAULT.");
            }
        }

        for (int i = 0; i < columns.Count; i++)
        {
            if (assigned[i])
            {
                continue;
            }
            row[i] = pendingDefaults[i] is DefaultColumnSpec spec
                ? EvaluateInternal(spec.Expression, columns[i].Type, columns[i].IsNullable, ctx, dryRun: false)
                : DbValue.Null(columns[i].Type);
        }
        return row;
    }

    private static DbValue EvaluateInternal(
        string expression,
        ColumnType targetType,
        bool isNullable,
        DefaultEvaluationContext ctx,
        bool dryRun)
    {
        List<ExprToken> tokens = TokenizeExpression(expression);
        int pos = 0;
        DbValue raw = ParseAdditive(tokens, ref pos, targetType, ctx, dryRun);
        if (tokens[pos].Kind != ExprTokenKind.Eof)
        {
            throw new StrataStorageException("ST2041", $"Token inesperado '{tokens[pos].Lexeme}' na expressão DEFAULT '{expression}'.");
        }
        return CoerceToColumn(raw, targetType, isNullable, expression);
    }

    private static DbValue ParseAdditive(List<ExprToken> tokens, ref int pos, ColumnType targetType, DefaultEvaluationContext ctx, bool dryRun)
    {
        DbValue left = ParseMultiplicative(tokens, ref pos, targetType, ctx, dryRun);
        while (tokens[pos].Kind == ExprTokenKind.Operator && tokens[pos].Lexeme is "+" or "-" or "||")
        {
            string op = tokens[pos++].Lexeme;
            DbValue right = ParseMultiplicative(tokens, ref pos, targetType, ctx, dryRun);
            left = ApplyBinaryOp(left, op, right);
        }
        return left;
    }

    private static DbValue ParseMultiplicative(List<ExprToken> tokens, ref int pos, ColumnType targetType, DefaultEvaluationContext ctx, bool dryRun)
    {
        DbValue left = ParsePrimary(tokens, ref pos, targetType, ctx, dryRun);
        while (tokens[pos].Kind == ExprTokenKind.Operator && tokens[pos].Lexeme is "*" or "/")
        {
            string op = tokens[pos++].Lexeme;
            DbValue right = ParsePrimary(tokens, ref pos, targetType, ctx, dryRun);
            left = ApplyBinaryOp(left, op, right);
        }
        return left;
    }

    private static DbValue ParsePrimary(List<ExprToken> tokens, ref int pos, ColumnType targetType, DefaultEvaluationContext ctx, bool dryRun)
    {
        ExprToken tok = tokens[pos];
        if (tok.Kind == ExprTokenKind.Operator && tok.Lexeme == "-")
        {
            pos++;
            DbValue inner = ParsePrimary(tokens, ref pos, targetType, ctx, dryRun);
            if (inner.IsNull) return inner;
            if (inner.Type == ColumnType.Int) return DbValue.FromInt(-inner.IntValue);
            if (inner.Type == ColumnType.Real) return DbValue.FromReal(-inner.RealValue);
            throw new StrataStorageException("ST2042", "Operador unário '-' exige operando numérico.");
        }
        if (tok.Kind == ExprTokenKind.LParen)
        {
            pos++;
            DbValue nested = ParseAdditive(tokens, ref pos, targetType, ctx, dryRun);
            if (tokens[pos].Kind != ExprTokenKind.RParen)
            {
                throw new StrataStorageException("ST2041", "Parêntese ')' esperado na expressão DEFAULT.");
            }
            pos++;
            return nested;
        }
        if (tok.Kind == ExprTokenKind.StringLiteral)
        {
            pos++;
            return DbValue.FromText(tok.Lexeme);
        }
        if (tok.Kind == ExprTokenKind.Number)
        {
            pos++;
            if (tok.Lexeme.Contains('.', StringComparison.Ordinal))
            {
                if (!double.TryParse(tok.Lexeme, NumberStyles.Float, CultureInfo.InvariantCulture, out double r))
                {
                    throw new StrataStorageException("ST2041", $"Literal real inválido: '{tok.Lexeme}'.");
                }
                return DbValue.FromReal(r);
            }
            if (!long.TryParse(tok.Lexeme, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
            {
                throw new StrataStorageException("ST2041", $"Literal inteiro inválido: '{tok.Lexeme}'.");
            }
            return DbValue.FromInt(l);
        }
        if (tok.Kind == ExprTokenKind.Word)
        {
            pos++;
            string upper = tok.Lexeme.ToUpperInvariant();
            if (tokens[pos].Kind == ExprTokenKind.LParen)
            {
                return EvaluateFunction(upper, tokens, ref pos, targetType, ctx, dryRun);
            }
            return EvaluateKeyword(upper, targetType, ctx, dryRun);
        }
        throw new StrataStorageException("ST2041", $"Expressão DEFAULT inválida próximo a '{tok.Lexeme}'.");
    }

    private static DbValue EvaluateKeyword(string keyword, ColumnType targetType, DefaultEvaluationContext ctx, bool dryRun)
    {
        DateTimeOffset now = dryRun ? DateTimeOffset.UnixEpoch : (ctx.UtcNow ?? DateTimeOffset.UtcNow);
        return keyword switch
        {
            "NULL" => DbValue.Null(targetType),
            "TRUE" => DbValue.FromBool(true),
            "FALSE" => DbValue.FromBool(false),
            "CURRENT_USER" or "SESSION_USER" => DbValue.FromText(ctx.CurrentUser),
            "CURRENT_DATE" => DbValue.FromText(now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            "CURRENT_TIMESTAMP" => targetType == ColumnType.Int
                ? DbValue.FromInt(now.ToUnixTimeMilliseconds())
                : DbValue.FromText(now.ToString("O", CultureInfo.InvariantCulture)),
            _ => throw new StrataStorageException("ST2041", $"Símbolo ou palavra-chave DEFAULT não suportada: '{keyword}'.")
        };
    }

    private static DbValue EvaluateFunction(
        string funcName,
        List<ExprToken> tokens,
        ref int pos,
        ColumnType targetType,
        DefaultEvaluationContext ctx,
        bool dryRun)
    {
        pos++;
        List<DbValue> args = new();
        if (tokens[pos].Kind != ExprTokenKind.RParen)
        {
            while (true)
            {
                args.Add(ParseAdditive(tokens, ref pos, targetType, ctx, dryRun));
                if (tokens[pos].Kind == ExprTokenKind.Comma) { pos++; continue; }
                break;
            }
        }
        if (tokens[pos].Kind != ExprTokenKind.RParen)
        {
            throw new StrataStorageException("ST2041", $"Esperado ')' após argumentos de {funcName}.");
        }
        pos++;

        return funcName switch
        {
            "NOW" => EvaluateKeyword("CURRENT_TIMESTAMP", targetType, ctx, dryRun),
            "UUID" or "NEW_UUID" or "GEN_RANDOM_UUID" when args.Count == 0 =>
                DbValue.FromText((dryRun ? Guid.Empty : (ctx.GuidFactory?.Invoke() ?? Guid.NewGuid())).ToString("D")),
            "NEXTVAL" when args.Count == 1 && args[0].Type == ColumnType.Text && !args[0].IsNull =>
                EvaluateNextVal(args[0].TextValue ?? string.Empty, ctx, dryRun),
            "COALESCE" when args.Count >= 1 =>
                args.FirstOrDefault(a => !a.IsNull) ?? DbValue.Null(targetType),
            "UPPER" when args.Count == 1 && (args[0].Type == ColumnType.Text || args[0].IsNull) =>
                args[0].IsNull ? DbValue.Null(ColumnType.Text) : DbValue.FromText((args[0].TextValue ?? string.Empty).ToUpperInvariant()),
            "LOWER" when args.Count == 1 && (args[0].Type == ColumnType.Text || args[0].IsNull) =>
                args[0].IsNull ? DbValue.Null(ColumnType.Text) : DbValue.FromText((args[0].TextValue ?? string.Empty).ToLowerInvariant()),
            "TRIM" when args.Count == 1 && (args[0].Type == ColumnType.Text || args[0].IsNull) =>
                args[0].IsNull ? DbValue.Null(ColumnType.Text) : DbValue.FromText((args[0].TextValue ?? string.Empty).Trim()),
            "LENGTH" when args.Count == 1 && (args[0].Type == ColumnType.Text || args[0].IsNull) =>
                args[0].IsNull ? DbValue.Null(ColumnType.Int) : DbValue.FromInt((args[0].TextValue ?? string.Empty).Length),
            "ABS" when args.Count == 1 && args[0].Type == ColumnType.Int =>
                args[0].IsNull ? DbValue.Null(ColumnType.Int) : DbValue.FromInt(Math.Abs(args[0].IntValue)),
            "ABS" when args.Count == 1 && args[0].Type == ColumnType.Real =>
                args[0].IsNull ? DbValue.Null(ColumnType.Real) : DbValue.FromReal(Math.Abs(args[0].RealValue)),
            _ => throw new StrataStorageException("ST2041", $"Função '{funcName}' desconhecida ou aridade/tipos inválidos.")
        };
    }

    private static DbValue EvaluateNextVal(string seqName, DefaultEvaluationContext ctx, bool dryRun)
    {
        if (string.IsNullOrWhiteSpace(seqName))
        {
            throw new StrataStorageException("ST2041", "NEXTVAL exige nome de sequência não vazio.");
        }
        if (dryRun)
        {
            return DbValue.FromInt(0);
        }
        if (ctx.Sequences is null)
        {
            throw new StrataStorageException("ST2045", $"SequenceGeneratorEngine não fornecido no contexto para NEXTVAL('{seqName}').");
        }
        return DbValue.FromInt(ctx.Sequences.NextVal(seqName));
    }

    private static DbValue ApplyBinaryOp(DbValue left, string op, DbValue right)
    {
        if (op == "||")
        {
            if (left.IsNull || right.IsNull) return DbValue.Null(ColumnType.Text);
            return DbValue.FromText(left.FormatDisplay() + right.FormatDisplay());
        }
        if (left.IsNull || right.IsNull)
        {
            return DbValue.Null(left.Type == ColumnType.Real || right.Type == ColumnType.Real ? ColumnType.Real : ColumnType.Int);
        }
        if (left.Type is not (ColumnType.Int or ColumnType.Real) || right.Type is not (ColumnType.Int or ColumnType.Real))
        {
            throw new StrataStorageException("ST2042", $"Operador '{op}' requer operandos numéricos.");
        }
        if (left.Type == ColumnType.Int && right.Type == ColumnType.Int)
        {
            if (op == "/" && right.IntValue == 0) throw new StrataStorageException("ST2046", "Divisão por zero em expressão DEFAULT.");
            return op switch
            {
                "+" => DbValue.FromInt(checked(left.IntValue + right.IntValue)),
                "-" => DbValue.FromInt(checked(left.IntValue - right.IntValue)),
                "*" => DbValue.FromInt(checked(left.IntValue * right.IntValue)),
                "/" => DbValue.FromInt(left.IntValue / right.IntValue),
                _ => throw new StrataStorageException("ST2041", $"Operador inválido '{op}'.")
            };
        }
        double dl = left.Type == ColumnType.Real ? left.RealValue : left.IntValue;
        double dr = right.Type == ColumnType.Real ? right.RealValue : right.IntValue;
        if (op == "/" && dr == 0.0) throw new StrataStorageException("ST2046", "Divisão por zero em expressão DEFAULT.");
        return DbValue.FromReal(op switch { "+" => dl + dr, "-" => dl - dr, "*" => dl * dr, "/" => dl / dr, _ => 0.0 });
    }

    private static DbValue CoerceToColumn(DbValue value, ColumnType targetType, bool isNullable, string label)
    {
        if (value.IsNull)
        {
            if (!isNullable)
            {
                throw new StrataStorageException("ST2043", $"Coluna NOT NULL '{label}' não aceita valor NULL.");
            }
            return DbValue.Null(targetType);
        }
        if (value.Type == targetType)
        {
            return value;
        }
        if (value.Type == ColumnType.Int && targetType == ColumnType.Real)
        {
            return DbValue.FromReal(value.IntValue);
        }
        throw new StrataStorageException("ST2042", $"Incompatibilidade de tipo em '{label}': esperado {targetType}, obtido {value.Type}.");
    }

    private static List<ExprToken> TokenizeExpression(string expr)
    {
        List<ExprToken> tokens = new();
        int i = 0;
        while (i < expr.Length)
        {
            char ch = expr[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            if (ch == '(') { tokens.Add(new ExprToken(ExprTokenKind.LParen, "(")); i++; continue; }
            if (ch == ')') { tokens.Add(new ExprToken(ExprTokenKind.RParen, ")")); i++; continue; }
            if (ch == ',') { tokens.Add(new ExprToken(ExprTokenKind.Comma, ",")); i++; continue; }
            if (ch == '|' && i + 1 < expr.Length && expr[i + 1] == '|') { tokens.Add(new ExprToken(ExprTokenKind.Operator, "||")); i += 2; continue; }
            if (ch is '+' or '-' or '*' or '/') { tokens.Add(new ExprToken(ExprTokenKind.Operator, ch.ToString())); i++; continue; }
            if (ch == '\'')
            {
                i++;
                string literal = string.Empty;
                bool closed = false;
                while (i < expr.Length)
                {
                    if (expr[i] == '\'' && i + 1 < expr.Length && expr[i + 1] == '\'') { literal += '\''; i += 2; continue; }
                    if (expr[i] == '\'') { closed = true; i++; break; }
                    literal += expr[i++];
                }
                if (!closed) throw new StrataStorageException("ST2041", "Literal texto não fechado em expressão DEFAULT.");
                tokens.Add(new ExprToken(ExprTokenKind.StringLiteral, literal));
                continue;
            }
            if (char.IsDigit(ch))
            {
                int start = i++;
                while (i < expr.Length && (char.IsDigit(expr[i]) || expr[i] == '.')) i++;
                tokens.Add(new ExprToken(ExprTokenKind.Number, expr[start..i]));
                continue;
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                int start = i++;
                while (i < expr.Length && (char.IsLetterOrDigit(expr[i]) || expr[i] == '_')) i++;
                tokens.Add(new ExprToken(ExprTokenKind.Word, expr[start..i]));
                continue;
            }
            throw new StrataStorageException("ST2041", $"Caractere inesperado '{ch}' em expressão DEFAULT.");
        }
        tokens.Add(new ExprToken(ExprTokenKind.Eof, string.Empty));
        return tokens;
    }

    private static bool TryGetExplicitValue(
        IReadOnlyDictionary<string, DbValue>? explicitValues,
        string columnName,
        [NotNullWhen(true)] out DbValue? value)
    {
        value = null;
        if (explicitValues is null)
        {
            return false;
        }
        if (explicitValues.TryGetValue(columnName, out DbValue? exact) && exact is not null)
        {
            value = exact;
            return true;
        }
        foreach (KeyValuePair<string, DbValue> kv in explicitValues)
        {
            if (string.Equals(kv.Key, columnName, StringComparison.OrdinalIgnoreCase) && kv.Value is not null)
            {
                value = kv.Value;
                return true;
            }
        }
        return false;
    }

    private static string NormalizeRequired(string value, string role)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new StrataStorageException("ST2040", $"Parâmetro '{role}' não pode ser vazio.");
        }
        return value.Trim();
    }
}
