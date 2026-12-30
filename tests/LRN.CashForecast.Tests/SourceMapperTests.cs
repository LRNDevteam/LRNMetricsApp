using System.Globalization;
using LRN.CashForecast;
using LRN.CashForecast.Source;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>Part 7: denial-code rules, the source mapper, and the golden sample replayed through it.</summary>
public class DenialCodeTests
{
    [Theory]
    [InlineData("PR 204", "PR", "204")]
    [InlineData("co-29", "CO", "29")]
    [InlineData("CO29", "CO", "29")]
    [InlineData("OA:23", "OA", "23")]
    [InlineData("N57", null, "N57")]
    [InlineData("MA130", null, "MA130")]
    [InlineData("204", null, "204")]
    [InlineData("CO", null, "CO")]      // as the AR Workbench: a prefix needs something after it
    public void Normalize_matches_the_AR_Workbench(string raw, string? group, string code)
    {
        var p = DenialCodes.Normalize(raw);
        Assert.NotNull(p);
        Assert.Equal(group, p!.Value.Group);
        Assert.Equal(code, p.Value.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("NULL")]
    public void Blank_codes_are_ignored(string? raw) => Assert.Null(DenialCodes.Normalize(raw));

    [Fact]
    public void Split_uses_the_AR_Workbench_delimiters_and_keeps_spaces_inside_a_code()
    {
        var codes = DenialCodes.Split("CO 16, PR-1;N57|OA 23/ 204\r\nNULL,,");
        Assert.Equal(new[] { "CO-16", "PR-1", "N57", "OA-23", "204" }, codes.Select(c => c.ToString()));
    }

    [Fact]
    public void Resolve_group_key_beats_bare_key_and_most_severe_wins()
    {
        var lookup = DenialCodes.BuildLookup(new Dictionary<string, string>
        {
            ["PR-1"] = "PATIENT_RESP", ["204"] = "HARD_DENIAL", ["N57"] = "NONE", ["CO 45"] = "DENIAL_WORKING",
        });
        Assert.Equal("PATIENT_RESP", DenialCodes.Resolve(DenialCodes.Split("PR1"), lookup));
        Assert.Equal("DENIAL_WORKING", DenialCodes.Resolve(DenialCodes.Split("CO-1"), lookup));     // PR-1 is group-specific
        Assert.Equal("HARD_DENIAL", DenialCodes.Resolve(DenialCodes.Split("CO 204"), lookup));      // bare key, any group
        Assert.Equal("HARD_DENIAL", DenialCodes.Resolve(DenialCodes.Split("PR 1, CO 204"), lookup)); // most severe
        Assert.Equal("NONE", DenialCodes.Resolve(DenialCodes.Split("N57"), lookup));                // informational only
        Assert.Equal("PATIENT_RESP", DenialCodes.Resolve(DenialCodes.Split("N57, PR-1"), lookup));
        Assert.Null(DenialCodes.Resolve(DenialCodes.Split(""), lookup));

        var unmapped = new List<DenialCodeParts>();
        Assert.Equal("DENIAL_WORKING", DenialCodes.Resolve(DenialCodes.Split("CO 97, N57"), lookup, unmapped));
        Assert.Equal("CO-97", Assert.Single(unmapped).ToString());
    }
}

public class SourceMapperTests
{
    private static readonly IReadOnlyDictionary<string, decimal> Fees = new Dictionary<string, decimal> { ["87798"] = 35.09m, ["80053"] = 10.56m };

    private static SourceClaim Claim(string id, string? queue = null, string? denial = null, string? panelType = "Molecular",
        string? panel = "UTI Panel", string? dos = "2026-10-02", string? billed = "2026-10-06", string? check = null) => new()
    {
        ClaimId = id, PayerName = "Medicare", PayerType = "", DateOfService = dos, FirstBilledDate = billed,
        ClaimStatus = "No Response", InsurancePayment = "0", CheckDate = check, PanelType = panelType, PanelName = panel,
        DenialCode = denial, SalesRep = "J. Smith", Clinic = "Northside", ReferringProvider = "Dr. Lee", ArwbQueue = queue,
    };

