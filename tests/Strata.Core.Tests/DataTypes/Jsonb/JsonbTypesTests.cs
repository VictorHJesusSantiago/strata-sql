using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Strata.Core.Catalog;
using Strata.Core.DataTypes.Jsonb;
using Strata.Core.Engine;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.DataTypes.Jsonb;

public sealed class JsonbTypesTests
{
    [Fact]
    public void JsonBinaryEncoder_ShouldRoundTripDeduplicateKeysAndSearchInBinary()
    {
        JsonBinaryEncoder encoder = new();
        string rawJson = """
            {
              "zebra": true,
              "alpha": 42,
              "alpha": 99,
              "price": 19.9500,
              "big": 9223372036854775808,
              "sci": 1.5e25,
              "empty": null,
              "tags": ["sql", "jsonb", "oltp"],
              "meta": { "region": "sa-east-1", "tier": 2 }
            }
            """;

        byte[] binary = encoder.Encode(rawJson, out JsonbStats stats);
        Assert.Equal(JsonbTokenType.Object, encoder.PeekTokenType(binary));
        Assert.Equal(1, stats.DuplicateKeysDropped);
        Assert.Equal(10, stats.UniqueKeys);
        Assert.Equal(3, stats.MaxDepth);
        Assert.True(stats.TotalBytes > 20);

        Assert.True(encoder.TryGetObjectMember(binary, "alpha", out byte[] alphaBin));
        Assert.Equal(JsonbTokenType.Int64, encoder.PeekTokenType(alphaBin));
        Assert.Equal("99", encoder.DecodeToJson(alphaBin));

        Assert.True(encoder.TryGetObjectMember(binary, "price", out byte[] priceBin));
        Assert.Equal(JsonbTokenType.Decimal, encoder.PeekTokenType(priceBin));
        Assert.Equal("19.95", encoder.DecodeToJson(priceBin));

        Assert.False(encoder.TryGetObjectMember(binary, "missing_key", out _));
        Assert.False(encoder.TryGetArrayElement(binary, 0, out _));

        Assert.True(encoder.TryGetObjectMember(binary, "tags", out byte[] tagsBin));
        Assert.Equal(JsonbTokenType.Array, encoder.PeekTokenType(tagsBin));
        Assert.True(encoder.TryGetArrayElement(tagsBin, 1, out byte[] tag1));
        Assert.Equal("\"jsonb\"", encoder.DecodeToJson(tag1));
        Assert.False(encoder.TryGetArrayElement(tagsBin, 9, out _));
        Assert.False(encoder.TryGetArrayElement(tagsBin, -1, out _));

        JsonNode? decoded = encoder.DecodeToNode(binary);
        JsonObject decodedObj = Assert.IsType<JsonObject>(decoded);
        Assert.Equal(99L, decodedObj["alpha"]!.GetValue<long>());
        byte[] reencoded = encoder.EncodeNode(decodedObj);
        Assert.True(encoder.CanonicalEquals(binary, reencoded));
    }

    [Fact]
    public void JsonBinaryEncoder_ContainmentCanonicalEqualityAndErrors_ShouldBehaveCorrectly()
    {
        JsonBinaryEncoder encoder = new();

        byte[] left = encoder.Encode("""{"b": 5.0, "a": {"x": 1, "y": "ok"}}""");
        byte[] right = encoder.Encode("""{"a": {"y": "ok", "x": 1.00}, "b": 5}""");
        Assert.True(encoder.CanonicalEquals(left, right));

        byte[] doc = encoder.Encode("""
            {
              "user": { "id": 10, "roles": ["admin", "ops"], "active": true },
              "matrix": [[1, 2], [3, 4]]
            }
            """);
        Assert.True(encoder.Contains(doc, encoder.Encode("""{"user": {"roles": ["ops"], "active": true}}""")));
        Assert.False(encoder.Contains(doc, encoder.Encode("""{"user": {"roles": ["guest"]}}""")));
        Assert.True(encoder.Contains(encoder.Encode("[10, 20, 30]"), encoder.Encode("20")));
        Assert.False(encoder.Contains(encoder.Encode("[[1, 2], 3]"), encoder.Encode("[1]")));
        Assert.True(encoder.Contains(encoder.Encode("[[1, 2], 3]"), encoder.Encode("[[1]]")));
        Assert.False(encoder.Contains(encoder.Encode("""{"a": 1}"""), encoder.Encode("1")));

        Assert.Equal("ST4201", Assert.Throws<StrataStorageException>(() => encoder.Encode("")).Code);
        Assert.Equal("ST4201", Assert.Throws<StrataStorageException>(() => encoder.Encode("{broken")).Code);
        Assert.Equal("ST4203", Assert.Throws<StrataStorageException>(() => encoder.DecodeToNode([0x00, 0x01, 0x02])).Code);

        JsonBinaryEncoder shallow = new(maxDepth: 2);
        Assert.Equal("ST4202", Assert.Throws<StrataStorageException>(() => shallow.Encode("""{"a": {"b": {"c": 1}}}""")).Code);

        byte[] valid = encoder.Encode("""{"k": "hello"}""");
        valid[^1] ^= 0xFF;
        byte[] truncated = valid[..^3];
        Assert.Equal("ST4203", Assert.Throws<StrataStorageException>(() => encoder.DecodeToJson(truncated)).Code);
    }

