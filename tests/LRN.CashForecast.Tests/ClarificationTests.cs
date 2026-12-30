using System.Globalization;
using System.Text.Json;
using LRN.CashForecast;
using LRN.CashForecast.Source;
using Xunit;
using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Tests;

/// <summary>
/// "Forecasting Model Clarifications" (2026-12-24): aging from DOS or the billed date (with the paid rates
/// learned from the same date), and the expected amount as the most frequent paid amount per CPT.
/// </summary>
public class AgingBasisTests
{
    private static readonly DateOnly A = new(2026, 12, 4);
    private int _n;

    /// <summary>A claim tested <paramref name="dosDays"/> before as-of and billed <paramref name="billDelay"/> days after its DOS.</summary>
    private StdClaim Claim(string payer, int dosDays, int? billDelay, int? paidDaysAfterBill = null, double expected = 100) => new()
    {
        Id = "C" + ++_n, Payer = payer, Type = "insurance", Dos = A.AddDays(-dosDays), Submitted = true,
        SubmittedDate = billDelay is { } b ? A.AddDays(-dosDays + b) : null,
        Status = paidDaysAfterBill is null ? "OPEN" : "PAID", ExpectedAmount = expected, InsPaid = paidDaysAfterBill is null ? 0 : expected,
        PaymentDate = paidDaysAfterBill is { } p ? A.AddDays(-dosDays + (billDelay ?? 0) + p) : null, TestCategory = "All", WorkStatus = "NONE",
        SalesRep = NotSet, Clinic = NotSet, ReferringProvider = NotSet, Panel = NotSet,
    };

    private static ForecastParams Billed(ForecastParams? p = null) => (p ?? new ForecastParams()) with { AgingBasis = ForecastParams.AgingBilled };

    [Theory]
    [InlineData("\"billed\"", "billed")]
    [InlineData("\" BILLED \"", "billed")]
    [InlineData("\"dos\"", "dos")]
    [InlineData("null", "dos")]
    [InlineData("\"\"", "dos")]
    public void Aging_basis_is_read_ignoring_case(string json, string expected)
    {
        var p = new ForecastParams().With(new Dictionary<string, JsonElement> { ["aging_basis"] = JsonDocument.Parse(json).RootElement });
        Assert.Equal(expected, p.AgingBasis);
        Assert.Equal(expected, p.ToDictionary()["aging_basis"]);
    }

    [Fact]
    public void Default_is_dos_and_a_bad_value_is_refused()
    {
        Assert.Equal(ForecastParams.AgingDos, new ForecastParams().AgingBasis);
        Assert.Throws<FormatException>(() => new ForecastParams().With(new Dictionary<string, JsonElement> { ["aging_basis"] = JsonDocument.Parse("\"check\"").RootElement }));
        Assert.Contains(LabForecastConfig.Parse("""{ "params": { "aging_basis": 1 } }""").Validate(), e => e.Contains("aging_basis"));
        Assert.Empty(LabForecastConfig.Parse("""{ "params": { "aging_basis": "billed" } }""").Validate());
    }

    [Fact]
    public void Billed_basis_ages_open_claims_from_the_billed_date_and_falls_back_to_dos()
    {
        var claims = new List<StdClaim> { Claim("X", 100, 30), Claim("X", 50, null) };
        for (int i = 0; i < 30; i++) claims.Add(Claim("X", 200, 10, 20));
        var dos = ForecastEngine.Run(claims, A);
        var billed = ForecastEngine.Run(claims, A, Billed());
        Assert.Equal(100, dos.Detail.Single(d => d.ClaimId == "C1").AgeDays);
        Assert.Equal(70, billed.Detail.Single(d => d.ClaimId == "C1").AgeDays);
        Assert.Equal(50, billed.Detail.Single(d => d.ClaimId == "C2").AgeDays);   // no billed date: DOS
        Assert.Equal(1, billed.AgedFromDosFallback);
        Assert.Equal(0, dos.AgedFromDosFallback);
    }

    [Fact]
    public void Billed_basis_learns_time_to_payment_from_the_billed_date()
    {
        // Tested 30 days before billing, paid 14 days after billing.
        var claims = new List<StdClaim>();
        for (int i = 0; i < 40; i++) claims.Add(Claim("X", 120, 30, 14));
        var p = new ForecastParams { MinClaimsOwnPattern = 10 };
        Assert.Equal(44, ForecastEngine.Run(claims, A, p).Groups.Single(g => g.Group == "X").MedianDaysToPay);
        Assert.Equal(14, ForecastEngine.Run(claims, A, Billed(p)).Groups.Single(g => g.Group == "X").MedianDaysToPay);

        // Week-2 payment rate: everyone pays in week 2 from billing (14 days), week 6 from DOS (44 days).
        var rb = ForecastEngine.Run(claims, A, Billed(p)).Groups.Single(g => g.Group == "X").WeeklyRateByAgeBucket;
        var rd = ForecastEngine.Run(claims, A, p).Groups.Single(g => g.Group == "X").WeeklyRateByAgeBucket;
        Assert.Equal(1.0, rb[2]);
        Assert.Equal(0.0, rd[2]);
    }

