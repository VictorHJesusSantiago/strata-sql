using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Jsonb;

public sealed record JsonSchemaValidationError(
    string InstancePath,
    string SchemaPath,
    string Keyword,
    string Message);

public sealed record JsonSchemaValidationResult(
    bool IsValid,
    IReadOnlyList<JsonSchemaValidationError> Errors);

/// <summary>
/// Validador de JSON Schema (subconjunto Draft 2020-12 / Draft-07) para restrições CHECK em colunas JSONB,
/// suportando tipos, padrões, formatos, objetos, tuplas/arrays, combinadores lógicos e $ref local.
/// </summary>
public sealed class JsonSchemaValidator
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly HashSet<string> ValidTypes = new(StringComparer.Ordinal)
    {
        "object", "array", "string", "integer", "number", "boolean", "null"
    };

    private readonly int _maxDepth;

    public JsonSchemaValidator(int maxDepth = 64)
    {
        if (maxDepth < 1 || maxDepth > 512)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "Profundidade máxima deve estar entre 1 e 512.");
        }
        _maxDepth = maxDepth;
    }

    public JsonSchemaValidationResult Validate(string instanceJson, string schemaJson)
    {
        if (instanceJson is null)
        {
            throw new ArgumentNullException(nameof(instanceJson));
        }
        if (schemaJson is null)
        {
            throw new ArgumentNullException(nameof(schemaJson));
        }
        JsonNode? instance = ParseJson(instanceJson, "instância");
        JsonNode? schema = ParseJson(schemaJson, "schema");
        return Validate(instance, schema);
    }

    public JsonSchemaValidationResult ValidateBinary(ReadOnlySpan<byte> jsonb, string schemaJson, JsonBinaryEncoder? encoder = null)
    {
        if (schemaJson is null)
        {
            throw new ArgumentNullException(nameof(schemaJson));
        }
        JsonBinaryEncoder enc = encoder ?? new JsonBinaryEncoder();
        JsonNode? instance = enc.DecodeToNode(jsonb);
        JsonNode? schema = ParseJson(schemaJson, "schema");
        return Validate(instance, schema);
    }

    public JsonSchemaValidationResult Validate(JsonNode? instance, JsonNode? schema)
    {
        ValidateSchemaDefinition(schema);
        List<JsonSchemaValidationError> errors = new();
        HashSet<(string InstancePath, string SchemaPointer)> activeRefs = new();
        ValidateNode(instance, schema, schema, "$", "#", errors, activeRefs, depth: 1);
        return new JsonSchemaValidationResult(errors.Count == 0, errors);
    }

    public void ValidateOrThrow(string instanceJson, string schemaJson)
    {
        JsonSchemaValidationResult result = Validate(instanceJson, schemaJson);
        if (!result.IsValid)
        {
            string summary = string.Join("; ", result.Errors.Take(3).Select(e => $"{e.InstancePath}: {e.Message}"));
            throw new StrataStorageException("ST4220", $"Documento JSONB violou JSON Schema: {summary}");
        }
    }

    public void ValidateOrThrow(JsonNode? instance, JsonNode? schema)
    {
        JsonSchemaValidationResult result = Validate(instance, schema);
        if (!result.IsValid)
        {
            string summary = string.Join("; ", result.Errors.Take(3).Select(e => $"{e.InstancePath}: {e.Message}"));
            throw new StrataStorageException("ST4220", $"Documento JSONB violou JSON Schema: {summary}");
        }
    }

    public void ValidateSchemaDefinition(JsonNode? schema)
    {
        ValidateSchemaNodeDefinition(schema, rootSchema: schema, "#", depth: 1);
    }

    private void ValidateSchemaNodeDefinition(JsonNode? schema, JsonNode? rootSchema, string schemaPath, int depth)
    {
        if (depth > _maxDepth)
        {
            throw new StrataStorageException("ST4221", $"Profundidade máxima de definição do JSON Schema ({_maxDepth}) excedida em '{schemaPath}'.");
        }
        if (schema is null)
        {
            throw new StrataStorageException("ST4221", $"Schema não pode ser nulo em '{schemaPath}'.");
        }
        JsonValueKind kind = schema.GetValueKind();
        if (kind == JsonValueKind.True || kind == JsonValueKind.False)
        {
            return;
        }
        if (schema is not JsonObject obj)
        {
            throw new StrataStorageException("ST4221", $"Schema deve ser objeto ou booleano em '{schemaPath}'.");
        }

        if (obj.TryGetPropertyValue("$ref", out JsonNode? refNode))
        {
            if (refNode is null || refNode.GetValueKind() != JsonValueKind.String)
            {
                throw new StrataStorageException("ST4221", $"Palavra-chave '$ref' deve ser string em '{schemaPath}'.");
            }
            string pointer = JsonBinaryEncoder.ExtractString(refNode);
            _ = ResolveJsonPointerOrThrow(rootSchema, pointer, schemaPath);
        }

        if (obj.TryGetPropertyValue("type", out JsonNode? typeNode))
        {
            ValidateTypeDefinition(typeNode, schemaPath);
        }

        ValidateNonNegativeIntKeyword(obj, "minLength", schemaPath);
        ValidateNonNegativeIntKeyword(obj, "maxLength", schemaPath);
        ValidateRangePair(obj, "minLength", "maxLength", schemaPath);
        ValidateNonNegativeIntKeyword(obj, "minItems", schemaPath);
        ValidateNonNegativeIntKeyword(obj, "maxItems", schemaPath);
        ValidateRangePair(obj, "minItems", "maxItems", schemaPath);
        ValidateNonNegativeIntKeyword(obj, "minProperties", schemaPath);
        ValidateNonNegativeIntKeyword(obj, "maxProperties", schemaPath);
        ValidateRangePair(obj, "minProperties", "maxProperties", schemaPath);

        if (obj.TryGetPropertyValue("multipleOf", out JsonNode? multNode))
        {
            if (!JsonBinaryEncoder.TryExtractNumeric(multNode, out decimal mDec, out double mDbl, out _) || mDbl <= 0 || mDec < 0m)
            {
                throw new StrataStorageException("ST4221", $"'multipleOf' deve ser número estritamente positivo em '{schemaPath}'.");
            }
        }

        if (obj.TryGetPropertyValue("pattern", out JsonNode? patNode))
        {
            if (patNode is null || patNode.GetValueKind() != JsonValueKind.String)
            {
                throw new StrataStorageException("ST4221", $"'pattern' deve ser string em '{schemaPath}'.");
            }
            CompileRegexOrThrow(JsonBinaryEncoder.ExtractString(patNode), $"{schemaPath}/pattern");
        }

        if (obj.TryGetPropertyValue("properties", out JsonNode? propsNode))
        {
            if (propsNode is not JsonObject propsObj)
            {
                throw new StrataStorageException("ST4221", $"'properties' deve ser objeto em '{schemaPath}'.");
            }
            foreach (KeyValuePair<string, JsonNode?> kvp in propsObj)
            {
                ValidateSchemaNodeDefinition(kvp.Value, rootSchema, $"{schemaPath}/properties/{kvp.Key}", depth + 1);
            }
        }

        if (obj.TryGetPropertyValue("patternProperties", out JsonNode? patPropsNode))
        {
            if (patPropsNode is not JsonObject patPropsObj)
            {
                throw new StrataStorageException("ST4221", $"'patternProperties' deve ser objeto em '{schemaPath}'.");
            }
            foreach (KeyValuePair<string, JsonNode?> kvp in patPropsObj)
            {
                CompileRegexOrThrow(kvp.Key, $"{schemaPath}/patternProperties");
                ValidateSchemaNodeDefinition(kvp.Value, rootSchema, $"{schemaPath}/patternProperties/{kvp.Key}", depth + 1);
            }
        }

        if (obj.TryGetPropertyValue("additionalProperties", out JsonNode? addNode))
        {
            ValidateSchemaNodeDefinition(addNode, rootSchema, $"{schemaPath}/additionalProperties", depth + 1);
        }

        if (obj.TryGetPropertyValue("items", out JsonNode? itemsNode))
        {
            ValidateSchemaNodeDefinition(itemsNode, rootSchema, $"{schemaPath}/items", depth + 1);
        }

        ValidateSchemaArrayKeyword(obj, "prefixItems", rootSchema, schemaPath, depth);
        ValidateSchemaArrayKeyword(obj, "allOf", rootSchema, schemaPath, depth);
        ValidateSchemaArrayKeyword(obj, "anyOf", rootSchema, schemaPath, depth);
        ValidateSchemaArrayKeyword(obj, "oneOf", rootSchema, schemaPath, depth);

        ValidateSchemaMapKeyword(obj, "$defs", rootSchema, schemaPath, depth);
        ValidateSchemaMapKeyword(obj, "definitions", rootSchema, schemaPath, depth);

        if (obj.TryGetPropertyValue("not", out JsonNode? notNode))
        {
            ValidateSchemaNodeDefinition(notNode, rootSchema, $"{schemaPath}/not", depth + 1);
        }
    }

    private void ValidateSchemaMapKeyword(JsonObject obj, string keyword, JsonNode? rootSchema, string schemaPath, int depth)
    {
        if (!obj.TryGetPropertyValue(keyword, out JsonNode? node))
        {
            return;
        }
        if (node is not JsonObject mapObj)
        {
            throw new StrataStorageException("ST4221", $"'{keyword}' deve ser um objeto em '{schemaPath}'.");
        }
        foreach (KeyValuePair<string, JsonNode?> kvp in mapObj)
        {
            ValidateSchemaNodeDefinition(kvp.Value, rootSchema, $"{schemaPath}/{keyword}/{kvp.Key}", depth + 1);
        }
    }

    private void ValidateSchemaArrayKeyword(JsonObject obj, string keyword, JsonNode? rootSchema, string schemaPath, int depth)
    {
        if (!obj.TryGetPropertyValue(keyword, out JsonNode? node))
        {
            return;
        }
        if (node is not JsonArray arr)
        {
            throw new StrataStorageException("ST4221", $"'{keyword}' deve ser um array em '{schemaPath}'.");
        }
        for (int i = 0; i < arr.Count; i++)
        {
            ValidateSchemaNodeDefinition(arr[i], rootSchema, $"{schemaPath}/{keyword}/{i}", depth + 1);
        }
    }

    private void ValidateNode(
        JsonNode? instance,
        JsonNode? schema,
        JsonNode? rootSchema,
        string instancePath,
        string schemaPath,
        List<JsonSchemaValidationError> errors,
        HashSet<(string InstancePath, string SchemaPointer)> activeRefs,
        int depth)
    {
        if (depth > _maxDepth)
        {
            throw new StrataStorageException("ST4222", $"Profundidade máxima de validação ({_maxDepth}) excedida em '{instancePath}'.");
        }
        if (schema is null)
        {
            return;
        }

        JsonValueKind schemaKind = schema.GetValueKind();
        if (schemaKind == JsonValueKind.True)
        {
            return;
        }
        if (schemaKind == JsonValueKind.False)
        {
            errors.Add(new JsonSchemaValidationError(instancePath, schemaPath, "false", "Subschema booleano 'false' rejeitou o valor."));
            return;
        }
        if (schema is not JsonObject schemaObj)
        {
            return;
        }

        if (schemaObj.TryGetPropertyValue("$ref", out JsonNode? refNode) && refNode is not null)
        {
            string pointer = JsonBinaryEncoder.ExtractString(refNode);
            (string InstancePath, string SchemaPointer) refKey = (instancePath, pointer);
            if (!activeRefs.Add(refKey))
            {
                throw new StrataStorageException("ST4222", $"Ciclo não produtivo em '$ref' detectado para '{pointer}' em '{instancePath}'.");
            }
            try
            {
                JsonNode? targetSchema = ResolveJsonPointerOrThrow(rootSchema, pointer, schemaPath);
                ValidateNode(instance, targetSchema, rootSchema, instancePath, pointer, errors, activeRefs, depth + 1);
            }
            finally
            {
                activeRefs.Remove(refKey);
            }
        }

        if (schemaObj.TryGetPropertyValue("type", out JsonNode? typeNode))
        {
            ValidateType(instance, typeNode, instancePath, schemaPath, errors);
        }
        if (schemaObj.TryGetPropertyValue("const", out JsonNode? constNode))
        {
            if (!JsonBinaryEncoder.DeepEquals(instance, constNode))
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/const", "const", "Valor difere da constante exigida."));
            }
        }
        if (schemaObj.TryGetPropertyValue("enum", out JsonNode? enumNode) && enumNode is JsonArray enumArr)
        {
            bool matched = false;
            foreach (JsonNode? candidate in enumArr)
            {
                if (JsonBinaryEncoder.DeepEquals(instance, candidate))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/enum", "enum", "Valor não pertence à lista enum permitida."));
            }
        }

        if (instance is not null)
        {
            JsonValueKind instKind = instance.GetValueKind();
            if (instKind == JsonValueKind.String)
            {
                ValidateStringConstraints(JsonBinaryEncoder.ExtractString(instance), schemaObj, instancePath, schemaPath, errors);
            }
            else if (instKind == JsonValueKind.Number)
            {
                ValidateNumberConstraints(instance, schemaObj, instancePath, schemaPath, errors);
            }
            else if (instance is JsonArray instArr)
            {
                ValidateArrayConstraints(instArr, schemaObj, rootSchema, instancePath, schemaPath, errors, activeRefs, depth);
            }
            else if (instance is JsonObject instObj)
            {
                ValidateObjectConstraints(instObj, schemaObj, rootSchema, instancePath, schemaPath, errors, activeRefs, depth);
            }
        }

        ValidateCombinators(instance, schemaObj, rootSchema, instancePath, schemaPath, errors, activeRefs, depth);
    }

    private void ValidateCombinators(
        JsonNode? instance,
        JsonObject schemaObj,
        JsonNode? rootSchema,
        string instancePath,
        string schemaPath,
        List<JsonSchemaValidationError> errors,
        HashSet<(string InstancePath, string SchemaPointer)> activeRefs,
        int depth)
    {
        if (schemaObj.TryGetPropertyValue("allOf", out JsonNode? allOfNode) && allOfNode is JsonArray allArr)
        {
            for (int i = 0; i < allArr.Count; i++)
            {
                ValidateNode(instance, allArr[i], rootSchema, instancePath, $"{schemaPath}/allOf/{i}", errors, activeRefs, depth + 1);
            }
        }

        if (schemaObj.TryGetPropertyValue("anyOf", out JsonNode? anyOfNode) && anyOfNode is JsonArray anyArr)
        {
            bool anyMatched = false;
            for (int i = 0; i < anyArr.Count; i++)
            {
                List<JsonSchemaValidationError> branchErrors = new();
                ValidateNode(instance, anyArr[i], rootSchema, instancePath, $"{schemaPath}/anyOf/{i}", branchErrors, activeRefs, depth + 1);
                if (branchErrors.Count == 0)
                {
                    anyMatched = true;
                    break;
                }
            }
            if (!anyMatched)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/anyOf", "anyOf", "Nenhum ramo de 'anyOf' foi satisfeito."));
            }
        }

        if (schemaObj.TryGetPropertyValue("oneOf", out JsonNode? oneOfNode) && oneOfNode is JsonArray oneArr)
        {
            int matchCount = 0;
            for (int i = 0; i < oneArr.Count; i++)
            {
                List<JsonSchemaValidationError> branchErrors = new();
                ValidateNode(instance, oneArr[i], rootSchema, instancePath, $"{schemaPath}/oneOf/{i}", branchErrors, activeRefs, depth + 1);
                if (branchErrors.Count == 0)
                {
                    matchCount++;
                }
            }
            if (matchCount != 1)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/oneOf", "oneOf", $"Esperado exatamente 1 ramo válido em 'oneOf', mas {matchCount} corresponderam."));
            }
        }

        if (schemaObj.TryGetPropertyValue("not", out JsonNode? notNode) && notNode is not null)
        {
            List<JsonSchemaValidationError> notErrors = new();
            ValidateNode(instance, notNode, rootSchema, instancePath, $"{schemaPath}/not", notErrors, activeRefs, depth + 1);
            if (notErrors.Count == 0)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/not", "not", "Valor correspondeu ao subschema proibido por 'not'."));
            }
        }
    }

    private static void ValidateStringConstraints(
        string text,
        JsonObject schemaObj,
        string instancePath,
        string schemaPath,
        List<JsonSchemaValidationError> errors)
    {
        int runeCount = text.EnumerateRunes().Count();
        if (TryGetIntKeyword(schemaObj, "minLength", out int minLen) && runeCount < minLen)
        {
            errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/minLength", "minLength", $"Comprimento {runeCount} é menor que minLength ({minLen})."));
        }
        if (TryGetIntKeyword(schemaObj, "maxLength", out int maxLen) && runeCount > maxLen)
        {
            errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/maxLength", "maxLength", $"Comprimento {runeCount} excede maxLength ({maxLen})."));
        }
        if (schemaObj.TryGetPropertyValue("pattern", out JsonNode? patNode) && patNode is not null && patNode.GetValueKind() == JsonValueKind.String)
        {
            string pattern = JsonBinaryEncoder.ExtractString(patNode);
            Regex regex = CompileRegexOrThrow(pattern, $"{schemaPath}/pattern");
            if (!IsRegexMatchSafe(regex, text))
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/pattern", "pattern", $"Texto não corresponde ao padrão '{pattern}'."));
            }
        }
        if (schemaObj.TryGetPropertyValue("format", out JsonNode? fmtNode) && fmtNode is not null && fmtNode.GetValueKind() == JsonValueKind.String)
        {
            string format = JsonBinaryEncoder.ExtractString(fmtNode);
            if (!MatchesStringFormat(text, format))
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/format", "format", $"Texto não atende ao formato '{format}'."));
            }
        }
    }

    private static void ValidateNumberConstraints(
        JsonNode instance,
        JsonObject schemaObj,
        string instancePath,
        string schemaPath,
        List<JsonSchemaValidationError> errors)
    {
        if (!JsonBinaryEncoder.TryExtractNumeric(instance, out decimal decVal, out double dblVal, out _))
        {
            return;
        }
        if (schemaObj.TryGetPropertyValue("minimum", out JsonNode? minNode) &&
            JsonBinaryEncoder.TryExtractNumeric(minNode, out _, out double minDbl, out _))
        {
            if (JsonBinaryEncoder.CompareScalars(instance, minNode, out bool ok) < 0 && ok)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/minimum", "minimum", $"Valor {dblVal.ToString(CultureInfo.InvariantCulture)} é menor que minimum ({minDbl.ToString(CultureInfo.InvariantCulture)})."));
            }
        }
        if (schemaObj.TryGetPropertyValue("maximum", out JsonNode? maxNode) &&
            JsonBinaryEncoder.TryExtractNumeric(maxNode, out _, out double maxDbl, out _))
        {
            if (JsonBinaryEncoder.CompareScalars(instance, maxNode, out bool ok) > 0 && ok)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/maximum", "maximum", $"Valor {dblVal.ToString(CultureInfo.InvariantCulture)} excede maximum ({maxDbl.ToString(CultureInfo.InvariantCulture)})."));
            }
        }
        if (schemaObj.TryGetPropertyValue("exclusiveMinimum", out JsonNode? exMinNode) &&
            JsonBinaryEncoder.TryExtractNumeric(exMinNode, out _, out double exMinDbl, out _))
        {
            if (JsonBinaryEncoder.CompareScalars(instance, exMinNode, out bool ok) <= 0 && ok)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/exclusiveMinimum", "exclusiveMinimum", $"Valor deve ser estritamente maior que {exMinDbl.ToString(CultureInfo.InvariantCulture)}."));
            }
        }
        if (schemaObj.TryGetPropertyValue("exclusiveMaximum", out JsonNode? exMaxNode) &&
            JsonBinaryEncoder.TryExtractNumeric(exMaxNode, out _, out double exMaxDbl, out _))
        {
            if (JsonBinaryEncoder.CompareScalars(instance, exMaxNode, out bool ok) >= 0 && ok)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/exclusiveMaximum", "exclusiveMaximum", $"Valor deve ser estritamente menor que {exMaxDbl.ToString(CultureInfo.InvariantCulture)}."));
            }
        }
        if (schemaObj.TryGetPropertyValue("multipleOf", out JsonNode? multNode) &&
            JsonBinaryEncoder.TryExtractNumeric(multNode, out decimal multDec, out double multDbl, out _) &&
            multDbl > 0)
        {
            bool isMultiple = multDec > 0m && decVal != 0m
                ? (decVal % multDec) == 0m
                : IsDoubleMultiple(dblVal, multDbl);
            if (decVal == 0m && dblVal == 0.0)
            {
                isMultiple = true;
            }
            if (!isMultiple)
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/multipleOf", "multipleOf", $"Valor não é múltiplo de {multDbl.ToString(CultureInfo.InvariantCulture)}."));
            }
        }
    }

    private void ValidateArrayConstraints(
        JsonArray arr,
        JsonObject schemaObj,
        JsonNode? rootSchema,
        string instancePath,
        string schemaPath,
        List<JsonSchemaValidationError> errors,
        HashSet<(string InstancePath, string SchemaPointer)> activeRefs,
        int depth)
    {
        if (TryGetIntKeyword(schemaObj, "minItems", out int minItems) && arr.Count < minItems)
        {
            errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/minItems", "minItems", $"Array possui {arr.Count} itens, abaixo de minItems ({minItems})."));
        }
        if (TryGetIntKeyword(schemaObj, "maxItems", out int maxItems) && arr.Count > maxItems)
        {
            errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/maxItems", "maxItems", $"Array possui {arr.Count} itens, acima de maxItems ({maxItems})."));
        }
        if (schemaObj.TryGetPropertyValue("uniqueItems", out JsonNode? uniqNode) &&
            uniqNode is not null && uniqNode.GetValueKind() == JsonValueKind.True)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                bool duplicateFound = false;
                for (int j = i + 1; j < arr.Count; j++)
                {
                    if (JsonBinaryEncoder.DeepEquals(arr[i], arr[j]))
                    {
                        errors.Add(new JsonSchemaValidationError($"{instancePath}[{j}]", $"{schemaPath}/uniqueItems", "uniqueItems", $"Elemento duplicado no índice {j} (igual ao índice {i})."));
                        duplicateFound = true;
                        break;
                    }
                }
                if (duplicateFound)
                {
                    break;
                }
            }
        }

        int prefixCount = 0;
        if (schemaObj.TryGetPropertyValue("prefixItems", out JsonNode? prefixNode) && prefixNode is JsonArray prefixArr)
        {
            prefixCount = Math.Min(prefixArr.Count, arr.Count);
            for (int i = 0; i < prefixCount; i++)
            {
                ValidateNode(arr[i], prefixArr[i], rootSchema, $"{instancePath}[{i}]", $"{schemaPath}/prefixItems/{i}", errors, activeRefs, depth + 1);
            }
        }

        if (schemaObj.TryGetPropertyValue("items", out JsonNode? itemsSchema) && itemsSchema is not null)
        {
            for (int i = prefixCount; i < arr.Count; i++)
            {
                ValidateNode(arr[i], itemsSchema, rootSchema, $"{instancePath}[{i}]", $"{schemaPath}/items", errors, activeRefs, depth + 1);
            }
        }
    }

    private void ValidateObjectConstraints(
        JsonObject obj,
        JsonObject schemaObj,
        JsonNode? rootSchema,
        string instancePath,
        string schemaPath,
        List<JsonSchemaValidationError> errors,
        HashSet<(string InstancePath, string SchemaPointer)> activeRefs,
        int depth)
    {
        if (TryGetIntKeyword(schemaObj, "minProperties", out int minProps) && obj.Count < minProps)
        {
            errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/minProperties", "minProperties", $"Objeto possui {obj.Count} propriedades, abaixo de minProperties ({minProps})."));
        }
        if (TryGetIntKeyword(schemaObj, "maxProperties", out int maxProps) && obj.Count > maxProps)
        {
            errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/maxProperties", "maxProperties", $"Objeto possui {obj.Count} propriedades, acima de maxProperties ({maxProps})."));
        }

        if (schemaObj.TryGetPropertyValue("required", out JsonNode? reqNode) && reqNode is JsonArray reqArr)
        {
            foreach (JsonNode? reqItem in reqArr)
            {
                if (reqItem is not null && reqItem.GetValueKind() == JsonValueKind.String)
                {
                    string key = JsonBinaryEncoder.ExtractString(reqItem);
                    if (!obj.ContainsKey(key))
                    {
                        errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/required", "required", $"Propriedade obrigatória ausente: '{key}'."));
                    }
                }
            }
        }

        JsonObject? propsSchema = schemaObj.TryGetPropertyValue("properties", out JsonNode? pn) ? pn as JsonObject : null;
        List<(string Pattern, Regex Regex, JsonNode? Schema)> patternProps = new();
        if (schemaObj.TryGetPropertyValue("patternProperties", out JsonNode? patNode) && patNode is JsonObject patObj)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in patObj)
            {
                patternProps.Add((kvp.Key, CompileRegexOrThrow(kvp.Key, $"{schemaPath}/patternProperties"), kvp.Value));
            }
        }

        bool hasAddProps = schemaObj.TryGetPropertyValue("additionalProperties", out JsonNode? addPropsSchema);

        foreach (KeyValuePair<string, JsonNode?> kvp in obj)
        {
            bool handled = false;
            string childPath = $"{instancePath}.{kvp.Key}";

            if (propsSchema is not null && propsSchema.TryGetPropertyValue(kvp.Key, out JsonNode? propSubschema))
            {
                handled = true;
                ValidateNode(kvp.Value, propSubschema, rootSchema, childPath, $"{schemaPath}/properties/{kvp.Key}", errors, activeRefs, depth + 1);
            }

            foreach ((string pattern, Regex regex, JsonNode? patSubschema) in patternProps)
            {
                if (IsRegexMatchSafe(regex, kvp.Key))
                {
                    handled = true;
                    ValidateNode(kvp.Value, patSubschema, rootSchema, childPath, $"{schemaPath}/patternProperties/{pattern}", errors, activeRefs, depth + 1);
                }
            }

            if (!handled && hasAddProps)
            {
                if (addPropsSchema is not null && addPropsSchema.GetValueKind() == JsonValueKind.False)
                {
                    errors.Add(new JsonSchemaValidationError(childPath, $"{schemaPath}/additionalProperties", "additionalProperties", $"Propriedade adicional não permitida: '{kvp.Key}'."));
                }
                else
                {
                    ValidateNode(kvp.Value, addPropsSchema, rootSchema, childPath, $"{schemaPath}/additionalProperties", errors, activeRefs, depth + 1);
                }
            }
        }
    }

    private static void ValidateType(
        JsonNode? instance,
        JsonNode? typeNode,
        string instancePath,
        string schemaPath,
        List<JsonSchemaValidationError> errors)
    {
        if (typeNode is null)
        {
            return;
        }
        if (typeNode.GetValueKind() == JsonValueKind.String)
        {
            string expected = JsonBinaryEncoder.ExtractString(typeNode);
            if (!MatchesType(instance, expected))
            {
                errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/type", "type", $"Esperado tipo '{expected}'."));
            }
        }
        else if (typeNode is JsonArray arr)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is not null && item.GetValueKind() == JsonValueKind.String &&
                    MatchesType(instance, JsonBinaryEncoder.ExtractString(item)))
                {
                    return;
                }
            }
            errors.Add(new JsonSchemaValidationError(instancePath, $"{schemaPath}/type", "type", "Tipo do valor não corresponde a nenhum dos tipos permitidos."));
        }
    }

    private static bool MatchesType(JsonNode? instance, string expectedType)
    {
        if (instance is null)
        {
            return expectedType == "null";
        }
        JsonValueKind kind = instance.GetValueKind();
        return expectedType switch
        {
            "null" => kind == JsonValueKind.Null,
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            "string" => kind == JsonValueKind.String,
            "array" => instance is JsonArray,
            "object" => instance is JsonObject,
            "number" => kind == JsonValueKind.Number,
            "integer" => kind == JsonValueKind.Number &&
                         JsonBinaryEncoder.TryExtractNumeric(instance, out _, out _, out bool isIntegral) &&
                         isIntegral,
            _ => false
        };
    }

    private static void ValidateTypeDefinition(JsonNode? typeNode, string schemaPath)
    {
        if (typeNode is not null && typeNode.GetValueKind() == JsonValueKind.String)
        {
            string t = JsonBinaryEncoder.ExtractString(typeNode);
            if (!ValidTypes.Contains(t))
            {
                throw new StrataStorageException("ST4221", $"Tipo JSON Schema inválido '{t}' em '{schemaPath}'.");
            }
            return;
        }
        if (typeNode is JsonArray arr && arr.Count > 0)
        {
            foreach (JsonNode? item in arr)
            {
                if (item is null || item.GetValueKind() != JsonValueKind.String || !ValidTypes.Contains(JsonBinaryEncoder.ExtractString(item)))
                {
                    throw new StrataStorageException("ST4221", $"Lista 'type' contém tipo inválido em '{schemaPath}'.");
                }
            }
            return;
        }
        throw new StrataStorageException("ST4221", $"Palavra-chave 'type' inválida em '{schemaPath}'.");
    }

    private static void ValidateNonNegativeIntKeyword(JsonObject obj, string keyword, string schemaPath)
    {
        if (!obj.TryGetPropertyValue(keyword, out JsonNode? node))
        {
            return;
        }
        if (!JsonBinaryEncoder.TryExtractNumeric(node, out decimal d, out _, out bool isInt) || !isInt || d < 0m || d > int.MaxValue)
        {
            throw new StrataStorageException("ST4221", $"'{keyword}' deve ser inteiro não negativo em '{schemaPath}'.");
        }
    }

    private static void ValidateRangePair(JsonObject obj, string minKey, string maxKey, string schemaPath)
    {
        if (TryGetIntKeyword(obj, minKey, out int minVal) &&
            TryGetIntKeyword(obj, maxKey, out int maxVal) &&
            minVal > maxVal)
        {
            throw new StrataStorageException("ST4221", $"'{minKey}' ({minVal}) não pode ser maior que '{maxKey}' ({maxVal}) em '{schemaPath}'.");
        }
    }

    private static bool TryGetIntKeyword(JsonObject obj, string keyword, out int value)
    {
        value = 0;
        if (obj.TryGetPropertyValue(keyword, out JsonNode? node) &&
            JsonBinaryEncoder.TryExtractNumeric(node, out decimal dec, out _, out bool isInt) &&
            isInt && dec >= 0m && dec <= int.MaxValue)
        {
            value = (int)dec;
            return true;
        }
        return false;
    }

    private static JsonNode? ResolveJsonPointerOrThrow(JsonNode? rootSchema, string pointer, string schemaPath)
    {
        if (pointer == "#")
        {
            return rootSchema;
        }
        if (!pointer.StartsWith("#/", StringComparison.Ordinal))
        {
            throw new StrataStorageException("ST4221", $"Apenas '$ref' por JSON Pointer local (#/...) é suportado em '{schemaPath}': '{pointer}'.");
        }
        JsonNode? current = rootSchema;
        string[] segments = pointer.Substring(2).Split('/');
        foreach (string rawSeg in segments)
        {
            string seg = rawSeg.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current is JsonObject obj && obj.TryGetPropertyValue(seg, out JsonNode? next))
            {
                current = next;
            }
            else if (current is JsonArray arr && int.TryParse(seg, NumberStyles.None, CultureInfo.InvariantCulture, out int idx) && idx >= 0 && idx < arr.Count)
            {
                current = arr[idx];
            }
            else
            {
                throw new StrataStorageException("ST4221", $"Referência '$ref' não resolvida: '{pointer}' em '{schemaPath}'.");
            }
        }
        return current;
    }

    private static Regex CompileRegexOrThrow(string pattern, string schemaPath)
    {
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            throw new StrataStorageException("ST4221", $"Expressão regular inválida em '{schemaPath}': {ex.Message}");
        }
    }

    private static bool IsRegexMatchSafe(Regex regex, string input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new StrataStorageException("ST4222", "Tempo limite excedido ao validar expressão regular no JSON Schema.");
        }
    }

    private static bool MatchesStringFormat(string text, string format)
    {
        return format switch
        {
            "uuid" => Guid.TryParseExact(text, "D", out _),
            "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
            "date-time" => (text.Contains('T', StringComparison.OrdinalIgnoreCase)) &&
                           (text.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || text.Contains('+', StringComparison.Ordinal) || text.LastIndexOf('-') > text.IndexOf('T', StringComparison.OrdinalIgnoreCase)) &&
                           DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
            "email" => IsBasicEmail(text),
            "uri" => Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && !string.IsNullOrEmpty(uri.Scheme),
            _ => true
        };
    }

    private static bool IsBasicEmail(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsWhiteSpace))
        {
            return false;
        }
        int at = text.IndexOf('@');
        if (at <= 0 || at != text.LastIndexOf('@') || at >= text.Length - 3)
        {
            return false;
        }
        string domain = text[(at + 1)..];
        int dot = domain.IndexOf('.');
        return dot > 0 && dot < domain.Length - 1;
    }

    private static bool IsDoubleMultiple(double value, double divisor)
    {
        double rem = Math.Abs(value % divisor);
        return rem < 1e-10 || Math.Abs(rem - divisor) < 1e-10;
    }

    private static JsonNode? ParseJson(string json, string role)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new StrataStorageException("ST4201", $"JSON de {role} inválido: {ex.Message}");
        }
    }
}