    [Fact]
    public void JsonPathQueryEngine_QueriesFiltersSlicingAndMutations_ShouldWorkAccurately()
    {
        JsonPathQueryEngine engine = new();
        JsonBinaryEncoder encoder = new();
        string catalogJson = """
            {
              "store": {
                "minPrice": 15,
                "books": [
                  { "id": 1, "title": "SQL Internals", "price": 25.5, "tags": ["db", "core"], "inStock": true },
                  { "id": 2, "title": "JSONB Guide", "price": 12.0, "tags": ["json"], "inStock": true },
                  { "id": 3, "title": "Legacy Storage", "price": 40.0, "tags": [], "inStock": false, "promo": null }
                ],
                "special.key": "quoted-val"
              }
            }
            """;

        JsonNode? root = JsonNode.Parse(catalogJson);
        Assert.Equal("quoted-val", engine.QueryScalarText(root, "$.store.\"special.key\""));
        Assert.Equal("quoted-val", engine.QueryScalarText(root, "$.store['special.key']"));

        IReadOnlyList<JsonNode?> lastBook = engine.Evaluate(root, "$.store.books[last].title");
        Assert.Single(lastBook);
        Assert.Equal("Legacy Storage", lastBook[0]!.GetValue<string>());

        IReadOnlyList<JsonNode?> secondToLast = engine.Evaluate(root, "$.store.books[last - 1].id");
        Assert.Single(secondToLast);
        Assert.Equal(2L, secondToLast[0]!.GetValue<long>());

        IReadOnlyList<JsonNode?> slice = engine.Evaluate(root, "$.store.books[-2:].id");
        Assert.Equal(new long[] { 2L, 3L }, slice.Select(n => n!.GetValue<long>()).ToArray());

        IReadOnlyList<JsonNode?> multiIdx = engine.Evaluate(root, "$.store.books[0, 2].id");
        Assert.Equal(new long[] { 1L, 3L }, multiIdx.Select(n => n!.GetValue<long>()).ToArray());

        IReadOnlyList<JsonNode?> filtered = engine.Evaluate(
            root,
            "$.store.books[?(@.inStock == true && @.price >= $.store.minPrice)].title");
        Assert.Single(filtered);
        Assert.Equal("SQL Internals", filtered[0]!.GetValue<string>());

        IReadOnlyList<JsonNode?> regexMatched = engine.Evaluate(
            root,
            "$.store.books[?(@.title =~ '^JSONB' || exists(@.promo))].id");
        Assert.Equal(new long[] { 2L, 3L }, regexMatched.Select(n => n!.GetValue<long>()).ToArray());

        IReadOnlyList<JsonNode?> nonEmptyTags = engine.Evaluate(
            root,
            "$.store.books[?(@.tags.size() > 0 && !(@.price > 30))].id");
        Assert.Equal(new long[] { 1L, 2L }, nonEmptyTags.Select(n => n!.GetValue<long>()).ToArray());

        IReadOnlyList<JsonNode?> groupedOr = engine.Evaluate(
            root,
            "$.store.books[?(@.id == 1) || (@.id == 3)].id");
        Assert.Equal(new long[] { 1L, 3L }, groupedOr.Select(n => n!.GetValue<long>()).ToArray());

        IReadOnlyList<JsonNode?> allPrices = engine.Evaluate(root, "$..price");
        Assert.Equal(3, allPrices.Count);
        Assert.True(engine.Exists(root, "$.store.books[?(@.promo == null)]"));

        byte[] encoded = encoder.Encode(catalogJson);
        IReadOnlyList<JsonNode?> fromBinary = engine.EvaluateBinary(encoded, "$.store.books[1].title", encoder);
        Assert.Equal("JSONB Guide", fromBinary[0]!.GetValue<string>());

        JsonNode? updated = engine.SetValue(root, "$.store.audit.updatedBy", JsonValue.Create("dba_1"), createMissing: true);
        Assert.Equal("dba_1", engine.QueryScalarText(updated, "$.store.audit.updatedBy"));
        Assert.Null(engine.QueryScalarText(root, "$.store.audit.updatedBy"));

        JsonNode? removed = engine.RemovePath(updated, "$.store.books[1]");
        Assert.Equal(2, engine.Evaluate(removed, "$.store.books[*]").Count);

        Assert.Equal("ST4210", Assert.Throws<StrataStorageException>(() => engine.Compile("store.books")).Code);
        Assert.Equal("ST4210", Assert.Throws<StrataStorageException>(() => engine.Compile("$.books[")).Code);
        Assert.Equal("ST4211", Assert.Throws<StrataStorageException>(() => engine.QueryScalarText(root, "$.store.books[*].id")).Code);
        Assert.Equal("ST4211", Assert.Throws<StrataStorageException>(() => engine.QueryScalarText(root, "$.store.books")).Code);
        Assert.Equal("ST4212", Assert.Throws<StrataStorageException>(() => engine.SetValue(root, "$.store.books[*].price", JsonValue.Create(0))).Code);
        Assert.Equal("ST4213", Assert.Throws<StrataStorageException>(() => engine.Evaluate(root, "$.store.books[?(@.title =~ '[unclosed')]")).Code);
    }