    private static SourceLine Line(string id, string? cpt, string? units = "1", string? charge = "100", string? paid = "") =>
        new() { ClaimId = id, CptCode = cpt, Units = units, ChargeAmount = charge, InsurancePayment = paid };

    private static SourceCheck Check(SourceLoad s, string key) => s.Checks.Single(c => c.Key == key);

    [Fact]
    public void Prices_lines_rate_times_units_and_sums_per_claim()
    {
        var s = SourceMapper.Map([Claim("A")], [Line("A", " 87798 ", "16"), Line("A", "80053", "0"), Line("A", "80053", "")], Fees, new(), false);
        Assert.Equal(35.09 * 16 + 10.56 + 10.56, double.Parse(s.ClaimRows[0]["expected_amount"]!, CultureInfo.InvariantCulture), 9);
        Assert.Equal("87798", s.LineRows[0]["cpt"]);
        Assert.Equal("16", s.LineRows[0]["units"]);
        Assert.Equal("1", s.LineRows[1]["units"]);     // 0 units = 1, as the AR Workbench
        Assert.Equal(0, Check(s, SourceMapper.CheckUnpricedLines).Count);
    }

    [Fact]
    public void Unpriced_cpts_and_lineless_claims_are_reported()
    {
        var s = SourceMapper.Map(
            [Claim("A"), Claim("B"), Claim("C")],
            [Line("A", "99999", charge: "$1,200.00"), Line("A", "99999", charge: "50"), Line("B", "87798"), Line("X", "80053"), Line("A", "")],
            Fees, new(), false);
        var unpriced = Check(s, SourceMapper.CheckUnpricedLines);
        Assert.Equal(3, unpriced.Count);
        Assert.Equal(1350.00, unpriced.Amount);                                  // 1200 + 50 + 100 (the blank-CPT line)
        Assert.Equal(new KeyValuePair<string, int>("99999", 2), unpriced.Top[0]);
        Assert.Equal("0", s.ClaimRows[0]["expected_amount"]);
        Assert.Equal(1, Check(s, SourceMapper.CheckClaimsNoPricedLines).Count);  // A
        Assert.Equal(1, Check(s, SourceMapper.CheckClaimsNoLines).Count);        // C
        Assert.Equal(1, Check(s, SourceMapper.CheckOrphanLines).Count);          // X
        Assert.Equal(5, s.LineRows.Count);                                        // all lines passed on; the engine drops orphans
    }

    [Fact]
    public void Repeated_claim_ids_keep_the_first_row()
    {
        var first = Claim("A") with { ClaimStatus = "Fully Paid" };
        var s = SourceMapper.Map([first, Claim(" A "), Claim("B")], [], Fees, new(), false);
        Assert.Equal(2, s.ClaimRows.Count);
        Assert.Equal("Fully Paid", s.ClaimRows[0]["status"]);
        Assert.Equal(1, Check(s, SourceMapper.CheckDuplicateClaims).Count);
    }

    [Fact]
    public void Work_status_queue_first_then_denial_codes_then_none()
    {
        var cfg = LabForecastConfig.Parse("""
            { "work_status_map": { "ARWB:denied_noncollectible": "HARD_DENIAL" },
              "denial_code_work_status": { "PR-1": "PATIENT_RESP" } }
            """);
        var s = SourceMapper.Map(
            [Claim("Q", queue: "denied_noncollectible", denial: "PR 1"), Claim("U", queue: "nonresponded_collectible"),
             Claim("D", denial: "PR 1"), Claim("W", denial: "CO 97"), Claim("N")],
            [], Fees, cfg, true);
        Assert.Equal(new[] { "ARWB:denied_noncollectible", "ARWB:nonresponded_collectible", "PATIENT_RESP", "DENIAL_WORKING", "" },
            s.ClaimRows.Select(r => r["work_status"]));
        Assert.Equal(2, Check(s, SourceMapper.CheckWorkStatusArwb).Count);
        Assert.Equal(2, Check(s, SourceMapper.CheckWorkStatusDenial).Count);
        Assert.Equal("ARWB:nonresponded_collectible", Assert.Single(Check(s, SourceMapper.CheckUnmappedArwbQueues).Top).Key);
        Assert.Equal("CO-97", Assert.Single(Check(s, SourceMapper.CheckUnmappedDenialCodes).Top).Key);
        Assert.True(s.IsArwbLab);

        // The engine maps the queue key through work_status_map and leaves the unmapped one as NONE (counted).
        var std = Standardiser.Standardise(s.ClaimRows, cfg);
        Assert.Equal(new[] { "HARD_DENIAL", "NONE", "PATIENT_RESP", "DENIAL_WORKING", "NONE" }, std.Claims.Select(c => c.WorkStatus));
        Assert.Equal(1, std.Issues[Standardiser.IssueUnmappedWorkStatus]);
    }

