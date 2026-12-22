using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LRN.Foundry.Shared;

/// <summary>
/// A JSON schema for structured output (response_format json_schema, strict). Checked when created against the
/// subset Azure OpenAI accepts in strict mode, so a bad schema fails here and not as an HTTP 400 in the weekly run.
/// </summary>
public sealed partial class FoundryJsonSchema
{
    // Azure OpenAI strict structured output: keywords it rejects (docs, "Unsupported type-specific keywords").
    internal static readonly string[] UnsupportedKeywords =
    {
        "minLength", "maxLength", "pattern", "format",
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf",
        "patternProperties", "unevaluatedProperties", "propertyNames", "minProperties", "maxProperties",
        "unevaluatedItems", "contains", "minContains", "maxContains", "minItems", "maxItems", "uniqueItems",
        "allOf", "oneOf", "not", "if", "then", "else", "dependentRequired", "dependentSchemas",
        "default", "const", "$schema", "$id",
    };

    internal const int MaxObjectDepth = 5;
    internal const int MaxProperties = 100;
    internal const int MaxEnumValues = 500;

    private FoundryJsonSchema(string name, JsonObject schema, bool strict)
    {
        Name = name;
        Schema = schema;
        Strict = strict;
    }

    /// <summary>The json_schema name (letters, digits, '_' and '-', up to 64).</summary>
    public string Name { get; }

    public JsonObject Schema { get; }

    public bool Strict { get; }

    /// <summary>Parses and checks a schema. Throws <see cref="ArgumentException"/> listing every problem.</summary>
    public static FoundryJsonSchema Parse(string name, string schemaJson, bool strict = true)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(schemaJson, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Schema '{name}' is not valid JSON: {ex.Message}", nameof(schemaJson), ex);
        }

        if (node is not JsonObject obj)
            throw new ArgumentException($"Schema '{name}' must be a JSON object.", nameof(schemaJson));

        var problems = Check(name, obj, strict);
        if (problems.Count > 0)
            throw new ArgumentException($"Schema '{name}' is not usable for structured output:\n  - " + string.Join("\n  - ", problems), nameof(schemaJson));