    [Fact]
    public void Timely_filing_still_counts_from_dos()
    {
        var claims = new List<StdClaim> { Claim("X", 400, 300) };   // billed 100 days ago, tested 400 days ago
        for (int i = 0; i < 30; i++) claims.Add(Claim("X", 200, 10, 20));
        var R = ForecastEngine.Run(claims, A, Billed());
        var c = R.Detail.Single(d => d.ClaimId == "C1");
        Assert.Equal(100, c.AgeDays);
        Assert.Equal(Classes[ClassTimelyFiling], c.ForecastClass);
    }

    [Fact]
    public void Performance_maturity_and_days_to_pay_follow_the_basis()
    {
        var claims = new List<StdClaim>();
        for (int i = 0; i < 40; i++) claims.Add(Claim("X", 100, 30, 14));   // 70 days since billing
        var p = new ForecastParams { MaturityDays = 90, RatingMinClaims = 1 };
        var dosRow = PerformanceEngine.Performance(claims, ForecastEngine.Run(claims, A, p), "payer", null).Rows.Single();
        var billedRow = PerformanceEngine.Performance(claims, ForecastEngine.Run(claims, A, Billed(p)), "payer", null).Rows.Single();
        Assert.Equal(40, dosRow.MaturedUnits);
        Assert.Equal(0, billedRow.MaturedUnits);   // 70 days since billing < 90
    }
}

[Collection("golden")]
public class AgingBasisGoldenTests(GoldenFixture g)
{
    [Fact]
    public void Dos_basis_is_the_reference_engine()
    {
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params with { AgingBasis = ForecastParams.AgingDos });
        Assert.Equal(128201.63, R.Totals.Total, 2);
    }

    [Fact]
    public void Billed_basis_runs_on_the_sample()
    {
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params with { AgingBasis = ForecastParams.AgingBilled });
        Assert.True(R.Totals.Total > 0);
        Assert.Equal(ForecastParams.AgingBilled, R.Params.AgingBasis);
        Assert.Equal(g.Std.Claims.Count(c => c.Type == "insurance" && c.Submitted && c.SubmittedDate is null && c.Dos <= g.AsOf), R.AgedFromDosFallback);
    }
}

public class HistoricalModeTests
{
    private static readonly IReadOnlyDictionary<string, decimal> Fees = new Dictionary<string, decimal> { ["87798"] = 35.09m, ["80053"] = 10.56m };

    private static SourceClaim Claim(string id, string payer = "Aetna", string panel = "UTI Panel") => new()
    {
        ClaimId = id, PayerName = payer, PayerType = "", DateOfService = "2026-10-02", FirstBilledDate = "2026-10-06",
        ClaimStatus = "Paid", InsurancePayment = "0", PanelType = "Molecular", PanelName = panel,
    };

    private static SourceLine Line(string id, string cpt, string paid, string units = "1") =>
        new() { ClaimId = id, CptCode = cpt, Units = units, ChargeAmount = "100", InsurancePayment = paid };

    private static double Expected(SourceLoad s, string id) =>
        double.Parse(s.ClaimRows.Single(r => r["claim_id"] == id)["expected_amount"]!, CultureInfo.InvariantCulture);

    private static int Count(SourceLoad s, string key) => s.Checks.Single(c => c.Key == key).Count;

    private static LabForecastConfig Cfg(int min = 3, string? method = null) =>
        new() { ExpectedModeMinPaidLines = min, ExpectedAmountMethod = method };

    /// <summary><paramref name="n"/> paid claims of one CPT line each, at <paramref name="amount"/>.</summary>
    private static IEnumerable<(SourceClaim, SourceLine)> Paid(string prefix, int n, string amount, string payer = "Aetna", string panel = "UTI Panel", string cpt = "87798")
    {
        for (int i = 0; i < n; i++)
        {
            var id = $"{prefix}{i}";
            yield return (Claim(id, payer, panel), Line(id, cpt, amount));
        }
    }

    private static SourceLoad Map(IEnumerable<(SourceClaim C, SourceLine L)> history, IEnumerable<SourceClaim> open, IEnumerable<SourceLine> openLines, LabForecastConfig cfg)
    {
        var h = history.ToList();
        return SourceMapper.Map(h.Select(x => x.C).Concat(open), h.Select(x => x.L).Concat(openLines), Fees, cfg, false);
    }