    [Fact]
    public void Test_category_from_panel_type_then_map_then_blank()
    {
        var cfg = LabForecastConfig.Parse("""{ "test_category_map": { "wound  panel": "Wound" } }""");
        var s = SourceMapper.Map(
            [Claim("A", panelType: "Tox"), Claim("B", panelType: "", panel: "Wound Panel"), Claim("C", panelType: null, panel: "Other")],
            [], Fees, cfg, false);
        Assert.Equal(new[] { "Tox", "Wound", "" }, s.ClaimRows.Select(r => r["test_category"]));
        Assert.Equal("Other", Assert.Single(Check(s, SourceMapper.CheckNoTestCategory).Top).Key);
    }

    [Theory]
    [InlineData("2026-10-02", "2026-10-02")]
    [InlineData("10/2/2026", "2026-10-02")]
    [InlineData("10/02/2026 12:00:00 AM", "2026-10-02")]
    [InlineData("2026-10-02 00:00:00.000", "2026-10-02")]
    [InlineData("20261002", "2026-10-02")]
    [InlineData("02-Oct-2026", "2026-10-02")]
    [InlineData("", "")]
    [InlineData("soon", "soon")]
    public void Dates_become_iso_or_pass_through(string raw, string expected)
    {
        var bad = new SourceMapper.Counter();
        Assert.Equal(expected, SourceMapper.Date(raw, "DateofService", bad));
        Assert.Equal(raw == "soon" ? 1 : 0, bad.Total);
    }

    [Theory]
    [InlineData("$1,234.50", 1234.5)]
    [InlineData("(12.00)", -12.0)]
    [InlineData(" 7 ", 7.0)]
    [InlineData("1.00", 1.0)]
    public void Money_text_is_read(string raw, double expected) => Assert.Equal(expected, SourceMapper.Money(raw));

    [Fact]
    public void Submitted_follows_first_billed_date_and_profile_suggests_as_of()
    {
        var s = SourceMapper.Map(
            [Claim("A", dos: "2026-10-01", billed: ""), Claim("B", dos: "11/20/2026", check: "2026-12-04"), Claim("C", dos: "2026-09-01", check: "12/01/2026")],
            [], Fees, new(), false);
        Assert.Equal(new[] { "N", "Y", "Y" }, s.ClaimRows.Select(r => r["submitted"]));
        Assert.Equal(new DateOnly(2026, 9, 1), s.Profile.FirstDos);
        Assert.Equal(new DateOnly(2026, 11, 20), s.Profile.LastDos);
        Assert.Equal(new DateOnly(2026, 12, 4), s.Profile.LastCheckDate);
        Assert.Equal(new DateOnly(2026, 12, 4), s.Profile.SuggestedAsOf);
        Assert.Equal(3, s.Profile.Statuses["No Response"]);
    }
}

/// <summary>
/// The golden sample rebuilt as lab rows (claims without expected_amount, lines priced from a fee schedule
/// derived from the sample, work status as AR Workbench queues) and replayed through the mapper: the engine
/// must produce the same results as from the sample directly.
/// </summary>
[Collection("golden")]
public class SourceMapperGoldenTests(GoldenFixture g)
{
    private const string UnpricedSuffix = "-NOFEE";

