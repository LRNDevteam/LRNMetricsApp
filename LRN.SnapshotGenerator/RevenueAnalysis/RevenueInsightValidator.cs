using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>
/// The result of checking one AI answer.
/// <para><see cref="Problems"/>: what is wrong, in words the model can act on (they quote the offending figures, so
/// they go back to the model in the retry and are never logged or stored).</para>
/// <para><see cref="Codes"/>: the same as counts per kind ("figures:2", "blocker_id:1"), with no values: safe for
/// logs and <c>dbo.RevenueInsightRun.ErrorText</c>.</para>
/// </summary>
public sealed record RevenueInsightCheck(IReadOnlyList<string> Problems, IReadOnlyList<string> Codes, JsonObject? Result)
{
    public bool Ok => Problems.Count == 0 && Result is not null;

    public string CodeText => Codes.Count == 0 ? "" : string.Join(", ", Codes);
}

/// <summary>
/// Spec 4.5: checks an AI answer before it is published.
/// <list type="number">
/// <item>It parses and matches the schema.</item>
/// <item>A page answer has exactly one entry, for the page that was asked for.</item>
/// <item>Figure check: every dollar amount, percentage and number with a thousands separator in the text is on the
/// page (in its snapshot), as displayed or as one of the page's raw chart values formatted the dashboard's way.</item>
/// <item>Every action names a blocker of the same page; blocker ids are unique.</item>
/// <item>No multipliers or fractions (prompt rule 2.3): "times", "twice", "doubled", "tripled", "half of", "3x".</item>
/// <item>Limits the schema cannot express: at most 3 highest / lowest per section, 5 top blockers.</item>
/// </list>
/// The account summary is checked the same way against the page results it was built from.
/// </summary>
public static partial class RevenueInsightValidator
{
    /// <summary>Fields that hold keys or citations, not statements: not figure-checked.</summary>
    private static readonly HashSet<string> NotChecked = new(StringComparer.Ordinal)
    {
        "page_id", "id", "blocker_id", "chart_id", "source", "sources", "pages", "schema_version", "rank",
    };

    public static RevenueInsightCheck ValidatePage(string answerJson, string pageId, string pageSnapshotJson, string filterContextJson)
    {
        var problems = new List<string>();
        var codes = new Codes();

        var root = ParseAndMatch(answerJson, RevenueInsightSchemas.Page, problems, codes);
        if (root is null)
            return new RevenueInsightCheck(problems, codes.ToList(), null);

        var pages = root["pages"] as JsonArray ?? new JsonArray();
        if (pages.Count != 1)
        {
            problems.Add($"\"pages\" must hold exactly one entry (for page_id \"{pageId}\"); it holds {pages.Count}.");
            codes.Add("pages");
        }
        var page = pages.FirstOrDefault(p => (string?)p?["page_id"] == pageId) as JsonObject
                   ?? pages.FirstOrDefault() as JsonObject;
        if (page is null)
            return new RevenueInsightCheck(problems, codes.ToList(), null);

        if ((string?)page["page_id"] != pageId)
        {
            problems.Add($"page_id must be \"{pageId}\", the page you were given.");
            codes.Add("page_id");
        }

        if (string.IsNullOrWhiteSpace((string?)page["headline"]))
        {
            problems.Add("headline is empty: give the single most important finding on this page, with its figure.");
            codes.Add("headline");
        }

        var sections = page["sections"] as JsonArray ?? new JsonArray();
        for (var i = 0; i < sections.Count; i++)
            foreach (var list in new[] { "highest", "lowest" })
                if ((sections[i]?[list] as JsonArray)?.Count > 3)
                {
                    problems.Add($"sections[{i}].{list} has more than 3 items; keep the top 3 as the page ranks them.");
                    codes.Add("limits");
                }

        CheckBlockers(page, problems, codes);

        var figures = FigureIndex.From(pageSnapshotJson, filterContextJson);
        foreach (var (path, text) in Statements(page, "pages[0]"))
        {
            foreach (var token in FigureIndex.Tokens(text))
                if (!figures.Supports(token))
                {
                    problems.Add($"\"{token.Text}\" in {path} is not on the page. Use only figures exactly as the page shows them, or leave the statement out.");
                    codes.Add("figures");
                }
            CheckWording(text, path, problems, codes);
        }

        return new RevenueInsightCheck(problems, codes.ToList(), page);
    }