    [Fact]
    public void JsonSchemaValidator_AllKeywordsRefsAndErrors_ShouldValidateAccurately()
    {
        JsonSchemaValidator validator = new();
        JsonBinaryEncoder encoder = new();

        string schemaJson = """
            {
              "$defs": {
                "tagList": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 4,
                  "uniqueItems": true,
                  "items": { "type": "string", "minLength": 2 }
                }
              },
              "type": "object",
              "required": ["orderId", "amount", "email", "tags", "meta"],
              "additionalProperties": false,
              "properties": {
                "orderId": { "type": "string", "format": "uuid" },
                "createdOn": { "type": ["string", "null"], "format": "date" },
                "amount": { "type": "number", "exclusiveMinimum": 0, "multipleOf": 0.25 },
                "quantity": { "type": "integer", "minimum": 1, "maximum": 100 },
                "email": { "type": "string", "format": "email" },
                "tags": { "$ref": "#/$defs/tagList" },
                "tuple": {
                  "type": "array",
                  "prefixItems": [{ "type": "integer" }, { "type": "string" }],
                  "items": false
                },
                "meta": {
                  "type": "object",
                  "minProperties": 1,
                  "patternProperties": { "^x-": { "type": "string" } },
                  "additionalProperties": false
                },
                "channel": { "enum": ["web", "api", "pos"] },
                "version": { "const": 2 },
                "payment": {
                  "oneOf": [
                    { "required": ["cardToken"] },
                    { "required": ["pixKey"] }
                  ]
                }
              }
            }
            """;

        string validDoc = """
            {
              "orderId": "d290f1ee-6c54-4b01-90e6-d701748f0851",
              "createdOn": "2026-12-21",
              "amount": 12.50,
              "quantity": 3.0,
              "email": "ops@strata.dev",
              "tags": ["fast", "sql"],
              "tuple": [7, "ok"],
              "meta": { "x-trace": "abc123" },
              "channel": "api",
              "version": 2,
              "payment": { "pixKey": "key-1" }
            }
            """;

        JsonSchemaValidationResult okRes = validator.Validate(validDoc, schemaJson);
        Assert.True(okRes.IsValid);
        Assert.Empty(okRes.Errors);

        byte[] binValid = encoder.Encode(validDoc);
        Assert.True(validator.ValidateBinary(binValid, schemaJson, encoder).IsValid);

        string invalidDoc = """
            {
              "orderId": "not-a-uuid",
              "amount": 10.10,
              "quantity": 1.5,
              "email": "bad-email",
              "tags": ["dup", "dup"],
              "tuple": [1, "a", "extra"],
              "meta": { "badProp": 123 },
              "channel": "fax",
              "version": 1,
              "payment": { "cardToken": "tok", "pixKey": "pix" },
              "unexpected": true
            }
            """;

        JsonSchemaValidationResult badRes = validator.Validate(invalidDoc, schemaJson);
        Assert.False(badRes.IsValid);
        Assert.Contains(badRes.Errors, e => e.Keyword == "format" && e.InstancePath == "$.orderId");
        Assert.Contains(badRes.Errors, e => e.Keyword == "multipleOf" && e.InstancePath == "$.amount");
        Assert.Contains(badRes.Errors, e => e.Keyword == "type" && e.InstancePath == "$.quantity");
        Assert.Contains(badRes.Errors, e => e.Keyword == "uniqueItems");
        Assert.Contains(badRes.Errors, e => e.Keyword == "false" && e.InstancePath == "$.tuple[2]");
        Assert.Contains(badRes.Errors, e => e.Keyword == "oneOf" && e.InstancePath == "$.payment");
        Assert.Contains(badRes.Errors, e => e.Keyword == "additionalProperties" && e.InstancePath == "$.unexpected");

        Assert.Equal("ST4220", Assert.Throws<StrataStorageException>(() => validator.ValidateOrThrow(invalidDoc, schemaJson)).Code);

        string recursiveTreeSchema = """
            {
              "$defs": {
                "node": {
                  "type": "object",
                  "required": ["name"],
                  "properties": {
                    "name": { "type": "string" },
                    "children": { "type": "array", "items": { "$ref": "#/$defs/node" } }
                  }
                }
              },
              "$ref": "#/$defs/node"
            }
            """;
        Assert.True(validator.Validate("""{"name": "root", "children": [{"name": "leaf"}]}""", recursiveTreeSchema).IsValid);

        string selfCycleSchema = """{"$defs": {"loop": {"$ref": "#/$defs/loop"}}, "$ref": "#/$defs/loop"}""";
        Assert.Equal("ST4222", Assert.Throws<StrataStorageException>(() => validator.Validate("{}", selfCycleSchema)).Code);
        Assert.Equal("ST4221", Assert.Throws<StrataStorageException>(() => validator.ValidateSchemaDefinition(JsonNode.Parse("""{"type": "bogus"}"""))).Code);
        Assert.Equal("ST4221", Assert.Throws<StrataStorageException>(() => validator.ValidateSchemaDefinition(JsonNode.Parse("""{"minLength": 5, "maxLength": 2}"""))).Code);
        Assert.Equal("ST4221", Assert.Throws<StrataStorageException>(() => validator.ValidateSchemaDefinition(JsonNode.Parse("""{"$ref": "#/$defs/missing"}"""))).Code);
    }