        return new FoundryJsonSchema(name, obj, strict);
    }

    /// <summary>
    /// Checks a value against this schema (the strict subset: type, properties, required, additionalProperties,
    /// items, enum, anyOf, $ref). Strict output should always match; this guards against a deployment that ignores
    /// the schema. Messages name the JSON path and the rule, never the value.
    /// </summary>
    public IReadOnlyList<string> Validate(JsonNode? instance)
    {
        var problems = new List<string>();
        var defs = Schema["$defs"] as JsonObject;

        void Check(JsonNode? s, JsonNode? v, string path)
        {
            if (problems.Count >= 50 || s is not JsonObject schema)
                return;

            if (schema["$ref"] is JsonValue r)
            {
                var target = r.GetValue<string>();
                Check(defs?[target.StartsWith("#/$defs/", StringComparison.Ordinal) ? target["#/$defs/".Length..] : ""], v, path);
                return;
            }

            if (schema["anyOf"] is JsonArray any)
            {
                foreach (var option in any)
                {
                    var before = problems.Count;
                    Check(option, v, path);
                    if (problems.Count == before)
                        return;
                    problems.RemoveRange(before, problems.Count - before);
                }
                problems.Add($"{path}: matches none of the allowed shapes");
                return;
            }

            var types = schema["type"] switch
            {
                JsonValue t => new[] { t.GetValue<string>() },
                JsonArray ts => ts.Select(x => x!.GetValue<string>()).ToArray(),
                _ => Array.Empty<string>(),
            };
            var kind = KindOf(v);
            if (types.Length > 0 && !types.Contains(kind) && !(kind == "integer" && types.Contains("number")))
            {
                problems.Add($"{path}: is {kind}, expected {string.Join(" or ", types)}");
                return;
            }

            if (schema["enum"] is JsonArray en && v is JsonValue
                && !en.Any(e => JsonNode.DeepEquals(e, v)))
                problems.Add($"{path}: is not one of the allowed values");

            if (v is JsonObject o && schema["properties"] is JsonObject props)
            {
                foreach (var req in (schema["required"] as JsonArray ?? new JsonArray()).Select(x => x!.GetValue<string>()))
                    if (!o.ContainsKey(req))
                        problems.Add($"{path}: missing '{req}'");
                var closed = schema["additionalProperties"] is JsonValue ap && ap.GetValueKind() == JsonValueKind.False;
                foreach (var p in o)
                {
                    if (props[p.Key] is { } ps)
                        Check(ps, p.Value, $"{path}.{p.Key}");
                    else if (closed)
                        problems.Add($"{path}: unexpected '{p.Key}'");
                }
            }
            else if (v is JsonArray a && schema["items"] is { } items)
            {
                for (var i = 0; i < a.Count; i++)
                    Check(items, a[i], $"{path}[{i}]");
            }
        }

        Check(Schema, instance, "$");
        return problems;
    }

    private static string KindOf(JsonNode? v) => v switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue x => x.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => x.TryGetValue<long>(out _) || (x.TryGetValue<double>(out var d) && d == Math.Floor(d)) ? "integer" : "number",
            JsonValueKind.Null => "null",
            _ => "unknown",
        },
        _ => "unknown",
    };

    /// <summary>The response_format value for the chat completions request.</summary>
    internal JsonObject ToResponseFormat() => new()
    {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject
        {
            ["name"] = Name,
            ["strict"] = Strict,
            ["schema"] = Schema.DeepClone(),
        },
    };

    /// <summary>Every problem found; empty when the schema is usable.</summary>
    public static IReadOnlyList<string> Check(string name, JsonObject root, bool strict = true)
    {
        var problems = new List<string>();
        if (!NamePattern().IsMatch(name ?? ""))
            problems.Add($"name '{name}' must be 1-64 letters, digits, '_' or '-'");

        if (TypeOf(root) is not "object")
            problems.Add("the root must be \"type\": \"object\" (not anyOf, not an array)");

        var defs = root["$defs"] as JsonObject;
        var properties = 0;
        var enumValues = 0;

        // Every definition once, for the per-node rules and the totals.
        void Visit(JsonNode? n, string path)
        {
            if (n is not JsonObject s)
            {
                problems.Add($"{path}: a schema must be an object");
                return;
            }

            foreach (var kw in UnsupportedKeywords)
                if (s.ContainsKey(kw))
                    problems.Add($"{path}: '{kw}' is not supported in strict mode");

            if (s["enum"] is JsonArray en)
                enumValues += en.Count;

            if (s["$ref"] is JsonValue r)
            {
                var target = r.GetValue<string>();
                if (!target.StartsWith("#/$defs/", StringComparison.Ordinal) || defs?[target["#/$defs/".Length..]] is null)
                    problems.Add($"{path}: $ref '{target}' must point to an entry of the root's $defs");
                return;
            }

            if (s["anyOf"] is JsonArray any)
            {
                for (var i = 0; i < any.Count; i++)
                    Visit(any[i], $"{path}.anyOf[{i}]");
                return;
            }

            var type = TypeOf(s);
            if (type is null)
            {
                problems.Add($"{path}: needs a \"type\"");
                return;
            }

            if (type == "object")
            {
                var props = s["properties"] as JsonObject;
                if (props is null)
                {
                    problems.Add($"{path}: an object needs \"properties\"");
                    return;
                }

                properties += props.Count;
                if (strict)
                {
                    if (s["additionalProperties"] is not JsonValue ap || ap.GetValueKind() != JsonValueKind.False)
                        problems.Add($"{path}: needs \"additionalProperties\": false");

                    var required = (s["required"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal)
                                   ?? new HashSet<string>(StringComparer.Ordinal);
                    foreach (var p in props)
                        if (!required.Contains(p.Key))
                            problems.Add($"{path}: property '{p.Key}' must be listed in \"required\" (use a null type for optional values)");
                    foreach (var q in required)
                        if (!props.ContainsKey(q))
                            problems.Add($"{path}: \"required\" names '{q}', which is not a property");
                }

                foreach (var p in props)
                    Visit(p.Value, $"{path}.{p.Key}");
            }
            else if (type == "array")
            {
                if (s["items"] is null)
                    problems.Add($"{path}: an array needs \"items\"");
                else
                    Visit(s["items"], $"{path}[]");
            }
        }

        Visit(root, "$");
        if (defs is not null)
            foreach (var d in defs)
                Visit(d.Value, $"$defs.{d.Key}");

        if (properties > MaxProperties)
            problems.Add($"{properties} object properties in all; strict mode allows {MaxProperties}");
        if (enumValues > MaxEnumValues)
            problems.Add($"{enumValues} enum values in all; strict mode allows {MaxEnumValues}");

        var depth = ObjectDepth(root, defs, 0, new HashSet<string>(StringComparer.Ordinal));
        if (depth < 0)
            problems.Add("$defs refer to themselves (recursive schemas are not checked here; avoid them)");
        else if (depth > MaxObjectDepth)
            problems.Add($"objects nest {depth} deep; strict mode allows {MaxObjectDepth}");

        return problems;
    }

    /// <summary>The deepest chain of nested objects (root = 1), following $refs; -1 on a recursive $ref.</summary>
    private static int ObjectDepth(JsonNode? n, JsonObject? defs, int depth, HashSet<string> refStack)
    {
        if (n is not JsonObject s)
            return depth;

        if (s["$ref"] is JsonValue r)
        {
            var target = r.GetValue<string>();
            if (!refStack.Add(target))
                return -1;
            var key = target.StartsWith("#/$defs/", StringComparison.Ordinal) ? target["#/$defs/".Length..] : "";
            var d = ObjectDepth(defs?[key], defs, depth, refStack);
            refStack.Remove(target);
            return d;
        }

        var deepest = depth;
        void Take(JsonNode? child, int level)
        {
            var d = ObjectDepth(child, defs, level, refStack);
            deepest = d < 0 || deepest < 0 ? -1 : Math.Max(deepest, d);
        }

        if (s["anyOf"] is JsonArray any)
        {
            foreach (var a in any)
                Take(a, depth);
            return deepest;
        }

        var type = TypeOf(s);
        if (type == "object")
        {
            deepest = depth + 1;
            if (s["properties"] is JsonObject props)
                foreach (var p in props)
                    Take(p.Value, depth + 1);
        }
        else if (type == "array")
        {
            Take(s["items"], depth);
        }

        return deepest;
    }

    /// <summary>"object", "array", "string", ... ; for a type list such as ["string","null"], the non-null one.</summary>
    private static string? TypeOf(JsonObject s) => s["type"] switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonArray a => a.Select(x => x?.GetValue<string>()).FirstOrDefault(t => t != "null") ?? "null",
        _ => null,
    };

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex NamePattern();
}
