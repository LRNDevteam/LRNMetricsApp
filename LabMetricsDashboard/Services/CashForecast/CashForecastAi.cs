using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LRN.CashForecast;
using LRN.CashForecast.Views;
using LRN.Foundry.Shared;
using Microsoft.Extensions.Caching.Memory;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>One key insight on a tab. Tone: good, info, watch, risk or action.</summary>
public sealed record CashForecastAiInsight(string Title, string Detail, string Tone);

/// <summary>What the AI model wrote about one tab of one forecast run. Every amount in it comes from the engine's numbers.</summary>
public sealed record CashForecastAiInsights(
    string Tab, string Headline, IReadOnlyList<CashForecastAiInsight> Insights, string Confidence, string ConfidenceReason,
    string Model, DateTime GeneratedAtUtc);

/// <summary>The numbers a tab's insights are written from; the AI class picks what each tab needs.</summary>
public sealed record CashForecastAiInput(
    ForecastView View, ForecastSheetsView? Sheets, IReadOnlyList<BacktestView> Backtests, PerformanceView? Performance);

public interface ICashForecastAi
{
    /// <summary><c>CashForecast:Ai:Enabled</c> is true and the Foundry endpoint is set.</summary>
    bool Enabled { get; }

    /// <summary>The model's key insights for one tab of a run, cached with the run (30 minutes sliding).</summary>
    /// <exception cref="FoundryException">The AI service failed or is not set up.</exception>
    /// <exception cref="CashForecastRequestException">The tab is not one of <see cref="CashForecastAi.Tabs"/>.</exception>
    Task<CashForecastAiInsights> InsightsAsync(string tab, CashForecastRunContext run, CashForecastAiInput input, CancellationToken ct);
}

/// <summary>
/// The Cash Forecast page's AI key insights, one set per tab: the Azure OpenAI (Foundry) deployment LRN.SnapshotGenerator
/// already uses, through LRN.Foundry.Shared. The forecast itself is never computed by the model (the engine follows the
/// reporting team's method exactly); the model reads the numbers a tab shows and writes its key insights.
/// <para>Only aggregates are sent: totals by week, payer group, class, month and performance value, the back-tests and
/// the parameters. No claim IDs, patients or claim-level rows. Off unless <c>CashForecast:Ai:Enabled</c> is true.</para>
/// </summary>
public sealed class CashForecastAi : ICashForecastAi
{
    public const string EnabledKey = "CashForecast:Ai:Enabled";
    private const int TopRows = 15;