    private (StandardiseResult Std, LineStandardiseResult Lines, SourceLoad Load) Replay()
    {
        var rawClaims = CsvTable.ReadFile(Golden.Path("sample_claims.csv"));
        var rawLines = CsvTable.ReadFile(Golden.Path("sample_lines.csv"));

        // Fee schedule = the sample's rate per CPT. Lines the sample priced at 0 get a CPT with no rate.
        var fees = new Dictionary<string, decimal>();
        var lines = new List<SourceLine>();
        foreach (var l in rawLines)
        {
            var units = double.Parse(l["units"]!, CultureInfo.InvariantCulture);
            var exp = double.Parse(l["expected_amount"]!, CultureInfo.InvariantCulture);
            var cpt = l["cpt"]!;
            if (exp == 0) cpt += UnpricedSuffix;
            else fees[cpt] = decimal.Round((decimal)(exp / units), 2);
            lines.Add(new SourceLine { ClaimId = l["claim_id"], CptCode = cpt, Units = l["units"], InsurancePayment = l["paid_amount"], ChargeAmount = "" });
        }

        var claims = rawClaims.Select(r => new SourceClaim
        {
            ClaimId = r["claim_id"], PayerName = r["payer"], PayerType = r["payer_type"], DateOfService = r["dos"],
            FirstBilledDate = r["submitted_date"], ClaimStatus = r["status"], InsurancePayment = r["ins_paid"],
            CheckDate = r["payment_date"], PanelType = r["test_category"], PanelName = r["panel"], SalesRep = r["sales_rep"],
            Clinic = r["clinic"], ReferringProvider = r["referring_provider"],
            ArwbQueue = string.IsNullOrEmpty(r["work_status"]) ? null : r["work_status"],
        }).ToList();

        // Same config, with each worklist value re-keyed as the AR Workbench queue the mapper emits.
        // The sample's expected amounts are fee-schedule prices, so the replay prices from the fee schedule.
        var cfg = LabForecastConfig.Parse(g.Config.ToJson());
        cfg.ExpectedAmountMethod = LabForecastConfig.ExpectedFeeSchedule;
        foreach (var (k, v) in g.Config.WorkStatusMap) cfg.WorkStatusMap[SourceMapper.ArwbPrefix + k] = v;

        var load = SourceMapper.Map(claims, lines, fees, cfg, true);
        var std = Standardiser.Standardise(load.ClaimRows, cfg);
        return (std, Standardiser.StandardiseLines(load.LineRows, std.Claims), load);
    }

    [Fact]
    public void Replayed_sample_standardises_the_same()
    {
        var (std, lines, load) = Replay();
        Assert.Equal(g.Std.Issues, std.Issues);
        Assert.Equal(g.Lines.Issues, lines.Issues);
        Assert.Equal(g.Std.Claims.Count, std.Claims.Count);
        var d = new Diffs();
        for (int i = 0; i < std.Claims.Count; i++)
        {
            var (a, e) = (std.Claims[i], g.Std.Claims[i]);
            d.Eq(a.Id, e.Id, $"claim[{i}].id");
            d.Eq(a.WorkStatus, e.WorkStatus, $"{e.Id}.work_status");
            d.Eq(a.Status, e.Status, $"{e.Id}.status");
            d.Eq(a.Type, e.Type, $"{e.Id}.type");
            d.Eq(a.TestCategory, e.TestCategory, $"{e.Id}.test_category");
            d.Eq(a.Submitted, e.Submitted, $"{e.Id}.submitted");
            d.Eq(a.PaymentDate, e.PaymentDate, $"{e.Id}.payment_date");
            d.Near(a.ExpectedAmount, e.ExpectedAmount, 1e-6, $"{e.Id}.expected");
            d.Near(a.InsPaid, e.InsPaid, 1e-9, $"{e.Id}.ins_paid");
        }
        d.AssertNone();
        Assert.Equal(0, load.Checks.Single(c => c.Key == SourceMapper.CheckUnmappedArwbQueues).Count);
        Assert.Equal(0, load.Checks.Single(c => c.Key == SourceMapper.CheckOrphanLines).Count);
    }