    /// <param name="pageResults">The validated page entries the summary was built from.</param>
    public static RevenueInsightCheck ValidateSummary(string answerJson, IReadOnlyList<JsonObject> pageResults)
    {
        var problems = new List<string>();
        var codes = new Codes();

        var root = ParseAndMatch(answerJson, RevenueInsightSchemas.Summary, problems, codes);
        if (root?["account_summary"] is not JsonObject summary)
            return new RevenueInsightCheck(problems, codes.ToList(), null);

        var given = pageResults.Select(p => (string?)p["page_id"]).Where(p => p is not null).ToHashSet(StringComparer.Ordinal);
        var top = summary["top_blockers"] as JsonArray ?? new JsonArray();
        if (top.Count > 5)
        {
            problems.Add($"top_blockers holds {top.Count} entries; keep the 5 with the largest displayed amounts.");
            codes.Add("limits");
        }
        for (var i = 0; i < top.Count; i++)
        {
            if (top[i]?["rank"] is JsonValue rank && rank.TryGetValue<int>(out var r) && r != i + 1)
            {
                problems.Add($"top_blockers[{i}].rank must be {i + 1} (ranks run 1, 2, 3 ... in order).");
                codes.Add("rank");
            }
            CheckPagesGiven(top[i]?["pages"] as JsonArray, $"top_blockers[{i}].pages", given, problems, codes);
        }
        var links = summary["cross_page_links"] as JsonArray ?? new JsonArray();
        for (var i = 0; i < links.Count; i++)
            CheckPagesGiven(links[i]?["pages"] as JsonArray, $"cross_page_links[{i}].pages", given, problems, codes);

        // Figures must be in the page results as written there (strings only: the results carry no raw chart values).
        var figures = FigureIndex.From(pageResults.Select(p => p.ToJsonString()).ToArray());
        foreach (var (path, text) in Statements(summary, "account_summary"))
        {
            foreach (var token in FigureIndex.Tokens(text))
                if (!figures.Supports(token))
                {
                    problems.Add($"\"{token.Text}\" in {path} is not in the page results. Use only figures exactly as they appear there.");
                    codes.Add("figures");
                }
            CheckWording(text, path, problems, codes);
        }

        return new RevenueInsightCheck(problems, codes.ToList(), summary);
    }

    /// <summary>The note appended to the user message for the one retry.</summary>
    public static string RetryNote(IReadOnlyList<string> problems)
    {
        const int max = 30;
        var lines = problems.Take(max).Select(p => "- " + p);
        var more = problems.Count > max ? $"\n- … and {problems.Count - max} more of the same kinds." : "";
        return "\n\nYour previous answer for this input failed these checks. Return the complete corrected JSON. "
               + "Fix every item listed; where a figure is not on the page, leave the statement out rather than "
               + "inventing a replacement.\n" + string.Join("\n", lines) + more;
    }

