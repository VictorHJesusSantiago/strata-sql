using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Strata.Core.Catalog;
using Strata.Core.Engine;
using Strata.Core.Storage;

namespace Strata.Core.Catalog.SecurityDiff;

public enum ComputedStorageMode
{
    Virtual = 1,
    Stored = 2
}

public sealed record ComputedColumnSpec(
    string ColumnName,
    ColumnType ResultType,
    string Expression,
    ComputedStorageMode StorageMode = ComputedStorageMode.Virtual,
    bool IsNullable = true);

/// <summary>
/// Valida dependências, ordena topologicamente e avalia colunas computadas (GENERATED ALWAYS AS).
/// </summary>
public sealed class ComputedColumnEvaluator
{
    private enum TokenKind
    {
        Number,
        Text,
        Identifier,
        Plus,
        Minus,
        Star,
        Slash,
        Percent,
        Concat,
        Equal,
        NotEqual,
        Less,
        LessEqual,
        Greater,
        GreaterEqual,
        LParen,
        RParen,
        Comma,
        Eof
    }

    private readonly record struct Token(TokenKind Kind, string Lexeme);

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "NULL", "TRUE", "FALSE", "AND", "OR", "NOT"
    };

    private readonly Dictionary<string, Dictionary<string, ComputedColumnSpec>> _specs =
        new(StringComparer.OrdinalIgnoreCase);

    public void RegisterComputedColumn(string tableName, ComputedColumnSpec spec)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new StrataStorageException("ST2101", "Nome de tabela inválido para coluna computada.");
        }
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.ColumnName))
        {
            throw new StrataStorageException("ST2101", "Nome de coluna computada não pode ser vazio.");
        }
        if (string.IsNullOrWhiteSpace(spec.Expression))
        {
            throw new StrataStorageException("ST2102", $"Expressão da coluna '{spec.ColumnName}' não pode ser vazia.");
        }

        string normalizedTable = tableName.Trim();
        string normalizedCol = spec.ColumnName.Trim();
        ComputedColumnSpec cleanSpec = spec with { ColumnName = normalizedCol, Expression = spec.Expression.Trim() };
        IReadOnlyList<string> refs = ExtractReferencedColumns(cleanSpec.Expression);
        if (refs.Contains(normalizedCol, StringComparer.OrdinalIgnoreCase))
        {
            throw new StrataStorageException("ST2103", $"Coluna computada '{normalizedCol}' não pode referenciar a si mesma.");
        }

        if (!_specs.TryGetValue(normalizedTable, out Dictionary<string, ComputedColumnSpec>? tableSpecs))
        {
            tableSpecs = new Dictionary<string, ComputedColumnSpec>(StringComparer.OrdinalIgnoreCase);
            _specs[normalizedTable] = tableSpecs;
        }

        bool hadPrevious = tableSpecs.TryGetValue(normalizedCol, out ComputedColumnSpec? previous);
        tableSpecs[normalizedCol] = cleanSpec;
        try
        {
            _ = ResolveEvaluationOrder(normalizedTable);
        }
        catch
        {
            if (hadPrevious && previous is not null)
            {
                tableSpecs[normalizedCol] = previous;
            }
            else
            {
                tableSpecs.Remove(normalizedCol);
            }
            throw;
        }
    }

    public bool TryGetSpec(string tableName, string columnName, out ComputedColumnSpec? spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }
        return _specs.TryGetValue(tableName.Trim(), out Dictionary<string, ComputedColumnSpec>? tableSpecs)
            && tableSpecs.TryGetValue(columnName.Trim(), out spec);
    }

    public IReadOnlyList<ComputedColumnSpec> GetSpecsForTable(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName) ||
            !_specs.TryGetValue(tableName.Trim(), out Dictionary<string, ComputedColumnSpec>? tableSpecs))
        {
            return Array.Empty<ComputedColumnSpec>();
        }
        return tableSpecs.Values.OrderBy(s => s.ColumnName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public IReadOnlyList<ComputedColumnSpec> GetStoredColumns(string tableName)
    {
        return GetSpecsForTable(tableName).Where(s => s.StorageMode == ComputedStorageMode.Stored).ToArray();
    }

    public IReadOnlyList<ComputedColumnSpec> GetVirtualColumns(string tableName)
    {
        return GetSpecsForTable(tableName).Where(s => s.StorageMode == ComputedStorageMode.Virtual).ToArray();
    }

    public IReadOnlyList<string> ExtractReferencedColumns(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return Array.Empty<string>();
        }
        List<Token> tokens = Tokenize(expression);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<string> ordered = new();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != TokenKind.Identifier)
            {
                continue;
            }
            string lex = tokens[i].Lexeme;
            if (Keywords.Contains(lex))
            {
                continue;
            }
            bool isCall = i + 1 < tokens.Count && tokens[i + 1].Kind == TokenKind.LParen;
            if (!isCall && seen.Add(lex))
            {
                ordered.Add(lex);
            }
        }
        return ordered;
    }

    public IReadOnlyList<ComputedColumnSpec> ResolveEvaluationOrder(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName) ||
            !_specs.TryGetValue(tableName.Trim(), out Dictionary<string, ComputedColumnSpec>? tableSpecs) ||
            tableSpecs.Count == 0)
        {
            return Array.Empty<ComputedColumnSpec>();
        }

        Dictionary<string, int> inDegree = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>> dependents = new(StringComparer.OrdinalIgnoreCase);
        foreach (string col in tableSpecs.Keys)
        {
            inDegree[col] = 0;
            dependents[col] = new List<string>();
        }

        foreach (ComputedColumnSpec spec in tableSpecs.Values)
        {
            foreach (string dep in ExtractReferencedColumns(spec.Expression))
            {
                if (tableSpecs.ContainsKey(dep))
                {
                    dependents[dep].Add(spec.ColumnName);
                    inDegree[spec.ColumnName] += 1;
                }
            }
        }

        Queue<string> ready = new(
            inDegree.Where(kv => kv.Value == 0)
                    .Select(kv => kv.Key)
                    .OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
        List<ComputedColumnSpec> ordered = new(tableSpecs.Count);

        while (ready.Count > 0)
        {
            string current = ready.Dequeue();
            ordered.Add(tableSpecs[current]);
            foreach (string next in dependents[current].OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                inDegree[next] -= 1;
                if (inDegree[next] == 0)
                {
                    ready.Enqueue(next);
                }
            }
        }

        if (ordered.Count != tableSpecs.Count)
        {
            string cyclic = string.Join(", ", inDegree.Where(kv => kv.Value > 0).Select(kv => kv.Key));
            throw new StrataStorageException(
                "ST2103",
                $"Ciclo de dependência detectado entre colunas computadas em '{tableName}': {cyclic}.");
        }
        return ordered;
    }

    public IReadOnlyDictionary<string, DbValue> EvaluateRow(
        TableSchema schema,
        IReadOnlyDictionary<string, DbValue> baseValues)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(baseValues);

        Dictionary<string, DbValue> scope = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, DbValue> entry in baseValues)
        {
            scope[entry.Key] = entry.Value;
        }

        IReadOnlyList<ComputedColumnSpec> ordered = ResolveEvaluationOrder(schema.Name);
        Dictionary<string, DbValue> computed = new(StringComparer.OrdinalIgnoreCase);
        foreach (ComputedColumnSpec spec in ordered)
        {
            DbValue raw = EvaluateSingle(spec.Expression, scope);
            DbValue coerced = CoerceResult(spec, raw);
            scope[spec.ColumnName] = coerced;
            computed[spec.ColumnName] = coerced;
        }
        return computed;
    }

    public DbValue EvaluateSingle(string expression, IReadOnlyDictionary<string, DbValue> rowValues)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new StrataStorageException("ST2102", "Expressão computada não pode ser vazia.");
        }
        ArgumentNullException.ThrowIfNull(rowValues);
        Dictionary<string, DbValue> caseInsensitiveRow = new(rowValues, StringComparer.OrdinalIgnoreCase);
        List<Token> tokens = Tokenize(expression);
        ExpressionParser parser = new(tokens, caseInsensitiveRow);
        return parser.ParseExpression();
    }

    private static DbValue CoerceResult(ComputedColumnSpec spec, DbValue value)
    {
        if (value.IsNull)
        {
            if (!spec.IsNullable)
            {
                throw new StrataStorageException(
                    "ST2107",
                    $"Coluna computada NOT NULL '{spec.ColumnName}' produziu resultado NULL.");
            }
            return DbValue.Null(spec.ResultType);
        }

        if (value.Type == spec.ResultType)
        {
            return value;
        }
        if (spec.ResultType == ColumnType.Real && value.Type == ColumnType.Int)
        {
            return DbValue.FromReal(value.IntValue);
        }
        if (spec.ResultType == ColumnType.Text)
        {
            return DbValue.FromText(value.FormatDisplay());
        }

        throw new StrataStorageException(
            "ST2108",
            $"Coluna computada '{spec.ColumnName}' espera tipo {spec.ResultType}, mas expressão resultou em {value.Type}.");
    }

    private static List<Token> Tokenize(string expression)
    {
        List<Token> tokens = new();
        int i = 0;
        while (i < expression.Length)
        {
            char ch = expression[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }
            if (ch == '\'')
            {
                tokens.Add(ReadStringLiteral(expression, ref i));
                continue;
            }
            if (char.IsDigit(ch))
            {
                tokens.Add(ReadNumberLiteral(expression, ref i));
                continue;
            }
            if (char.IsLetter(ch) || ch == '_')
            {
                int start = i;
                while (i < expression.Length && (char.IsLetterOrDigit(expression[i]) || expression[i] == '_'))
                {
                    i++;
                }
                tokens.Add(new Token(TokenKind.Identifier, expression[start..i]));
                continue;
            }

            tokens.Add(ReadOperatorOrPunctuation(expression, ref i));
        }

        tokens.Add(new Token(TokenKind.Eof, string.Empty));
        return tokens;
    }

    private static Token ReadStringLiteral(string expr, ref int idx)
    {
        idx++;
        List<char> chars = new();
        while (idx < expr.Length)
        {
            char ch = expr[idx++];
            if (ch == '\'')
            {
                if (idx < expr.Length && expr[idx] == '\'')
                {
                    chars.Add('\'');
                    idx++;
                    continue;
                }
                return new Token(TokenKind.Text, new string(chars.ToArray()));
            }
            chars.Add(ch);
        }
        throw new StrataStorageException("ST2104", "Literal de texto não fechado na expressão computada.");
    }

    private static Token ReadNumberLiteral(string expr, ref int idx)
    {
        int start = idx;
        bool seenDot = false;
        while (idx < expr.Length)
        {
            char c = expr[idx];
            if (char.IsDigit(c))
            {
                idx++;
            }
            else if (c == '.' && !seenDot)
            {
                seenDot = true;
                idx++;
            }
            else
            {
                break;
            }
        }
        return new Token(TokenKind.Number, expr[start..idx]);
    }

    private static Token ReadOperatorOrPunctuation(string expr, ref int idx)
    {
        char ch = expr[idx];
        char next = idx + 1 < expr.Length ? expr[idx + 1] : '\0';
        switch (ch)
        {
            case '+': idx++; return new Token(TokenKind.Plus, "+");
            case '-': idx++; return new Token(TokenKind.Minus, "-");
            case '*': idx++; return new Token(TokenKind.Star, "*");
            case '/': idx++; return new Token(TokenKind.Slash, "/");
            case '%': idx++; return new Token(TokenKind.Percent, "%");
            case '=': idx++; return new Token(TokenKind.Equal, "=");
            case '(': idx++; return new Token(TokenKind.LParen, "(");
            case ')': idx++; return new Token(TokenKind.RParen, ")");
            case ',': idx++; return new Token(TokenKind.Comma, ",");
            case '|':
                if (next == '|') { idx += 2; return new Token(TokenKind.Concat, "||"); }
                break;
            case '!':
                if (next == '=') { idx += 2; return new Token(TokenKind.NotEqual, "!="); }
                break;
            case '<':
                if (next == '=') { idx += 2; return new Token(TokenKind.LessEqual, "<="); }
                if (next == '>') { idx += 2; return new Token(TokenKind.NotEqual, "<>"); }
                idx++;
                return new Token(TokenKind.Less, "<");
            case '>':
                if (next == '=') { idx += 2; return new Token(TokenKind.GreaterEqual, ">="); }
                idx++;
                return new Token(TokenKind.Greater, ">");
        }
        throw new StrataStorageException("ST2104", $"Símbolo inesperado '{ch}' na expressão computada.");
    }

    private sealed class ExpressionParser
    {
        private readonly List<Token> _tokens;
        private readonly IReadOnlyDictionary<string, DbValue> _row;
        private int _pos;

        public ExpressionParser(List<Token> tokens, IReadOnlyDictionary<string, DbValue> row)
        {
            _tokens = tokens;
            _row = row;
        }

        public DbValue ParseExpression()
        {
            DbValue value = ParseOr();
            if (Current.Kind != TokenKind.Eof)
            {
                throw new StrataStorageException("ST2104", $"Token inesperado '{Current.Lexeme}' ao final da expressão.");
            }
            return value;
        }

        private Token Current => _tokens[_pos];

        private bool Match(TokenKind kind)
        {
            if (Current.Kind == kind)
            {
                _pos++;
                return true;
            }
            return false;
        }

        private bool MatchKeyword(string keyword)
        {
            if (Current.Kind == TokenKind.Identifier &&
                string.Equals(Current.Lexeme, keyword, StringComparison.OrdinalIgnoreCase))
            {
                _pos++;
                return true;
            }
            return false;
        }

        private DbValue ParseOr()
        {
            DbValue left = ParseAnd();
            while (MatchKeyword("OR"))
            {
                DbValue right = ParseAnd();
                left = EvalOr(left, right);
            }
            return left;
        }

        private DbValue ParseAnd()
        {
            DbValue left = ParseComparison();
            while (MatchKeyword("AND"))
            {
                DbValue right = ParseComparison();
                left = EvalAnd(left, right);
            }
            return left;
        }

        private DbValue ParseComparison()
        {
            DbValue left = ParseAdditive();
            TokenKind kind = Current.Kind;
            if (kind is TokenKind.Equal or TokenKind.NotEqual or TokenKind.Less or
                TokenKind.LessEqual or TokenKind.Greater or TokenKind.GreaterEqual)
            {
                _pos++;
                DbValue right = ParseAdditive();
                return EvalCompare(left, right, kind);
            }
            return left;
        }

        private DbValue ParseAdditive()
        {
            DbValue left = ParseMultiplicative();
            while (Current.Kind is TokenKind.Plus or TokenKind.Minus or TokenKind.Concat)
            {
                TokenKind op = Current.Kind;
                _pos++;
                DbValue right = ParseMultiplicative();
                left = op == TokenKind.Concat ? EvalConcat(left, right) : EvalArithmetic(left, right, op);
            }
            return left;
        }

        private DbValue ParseMultiplicative()
        {
            DbValue left = ParseUnary();
            while (Current.Kind is TokenKind.Star or TokenKind.Slash or TokenKind.Percent)
            {
                TokenKind op = Current.Kind;
                _pos++;
                DbValue right = ParseUnary();
                left = EvalArithmetic(left, right, op);
            }
            return left;
        }

        private DbValue ParseUnary()
        {
            if (Match(TokenKind.Minus))
            {
                DbValue v = ParseUnary();
                if (v.IsNull) return v;
                return v.Type switch
                {
                    ColumnType.Int => DbValue.FromInt(-v.IntValue),
                    ColumnType.Real => DbValue.FromReal(-v.RealValue),
                    _ => throw new StrataStorageException("ST2106", $"Operador unário '-' incompatível com {v.Type}.")
                };
            }
            if (Match(TokenKind.Plus))
            {
                return ParseUnary();
            }
            if (MatchKeyword("NOT"))
            {
                DbValue v = ParseUnary();
                return v.IsNull ? DbValue.Null(ColumnType.Bool) : DbValue.FromBool(!AsBool(v));
            }
            return ParsePrimary();
        }

        private DbValue ParsePrimary()
        {
            if (Match(TokenKind.LParen))
            {
                DbValue inner = ParseOr();
                if (!Match(TokenKind.RParen))
                {
                    throw new StrataStorageException("ST2104", "Parêntese ')' esperado na expressão computada.");
                }
                return inner;
            }
            if (Current.Kind == TokenKind.Number)
            {
                string raw = Current.Lexeme;
                _pos++;
                return raw.Contains('.', StringComparison.Ordinal)
                    ? DbValue.FromReal(double.Parse(raw, CultureInfo.InvariantCulture))
                    : DbValue.FromInt(long.Parse(raw, CultureInfo.InvariantCulture));
            }
            if (Current.Kind == TokenKind.Text)
            {
                string text = Current.Lexeme;
                _pos++;
                return DbValue.FromText(text);
            }
            if (Current.Kind == TokenKind.Identifier)
            {
                string ident = Current.Lexeme;
                _pos++;
                if (string.Equals(ident, "NULL", StringComparison.OrdinalIgnoreCase))
                {
                    return DbValue.Null(ColumnType.Text);
                }
                if (string.Equals(ident, "TRUE", StringComparison.OrdinalIgnoreCase))
                {
                    return DbValue.FromBool(true);
                }
                if (string.Equals(ident, "FALSE", StringComparison.OrdinalIgnoreCase))
                {
                    return DbValue.FromBool(false);
                }
                if (Match(TokenKind.LParen))
                {
                    return ParseFunctionCall(ident);
                }
                if (!_row.TryGetValue(ident, out DbValue? found) || found is null)
                {
                    throw new StrataStorageException("ST2109", $"Coluna referenciada '{ident}' não encontrada na linha.");
                }
                return found;
            }

            throw new StrataStorageException("ST2104", $"Token inesperado '{Current.Lexeme}' na expressão computada.");
        }

        private DbValue ParseFunctionCall(string funcName)
        {
            List<DbValue> args = new();
            if (!Match(TokenKind.RParen))
            {
                do
                {
                    args.Add(ParseOr());
                } while (Match(TokenKind.Comma));

                if (!Match(TokenKind.RParen))
                {
                    throw new StrataStorageException("ST2104", $"Parêntese ')' esperado após argumentos de {funcName}.");
                }
            }

            string upper = funcName.ToUpperInvariant();
            return upper switch
            {
                "COALESCE" => EvalCoalesce(args),
                "ABS" => EvalAbs(RequireArgCount(upper, args, 1)[0]),
                "ROUND" => EvalRound(args),
                "UPPER" => EvalTextTransform(upper, args, s => s.ToUpperInvariant()),
                "LOWER" => EvalTextTransform(upper, args, s => s.ToLowerInvariant()),
                "TRIM" => EvalTextTransform(upper, args, s => s.Trim()),
                "LENGTH" => EvalLength(RequireArgCount(upper, args, 1)[0]),
                "IIF" => EvalIif(RequireArgCount(upper, args, 3)),
                _ => throw new StrataStorageException("ST2110", $"Função escalar '{funcName}' não suportada em colunas computadas.")
            };
        }

        private static List<DbValue> RequireArgCount(string name, List<DbValue> args, int expected)
        {
            if (args.Count != expected)
            {
                throw new StrataStorageException("ST2110", $"Função {name} requer exatamente {expected} argumento(s).");
            }
            return args;
        }

        private static DbValue EvalCoalesce(List<DbValue> args)
        {
            if (args.Count == 0)
            {
                throw new StrataStorageException("ST2110", "COALESCE requer ao menos um argumento.");
            }
            foreach (DbValue arg in args)
            {
                if (!arg.IsNull)
                {
                    return arg;
                }
            }
            return DbValue.Null(args[0].Type);
        }

        private static DbValue EvalAbs(DbValue v)
        {
            if (v.IsNull) return v;
            return v.Type switch
            {
                ColumnType.Int => DbValue.FromInt(Math.Abs(v.IntValue)),
                ColumnType.Real => DbValue.FromReal(Math.Abs(v.RealValue)),
                _ => throw new StrataStorageException("ST2106", $"ABS requer operando numérico, recebido {v.Type}.")
            };
        }

        private static DbValue EvalRound(List<DbValue> args)
        {
            if (args.Count is < 1 or > 2)
            {
                throw new StrataStorageException("ST2110", "ROUND aceita 1 ou 2 argumentos.");
            }
            DbValue target = args[0];
            if (target.IsNull) return target;
            int digits = args.Count == 2 && !args[1].IsNull ? (int)AsInt(args[1]) : 0;
            return target.Type switch
            {
                ColumnType.Int => DbValue.FromInt(target.IntValue),
                ColumnType.Real => DbValue.FromReal(Math.Round(target.RealValue, digits, MidpointRounding.AwayFromZero)),
                _ => throw new StrataStorageException("ST2106", $"ROUND requer operando numérico, recebido {target.Type}.")
            };
        }

        private static DbValue EvalTextTransform(string name, List<DbValue> args, Func<string, string> transform)
        {
            DbValue v = RequireArgCount(name, args, 1)[0];
            if (v.IsNull) return DbValue.Null(ColumnType.Text);
            if (v.Type != ColumnType.Text)
            {
                throw new StrataStorageException("ST2106", $"{name} requer argumento Text, recebido {v.Type}.");
            }
            return DbValue.FromText(transform(v.TextValue ?? string.Empty));
        }

        private static DbValue EvalLength(DbValue v)
        {
            if (v.IsNull) return DbValue.Null(ColumnType.Int);
            if (v.Type != ColumnType.Text)
            {
                throw new StrataStorageException("ST2106", $"LENGTH requer argumento Text, recebido {v.Type}.");
            }
            return DbValue.FromInt((v.TextValue ?? string.Empty).Length);
        }

        private static DbValue EvalIif(List<DbValue> args)
        {
            bool cond = !args[0].IsNull && AsBool(args[0]);
            return cond ? args[1] : args[2];
        }

        private static DbValue EvalConcat(DbValue left, DbValue right)
        {
            if (left.IsNull || right.IsNull)
            {
                return DbValue.Null(ColumnType.Text);
            }
            return DbValue.FromText(left.FormatDisplay() + right.FormatDisplay());
        }

        private static DbValue EvalArithmetic(DbValue left, DbValue right, TokenKind op)
        {
            bool bothInt = left.Type == ColumnType.Int && right.Type == ColumnType.Int;
            if (left.IsNull || right.IsNull)
            {
                return DbValue.Null(bothInt ? ColumnType.Int : ColumnType.Real);
            }
            if (bothInt)
            {
                long a = left.IntValue;
                long b = right.IntValue;
                if (op is TokenKind.Slash or TokenKind.Percent && b == 0)
                {
                    throw new StrataStorageException("ST2105", "Divisão por zero em coluna computada.");
                }
                return op switch
                {
                    TokenKind.Plus => DbValue.FromInt(checked(a + b)),
                    TokenKind.Minus => DbValue.FromInt(checked(a - b)),
                    TokenKind.Star => DbValue.FromInt(checked(a * b)),
                    TokenKind.Slash => DbValue.FromInt(a / b),
                    TokenKind.Percent => DbValue.FromInt(a % b),
                    _ => throw new StrataStorageException("ST2106", "Operador aritmético inválido.")
                };
            }

            double da = AsDouble(left);
            double db = AsDouble(right);
            if (op is TokenKind.Slash or TokenKind.Percent && Math.Abs(db) < 1e-15)
            {
                throw new StrataStorageException("ST2105", "Divisão por zero em coluna computada.");
            }
            return op switch
            {
                TokenKind.Plus => DbValue.FromReal(da + db),
                TokenKind.Minus => DbValue.FromReal(da - db),
                TokenKind.Star => DbValue.FromReal(da * db),
                TokenKind.Slash => DbValue.FromReal(da / db),
                TokenKind.Percent => DbValue.FromReal(da % db),
                _ => throw new StrataStorageException("ST2106", "Operador aritmético inválido.")
            };
        }

        private static DbValue EvalCompare(DbValue left, DbValue right, TokenKind op)
        {
            if (left.IsNull || right.IsNull)
            {
                return DbValue.Null(ColumnType.Bool);
            }
            int cmp;
            if (left.Type is ColumnType.Int or ColumnType.Real && right.Type is ColumnType.Int or ColumnType.Real)
            {
                cmp = left.Type == ColumnType.Int && right.Type == ColumnType.Int
                    ? left.IntValue.CompareTo(right.IntValue)
                    : AsDouble(left).CompareTo(AsDouble(right));
            }
            else if (left.Type == ColumnType.Text && right.Type == ColumnType.Text)
            {
                cmp = string.CompareOrdinal(left.TextValue ?? string.Empty, right.TextValue ?? string.Empty);
            }
            else if (left.Type == ColumnType.Bool && right.Type == ColumnType.Bool)
            {
                cmp = left.BoolValue.CompareTo(right.BoolValue);
            }
            else
            {
                throw new StrataStorageException("ST2106", $"Tipos incompatíveis na comparação: {left.Type} e {right.Type}.");
            }

            return DbValue.FromBool(op switch
            {
                TokenKind.Equal => cmp == 0,
                TokenKind.NotEqual => cmp != 0,
                TokenKind.Less => cmp < 0,
                TokenKind.LessEqual => cmp <= 0,
                TokenKind.Greater => cmp > 0,
                TokenKind.GreaterEqual => cmp >= 0,
                _ => false
            });
        }

        private static DbValue EvalAnd(DbValue left, DbValue right)
        {
            if (!left.IsNull && !AsBool(left)) return DbValue.FromBool(false);
            if (!right.IsNull && !AsBool(right)) return DbValue.FromBool(false);
            if (left.IsNull || right.IsNull) return DbValue.Null(ColumnType.Bool);
            return DbValue.FromBool(true);
        }

        private static DbValue EvalOr(DbValue left, DbValue right)
        {
            if (!left.IsNull && AsBool(left)) return DbValue.FromBool(true);
            if (!right.IsNull && AsBool(right)) return DbValue.FromBool(true);
            if (left.IsNull || right.IsNull) return DbValue.Null(ColumnType.Bool);
            return DbValue.FromBool(false);
        }

        private static long AsInt(DbValue v)
        {
            if (v.Type != ColumnType.Int)
            {
                throw new StrataStorageException("ST2106", $"Esperado inteiro, recebido {v.Type}.");
            }
            return v.IntValue;
        }

        private static double AsDouble(DbValue v) => v.Type switch
        {
            ColumnType.Int => v.IntValue,
            ColumnType.Real => v.RealValue,
            _ => throw new StrataStorageException("ST2106", $"Esperado operando numérico, recebido {v.Type}.")
        };

        private static bool AsBool(DbValue v)
        {
            if (v.Type != ColumnType.Bool)
            {
                throw new StrataStorageException("ST2106", $"Esperado booleano, recebido {v.Type}.");
            }
            return v.BoolValue;
        }
    }
}