    [Fact]
    public void Replayed_sample_forecasts_and_back_tests_the_same()
    {
        var (std, _, _) = Replay();
        var a = ForecastEngine.Run(std.Claims, g.AsOf, g.Params);
        var e = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);
        var d = new Diffs();
        d.Near(a.Totals.Total, e.Totals.Total, 0.006, "total");
        d.Near(a.Totals.Total, 128201.63, 0.006, "total vs spec");
        for (int k = 0; k < e.Weekly.Count; k++) d.Near(a.Weekly[k].Total, e.Weekly[k].Total, 0.006, $"week {k + 1}");
        for (int k = 0; k < e.OpenClaimClasses.Count; k++)
        {
            d.Eq(a.OpenClaimClasses[k].Claims, e.OpenClaimClasses[k].Claims, $"class {e.OpenClaimClasses[k].ForecastClass}.claims");
            d.Near(a.OpenClaimClasses[k].Expected, e.OpenClaimClasses[k].Expected, 0.006, $"class {e.OpenClaimClasses[k].ForecastClass}.expected");
        }
        d.Eq(string.Join("|", a.NonpayingPayers.Select(p => p.Payer)), string.Join("|", e.NonpayingPayers.Select(p => p.Payer)), "non-paying");
        d.Eq(a.Detail.Count, e.Detail.Count, "detail rows");

        var ba = ForecastEngine.Backtest(std.Claims, new DateOnly(2026, 8, 28), g.Params);
        var be = ForecastEngine.Backtest(g.Std.Claims, new DateOnly(2026, 8, 28), g.Params);
        d.Near(ba.ForecastTotal, be.ForecastTotal, 0.006, "backtest forecast");
        d.Near(ba.ActualTotal, be.ActualTotal, 0.006, "backtest actual");
        d.AssertNone();
    }

    [Theory]
    [InlineData("sales_rep", null)]
    [InlineData("clinic", null)]
    [InlineData("referring_provider", null)]
    [InlineData("payer", null)]
    [InlineData("panel", null)]
    [InlineData("clinic", "panel")]
    public void Replayed_sample_performance_is_the_same(string dim, string? by)
    {
        // CPT views differ by design: the sample's zero-priced lines carry a "-NOFEE" CPT in the replay.
        var (std, lines, _) = Replay();
        var ra = ForecastEngine.Run(std.Claims, g.AsOf, g.Params);
        var re = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);
        var a = PerformanceEngine.Performance(std.Claims, ra, dim, by, lines.Lines).Rows;
        var e = PerformanceEngine.Performance(g.Std.Claims, re, dim, by, g.Lines.Lines).Rows;
        Assert.Equal(e.Count, a.Count);
        var d = new Diffs();
        for (int i = 0; i < e.Count; i++)
        {
            d.Eq(a[i].Value, e[i].Value, $"[{i}].value");
            d.Eq(a[i].ByValue, e[i].ByValue, $"[{i}].by_value");
            d.Eq(a[i].Rating, e[i].Rating, $"[{i}].rating");
            d.Near(a[i].Units, e[i].Units, 1e-6, $"[{i}].units");
            d.Near(a[i].Expected, e[i].Expected, 1e-6 * Math.Max(1, e[i].Expected), $"[{i}].expected");
            d.Near(a[i].Collected, e[i].Collected, 1e-6 * Math.Max(1, e[i].Collected), $"[{i}].collected");
            d.Near(a[i].Index ?? -1, e[i].Index ?? -1, 1e-6, $"[{i}].index");
            d.Near(a[i].Forecast13w, e[i].Forecast13w, 1e-6 * Math.Max(1, e[i].Forecast13w), $"[{i}].forecast_13w");
        }
        d.AssertNone();
    }
}