    private static JsonObject? ParseAndMatch(string answerJson, Foundry.Shared.FoundryJsonSchema schema, List<string> problems, Codes codes)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(answerJson); }
        catch (JsonException)
        {
            problems.Add("The answer is not valid JSON. Return one JSON object only.");
            codes.Add("json");
            return null;
        }
        if (node is not JsonObject root)
        {
            problems.Add("The answer must be one JSON object.");
            codes.Add("json");
            return null;
        }

        foreach (var p in schema.Validate(root))
        {
            problems.Add("Schema: " + p);
            codes.Add("schema");
        }
        return root;
    }

    private static void CheckBlockers(JsonObject page, List<string> problems, Codes codes)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var blockers = page["revenue_blockers"] as JsonArray ?? new JsonArray();
        for (var i = 0; i < blockers.Count; i++)
        {
            var id = (string?)blockers[i]?["id"];
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id))
            {
                problems.Add($"revenue_blockers[{i}].id must be unique and not empty (for example \"{page["page_id"]}-B{i + 1}\").");
                codes.Add("blocker_id");
            }
        }

        var actions = page["actions"] as JsonArray ?? new JsonArray();
        for (var i = 0; i < actions.Count; i++)
        {
            var id = (string?)actions[i]?["blocker_id"];
            if (id is null || !ids.Contains(id))
            {
                problems.Add($"actions[{i}].blocker_id \"{id}\" is not the id of a revenue_blockers entry on this page.");
                codes.Add("blocker_id");
            }
        }
    }

    private static void CheckPagesGiven(JsonArray? pages, string path, HashSet<string> given, List<string> problems, Codes codes)
    {
        var list = pages?.Select(p => (string?)p).ToList() ?? new List<string?>();
        if (list.Count == 0)
        {
            problems.Add($"{path} is empty: name the pages the finding comes from.");
            codes.Add("pages");
        }
        foreach (var p in list.Where(p => p is null || !given.Contains(p)))
        {
            problems.Add($"{path} names \"{p}\", which is not one of the page results you were given.");
            codes.Add("pages");
        }
    }

    private static void CheckWording(string text, string path, List<string> problems, Codes codes)
    {
        foreach (Match m in BannedWording().Matches(text))
        {
            problems.Add($"{path} says \"{m.Value}\": don't state multipliers or fractions; quote both displayed values instead.");
            codes.Add("wording");
        }
    }

    /// <summary>Every string under <paramref name="node"/> except keys and citations, with its JSON path.</summary>
    internal static IEnumerable<(string Path, string Text)> Statements(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var p in o)
                    if (!NotChecked.Contains(p.Key))
                        foreach (var s in Statements(p.Value, $"{path}.{p.Key}"))
                            yield return s;
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    foreach (var s in Statements(a[i], $"{path}[{i}]"))
                        yield return s;
                break;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                yield return (path, v.GetValue<string>());
                break;
        }
    }

    // "three times", "2.5 times", "times higher"; "twice"; "doubled" / "tripled" / "quadrupled" / "halved";
    // "half of", "about half", "nearly half"; "3x" / "3.5x" as a multiplier.
    [GeneratedRegex(@"\b(?:times|twice|doubled|doubling|tripled|quadrupled|halved)\b|\b(?:half\s+of|about\s+half|nearly\s+half|almost\s+half|roughly\s+half)\b|\b\d+(?:\.\d+)?\s?x\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BannedWording();

    /// <summary>Kinds of problem with their counts, in first-seen order.</summary>
    private sealed class Codes
    {
        private readonly List<string> _order = new();
        private readonly Dictionary<string, int> _count = new(StringComparer.Ordinal);

        public void Add(string code)
        {
            if (_count.TryGetValue(code, out var n)) _count[code] = n + 1;
            else { _order.Add(code); _count[code] = 1; }
        }

        public List<string> ToList() => _order.Select(c => _count[c] == 1 ? c : $"{c}:{_count[c]}").ToList();
    }
}

public enum FigureKind { Dollar, Percent, Number }

/// <summary>A figure in a text: "$7,799,208", "$7.8M", "55.2%", "4,610", "41.9K".</summary>
/// <param name="Mantissa">The written number without sign and suffix (7.8 for "$7.8M").</param>
/// <param name="Decimals">Decimals written (1 for "$7.8M").</param>
/// <param name="Scale">1, 1,000, 1,000,000 or 1,000,000,000 for no suffix, K, M, B.</param>
public sealed record FigureToken(string Text, FigureKind Kind, decimal Mantissa, int Decimals, decimal Scale);

/// <summary>
/// The figures a text may use: every figure written in the source strings, plus every raw number (chart data,
/// counts) that the dashboard formats when it displays it. A figure is supported when one of them, of a compatible
/// kind, shows as that figure at the figure's own precision: "$7,799,208" or "$7.8M" from 7799208.4; "55.2%" from
/// 55.21 or 0.5521; "$1,235" from "$1,234.56". More precision than the source has ("$1,234.56" from "$1,235") or a
/// different value is not supported. Signs are ignored ("a drop of $5,000" may quote "-$5,000").
/// </summary>
public sealed partial class FigureIndex
{
    private readonly List<(FigureKind? Kind, decimal Value)> _values = new();

    public static FigureIndex From(params string[] jsons)
    {
        var index = new FigureIndex();
        foreach (var json in jsons)
        {
            if (string.IsNullOrWhiteSpace(json)) continue;
            index.Walk(JsonNode.Parse(json));
        }
        return index;
    }

    public int Count => _values.Count;

    private void Walk(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var p in o) Walk(p.Value);
                break;
            case JsonArray a:
                foreach (var x in a) Walk(x);
                break;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                foreach (var t in Tokens(v.GetValue<string>()))
                    _values.Add((t.Kind, t.Mantissa * t.Scale));
                break;
            case JsonValue v when v.GetValueKind() == JsonValueKind.Number:
                if (v.TryGetValue<decimal>(out var d))
                    _values.Add((null, Math.Abs(d)));
                else if (v.TryGetValue<double>(out var dbl) && !double.IsNaN(dbl) && !double.IsInfinity(dbl) && Math.Abs(dbl) < 7.9e27)
                    _values.Add((null, (decimal)Math.Abs(dbl)));
                break;
        }
    }

    public bool Supports(FigureToken token)
    {
        foreach (var (kind, value) in _values)
        {
            if (token.Kind == FigureKind.Percent)
            {
                if (kind is FigureKind.Percent && Shows(value, token))
                    return true;
                if (kind is null && (Shows(value, token) || (value <= 10m && Shows(value * 100m, token))))
                    return true;
            }
            else if (kind is not FigureKind.Percent && Shows(value, token))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Does <paramref name="value"/> display as the token at its precision (either midpoint rule)?</summary>
    private static bool Shows(decimal value, FigureToken token)
    {
        var scaled = value / token.Scale;
        return Math.Round(scaled, token.Decimals, MidpointRounding.AwayFromZero) == token.Mantissa
               || Math.Round(scaled, token.Decimals, MidpointRounding.ToEven) == token.Mantissa;
    }

    public static IEnumerable<FigureToken> Tokens(string text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (Match m in FigurePattern().Matches(text))
        {
            FigureKind kind;
            Group num, dec, suf;
            if (m.Groups["d"].Success) { kind = FigureKind.Dollar; num = m.Groups["dn"]; dec = m.Groups["dd"]; suf = m.Groups["ds"]; }
            else if (m.Groups["p"].Success) { kind = FigureKind.Percent; num = m.Groups["pn"]; dec = m.Groups["pd"]; suf = m.Groups["none"]; }
            else if (m.Groups["t"].Success) { kind = FigureKind.Number; num = m.Groups["tn"]; dec = m.Groups["td"]; suf = m.Groups["ts"]; }
            else if (m.Groups["a"].Success) { kind = FigureKind.Number; num = m.Groups["an"]; dec = m.Groups["ad"]; suf = m.Groups["as"]; }
            else continue;

            var digits = num.Value.Replace(",", "", StringComparison.Ordinal) + (dec.Success ? dec.Value : "");
            if (!decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mantissa))
                continue;
            var scale = suf.Success ? char.ToUpperInvariant(suf.Value[0]) switch { 'K' => 1_000m, 'M' => 1_000_000m, 'B' => 1_000_000_000m, _ => 1m } : 1m;
            yield return new FigureToken(m.Value.Trim(), kind, mantissa, dec.Success ? dec.Value.Length - 1 : 0, scale);
        }
    }

    // d: "$7,799,208", "$ 7.8M", "-$5,000", "$(5,000)"; p: "55.2%", "1,234.5 %"; t: "4,610", "1,234.56", "12,300K";
    // a: "41.9K", "3M" (an abbreviated count). Thousands groups must be whole ("1,23" is not a figure).
    [GeneratedRegex(@"(?<d>\$\s?\(?-?(?<dn>\d{1,3}(?:,\d{3})+|\d+)(?<dd>\.\d+)?\)?(?:\s?(?<ds>[KMB])(?![A-Za-z]))?)"
                    + @"|(?<p>(?<![\d.,])(?<pn>\d{1,3}(?:,\d{3})+|\d+)(?<pd>\.\d+)?\s?%)"
                    + @"|(?<t>(?<![\d.,])(?<tn>\d{1,3}(?:,\d{3})+)(?<td>\.\d+)?(?![\d,]\d)(?:\s?(?<ts>[KMB])(?![A-Za-z]))?)"
                    + @"|(?<a>(?<![\d.,$])(?<an>\d+)(?<ad>\.\d+)?(?<as>[KMB])(?![A-Za-z]))"
                    + @"(?<none>(?!))?",
        RegexOptions.CultureInvariant)]
    private static partial Regex FigurePattern();
}