    [Fact]
    public void Blank_method_is_historical_mode()
    {
        Assert.Equal(LabForecastConfig.ExpectedHistoricalMode, new LabForecastConfig().ExpectedAmountMethodOrDefault);
        Assert.Equal(5, new LabForecastConfig().ModeMinPaidLines);
        Assert.Contains(LabForecastConfig.Parse("""{ "expected_amount_method": "average" }""").Validate(), e => e.Contains("expected_amount_method"));
        Assert.Contains(LabForecastConfig.Parse("""{ "expected_mode_min_paid_lines": 0 }""").Validate(), e => e.Contains("expected_mode_min_paid_lines"));
        Assert.DoesNotContain("expected_amount_method", new LabForecastConfig().ToJson());   // blank stays out of the saved JSON
    }

    [Fact]
    public void Mode_of_the_payer_and_panel_is_used_and_summed_per_claim()
    {
        var history = Paid("H", 3, "40").Concat(Paid("J", 2, "25")).Concat(Paid("K", 3, "8", cpt: "80053"));
        var s = Map(history, [Claim("OPEN")], [Line("OPEN", "87798", ""), Line("OPEN", "80053", "", units: "2")], Cfg());
        Assert.Equal(40 + 8 * 2, Expected(s, "OPEN"));
        Assert.Equal(8 + 2, Count(s, SourceMapper.CheckExpectedModePayerPanel));   // 8 history lines and the 2 open lines
        Assert.Equal(0, Count(s, SourceMapper.CheckUnpricedLines));
    }

    [Fact]
    public void Ties_go_to_the_higher_amount_and_amounts_are_per_unit()
    {
        var history = Paid("H", 2, "40").Concat(Paid("J", 2, "30")).ToList();
        history.Add((Claim("U"), Line("U", "87798", "80", units: "2")));   // $40 per unit
        history.Add((Claim("V"), Line("V", "87798", "60", units: "2")));   // $30 per unit
        var s = Map(history, [Claim("OPEN")], [Line("OPEN", "87798", "")], Cfg());
        Assert.Equal(40, Expected(s, "OPEN"));
    }

    [Fact]
    public void Falls_back_payer_then_cpt_then_fee_schedule_then_unpriced()
    {
        var history = Paid("A", 3, "40", panel: "Other Panel")                 // Aetna, another panel
            .Concat(Paid("B", 4, "20", payer: "Cigna"))                          // all payers: 4 × 20 beats 3 × 40
            .Concat(Paid("C", 2, "99", payer: "Humana", cpt: "80053"));          // too few for 80053
        var s = Map(history,
            [Claim("P1"), Claim("P2", payer: "Small Payer"), Claim("P3"), Claim("P4")],
            [Line("P1", "87798", ""), Line("P2", "87798", ""), Line("P3", "80053", ""), Line("P4", "99999", "")], Cfg());
        Assert.Equal(40, Expected(s, "P1"));         // Aetna + CPT (no Aetna + UTI Panel history)
        Assert.Equal(20, Expected(s, "P2"));         // CPT over all payers
        Assert.Equal(10.56, Expected(s, "P3"), 9);   // fee schedule
        Assert.Equal(0, Expected(s, "P4"));          // unpriced
        Assert.Equal(1, Count(s, SourceMapper.CheckExpectedModeCpt));
        Assert.Equal(3, Count(s, SourceMapper.CheckExpectedFeeSchedule));   // P3 and the 2 Humana history lines
        Assert.Equal(1, Count(s, SourceMapper.CheckUnpricedLines));
    }

    [Fact]
    public void Fee_schedule_method_ignores_paid_history()
    {
        var s = Map(Paid("H", 5, "40"), [Claim("OPEN")], [Line("OPEN", "87798", "")], Cfg(method: LabForecastConfig.ExpectedFeeSchedule));
        Assert.Equal(35.09, Expected(s, "OPEN"), 9);
        Assert.DoesNotContain(s.Checks, c => c.Key == SourceMapper.CheckExpectedModeCpt);
    }

    [Fact]
    public void Payer_alias_and_case_are_applied_before_grouping()
    {
        var cfg = Cfg();
        cfg.PayerAlias["Aetna Inc"] = "Aetna";
        var history = Paid("H", 2, "40", payer: "AETNA").Concat(Paid("J", 1, "40", payer: "Aetna Inc")).Concat(Paid("K", 3, "20", payer: "Cigna"));
        var s = Map(history, [Claim("OPEN")], [Line("OPEN", "87798", "")], cfg);
        Assert.Equal(40, Expected(s, "OPEN"));
        Assert.Equal(3 + 3 + 1, Count(s, SourceMapper.CheckExpectedModePayerPanel));   // Aetna (merged) 3, Cigna 3, the open line
    }
}
