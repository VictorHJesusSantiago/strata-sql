using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Jsonb;

public sealed class CompiledJsonPath
{
    private readonly IReadOnlyList<JsonPathQueryEngine.PathSegment> _segments;

    internal CompiledJsonPath(
        string sourcePath,
        bool isConcretePath,
        IReadOnlyList<JsonPathQueryEngine.PathSegment> segments)
    {
        SourcePath = sourcePath;
        IsConcretePath = isConcretePath;
        _segments = segments;
    }

    public string SourcePath { get; }
    public bool IsConcretePath { get; }
    internal IReadOnlyList<JsonPathQueryEngine.PathSegment> Segments => _segments;
}

/// <summary>
/// Motor de consultas SQL/JSONPath para navegação, filtros booleanos, fatiamento,
/// descida recursiva, verificação de existência e mutação imutável em documentos JSONB.
/// </summary>
public sealed class JsonPathQueryEngine
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    internal abstract record PathSegment;
    internal sealed record MemberSegment(string Name) : PathSegment;
    internal sealed record WildcardSegment() : PathSegment;
    internal sealed record IndexListSegment(IReadOnlyList<IndexSpec> Indices) : PathSegment;
    internal sealed record SliceSegment(int? Start, int? End) : PathSegment;
    internal sealed record RecursiveDescentSegment(string? MemberName) : PathSegment;
    internal sealed record FilterSegment(FilterExpr Predicate) : PathSegment;
    internal sealed record FunctionSegment(string FunctionName) : PathSegment;

    internal readonly record struct IndexSpec(int Index, bool FromEnd);

    internal abstract record FilterExpr;
    internal sealed record LogicalOrExpr(FilterExpr Left, FilterExpr Right) : FilterExpr;
    internal sealed record LogicalAndExpr(FilterExpr Left, FilterExpr Right) : FilterExpr;
    internal sealed record LogicalNotExpr(FilterExpr Operand) : FilterExpr;
    internal sealed record ExistsExpr(bool StartsAtRoot, IReadOnlyList<PathSegment> Path) : FilterExpr;
    internal sealed record ComparisonExpr(FilterOperand Left, string Operator, FilterOperand Right) : FilterExpr;

    internal abstract record FilterOperand;
    internal sealed record PathOperand(bool StartsAtRoot, IReadOnlyList<PathSegment> Path) : FilterOperand;
    internal sealed record LiteralOperand(JsonNode? Value) : FilterOperand;

    public CompiledJsonPath Compile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new StrataStorageException("ST4210", "Expressão JSONPath não pode ser vazia.");
        }
        PathParser parser = new(path.Trim());
        List<PathSegment> segments = parser.ParseRootPath();
        bool concrete = segments.Count > 0 || path.Trim() == "$";
        foreach (PathSegment seg in segments)
        {
            if (seg is not MemberSegment && seg is not IndexListSegment { Indices.Count: 1 })
            {
                concrete = false;
                break;
            }
        }
        return new CompiledJsonPath(path, concrete, segments);
    }

    public IReadOnlyList<JsonNode?> EvaluateJson(string json, string path)
    {
        if (json is null)
        {
            throw new ArgumentNullException(nameof(json));
        }
        JsonNode? root = ParseJsonOrThrow(json);
        return Evaluate(root, path);
    }

    public IReadOnlyList<JsonNode?> EvaluateBinary(ReadOnlySpan<byte> jsonb, string path, JsonBinaryEncoder? encoder = null)
    {
        JsonBinaryEncoder enc = encoder ?? new JsonBinaryEncoder();
        JsonNode? root = enc.DecodeToNode(jsonb);
        return Evaluate(root, path);
    }

    public IReadOnlyList<JsonNode?> Evaluate(JsonNode? root, string path)
    {
        CompiledJsonPath compiled = Compile(path);
        return Evaluate(root, compiled);
    }

    public IReadOnlyList<JsonNode?> Evaluate(JsonNode? root, CompiledJsonPath compiledPath)
    {
        ArgumentNullException.ThrowIfNull(compiledPath);
        List<JsonNode?> current = [root];
        foreach (PathSegment segment in compiledPath.Segments)
        {
            current = ApplySegment(current, segment, root);
            if (current.Count == 0)
            {
                break;
            }
        }

        List<JsonNode?> cloned = new(current.Count);
        foreach (JsonNode? node in current)
        {
            cloned.Add(JsonBinaryEncoder.CloneNode(node));
        }
        return cloned;
    }

    public bool Exists(JsonNode? root, string path)
    {
        return Evaluate(root, path).Count > 0;
    }

    public bool Exists(JsonNode? root, CompiledJsonPath compiledPath)
    {
        return Evaluate(root, compiledPath).Count > 0;
    }

    public JsonNode? QueryFirstOrDefault(JsonNode? root, string path)
    {
        IReadOnlyList<JsonNode?> matches = Evaluate(root, path);
        return matches.Count > 0 ? matches[0] : null;
    }

    public string? QueryScalarText(
        JsonNode? root,
        string path,
        bool throwOnMultiple = true,
        bool throwOnContainer = true)
    {
        IReadOnlyList<JsonNode?> matches = Evaluate(root, path);
        if (matches.Count == 0)
        {
            return null;
        }
        if (matches.Count > 1 && throwOnMultiple)
        {
            throw new StrataStorageException("ST4211", $"JSON_VALUE esperava um único resultado para '{path}', mas obteve {matches.Count}.");
        }
        JsonNode? target = matches[0];
        if (target is null || target.GetValueKind() == JsonValueKind.Null)
        {
            return null;
        }
        if (target is JsonObject || target is JsonArray)
        {
            if (throwOnContainer)
            {
                throw new StrataStorageException("ST4211", $"JSON_VALUE não pode converter contêiner em escalar para '{path}'.");
            }
            return target.ToJsonString();
        }
        return target.GetValueKind() switch
        {
            JsonValueKind.String => JsonBinaryEncoder.ExtractString(target),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => target.ToJsonString(),
            _ => target.ToJsonString()
        };
    }

    public JsonNode? SetValue(JsonNode? root, string concretePath, JsonNode? newValue, bool createMissing = true)
    {
        CompiledJsonPath compiled = Compile(concretePath);
        if (!compiled.IsConcretePath)
        {
            throw new StrataStorageException("ST4212", $"SetValue requer caminho concreto sem curingas ou filtros: '{concretePath}'.");
        }
        if (compiled.Segments.Count == 0)
        {
            return JsonBinaryEncoder.CloneNode(newValue);
        }

        JsonNode? copy = JsonBinaryEncoder.CloneNode(root);
        if (copy is null)
        {
            if (!createMissing || compiled.Segments[0] is not MemberSegment)
            {
                throw new StrataStorageException("ST4212", $"Não é possível navegar em documento nulo para '{concretePath}'.");
            }
            copy = new JsonObject();
        }

        JsonNode current = copy;
        for (int i = 0; i < compiled.Segments.Count - 1; i++)
        {
            PathSegment seg = compiled.Segments[i];
            PathSegment nextSeg = compiled.Segments[i + 1];

            if (seg is MemberSegment member)
            {
                if (current is not JsonObject obj)
                {
                    throw new StrataStorageException("ST4212", $"Esperado objeto ao navegar propriedade '{member.Name}'.");
                }
                if (!obj.TryGetPropertyValue(member.Name, out JsonNode? child) || child is null)
                {
                    if (!createMissing || nextSeg is not MemberSegment)
                    {
                        throw new StrataStorageException("ST4212", $"Propriedade intermediária ausente: '{member.Name}'.");
                    }
                    child = new JsonObject();
                    obj[member.Name] = child;
                }
                current = child;
            }
            else if (seg is IndexListSegment idxSeg)
            {
                if (current is not JsonArray arr)
                {
                    throw new StrataStorageException("ST4212", "Esperado array ao indexar caminho intermediário.");
                }
                int resolved = ResolveArrayIndex(idxSeg.Indices[0], arr.Count);
                if (resolved < 0 || resolved >= arr.Count || arr[resolved] is null)
                {
                    throw new StrataStorageException("ST4212", $"Índice intermediário fora dos limites: {resolved}.");
                }
                current = arr[resolved]!;
            }
        }

        PathSegment last = compiled.Segments[^1];
        if (last is MemberSegment finalMember)
        {
            if (current is not JsonObject targetObj)
            {
                throw new StrataStorageException("ST4212", $"Esperado objeto ao atribuir '{finalMember.Name}'.");
            }
            targetObj[finalMember.Name] = JsonBinaryEncoder.CloneNode(newValue);
        }
        else if (last is IndexListSegment finalIdx)
        {
            if (current is not JsonArray targetArr)
            {
                throw new StrataStorageException("ST4212", "Esperado array ao atribuir por índice.");
            }
            int resolved = ResolveArrayIndex(finalIdx.Indices[0], targetArr.Count);
            if (resolved < 0 || resolved >= targetArr.Count)
            {
                throw new StrataStorageException("ST4212", $"Índice de destino fora dos limites: {resolved}.");
            }
            targetArr[resolved] = JsonBinaryEncoder.CloneNode(newValue);
        }
        return copy;
    }

    public JsonNode? RemovePath(JsonNode? root, string concretePath)
    {
        CompiledJsonPath compiled = Compile(concretePath);
        if (!compiled.IsConcretePath)
        {
            throw new StrataStorageException("ST4212", $"RemovePath requer caminho concreto sem curingas ou filtros: '{concretePath}'.");
        }
        if (root is null)
        {
            return null;
        }
        if (compiled.Segments.Count == 0)
        {
            return null;
        }

        JsonNode? copy = JsonBinaryEncoder.CloneNode(root);
        JsonNode? current = copy;
        for (int i = 0; i < compiled.Segments.Count - 1; i++)
        {
            if (current is null)
            {
                return copy;
            }
            PathSegment seg = compiled.Segments[i];
            if (seg is MemberSegment member)
            {
                if (current is not JsonObject obj || !obj.TryGetPropertyValue(member.Name, out current))
                {
                    return copy;
                }
            }
            else if (seg is IndexListSegment idxSeg)
            {
                if (current is not JsonArray arr)
                {
                    return copy;
                }
                int resolved = ResolveArrayIndex(idxSeg.Indices[0], arr.Count);
                if (resolved < 0 || resolved >= arr.Count)
                {
                    return copy;
                }
                current = arr[resolved];
            }
        }

        if (current is null)
        {
            return copy;
        }
        PathSegment last = compiled.Segments[^1];
        if (last is MemberSegment finalMember && current is JsonObject targetObj)
        {
            targetObj.Remove(finalMember.Name);
        }
        else if (last is IndexListSegment finalIdx && current is JsonArray targetArr)
        {
            int resolved = ResolveArrayIndex(finalIdx.Indices[0], targetArr.Count);
            if (resolved >= 0 && resolved < targetArr.Count)
            {
                targetArr.RemoveAt(resolved);
            }
        }
        return copy;
    }

    private List<JsonNode?> ApplySegment(List<JsonNode?> inputs, PathSegment segment, JsonNode? root)
    {
        List<JsonNode?> output = new();
        foreach (JsonNode? node in inputs)
        {
            switch (segment)
            {
                case MemberSegment member:
                    if (node is JsonObject obj && obj.TryGetPropertyValue(member.Name, out JsonNode? propVal))
                    {
                        output.Add(propVal);
                    }
                    break;

                case WildcardSegment:
                    if (node is JsonObject wObj)
                    {
                        foreach (KeyValuePair<string, JsonNode?> kvp in wObj)
                        {
                            output.Add(kvp.Value);
                        }
                    }
                    else if (node is JsonArray wArr)
                    {
                        foreach (JsonNode? item in wArr)
                        {
                            output.Add(item);
                        }
                    }
                    break;

                case IndexListSegment idxSeg:
                    if (node is JsonArray iArr)
                    {
                        foreach (IndexSpec spec in idxSeg.Indices)
                        {
                            int resolved = ResolveArrayIndex(spec, iArr.Count);
                            if (resolved >= 0 && resolved < iArr.Count)
                            {
                                output.Add(iArr[resolved]);
                            }
                        }
                    }
                    break;

                case SliceSegment sliceSeg:
                    if (node is JsonArray sArr)
                    {
                        int start = NormalizeSliceBound(sliceSeg.Start, sArr.Count, defaultVal: 0);
                        int end = NormalizeSliceBound(sliceSeg.End, sArr.Count, defaultVal: sArr.Count);
                        for (int i = start; i < end; i++)
                        {
                            output.Add(sArr[i]);
                        }
                    }
                    break;

                case RecursiveDescentSegment recSeg:
                    CollectRecursive(node, recSeg.MemberName, output);
                    break;

                case FilterSegment filterSeg:
                    if (node is JsonArray fArr)
                    {
                        foreach (JsonNode? item in fArr)
                        {
                            if (EvaluateFilter(filterSeg.Predicate, item, root))
                            {
                                output.Add(item);
                            }
                        }
                    }
                    else if (node is JsonObject fObj)
                    {
                        foreach (KeyValuePair<string, JsonNode?> kvp in fObj)
                        {
                            if (EvaluateFilter(filterSeg.Predicate, kvp.Value, root))
                            {
                                output.Add(kvp.Value);
                            }
                        }
                    }
                    break;

                case FunctionSegment fnSeg:
                    EvaluateFunction(node, fnSeg.FunctionName, output);
                    break;
            }
        }
        return output;
    }

    private static void EvaluateFunction(JsonNode? node, string functionName, List<JsonNode?> output)
    {
        if (string.Equals(functionName, "size", StringComparison.OrdinalIgnoreCase))
        {
            int size = node switch
            {
                JsonArray arr => arr.Count,
                JsonObject obj => obj.Count,
                null => 0,
                _ => 1
            };
            output.Add(JsonValue.Create(size));
        }
        else if (string.Equals(functionName, "type", StringComparison.OrdinalIgnoreCase))
        {
            string kind = node?.GetValueKind() switch
            {
                JsonValueKind.Object => "object",
                JsonValueKind.Array => "array",
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                _ => "null"
            };
            output.Add(JsonValue.Create(kind));
        }
    }

    private static void CollectRecursive(JsonNode? current, string? targetMember, List<JsonNode?> output)
    {
        if (current is null)
        {
            return;
        }
        if (current is JsonObject obj)
        {
            if (targetMember is null)
            {
                foreach (KeyValuePair<string, JsonNode?> kvp in obj)
                {
                    output.Add(kvp.Value);
                }
            }
            else if (obj.TryGetPropertyValue(targetMember, out JsonNode? match))
            {
                output.Add(match);
            }

            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                CollectRecursive(kvp.Value, targetMember, output);
            }
        }
        else if (current is JsonArray arr)
        {
            if (targetMember is null)
            {
                foreach (JsonNode? item in arr)
                {
                    output.Add(item);
                }
            }
            foreach (JsonNode? item in arr)
            {
                CollectRecursive(item, targetMember, output);
            }
        }
    }

    private bool EvaluateFilter(FilterExpr expr, JsonNode? current, JsonNode? root)
    {
        switch (expr)
        {
            case LogicalOrExpr orExpr:
                return EvaluateFilter(orExpr.Left, current, root) || EvaluateFilter(orExpr.Right, current, root);
            case LogicalAndExpr andExpr:
                return EvaluateFilter(andExpr.Left, current, root) && EvaluateFilter(andExpr.Right, current, root);
            case LogicalNotExpr notExpr:
                return !EvaluateFilter(notExpr.Operand, current, root);
            case ExistsExpr exExpr:
                return EvaluateSubPath(exExpr.StartsAtRoot ? root : current, exExpr.Path, root).Count > 0;
            case ComparisonExpr cmpExpr:
                return EvaluateComparison(cmpExpr, current, root);
            default:
                return false;
        }
    }

    private bool EvaluateComparison(ComparisonExpr cmp, JsonNode? current, JsonNode? root)
    {
        IReadOnlyList<JsonNode?> leftVals = ResolveOperand(cmp.Left, current, root);
        IReadOnlyList<JsonNode?> rightVals = ResolveOperand(cmp.Right, current, root);
        foreach (JsonNode? lv in leftVals)
        {
            foreach (JsonNode? rv in rightVals)
            {
                if (ComparePair(lv, cmp.Operator, rv))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool ComparePair(JsonNode? left, string op, JsonNode? right)
    {
        if (op == "==")
        {
            return JsonBinaryEncoder.DeepEquals(left, right);
        }
        if (op == "!=")
        {
            return !JsonBinaryEncoder.DeepEquals(left, right);
        }
        if (op == "=~" || op == "like_regex")
        {
            if (left is null || right is null ||
                left.GetValueKind() != JsonValueKind.String ||
                right.GetValueKind() != JsonValueKind.String)
            {
                return false;
            }
            string text = JsonBinaryEncoder.ExtractString(left);
            string pattern = JsonBinaryEncoder.ExtractString(right);
            try
            {
                return Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant, RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                throw new StrataStorageException("ST4213", $"Expressão regular inválida no filtro JSONPath: {ex.Message}");
            }
            catch (RegexMatchTimeoutException)
            {
                throw new StrataStorageException("ST4213", "Tempo limite excedido ao avaliar regex no filtro JSONPath.");
            }
        }

        int cmp = JsonBinaryEncoder.CompareScalars(left, right, out bool comparable);
        if (!comparable)
        {
            return false;
        }
        return op switch
        {
            "<" => cmp < 0,
            "<=" => cmp <= 0,
            ">" => cmp > 0,
            ">=" => cmp >= 0,
            _ => false
        };
    }

    private IReadOnlyList<JsonNode?> ResolveOperand(FilterOperand operand, JsonNode? current, JsonNode? root)
    {
        return operand switch
        {
            LiteralOperand lit => [lit.Value],
            PathOperand pathOp => EvaluateSubPath(pathOp.StartsAtRoot ? root : current, pathOp.Path, root),
            _ => Array.Empty<JsonNode?>()
        };
    }

    private IReadOnlyList<JsonNode?> EvaluateSubPath(JsonNode? startNode, IReadOnlyList<PathSegment> segments, JsonNode? root)
    {
        List<JsonNode?> current = [startNode];
        foreach (PathSegment seg in segments)
        {
            current = ApplySegment(current, seg, root);
            if (current.Count == 0)
            {
                break;
            }
        }
        return current;
    }

    private static int ResolveArrayIndex(IndexSpec spec, int count)
    {
        if (spec.FromEnd)
        {
            return count - 1 - spec.Index;
        }
        return spec.Index < 0 ? count + spec.Index : spec.Index;
    }

    private static int NormalizeSliceBound(int? bound, int count, int defaultVal)
    {
        if (!bound.HasValue)
        {
            return defaultVal;
        }
        int val = bound.Value < 0 ? count + bound.Value : bound.Value;
        return Math.Clamp(val, 0, count);
    }

    private static JsonNode? ParseJsonOrThrow(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new StrataStorageException("ST4201", $"JSON inválido para consulta JSONPath: {ex.Message}");
        }
    }

    private sealed class PathParser
    {
        private readonly string _text;
        private int _pos;

        public PathParser(string text)
        {
            _text = text;
        }

        public List<PathSegment> ParseRootPath()
        {
            SkipWhitespace();
            if (_pos >= _text.Length || _text[_pos] != '$')
            {
                throw new StrataStorageException("ST4210", "JSONPath deve iniciar com '$'.");
            }
            _pos++;
            List<PathSegment> segments = ParseSegments(stopOnFilterDelimiter: false);
            SkipWhitespace();
            if (_pos < _text.Length)
            {
                throw new StrataStorageException("ST4210", $"Token inesperado na posição {_pos} de JSONPath: '{_text[_pos..]}'.");
            }
            return segments;
        }

        private List<PathSegment> ParseSegments(bool stopOnFilterDelimiter)
        {
            List<PathSegment> segments = new();
            while (_pos < _text.Length)
            {
                if (stopOnFilterDelimiter && IsFilterStopChar(_text[_pos]))
                {
                    break;
                }
                if (_text[_pos] == '.')
                {
                    if (_pos + 1 < _text.Length && _text[_pos + 1] == '.')
                    {
                        _pos += 2;
                        segments.Add(ParseRecursiveSegment());
                    }
                    else
                    {
                        _pos++;
                        segments.Add(ParseDotSegment());
                    }
                }
                else if (_text[_pos] == '[')
                {
                    segments.Add(ParseBracketSegment());
                }
                else if (stopOnFilterDelimiter && char.IsWhiteSpace(_text[_pos]))
                {
                    break;
                }
                else
                {
                    throw new StrataStorageException("ST4210", $"Caractere inesperado '{_text[_pos]}' na posição {_pos} do JSONPath.");
                }
            }
            return segments;
        }

        private PathSegment ParseRecursiveSegment()
        {
            if (_pos >= _text.Length)
            {
                throw new StrataStorageException("ST4210", "Operador '..' incompleto no final do JSONPath.");
            }
            if (_text[_pos] == '*')
            {
                _pos++;
                return new RecursiveDescentSegment(null);
            }
            if (_text[_pos] == '"' || _text[_pos] == '\'')
            {
                return new RecursiveDescentSegment(ReadQuotedString(_text[_pos]));
            }
            string ident = ReadIdentifier();
            return new RecursiveDescentSegment(ident);
        }

        private PathSegment ParseDotSegment()
        {
            if (_pos >= _text.Length)
            {
                throw new StrataStorageException("ST4210", "Ponto '.' final sem nome de propriedade no JSONPath.");
            }
            if (_text[_pos] == '*')
            {
                _pos++;
                return new WildcardSegment();
            }
            if (_text[_pos] == '"' || _text[_pos] == '\'')
            {
                return new MemberSegment(ReadQuotedString(_text[_pos]));
            }
            string ident = ReadIdentifier();
            if (_pos + 1 < _text.Length && _text[_pos] == '(' && _text[_pos + 1] == ')')
            {
                _pos += 2;
                if (!string.Equals(ident, "size", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ident, "type", StringComparison.OrdinalIgnoreCase))
                {
                    throw new StrataStorageException("ST4210", $"Função JSONPath desconhecida: '{ident}()'.");
                }
                return new FunctionSegment(ident);
            }
            return new MemberSegment(ident);
        }

        private PathSegment ParseBracketSegment()
        {
            _pos++; // '['
            SkipWhitespace();
            if (_pos >= _text.Length)
            {
                throw new StrataStorageException("ST4210", "Colchete '[' não fechado no JSONPath.");
            }
            if (_text[_pos] == '?')
            {
                _pos++;
                SkipWhitespace();
                FilterExpr pred = ParseOrExpr();
                SkipWhitespace();
                ExpectChar(']');
                return new FilterSegment(pred);
            }
            if (_text[_pos] == '*')
            {
                _pos++;
                SkipWhitespace();
                ExpectChar(']');
                return new WildcardSegment();
            }
            if (_text[_pos] == '"' || _text[_pos] == '\'')
            {
                string key = ReadQuotedString(_text[_pos]);
                SkipWhitespace();
                ExpectChar(']');
                return new MemberSegment(key);
            }

            return ParseIndexOrSliceBracket();
        }

        private PathSegment ParseIndexOrSliceBracket()
        {
            if (_pos < _text.Length && _text[_pos] == ':')
            {
                _pos++;
                SkipWhitespace();
                int? endOnly = (_pos < _text.Length && _text[_pos] != ']') ? ReadSignedInt() : null;
                SkipWhitespace();
                ExpectChar(']');
                return new SliceSegment(null, endOnly);
            }

            if (StartsWithLastKeyword())
            {
                List<IndexSpec> lastList = [ReadLastOrIntIndex()];
                ReadRemainingIndexSpecs(lastList);
                ExpectChar(']');
                return new IndexListSegment(lastList);
            }

            int firstVal = ReadSignedInt();
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == ':')
            {
                _pos++;
                SkipWhitespace();
                int? secondVal = (_pos < _text.Length && _text[_pos] != ']') ? ReadSignedInt() : null;
                SkipWhitespace();
                ExpectChar(']');
                return new SliceSegment(firstVal, secondVal);
            }

            List<IndexSpec> indices = [new IndexSpec(firstVal, FromEnd: false)];
            ReadRemainingIndexSpecs(indices);
            ExpectChar(']');
            return new IndexListSegment(indices);
        }

        private void ReadRemainingIndexSpecs(List<IndexSpec> indices)
        {
            while (true)
            {
                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == ',')
                {
                    _pos++;
                    SkipWhitespace();
                    indices.Add(ReadLastOrIntIndex());
                }
                else
                {
                    break;
                }
            }
        }

        private bool StartsWithLastKeyword()
        {
            if (_pos + 4 > _text.Length || !_text.AsSpan(_pos, 4).Equals("last", StringComparison.Ordinal))
            {
                return false;
            }
            if (_pos + 4 < _text.Length)
            {
                char next = _text[_pos + 4];
                if (char.IsLetterOrDigit(next) || next == '_')
                {
                    return false;
                }
            }
            return true;
        }

        private IndexSpec ReadLastOrIntIndex()
        {
            if (MatchKeyword("last"))
            {
                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == '-')
                {
                    _pos++;
                    SkipWhitespace();
                    int offset = ReadUnsignedInt();
                    return new IndexSpec(offset, FromEnd: true);
                }
                return new IndexSpec(0, FromEnd: true);
            }
            int idx = ReadSignedInt();
            return new IndexSpec(idx, FromEnd: false);
        }

        private FilterExpr ParseOrExpr()
        {
            FilterExpr left = ParseAndExpr();
            while (true)
            {
                SkipWhitespace();
                if (_pos + 1 < _text.Length && _text[_pos] == '|' && _text[_pos + 1] == '|')
                {
                    _pos += 2;
                    FilterExpr right = ParseAndExpr();
                    left = new LogicalOrExpr(left, right);
                }
                else
                {
                    break;
                }
            }
            return left;
        }

        private FilterExpr ParseAndExpr()
        {
            FilterExpr left = ParseUnaryExpr();
            while (true)
            {
                SkipWhitespace();
                if (_pos + 1 < _text.Length && _text[_pos] == '&' && _text[_pos + 1] == '&')
                {
                    _pos += 2;
                    FilterExpr right = ParseUnaryExpr();
                    left = new LogicalAndExpr(left, right);
                }
                else
                {
                    break;
                }
            }
            return left;
        }

        private FilterExpr ParseUnaryExpr()
        {
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == '!')
            {
                _pos++;
                return new LogicalNotExpr(ParseUnaryExpr());
            }
            if (_pos < _text.Length && _text[_pos] == '(')
            {
                _pos++;
                FilterExpr inner = ParseOrExpr();
                SkipWhitespace();
                ExpectChar(')');
                return inner;
            }
            if (MatchKeyword("exists"))
            {
                SkipWhitespace();
                ExpectChar('(');
                SkipWhitespace();
                PathOperand p = ReadSubPathOperand();
                SkipWhitespace();
                ExpectChar(')');
                return new ExistsExpr(p.StartsAtRoot, p.Path);
            }

            FilterOperand left = ParseFilterOperand();
            SkipWhitespace();
            string? op = TryReadComparisonOperator();
            if (op is null)
            {
                if (left is PathOperand p)
                {
                    return new ExistsExpr(p.StartsAtRoot, p.Path);
                }
                throw new StrataStorageException("ST4210", "Expressão de filtro JSONPath inválida sem operador relacional.");
            }
            SkipWhitespace();
            FilterOperand right = ParseFilterOperand();
            return new ComparisonExpr(left, op, right);
        }

        private FilterOperand ParseFilterOperand()
        {
            SkipWhitespace();
            if (_pos >= _text.Length)
            {
                throw new StrataStorageException("ST4210", "Operando esperado no filtro JSONPath.");
            }
            if (_text[_pos] == '@' || _text[_pos] == '$')
            {
                return ReadSubPathOperand();
            }
            if (_text[_pos] == '"' || _text[_pos] == '\'')
            {
                return new LiteralOperand(JsonValue.Create(ReadQuotedString(_text[_pos])));
            }
            if (MatchKeyword("true"))
            {
                return new LiteralOperand(JsonValue.Create(true));
            }
            if (MatchKeyword("false"))
            {
                return new LiteralOperand(JsonValue.Create(false));
            }
            if (MatchKeyword("null"))
            {
                return new LiteralOperand(null);
            }
            return new LiteralOperand(ReadNumberLiteral());
        }

        private PathOperand ReadSubPathOperand()
        {
            bool atRoot = _text[_pos] == '$';
            _pos++;
            List<PathSegment> segs = ParseSegments(stopOnFilterDelimiter: true);
            return new PathOperand(atRoot, segs);
        }

        private string? TryReadComparisonOperator()
        {
            if (_pos + 1 < _text.Length)
            {
                string two = _text.Substring(_pos, 2);
                if (two is "==" or "!=" or "<=" or ">=" or "=~")
                {
                    _pos += 2;
                    return two;
                }
            }
            if (_pos < _text.Length && (_text[_pos] == '<' || _text[_pos] == '>'))
            {
                char ch = _text[_pos];
                _pos++;
                return ch.ToString();
            }
            if (MatchKeyword("like_regex"))
            {
                return "like_regex";
            }
            return null;
        }

        private JsonNode? ReadNumberLiteral()
        {
            int start = _pos;
            if (_text[_pos] == '-')
            {
                _pos++;
            }
            while (_pos < _text.Length && char.IsDigit(_text[_pos]))
            {
                _pos++;
            }
            bool isFloat = false;
            if (_pos < _text.Length && _text[_pos] == '.')
            {
                isFloat = true;
                _pos++;
                while (_pos < _text.Length && char.IsDigit(_text[_pos]))
                {
                    _pos++;
                }
            }
            string raw = _text[start.._pos];
            if (raw.Length == 0 || raw == "-")
            {
                throw new StrataStorageException("ST4210", $"Literal inválido na posição {start} do JSONPath.");
            }
            if (!isFloat && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
            {
                return JsonValue.Create(l);
            }
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal dec))
            {
                return JsonValue.Create(dec);
            }
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double dbl) && double.IsFinite(dbl))
            {
                return JsonValue.Create(dbl);
            }
            throw new StrataStorageException("ST4210", $"Literal numérico inválido no JSONPath: '{raw}'.");
        }

        private int ReadSignedInt()
        {
            int start = _pos;
            if (_pos < _text.Length && _text[_pos] == '-')
            {
                _pos++;
            }
            while (_pos < _text.Length && char.IsDigit(_text[_pos]))
            {
                _pos++;
            }
            string raw = _text[start.._pos];
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
            {
                throw new StrataStorageException("ST4210", $"Índice inteiro inválido no JSONPath na posição {start}.");
            }
            return val;
        }

        private int ReadUnsignedInt()
        {
            int start = _pos;
            while (_pos < _text.Length && char.IsDigit(_text[_pos]))
            {
                _pos++;
            }
            if (!int.TryParse(_text[start.._pos], NumberStyles.None, CultureInfo.InvariantCulture, out int val))
            {
                throw new StrataStorageException("ST4210", $"Deslocamento de índice inválido na posição {start}.");
            }
            return val;
        }

        private string ReadIdentifier()
        {
            int start = _pos;
            while (_pos < _text.Length)
            {
                char c = _text[_pos];
                if (c is '.' or '[' or ']' or '(' or ')' or '=' or '!' or '<' or '>' or '&' or '|' || char.IsWhiteSpace(c))
                {
                    break;
                }
                _pos++;
            }
            if (_pos == start)
            {
                throw new StrataStorageException("ST4210", $"Identificador esperado na posição {_pos} do JSONPath.");
            }
            return _text[start.._pos];
        }

        private string ReadQuotedString(char quote)
        {
            _pos++; // opening quote
            StringBuilder sb = new();
            while (_pos < _text.Length)
            {
                char c = _text[_pos++];
                if (c == '\\')
                {
                    if (_pos >= _text.Length)
                    {
                        throw new StrataStorageException("ST4210", "Escape incompleto em string JSONPath.");
                    }
                    char esc = _text[_pos++];
                    sb.Append(esc switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => esc
                    });
                }
                else if (c == quote)
                {
                    return sb.ToString();
                }
                else
                {
                    sb.Append(c);
                }
            }
            throw new StrataStorageException("ST4210", "String não fechada no JSONPath.");
        }

        private bool MatchKeyword(string keyword)
        {
            if (_pos + keyword.Length > _text.Length)
            {
                return false;
            }
            if (!_text.AsSpan(_pos, keyword.Length).Equals(keyword.AsSpan(), StringComparison.Ordinal))
            {
                return false;
            }
            if (_pos + keyword.Length < _text.Length)
            {
                char next = _text[_pos + keyword.Length];
                if (char.IsLetterOrDigit(next) || next == '_')
                {
                    return false;
                }
            }
            _pos += keyword.Length;
            return true;
        }

        private void ExpectChar(char expected)
        {
            if (_pos >= _text.Length || _text[_pos] != expected)
            {
                throw new StrataStorageException("ST4210", $"Esperado '{expected}' na posição {_pos} do JSONPath.");
            }
            _pos++;
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos]))
            {
                _pos++;
            }
        }

        private static bool IsFilterStopChar(char c)
        {
            return c is ')' or ']' or '=' or '!' or '<' or '>' or '&' or '|';
        }
    }
}
