using System.Text.Json.Nodes;
using LRN.Foundry.Shared;
using Xunit;

namespace LRN.Foundry.Shared.Tests;

public class FoundryJsonSchemaTests
{
    private static string SchemaFile(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Schemas", name));

    private static IReadOnlyList<string> Problems(string json, string name = "s")
        => FoundryJsonSchema.Check(name, (JsonObject)JsonNode.Parse(json)!);

    [Theory]
    [InlineData("revenue-insights-page.schema.json", "revenue_insights_page")]
    [InlineData("revenue-insights-summary.schema.json", "revenue_insights_summary")]
    public void The_revenue_analysis_schemas_are_usable_in_strict_mode(string file, string name)
    {
        var schema = FoundryJsonSchema.Parse(name, SchemaFile(file));
        Assert.True(schema.Strict);
        Assert.Equal(name, schema.Name);
    }

    [Fact]
    public void The_page_schema_holds_what_the_dashboard_panel_reads()
    {
        // RevenueAnalysisTemplate.html renderAiInsights reads these fields; the schema must require them.
        var root = (JsonObject)JsonNode.Parse(SchemaFile("revenue-insights-page.schema.json"))!;
        var page = root["$defs"]!["page"]!;
        var required = page["required"]!.AsArray().Select(x => (string)x!).ToHashSet();
        foreach (var field in new[] { "page_id", "headline", "sections", "revenue_drivers", "revenue_blockers", "actions", "data_notes", "not_assessable" })
            Assert.Contains(field, required);

        Assert.Equal(new[] { "overview", "trends", "payer", "service", "cpt", "provider_clinic", "provider_referring", "claimstatus", "denial" },
            page["properties"]!["page_id"]!["enum"]!.AsArray().Select(x => (string)x!));
        Assert.Equal("null", (string?)root["properties"]!["account_summary"]!["type"]);
    }

    [Fact]
    public void A_valid_small_schema_has_no_problems()
    {
        Assert.Empty(Problems("""
            { "type": "object",
              "properties": { "a": { "type": ["string","null"] }, "b": { "type": "array", "items": { "$ref": "#/$defs/x" } } },
              "required": ["a","b"], "additionalProperties": false,
              "$defs": { "x": { "type": "string", "enum": ["p","q"] } } }
            """));
    }

    [Fact]
    public void Strict_mode_rules_are_enforced()
    {
        var problems = Problems("""
            { "type": "object",
              "properties": {
                "a": { "type": "string", "maxLength": 5 },
                "b": { "type": "array", "minItems": 1, "items": { "type": "object", "properties": { "c": { "type": "string" } } } },
                "d": { "$ref": "#/definitions/nope" },
                "e": { "description": "no type" }
              },
              "required": ["a", "b", "d", "e", "zzz"], "additionalProperties": true }
            """, "bad name!");

        Assert.Contains(problems, p => p.Contains("name 'bad name!'"));
        Assert.Contains(problems, p => p.Contains("$.a: 'maxLength'"));
        Assert.Contains(problems, p => p.Contains("$.b: 'minItems'"));
        Assert.Contains(problems, p => p == "$: needs \"additionalProperties\": false");
        Assert.Contains(problems, p => p.Contains("$.b[]: needs \"additionalProperties\": false"));
        Assert.Contains(problems, p => p.Contains("$.b[]: property 'c' must be listed in \"required\""));
        Assert.Contains(problems, p => p.Contains("'zzz', which is not a property"));
        Assert.Contains(problems, p => p.Contains("$ref '#/definitions/nope'"));
        Assert.Contains(problems, p => p.Contains("$.e: needs a \"type\""));
    }

    [Fact]
    public void The_root_must_be_an_object()
    {
        Assert.Contains(Problems("""{ "anyOf": [ { "type": "string" } ] }"""), p => p.Contains("root must be"));
    }

    [Fact]
    public void Nesting_deeper_than_five_objects_is_refused()
    {
        static string Obj(string inner) => $$"""{ "type": "object", "properties": { "x": {{inner}} }, "required": ["x"], "additionalProperties": false }""";
        var five = Obj(Obj(Obj(Obj(Obj("""{ "type": "string" }""")))));
        Assert.Empty(Problems(five));
        Assert.Contains(Problems(Obj(five)), p => p.Contains("nest 6 deep"));
    }

    [Fact]
    public void Nesting_counts_through_refs_and_arrays()
    {
        Assert.Contains(Problems("""
            { "type": "object", "properties": { "a": { "type": "array", "items": { "$ref": "#/$defs/l2" } } }, "required": ["a"], "additionalProperties": false,
              "$defs": {
                "l2": { "type": "object", "properties": { "b": { "$ref": "#/$defs/l3" } }, "required": ["b"], "additionalProperties": false },
                "l3": { "type": "object", "properties": { "c": { "$ref": "#/$defs/l4" } }, "required": ["c"], "additionalProperties": false },
                "l4": { "type": "object", "properties": { "d": { "$ref": "#/$defs/l5" } }, "required": ["d"], "additionalProperties": false },
                "l5": { "type": "object", "properties": { "e": { "$ref": "#/$defs/l6" } }, "required": ["e"], "additionalProperties": false },
                "l6": { "type": "object", "properties": { "f": { "type": "string" } }, "required": ["f"], "additionalProperties": false } } }
            """), p => p.Contains("nest 6 deep"));
    }

    [Fact]
    public void A_recursive_ref_is_reported()
    {
        Assert.Contains(Problems("""
            { "type": "object", "properties": { "n": { "$ref": "#/$defs/node" } }, "required": ["n"], "additionalProperties": false,
              "$defs": { "node": { "type": "object", "properties": { "next": { "$ref": "#/$defs/node" } }, "required": ["next"], "additionalProperties": false } } }
            """), p => p.Contains("refer to themselves"));
    }

    private static readonly FoundryJsonSchema Sample = FoundryJsonSchema.Parse("sample", """
        { "type": "object",
          "properties": {
            "n": { "type": "integer" },
            "s": { "type": ["string", "null"] },
            "e": { "type": "string", "enum": ["a", "b"] },
            "list": { "type": "array", "items": { "$ref": "#/$defs/item" } },
            "either": { "anyOf": [ { "type": "number" }, { "type": "boolean" } ] }
          },
          "required": ["n", "s", "e", "list", "either"], "additionalProperties": false,
          "$defs": { "item": { "type": "object", "properties": { "k": { "type": "string" } }, "required": ["k"], "additionalProperties": false } } }
        """);

    [Fact]
    public void Validate_accepts_a_matching_value()
    {
        Assert.Empty(Sample.Validate(JsonNode.Parse("""{ "n": 3, "s": null, "e": "a", "list": [ { "k": "x" } ], "either": true }""")));
        Assert.Empty(Sample.Validate(JsonNode.Parse("""{ "n": 3.0, "s": "t", "e": "b", "list": [], "either": 2.5 }""")));
    }

    [Fact]
    public void Validate_names_each_mismatch_by_path_without_values()
    {
        var problems = Sample.Validate(JsonNode.Parse("""{ "n": 2.5, "e": "SECRET", "list": [ { "k": 1, "z": 0 } ], "either": "no", "extra": 1 }"""));

        Assert.Contains("$.n: is number, expected integer", problems);
        Assert.Contains("$: missing 's'", problems);
        Assert.Contains("$.e: is not one of the allowed values", problems);
        Assert.Contains("$.list[0].k: is integer, expected string", problems);
        Assert.Contains("$.list[0]: unexpected 'z'", problems);
        Assert.Contains("$.either: matches none of the allowed shapes", problems);
        Assert.Contains("$: unexpected 'extra'", problems);
        Assert.DoesNotContain(problems, p => p.Contains("SECRET"));
        Assert.Equal(new[] { "$: is array, expected object" }, Sample.Validate(JsonNode.Parse("[]")));
    }

    [Fact]
    public void Parse_throws_with_every_problem_listed()
    {
        var ex = Assert.Throws<ArgumentException>(() => FoundryJsonSchema.Parse("s", """{ "type": "object", "properties": { "a": { "type": "string", "pattern": "x" } } }"""));
        Assert.Contains("'pattern'", ex.Message);
        Assert.Contains("additionalProperties", ex.Message);
        Assert.Throws<ArgumentException>(() => FoundryJsonSchema.Parse("s", "not json"));
        Assert.Throws<ArgumentException>(() => FoundryJsonSchema.Parse("s", "[1]"));
    }
}