    /// <summary>The page's tabs, by the key the page sends, with what the insights on each should look at.</summary>
    public static readonly IReadOnlyDictionary<string, string> Tabs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["forecast"] = "The Forecast tab: the 13-week total, where the cash comes from (claims already sent, denials being worked, " +
            "recent tests not yet billed, future tests), the largest payer groups, the forecast weekly average against the last 13 weeks " +
            "of actual deposits, open claims given no value, payers that do not pay, and the back-tests (within plus or minus 10% is the target). " +
            "Include at least one risk and one action. Set confidence: high when every complete back-test is within plus or minus 10% " +
            "and there is no yield warning, low when a back-test misses by more than 25% or there is a yield warning, otherwise medium.",
        ["nyb"] = "The Not yet billed tab: money from recent tests not yet billed and from future tests, which payer groups and test " +
            "categories carry it, how many recent weeks are short of a normal week (the shortfall is what is still to be billed), " +
            "and how much of the forecast depends on tests that have not been billed or done yet.",
        ["rates"] = "The Rates and payment chance tab: which payer groups pay fastest and slowest (median days to pay, share paid by " +
            "week 4, 13 and 52), where weekly payment rates fall off with claim age, the all-payer rate used for thin groups, and the " +
            "chance an open claim of a given age is paid within the forecast.",
        ["claims"] = "The Claim detail tab, from its totals only: open billed claims by forecast class (in the forecast, denials being " +
            "worked, given no value and why), the payer groups with the most open money, and insurers that do not pay. Point to where " +
            "the AR team should look first.",
        ["nc"] = "The Not credentialed tab: what the not-credentialed rule removes from the forecast (forecast with the rule against " +
            "treating those payers as normal), what those payers actually paid in the last 13 weeks, and the past-date checks with them " +
            "as normal payers.",
        ["trend"] = "The Monthly trend tab: expected and collected amounts by month of test, the collection rate by month, rising or " +
            "falling test volume, and not-credentialed payers apart. Recent months are not mature yet: say so instead of calling them low.",
        ["how"] = "The Assumptions and how it works tab: which settings most shape the result (which are what-ifs changed on this page), " +
            "the overall yield and its warning, and whether the reconciliation checks match.",
        ["performance"] = "The Performance tab for the view given: which values collect above or below what their payer and test mix " +
            "predicts (index 1.0 = as expected), the money below expected, the paid percentage of expected, and what drives the " +
            "13-week forecast in this view.",
    };

    private static readonly FoundryJsonSchema Schema = FoundryJsonSchema.Parse("cash_forecast_tab_insights", """
        {
          "type": "object",
          "properties": {
            "headline": { "type": "string" },
            "insights": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "title": { "type": "string" },
                  "detail": { "type": "string" },
                  "tone": { "type": "string", "enum": [ "good", "info", "watch", "risk", "action" ] }
                },
                "required": [ "title", "detail", "tone" ],
                "additionalProperties": false
              }
            },
            "confidence": { "type": "string", "enum": [ "high", "medium", "low", "none" ] },
            "confidence_reason": { "type": "string" }
          },
          "required": [ "headline", "insights", "confidence", "confidence_reason" ],
          "additionalProperties": false
        }
        """);

    internal const string SystemPrompt = """
        You are a revenue-cycle analyst for a clinical laboratory. You are given, as JSON, the numbers shown on one tab of
        a fixed statistical insurance cash forecast page (13 weeks by default). The forecast was computed by the lab's own
        model; do not recompute, adjust or replace it, and never invent a number. Quote only amounts, percentages and dates
        that are in the input, written as full dollars with commas and no cents (for example $1,264,207), never $1.26M or
        $382K; shares in the input are fractions (0.25 = 25%). Write for finance managers: short plain sentences, no jargon,
        no markdown.
        headline: one sentence, the single most important thing on this tab, with its number.
        insights: 3 to 5 key insights, most important first. title: 3 to 8 words. detail: one or two sentences with the
        numbers behind it. tone: good (working well), info (context), watch (worth keeping an eye on), risk (could make
        the forecast wrong or cash late), action (a concrete next step for the billing or AR team).
        confidence: "none" unless the tab's instructions ask for it; confidence_reason: one sentence, or empty.
        """;

    private readonly IConfiguration _config;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CashForecastAi> _logger;
    private readonly Lazy<IFoundryChatClient> _client;

    public CashForecastAi(IConfiguration config, IMemoryCache cache, ILogger<CashForecastAi> logger, IFoundryChatClient? client = null)
    {
        _config = config;
        _cache = cache;
        _logger = logger;
        _client = new Lazy<IFoundryChatClient>(() => client ?? new FoundryChatClient(Options, FoundryChatClient.KeyFrom(k => config[k], Options),
            logger: logger));
    }

    private FoundryClientOptions Options =>
        _config.GetSection(FoundryClientOptions.Section).Get<FoundryClientOptions>() ?? new FoundryClientOptions();

    public bool Enabled => _config.GetValue<bool>(EnabledKey) && !string.IsNullOrWhiteSpace(Options.AzureOpenAiEndpoint);

    /// <summary>The tab key as <see cref="Tabs"/> spells it, or an error for an unknown tab.</summary>
    public static string TabKey(string? tab) =>
        Tabs.Keys.FirstOrDefault(k => k.Equals(tab?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new CashForecastRequestException($"'{tab}' is not a tab of this page.");

    public async Task<CashForecastAiInsights> InsightsAsync(string tab, CashForecastRunContext run, CashForecastAiInput input, CancellationToken ct)
    {
        tab = TabKey(tab);
        var key = run.Key + ":ai:" + tab + ":" + CacheSuffix(tab, input);
        if (_cache.TryGetValue(key, out CashForecastAiInsights? hit) && hit is not null) return hit;

        var facts = TabFacts(tab, input);
        var result = await _client.Value.CompleteAsync(new FoundryChatRequest
        {
            SystemPrompt = SystemPrompt,
            UserPrompt = "Tab: " + Tabs[tab] + "\n\nNumbers on the tab (JSON):\n" + facts.ToJsonString(),
            Schema = Schema,
            MaxCompletionTokens = 8000,
            Tag = "cash-forecast " + tab + " " + input.View.Lab,
        }, ct);

        var insights = Parse(tab, result.Content, result.Model);
        _logger.LogInformation("Cash forecast AI insights ({Tab}) for {Lab} as of {AsOf}: {Usage}.", tab, input.View.Lab, input.View.AsOf, result.Usage);
        _cache.Set(key, insights, new MemoryCacheEntryOptions { SlidingExpiration = CashForecastService.Sliding });
        return insights;
    }

    /// <summary>What besides the run changes a tab's numbers: the back-test dates (Forecast) and the view (Performance).</summary>
    private static string CacheSuffix(string tab, CashForecastAiInput input) => tab switch
    {
        "forecast" => string.Join(",", input.Backtests.Select(b => b.Result.AsOf.ToString("yyyyMMdd", CultureInfo.InvariantCulture))),
        "performance" => input.Performance is { } p ? p.Dimension + "|" + p.By : "",
        _ => "",
    };

    private static readonly HashSet<string> Tones = ["good", "info", "watch", "risk", "action"];

    internal static CashForecastAiInsights Parse(string tab, string content, string model)
    {
        JsonNode? n;
        try { n = JsonNode.Parse(content); }
        catch (JsonException ex) { throw new FoundryException(FoundryFailure.BadResponse, "The AI answer was not JSON.", 200, FoundryUsage.None, ex); }
        static string Str(JsonNode? x) => x is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : "";
        var items = (n?["insights"] as JsonArray ?? new JsonArray())
            .Select(x => new CashForecastAiInsight(Str(x?["title"]), Str(x?["detail"]), Str(x?["tone"]).ToLowerInvariant()))
            .Where(x => x.Title.Length > 0 || x.Detail.Length > 0)
            .Select(x => Tones.Contains(x.Tone) ? x : x with { Tone = "info" })
            .Take(6).ToList();
        var confidence = Str(n?["confidence"]).ToLowerInvariant();
        return new CashForecastAiInsights(tab, Str(n?["headline"]), items,
            confidence is "high" or "medium" or "low" ? confidence : "none", Str(n?["confidence_reason"]), model, DateTime.UtcNow);
    }

    /// <summary>The numbers one tab shows, in whole dollars and 4-decimal shares. Nothing claim-level.</summary>
    internal static JsonObject TabFacts(string tab, CashForecastAiInput input)
    {
        var v = input.View;
        var s = input.Sheets;
        var o = new JsonObject
        {
            ["lab"] = v.Lab, ["as_of"] = Iso(v.AsOf), ["latest_date_in_data"] = Iso(v.LastDataDate),
            ["forecast_total"] = D(v.Cards.Total), ["weeks"] = v.Cards.Weeks,
        };
        switch (tab)
        {
            case "forecast":
                return Facts(v, s, input.Backtests);

            case "nyb" when s is not null:
            {
                var n = s.NotYetBilled;
                o["run_rate_weeks"] = n.RunRateWeeks;
                o["normal_week_from"] = Iso(n.NormalFrom);
                o["normal_week_to"] = Iso(n.NormalTo);
                o["volume_factor_applied"] = P(n.Factor);
                o["recent_tests_not_yet_billed_total"] = D(n.Rows.Sum(r => r.RecentTotal));
                o["future_tests_total"] = D(n.Rows.Sum(r => r.FutureTotal));
                o["recent_weeks"] = new JsonArray(n.RecentWeeks.Select((w, i) => (JsonNode)new JsonObject
                {
                    ["dos_from"] = Iso(w.From), ["dos_to"] = Iso(w.To),
                    ["normal_week_expected"] = D(n.Rows.Sum(r => r.NormalWeek)),
                    ["billed_expected"] = D(n.Rows.Sum(r => i < r.Billed.Count ? r.Billed[i] : 0)),
                    ["still_missing_expected"] = D(n.Rows.Sum(r => i < r.Missing.Count ? r.Missing[i] : 0)),
                }).ToArray());
                o["by_payer_group"] = new JsonArray(n.Rows.GroupBy(r => r.Group)
                    .Select(g => (G: g.Key, R: g.Sum(r => r.RecentTotal), F: g.Sum(r => r.FutureTotal), N: g.Sum(r => r.NormalWeek)))
                    .OrderByDescending(x => x.R + x.F).Take(TopRows).Select(x => (JsonNode)new JsonObject
                    {
                        ["group"] = x.G, ["normal_week_expected"] = D(x.N), ["recent_tests_cash"] = D(x.R), ["future_tests_cash"] = D(x.F),
                    }).ToArray());
                o["by_test_category"] = new JsonArray(n.Rows.GroupBy(r => r.TestCategory)
                    .Select(g => (C: g.Key, R: g.Sum(r => r.RecentTotal), F: g.Sum(r => r.FutureTotal)))
                    .OrderByDescending(x => x.R + x.F).Take(TopRows).Select(x => (JsonNode)new JsonObject
                    {
                        ["test_category"] = x.C, ["recent_tests_cash"] = D(x.R), ["future_tests_cash"] = D(x.F),
                    }).ToArray());
                return o;
            }

            case "rates":
                o["claim_age_buckets_weeks"] = new JsonArray(v.AgeBuckets.Select(b => (JsonNode)JsonValue.Create(b)!).ToArray());
                o["all_payers_weekly_rate_by_age"] = new JsonArray(v.PooledRate.Select(r => P(r)).ToArray());
                o["payer_groups"] = new JsonArray(v.PaymentPatterns.OrderByDescending(x => x.Claims).Take(TopRows).Select(x => (JsonNode)new JsonObject
                {
                    ["group"] = x.Group, ["history_claims"] = x.Claims, ["share_paid_so_far"] = P(x.Claims > 0 ? (double)x.PaidClaims / x.Claims : null),
                    ["median_days_to_pay"] = P(x.MedianDaysToPay), ["paid_by_week_4"] = P(x.PaidByWeek4), ["paid_by_week_13"] = P(x.PaidByWeek13),
                    ["paid_by_week_52"] = P(x.PaidByWeek52), ["yield"] = P(x.YieldAll),
                    ["weekly_rate_by_age"] = new JsonArray(x.WeeklyRateByAgeBucket.Select(r => P(r)).ToArray()),
                }).ToArray());
                if (s is not null)
                    o["chance_paid_within_forecast"] = new JsonArray(s.PaymentChance
                        .Where(c => c.AgeWeeks is 0 or 4 or 13 or 26 or 52)
                        .GroupBy(c => c.Group).Take(TopRows)
                        .Select(g => (JsonNode)new JsonObject
                        {
                            ["group"] = g.Key,
                            ["by_claim_age_weeks"] = new JsonObject(g.DistinctBy(c => c.AgeWeeks).Select(c => KeyValuePair.Create(c.AgeWeeks.ToString(CultureInfo.InvariantCulture), P(c.PaidWithin)))),
                        }).ToArray());
                return o;

            case "claims":
                o["open_claims"] = v.Cards.OpenClaims;
                o["open_claims_expected_amount"] = D(v.Cards.OpenExpected);
                o["open_claims_given_no_value"] = v.Cards.NoValueClaims;
                o["open_claims_given_no_value_expected"] = D(v.Cards.NoValueExpected);
                o["from_open_claims_in_forecast"] = D(v.Weekly.Sum(w => w.OpenClaims));
                o["from_denials_being_worked"] = D(v.Weekly.Sum(w => w.DenialsWorking));
                o["by_forecast_class"] = ClassFacts(v);
                o["by_payer_group"] = new JsonArray(v.ByPayerGroup.OrderByDescending(g => g.TheirExpected).Take(TopRows).Select(g => (JsonNode)new JsonObject
                {
                    ["group"] = g.Group, ["open_claims_in_forecast"] = g.OpenClaimsInForecast, ["their_expected"] = D(g.TheirExpected),
                    ["from_open_claims"] = D(g.FromOpenClaims), ["denials_being_worked"] = D(g.DenialsWorking),
                }).ToArray());
                o["payers_that_do_not_pay"] = NonPayFacts(v);
                return o;

            case "nc":
                if (s?.Impact is { } im)
                {
                    o["not_credentialed_payers"] = new JsonArray(im.Payers.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray());
                    o["forecast_with_rule"] = D(im.TotalWithRule);
                    o["forecast_if_treated_as_normal_payers"] = D(im.TotalWithoutRule);
                    o["difference"] = D(im.TotalWithoutRule - im.TotalWithRule);
                    o["paid_by_them_last_13_weeks"] = D(im.PaidLast13Weeks);
                    o["paid_by_forecast_payers_last_13_weeks"] = D(v.ActualLast13Weeks.Sum(a => a.Total));
                    o["past_date_checks_as_normal_payers"] = new JsonArray(im.Backtests.Select(b => (JsonNode)new JsonObject
                    {
                        ["forecast_made_on"] = Iso(b.AsOf), ["forecast"] = D(b.Forecast), ["actual"] = D(b.Actual), ["difference_pct"] = P(b.DifferencePct),
                    }).ToArray());
                    o["monthly_last_12"] = new JsonArray(s.MonthlyTrend.TakeLast(12).Select(m => (JsonNode)new JsonObject
                    {
                        ["month"] = m.Month, ["claims"] = m.NcClaims, ["expected"] = D(m.NcExpected), ["collected"] = D(m.NcCollected),
                    }).ToArray());
                }
                else o["not_credentialed_payers"] = new JsonArray();
                return o;

            case "trend" when s is not null:
                o["months"] = new JsonArray(s.MonthlyTrend.TakeLast(24).Select(m => (JsonNode)new JsonObject
                {
                    ["month"] = m.Month, ["claims"] = m.Claims, ["expected"] = D(m.Expected), ["collected"] = D(m.Collected),
                    ["collected_share"] = P(m.Expected > 0 ? m.Collected / m.Expected : null),
                    ["not_credentialed_claims"] = m.NcClaims, ["not_credentialed_collected"] = D(m.NcCollected),
                }).ToArray());
                return o;

            case "how":
                o["overall_yield"] = P(v.YieldOverall);
                o["paid_claims_behind_the_yield"] = v.YieldPaidClaims;
                o["yield_warning_too_few_paid_claims"] = v.YieldTooFewPaid;
                o["claims_in_history"] = v.ClaimsInHistory;
                o["claims_billed"] = v.ClaimsBilled;
                o["aging_basis"] = v.AgingBasis;
                o["expected_amount_method"] = v.ExpectedAmountMethod;
                if (s is not null)
                {
                    o["settings"] = new JsonArray(s.Assumptions.Select(a => (JsonNode)new JsonObject
                    {
                        ["setting"] = a.Setting, ["value"] = a.Value, ["what_if_on_this_page"] = a.Live, ["what_it_does"] = a.WhatItDoes,
                    }).ToArray());
                    o["checks"] = new JsonArray(CashForecastExport.Checks(v, s.NotYetBilled).Select(c => (JsonNode)new JsonObject
                    {
                        ["check"] = c.Check, ["left"] = D(c.Left), ["right"] = D(c.Right), ["match"] = Math.Abs(c.Left - c.Right) < 1,
                    }).ToArray());
                }
                return o;

            case "performance" when input.Performance is { } p:
                o["view_by"] = p.Dimension;
                o["broken_down_by"] = p.By;
                o["unit"] = p.Unit;
                o["matured_after_days"] = p.MaturityDays;
                o["index_good_at_or_above"] = p.IndexGood;
                o["index_poor_below"] = p.IndexPoor;
                o["summary"] = new JsonObject
                {
                    ["paid_share_of_expected"] = P(p.Summary.PaidPctOfExpected), ["values"] = p.Summary.Rows,
                    ["above_expected_count"] = p.Summary.AboveCount, ["above_expected_amount"] = D(p.Summary.AboveExpected),
                    ["below_expected_count"] = p.Summary.BelowCount, ["below_expected_amount"] = D(p.Summary.BelowExpected),
                    ["below_expected_short_of_mix"] = D(p.Summary.BelowShortOfMix), ["forecast_13_weeks"] = D(p.Summary.Forecast13w),
                };
                o["largest_values"] = new JsonArray(p.Rows.OrderByDescending(r => r.Expected).Take(TopRows).Select(r => (JsonNode)new JsonObject
                {
                    ["value"] = r.ByValue is null ? r.Value : r.Value + " / " + r.ByValue, ["units"] = r.Units, ["expected"] = D(r.Expected),
                    ["collected"] = D(r.Collected), ["paid_share_of_expected"] = P(r.PaidPctOfExpected), ["index"] = P(r.Index),
                    ["rating"] = r.Rating, ["median_days_to_pay"] = P(r.MedianDaysToPay), ["open_expected"] = D(r.OpenExpected),
                    ["forecast_13_weeks"] = D(r.Forecast13w),
                }).ToArray());
                return o;

            default:
                throw new CashForecastRequestException("This tab's numbers are not available for the AI insights.");
        }
    }

    private static JsonNode D(double x) => JsonValue.Create(Math.Round(x, 0))!;
    private static JsonNode? P(double? x) => x is { } d && !double.IsNaN(d) && !double.IsInfinity(d) ? JsonValue.Create(Math.Round(d, 4)) : null;
    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static JsonArray ClassFacts(ForecastView v) =>
        new(v.OpenClaimClasses.Where(x => x.Claims > 0).Select(x => (JsonNode)new JsonObject
        {
            ["class"] = x.ForecastClass, ["claims"] = x.Claims, ["expected"] = D(x.Expected),
        }).ToArray());

    private static JsonArray NonPayFacts(ForecastView v) =>
        new(v.NonPayingPayers.OrderByDescending(x => x.Expected).Take(10).Select(x => (JsonNode)new JsonObject
        {
            ["payer"] = x.Payer, ["claims"] = x.Claims, ["expected"] = D(x.Expected),
        }).ToArray());

    /// <summary>The run's aggregates, in whole dollars. Nothing claim-level.</summary>
    internal static JsonObject Facts(ForecastView v, ForecastSheetsView? sheets, IReadOnlyList<BacktestView> backtests)
    {
        var c = v.Cards;
        var o = new JsonObject
        {
            ["lab"] = v.Lab,
            ["as_of"] = Iso(v.AsOf),
            ["latest_date_in_data"] = Iso(v.LastDataDate),
            ["weeks"] = c.Weeks,
            ["forecast_total"] = D(c.Total),
            ["next_4_weeks"] = D(c.Next4w),
            ["forecast_weekly_average"] = D(c.WeeklyAverage),
            ["actual_weekly_average_last_13_weeks_same_payers"] = D(c.ActualWeeklyAverage),
            ["from_claims_already_sent"] = D(c.FromBilledClaims),
            ["from_claims_already_sent_share"] = P(c.FromBilledShare),
            ["open_claims_already_sent"] = c.OpenClaims,
            ["open_claims_expected_amount"] = D(c.OpenExpected),
            ["open_claims_given_no_value"] = c.NoValueClaims,
            ["open_claims_given_no_value_expected"] = D(c.NoValueExpected),
            ["overall_yield"] = P(v.YieldOverall),
            ["yield_warning_too_few_paid_claims"] = v.YieldTooFewPaid,
            ["streams_total"] = new JsonObject
            {
                ["open_claims"] = D(v.Weekly.Sum(w => w.OpenClaims)),
                ["denials_being_worked"] = D(v.Weekly.Sum(w => w.DenialsWorking)),
                ["paid_not_posted"] = D(v.Weekly.Sum(w => w.PaidNotPosted)),
                ["recent_tests_not_yet_billed"] = D(v.Weekly.Sum(w => w.RecentNotBilled)),
                ["future_tests"] = D(v.Weekly.Sum(w => w.NewBillings)),
            },
            ["weekly_forecast"] = new JsonArray(v.Weekly.Select(w => (JsonNode)new JsonObject
            {
                ["week_ending"] = Iso(w.WeekEnding), ["total"] = D(w.Total), ["open_claims"] = D(w.OpenClaims),
                ["recent_and_future_tests"] = D(w.RecentNotBilled + w.NewBillings),
            }).ToArray()),
            ["actual_last_13_weeks"] = new JsonArray(v.ActualLast13Weeks.Select(h => (JsonNode)new JsonObject
            {
                ["week_ending"] = Iso(h.WeekEnding), ["forecast_payers"] = D(h.Total), ["not_credentialed_payers"] = D(h.NotCredentialed),
            }).ToArray()),
            ["by_payer_group"] = new JsonArray(v.ByPayerGroup.OrderByDescending(g => g.Total).Take(TopRows).Select(g => (JsonNode)new JsonObject
            {
                ["group"] = g.Group, ["forecast"] = D(g.Total), ["open_claims"] = g.OpenClaimsInForecast, ["open_expected"] = D(g.TheirExpected),
            }).ToArray()),
            ["open_claim_classes"] = new JsonArray(v.OpenClaimClasses.Where(x => x.Claims > 0).Select(x => (JsonNode)new JsonObject
            {
                ["class"] = x.ForecastClass, ["claims"] = x.Claims, ["expected"] = D(x.Expected),
            }).ToArray()),
            ["payers_that_do_not_pay"] = new JsonArray(v.NonPayingPayers.OrderByDescending(x => x.Expected).Take(10).Select(x => (JsonNode)new JsonObject
            {
                ["payer"] = x.Payer, ["claims"] = x.Claims, ["expected"] = D(x.Expected),
            }).ToArray()),
            ["payment_patterns"] = new JsonArray(v.PaymentPatterns.OrderByDescending(x => x.Claims).Take(TopRows).Select(x => (JsonNode)new JsonObject
            {
                ["group"] = x.Group, ["history_claims"] = x.Claims, ["median_days_to_pay"] = P(x.MedianDaysToPay),
                ["paid_by_week_13"] = P(x.PaidByWeek13), ["yield"] = P(x.YieldAll),
            }).ToArray()),
            ["back_tests"] = new JsonArray(backtests.Select(b => (JsonNode)new JsonObject
            {
                ["forecast_made_on"] = Iso(b.Result.AsOf), ["forecast"] = D(b.Result.ForecastTotal), ["actual"] = D(b.Result.ActualTotal),
                ["difference_pct"] = P(b.Result.DifferencePct), ["complete"] = b.CompleteWeeks >= b.Weeks,
            }).ToArray()),
        };
        if (sheets?.Impact is { } im)
            o["not_credentialed"] = new JsonObject
            {
                ["payers"] = new JsonArray(im.Payers.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
                ["forecast_with_rule"] = D(im.TotalWithRule),
                ["forecast_if_treated_as_normal_payers"] = D(im.TotalWithoutRule),
                ["paid_last_13_weeks"] = D(im.PaidLast13Weeks),
            };
        if (sheets is not null)
            o["monthly_trend_last_12"] = new JsonArray(sheets.MonthlyTrend.TakeLast(12).Select(m => (JsonNode)new JsonObject
            {
                ["month"] = m.Month, ["claims"] = m.Claims, ["expected"] = D(m.Expected), ["collected"] = D(m.Collected),
            }).ToArray());
        return o;
    }
}