    [Fact]
    public void JsonObjectMerger_ConcatDeepMergeRfc7396AndStrip_ShouldHandleAllModes()
    {
        JsonObjectMerger merger = new();

        string concatObj = merger.ShallowConcatJson("""{"a": 1, "b": {"x": 1}}""", """{"b": {"y": 2}, "c": 3}""");
        JsonObject concatObjNode = Assert.IsType<JsonObject>(JsonNode.Parse(concatObj));
        Assert.Null(concatObjNode["b"]!["x"]);
        Assert.Equal(2, concatObjNode["b"]!["y"]!.GetValue<int>());

        JsonNode? concatScalar = merger.ShallowConcat(JsonValue.Create(1), JsonValue.Create(2));
        Assert.Equal("[1,2]", concatScalar!.ToJsonString());

        JsonNode? target = JsonNode.Parse("""{"cfg": {"host": "db1", "port": 5432, "note": "old"}, "tags": ["a", "b"]}""");
        JsonNode? patch = JsonNode.Parse("""{"cfg": {"port": 6432, "note": null}, "tags": ["b", "c"]}""");

        JsonNode? unionMerged = merger.DeepMerge(
            target,
            patch,
            new JsonMergeOptions(
                ConflictStrategy: JsonMergeConflictStrategy.Overwrite,
                ArrayMode: JsonArrayMergeMode.UnionDistinct,
                NullRemovesKey: true));
        Assert.Equal("db1", unionMerged!["cfg"]!["host"]!.GetValue<string>());
        Assert.Equal(6432, unionMerged["cfg"]!["port"]!.GetValue<int>());
        Assert.False(unionMerged["cfg"]!.AsObject().ContainsKey("note"));
        Assert.Equal(new[] { "a", "b", "c" }, unionMerged["tags"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        JsonNode? keepExisting = merger.DeepMerge(
            JsonNode.Parse("""{"a": 1}"""),
            JsonNode.Parse("""{"a": 2, "b": 3}"""),
            new JsonMergeOptions(ConflictStrategy: JsonMergeConflictStrategy.KeepExisting));
        Assert.Equal(1, keepExisting!["a"]!.GetValue<int>());
        Assert.Equal(3, keepExisting["b"]!.GetValue<int>());

        Assert.Equal("ST4230", Assert.Throws<StrataStorageException>(() =>
            merger.DeepMerge(
                JsonNode.Parse("""{"a": 1}"""),
                JsonNode.Parse("""{"a": 2}"""),
                new JsonMergeOptions(ConflictStrategy: JsonMergeConflictStrategy.ThrowOnConflict))).Code);

        string rfcSource = """{"title": "v1", "author": {"name": "Ana", "phone": "123"}, "tags": ["a", "b"]}""";
        string rfcTarget = """{"title": "v2", "author": {"name": "Ana", "role": "lead"}, "tags": ["c"]}""";
        JsonNode? computedPatch = merger.ComputeMergePatch(JsonNode.Parse(rfcSource), JsonNode.Parse(rfcTarget), strictRfc7396: true);
        JsonNode? applied = merger.ApplyMergePatch(JsonNode.Parse(rfcSource), computedPatch);
        Assert.True(JsonBinaryEncoder.DeepEquals(JsonNode.Parse(rfcTarget), applied));

        Assert.Equal("ST4231", Assert.Throws<StrataStorageException>(() =>
            merger.ComputeMergePatch(JsonNode.Parse("""{"a": 1}"""), JsonNode.Parse("""{"a": null}"""), strictRfc7396: true)).Code);

        JsonNode? strippedKeys = merger.StripKeys(JsonNode.Parse("""{"a": 1, "secret": "x", "nested": {"secret": "y"}}"""), ["secret"], recursive: true);
        Assert.False(strippedKeys!["nested"]!.AsObject().ContainsKey("secret"));

        JsonNode? strippedNulls = merger.StripNulls(JsonNode.Parse("""{"a": null, "b": [1, null], "c": {"d": null, "e": 5}}"""));
        Assert.False(strippedNulls!.AsObject().ContainsKey("a"));
        Assert.Equal(2, strippedNulls["b"]!.AsArray().Count);
        Assert.False(strippedNulls["c"]!.AsObject().ContainsKey("d"));
        Assert.Equal(5, strippedNulls["c"]!["e"]!.GetValue<int>());
    }

    [Fact]
    public void JsonArrayUnnester_UnnestFlattenProjectAndLateralJoin_ShouldProduceAccurateRows()
    {
        JsonArrayUnnester unnester = new();

        string orderJson = """
            {
              "orderId": 500,
              "lines": [
                { "sku": "SKU-1", "qty": 2, "unitPrice": 10.5, "gift": false },
                { "sku": "SKU-2", "qty": "4", "unitPrice": 5, "gift": "true", "note": "fragile" }
              ],
              "attrs": { "zone": "SP", "channel": "app", "emptyArr": [] }
            }
            """;

        IReadOnlyList<UnnestedArrayElement> items = unnester.UnnestArrayJson(orderJson, "$.lines");
        Assert.Equal(2, items.Count);
        Assert.Equal(1, items[0].Ordinal);
        Assert.Equal(0, items[0].ZeroBasedIndex);
        Assert.Equal(JsonNodeKind.Object, items[0].Kind);
        Assert.Equal(2, items[1].Ordinal);

        IReadOnlyList<UnnestedObjectEntry> attrs = unnester.UnnestObjectJson(orderJson, "$.attrs", sortKeys: true);
        Assert.Equal(new[] { "channel", "emptyArr", "zone" }, attrs.Select(a => a.Key).ToArray());
        Assert.Equal("SP", attrs[2].TextValue);

        IReadOnlyList<FlattenedJsonRow> flat = unnester.Flatten(JsonNode.Parse(orderJson), includeContainers: false, preserveEmptyContainers: true);
        Assert.Contains(flat, r => r.Path == "$.lines[0].sku" && r.ArrayIndex is null && r.ParentKey == "sku" && r.TextValue == "SKU-1");
        Assert.Contains(flat, r => r.Path == "$.attrs.emptyArr" && r.Kind == JsonNodeKind.Array);

        IReadOnlyList<FlattenedJsonRow> flatWithContainers = unnester.Flatten(JsonNode.Parse(orderJson), includeContainers: true, preserveEmptyContainers: true);
        Assert.Contains(flatWithContainers, r => r.Path == "$.lines[0]" && r.ArrayIndex == 0 && r.ParentKey == "lines" && r.Kind == JsonNodeKind.Object);

        JsonColumnProjection[] schema =
        [
            new JsonColumnProjection("sku", "$.sku", ColumnType.Text, IsRequired: true),
            new JsonColumnProjection("qty", "$.qty", ColumnType.Int, IsRequired: true),
            new JsonColumnProjection("unit_price", "$.unitPrice", ColumnType.Real, IsRequired: true),
            new JsonColumnProjection("is_gift", "$.gift", ColumnType.Bool, IsRequired: true),
            new JsonColumnProjection("note", "$.note", ColumnType.Text, IsRequired: false, DefaultValue: DbValue.FromText("none"))
        ];

        JsonNode? linesNode = JsonNode.Parse(orderJson)!["lines"];
        IReadOnlyList<IReadOnlyDictionary<string, DbValue>> rows = unnester.ProjectToRecordSet(linesNode, schema, strictTypes: false);
        Assert.Equal(2, rows.Count);
        Assert.Equal("SKU-1", rows[0]["sku"].TextValue);
        Assert.Equal(2L, rows[0]["qty"].IntValue);
        Assert.Equal(10.5, rows[0]["unit_price"].RealValue);
        Assert.False(rows[0]["is_gift"].BoolValue);
        Assert.Equal("none", rows[0]["note"].TextValue);
        Assert.Equal(4L, rows[1]["qty"].IntValue);
        Assert.True(rows[1]["is_gift"].BoolValue);
        Assert.Equal("fragile", rows[1]["note"].TextValue);

        Assert.Equal("ST4244", Assert.Throws<StrataStorageException>(() =>
            unnester.ProjectToRecordSet(linesNode, schema, strictTypes: true)).Code);
        Assert.Equal("ST4240", Assert.Throws<StrataStorageException>(() =>
            unnester.UnnestArrayJson("""{"a": 1}""")).Code);
        Assert.Equal("ST4241", Assert.Throws<StrataStorageException>(() =>
            unnester.ProjectToRecordSet(linesNode, [new JsonColumnProjection("x", "$.a", ColumnType.Int), new JsonColumnProjection("X", "$.b", ColumnType.Int)])).Code);
        Assert.Equal("ST4243", Assert.Throws<StrataStorageException>(() =>
            unnester.ProjectToRecordSet(JsonNode.Parse("[{}]"), [new JsonColumnProjection("sku", "$.sku", ColumnType.Text, IsRequired: true)])).Code);

        var inputRows = new[]
        {
            (Id: 1, Tags: JsonNode.Parse("""["a", "b"]""")),
            (Id: 2, Tags: JsonNode.Parse("[]")),
            (Id: 3, Tags: (JsonNode?)null)
        };
        IReadOnlyList<((int Id, JsonNode? Tags) Row, UnnestedArrayElement? Element)> inner = unnester.LateralJoin(inputRows, r => r.Tags, leftJoinPreserveEmpty: false);
        Assert.Equal(2, inner.Count);

        IReadOnlyList<((int Id, JsonNode? Tags) Row, UnnestedArrayElement? Element)> left = unnester.LateralJoin(inputRows, r => r.Tags, leftJoinPreserveEmpty: true);
        Assert.Equal(4, left.Count);
        Assert.Null(left[2].Element);
        Assert.Null(left[3].Element);
    }
}
