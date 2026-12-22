using System.Text.Json.Nodes;
using LRN.SnapshotGenerator.RevenueAnalysis;

namespace LRN.SnapshotGenerator.Tests;

/// <summary>A small snapshot of each page and answers that pass or fail the checks.</summary>
internal static class RevenueInsightFixtures
{
    public const string FilterContext = """{"date_filter":"DOS: Jan 2025 – Nov 2026","dimension_filters":"None","sidebar":"Service period 01/2025 – 11/2026"}""";

    /// <summary>A page as the extractor writes it: tiles (strings), a chart (raw numbers), a table (strings).</summary>
    public static string PageSnapshot(string pageId) => new JsonObject
    {
        ["page_id"] = pageId,
        ["page_title"] = "Payer Analysis",
        ["tab"] = null,
        ["page_description"] = "Which payers carry the revenue.",
        ["blocks"] = new JsonArray
        {
            new JsonObject { ["kind"] = "kpi_tiles", ["tiles"] = new JsonArray("INSURANCE BALANCE O/S\n$7,799,208\nopen with payers", "TOTAL CLAIMS\n41,863", "DENIAL RATE\n12.4%") },
            new JsonObject
            {
                ["kind"] = "panel", ["section_label"] = "Payer Mix", ["title"] = "Payments by payer",
                ["charts"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["chart_id"] = "chart-payer-pay", ["type"] = "bar", ["labels"] = new JsonArray("Aetna", "Cigna"),
                        ["datasets"] = new JsonArray(new JsonObject { ["label"] = "Payments", ["data"] = new JsonArray(1234567.4, 98765.5) },
                                                     new JsonObject { ["label"] = "Paid rate", ["data"] = new JsonArray(0.5521, 61.25) }),
                    },
                },
                ["tables"] = new JsonArray(new JsonObject
                {
                    ["table_id"] = "payer-table", ["columns"] = new JsonArray("Payer", "Billed", "Claims"),
                    ["rows"] = new JsonArray(new JsonArray("Aetna", "$2,500,000.75", "4,610"), new JsonArray("Cigna", "$310,000", "912")),
                }),
            },
        },
    }.ToJsonString();

    public static RevenueAnalysisSnapshot Snapshot(IEnumerable<string>? pages = null)
    {
        var ids = (pages ?? RevenueAnalysisSnapshotExtractor.PageIds).ToList();
        var root = new JsonObject
        {
            ["dashboard"] = "Cove Revenue Analysis · LRN",
            ["filter_context"] = JsonNode.Parse(FilterContext),
            ["pages"] = new JsonArray(ids.Select(id => JsonNode.Parse(PageSnapshot(id))).ToArray()),
        };
        return RevenueAnalysisSnapshotExtractor.Read(root.ToJsonString(), ids, []);
    }

    /// <summary>A page entry that passes: every figure is on the page as written or as a formatted raw value.</summary>
    public static JsonObject PageEntry(string pageId) => new()
    {
        ["page_id"] = pageId,
        ["nav_label"] = "03 Payer Analysis",
        ["page_title"] = "Payer Analysis",
        ["tab"] = null,
        ["page_purpose"] = "Which payers carry the revenue.",
        ["headline"] = "Aetna carries the most payments at $1,234,567, with $7.8M still open with payers.",
        ["key_metrics"] = new JsonArray(new JsonObject
        {
            ["label"] = "Insurance Balance O/S", ["value"] = "$7,799,208", ["what_it_represents"] = "open with payers",
            ["source"] = $"{pageId} › KPI tiles › Insurance Balance O/S",
        }),
        ["sections"] = new JsonArray(new JsonObject
        {
            ["section_label"] = "Payer Mix", ["title"] = "Payments by payer", ["chart_id"] = "chart-payer-pay",
            ["toggle_variants_used"] = new JsonArray(), ["what_it_represents"] = "Payments by payer.",
            ["trend"] = new JsonObject { ["direction"] = "not_applicable", ["summary"] = "" },
            ["highest"] = new JsonArray(new JsonObject { ["item"] = "Aetna", ["value"] = "$1,234,567", ["metric"] = "Payments" }),
            ["lowest"] = new JsonArray(new JsonObject { ["item"] = "Cigna", ["value"] = "$98,766", ["metric"] = "Payments" }),
            ["insight"] = "Aetna's paid rate is 55.2% against Cigna's 61.3%; Aetna billed $2,500,001 on 4,610 claims.",
            ["source"] = $"{pageId} › Payer Mix › chart-payer-pay",
        }),
        ["revenue_drivers"] = new JsonArray(new JsonObject { ["text"] = "Aetna leads payments", ["figure"] = "$1.23M", ["source"] = "s" }),
        ["revenue_blockers"] = new JsonArray(new JsonObject
        {
            ["id"] = $"{pageId}-B1", ["blocker"] = "Open insurance balance", ["where_blocked"] = "Payer follow-up",
            ["amount"] = "$7,799,208", ["claims"] = "41,863 claims", ["concentrated_in"] = "Aetna", ["source"] = "s",
        }),
        ["actions"] = new JsonArray(new JsonObject { ["blocker_id"] = $"{pageId}-B1", ["action"] = "Work the Aetna AR", ["trigger_signal"] = "Denial rate 12.4%" }),
        ["not_assessable"] = new JsonArray(),
        ["data_notes"] = new JsonArray("Recent months are still maturing."),
    };

    public static string PageAnswer(JsonObject entry) => new JsonObject
    {
        ["schema_version"] = "1.0",
        ["dashboard"] = "Cove Revenue Analysis · LRN",
        ["filter_context"] = new JsonObject { ["date_filter"] = "DOS: Jan 2025 – Nov 2026", ["dimension_filters"] = "None" },
        ["pages"] = new JsonArray(entry),
        ["account_summary"] = null,
    }.ToJsonString();

    public static string SummaryAnswer(params string[] pages) => new JsonObject
    {
        ["account_summary"] = new JsonObject
        {
            ["revenue_position"] = new JsonArray(new JsonObject { ["component"] = "Insurance balance", ["value"] = "$7,799,208", ["pct_of_charges"] = null, ["source"] = "overview › KPI tiles" }),
            ["top_blockers"] = new JsonArray(new JsonObject
            {
                ["rank"] = 1, ["blocker"] = "Open insurance balance", ["amount"] = "$7,799,208", ["claims"] = "41,863 claims",
                ["pages"] = new JsonArray(pages.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
                ["concentrated_in"] = "Aetna", ["action"] = "Work the Aetna AR", ["sources"] = new JsonArray("payer › KPI tiles"),
            }),
            ["cross_page_links"] = new JsonArray(),
            ["data_gaps"] = new JsonArray(),
        },
    }.ToJsonString();
}
