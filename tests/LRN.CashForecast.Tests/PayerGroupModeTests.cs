using System.Globalization;
using LRN.CashForecast;
using LRN.CashForecast.Source;
using Xunit;
using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Tests;

/// <summary>"Update Expected Payment Calculation" (2026-12-24): payer group + CPT mode, lookback, minimum, write-offs.</summary>
public class PayerGroupModeTests
{
    private const string AsOf = "2026-12-01";
    private static readonly IReadOnlyDictionary<string, decimal> Fees = new Dictionary<string, decimal> { ["87798"] = 35.09m };

    private static readonly PayerGroupMap Groups = new(new Dictionary<string, string>
    {
        ["BCBS of Texas"] = "BCBS", ["Blue Cross Blue Shield of Florida"] = "BCBS",
        ["Aetna"] = "Aetna", ["Aetna FL"] = "Aetna", ["Medicare Part B"] = "Medicare",
    }, "v1");

    private int _n;

    private static LabForecastConfig Cfg(int? weeks = null, int? min = null, string? date = null, params string[] writeOff) => new()
    {
        AsOf = AsOf, ExpectedAmountMethod = LabForecastConfig.ExpectedPayerGroupMode, LookbackWeeks = weeks, MinPayments = min,
        LookbackDate = date, WriteOffStatuses = writeOff.Length > 0 ? writeOff.ToList() : null,
        StatusMap = new() { ["Open"] = "OPEN", ["Paid"] = "PAID" },
    };

    private SourceClaim Claim(string payer, string dos = "2026-11-01", string status = "Open", string? billingStatus = null,
        string? reason = null, string? ingested = null, string? id = null) => new()
    {
        ClaimId = id ?? $"C{++_n}", PayerName = payer, PayerType = "", DateOfService = dos, FirstBilledDate = dos, ClaimStatus = status,
        Status = billingStatus, WriteOffReason = reason, InsurancePayment = "0", PanelName = "UTI", PanelType = "Molecular", IngestedOn = ingested,
    };

    private static SourceLine Line(string id, string paid = "", string cpt = "87798", string units = "1", string? posted = null, string? status = null) =>
        new() { ClaimId = id, CptCode = cpt, Units = units, InsurancePayment = paid, ChargeAmount = "200", PaymentPostedDate = posted, Status = status };

    /// <summary><paramref name="n"/> paid claims of one line at <paramref name="amount"/>.</summary>
    private IEnumerable<(SourceClaim, SourceLine)> Paid(string payer, int n, string amount, string dos = "2026-11-01", string? posted = "2026-11-20", string cpt = "87798")
    {
        for (int i = 0; i < n; i++)
        {
            var c = Claim(payer, dos, "Paid");
            yield return (c, Line(c.ClaimId!, amount, cpt, posted: posted));
        }
    }

    private static SourceLoad Map(IEnumerable<(SourceClaim C, SourceLine L)> history, IEnumerable<SourceClaim> extra, IEnumerable<SourceLine> extraLines,
        LabForecastConfig cfg, PayerGroupMap? groups = null)
    {
        var h = history.ToList();
        return SourceMapper.Map(h.Select(x => x.C).Concat(extra), h.Select(x => x.L).Concat(extraLines), Fees, cfg, false, groups ?? Groups);
    }

    private static IReadOnlyDictionary<string, string?> Row(SourceLoad s, string id) => s.ClaimRows.Single(r => r["claim_id"] == id);
    private static double Expected(SourceLoad s, string id) => double.Parse(Row(s, id)["expected_amount"]!, CultureInfo.InvariantCulture);
    private static int Check(SourceLoad s, string key) => s.Checks.Single(c => c.Key == key).Count;

    [Fact]
    public void Most_frequent_amount_wins_not_the_highest()
    {
        var h = Paid("BCBS of Texas", 15, "150").Concat(Paid("Blue Cross Blue Shield of Florida", 25, "100"));
        var open = Claim("BCBS of Texas", id: "OPEN");
        var s = Map(h, [open], [Line("OPEN"), Line("OPEN", units: "2")], Cfg());
        Assert.Equal(100 + 200, Expected(s, "OPEN"));   // line level, summed per claim
        Assert.Equal("BCBS", Row(s, "OPEN")["payer_group"]);
    }

    [Theory]
    [InlineData(20, 100.0)]   // exactly 20: its own group
    [InlineData(19, 60.0)]    // 19: Other Payers for the same CPT
    public void Minimum_payments_then_other_payers(int bcbsPayments, double expected)
    {
        var h = Paid("BCBS of Texas", bcbsPayments, "100").Concat(Paid("Some Small Plan", 20, "60"));
        var s = Map(h, [Claim("BCBS of Texas", id: "OPEN")], [Line("OPEN")], Cfg());
        Assert.Equal(expected, Expected(s, "OPEN"));
        // Lines priced from each level: 20 → the BCBS lines from BCBS; 19 → every line (BCBS history, Other Payers, the open claim) from Other Payers.
        if (bcbsPayments >= 20) Assert.Equal(bcbsPayments + 1, Check(s, SourceMapper.CheckExpectedPayerGroup));
        else Assert.Equal(bcbsPayments + 20 + 1, Check(s, SourceMapper.CheckExpectedOtherPayers));
    }

    [Fact]
    public void Too_few_everywhere_means_no_expected_payment_never_an_all_payer_or_fee_amount()
    {
        // 19 BCBS + 19 Other Payers: 38 payments in total for the CPT, but no level has 20.
        var h = Paid("BCBS of Texas", 19, "100").Concat(Paid("Some Small Plan", 19, "60"));
        var s = Map(h, [Claim("BCBS of Texas", id: "OPEN")], [Line("OPEN")], Cfg());
        Assert.Equal(0, Expected(s, "OPEN"));
        Assert.Equal(SourceMapper.NoteNoPaymentHistory, Row(s, "OPEN")["expected_note"]);

        // The engine gives the open claim no value, under "no expected amount".
        var std = Standardiser.Standardise(s.ClaimRows, Cfg());
        var R = ForecastEngine.Run(std.Claims, new DateOnly(2026, 12, 1));
        Assert.Equal(Classes[ClassNoExpected], R.Detail.Single(d => d.ClaimId == "OPEN").ForecastClass);
        Assert.Equal(SourceMapper.NoteNoPaymentHistory, std.Claims.Single(c => c.Id == "OPEN").ExpectedNote);
    }

    [Fact]
    public void Partly_priced_claims_are_flagged()
    {
        var h = Paid("Aetna", 20, "40");
        var s = Map(h, [Claim("Aetna", id: "OPEN")], [Line("OPEN"), Line("OPEN", cpt: "99999")], Cfg());
        Assert.Equal(40, Expected(s, "OPEN"));
        Assert.Equal(SourceMapper.NotePartlyPriced, Row(s, "OPEN")["expected_note"]);
        Assert.Equal(1, Check(s, SourceMapper.CheckClaimsPartlyPriced));
    }

    [Fact]
    public void An_ungrouped_payer_is_other_payers()
    {
        var h = Paid("Brand New Health Plan", 20, "75");
        var s = Map(h, [Claim("Another Unknown Plan", id: "OPEN")], [Line("OPEN")], Cfg());
        Assert.Equal(PayerGroupMap.OtherPayers, Row(s, "OPEN")["payer_group"]);
        Assert.Equal(75, Expected(s, "OPEN"));
        Assert.True(Check(s, SourceMapper.CheckUngroupedPayers) > 0);
    }

    [Fact]
    public void A_tie_goes_to_the_most_recently_posted_amount()
    {
        var h = Paid("Aetna", 10, "100", posted: "2026-11-02").Concat(Paid("Aetna FL", 10, "120", posted: "2026-11-25"));
        var s = Map(h, [Claim("Aetna", id: "OPEN")], [Line("OPEN")], Cfg());
        Assert.Equal(120, Expected(s, "OPEN"));

        var h2 = Paid("Aetna", 10, "100", posted: "2026-11-28").Concat(Paid("Aetna FL", 10, "120", posted: "2026-11-25"));
        Assert.Equal(100, Expected(Map(h2, [Claim("Aetna", id: "OPEN")], [Line("OPEN")], Cfg()), "OPEN"));
    }

    [Fact]
    public void Lookback_weeks_and_date_come_from_the_settings()
    {
        // 20 old payments at $90 (DOS 20 weeks back), 20 recent at $50.
        var h = Paid("Aetna", 20, "90", dos: "2026-07-14").Concat(Paid("Aetna", 20, "50", dos: "2026-11-10")).ToList();
        Assert.Equal(50, Expected(Map(h, [Claim("Aetna", id: "OPEN")], [Line("OPEN")], Cfg()), "OPEN"));             // 15 weeks: recent only
        Assert.Equal(90, Expected(Map(h, [Claim("Aetna", id: "OPEN")], [Line("OPEN")], Cfg(weeks: 30)), "OPEN"));   // 30 weeks: 40 payments, tie → most recent posted (same) → higher

        // min_payments 25: neither the group (20 in the window) nor Other Payers qualifies.
        Assert.Equal(0, Expected(Map(h, [Claim("Aetna", id: "OPEN")], [Line("OPEN")], Cfg(min: 25)), "OPEN"));

        // Ingested date: the same payments counted by load date instead.
        var ing = h.Select(x => (x.Item1 with { IngestedOn = "2026-11-30" }, x.Item2)).ToList();
        Assert.Equal(90, Expected(Map(ing, [Claim("Aetna", id: "OPEN")], [Line("OPEN")], Cfg(date: LabForecastConfig.LookbackIngested)), "OPEN"));
    }

    [Fact]
    public void A_written_off_claim_has_no_expected_payment_and_shows_its_reason()
    {
        var h = Paid("Aetna", 20, "40");
        var wo = Claim("Aetna", status: "Fully Adjusted", billingStatus: "Denied (Written Off)", reason: "Timely Filing", id: "WO");
        var s = Map(h, [wo], [Line("WO", status: "Denied (Written Off)")], Cfg(writeOff: ["Denied (Written Off)", "Paid (Written Off)"]));
        Assert.Equal(0, Expected(s, "WO"));
        Assert.Equal(SourceMapper.NoteWrittenOff, Row(s, "WO")["expected_note"]);
        Assert.Equal("Timely Filing", Row(s, "WO")["write_off_reason"]);
        var std = Standardiser.Standardise(s.ClaimRows, Cfg());
        var c = std.Claims.Single(x => x.Id == "WO");
        Assert.Equal("ADJUSTED", c.Status);
        Assert.Equal("Timely Filing", c.WriteOffReason);
        Assert.DoesNotContain(ForecastEngine.Run(std.Claims, new DateOnly(2026, 12, 1)).Detail, d => d.ClaimId == "WO");
    }

    [Fact]
    public void Four_paid_and_six_written_off_lines_make_a_paid_claim_with_no_expected_payment()
    {
        var h = Paid("Aetna", 20, "40");
        var claim = Claim("Aetna", status: "Open", id: "MIX") with { InsurancePayment = "160" };
        var lines = Enumerable.Range(0, 4).Select(_ => Line("MIX", "40", posted: "2026-11-20", status: "Partly Paid"))
            .Concat(Enumerable.Range(0, 6).Select(_ => Line("MIX", "", status: "Written Off"))).ToList();
        var s = Map(h, [claim], lines, Cfg(writeOff: ["Written Off"]));
        Assert.Equal(0, Expected(s, "MIX"));
        Assert.Equal("PAID", Row(s, "MIX")["status_override"]);
        Assert.Equal("PAID", Standardiser.Standardise(s.ClaimRows, Cfg()).Claims.Single(x => x.Id == "MIX").Status);
        // Its 4 paid lines still count in the payment history: 20 + 4 payments in the window.
        Assert.Equal(24, Check(s, SourceMapper.CheckLookbackPayments));
    }

    [Fact]
    public void Paid_written_off_and_open_lines_give_no_expected_payment_for_the_whole_claim()
    {
        var h = Paid("Aetna", 20, "40");
        var lines = new[] { Line("MIX", "40", status: "Partly Paid"), Line("MIX", "", status: "Written Off"), Line("MIX", "", status: "Open") };
        var s = Map(h, [Claim("Aetna", status: "Open", id: "MIX")], lines, Cfg(writeOff: ["Written Off"]));
        Assert.Equal(0, Expected(s, "MIX"));
        Assert.Equal("", Row(s, "MIX")["status_override"]);   // still open: keeps its status
        var std = Standardiser.Standardise(s.ClaimRows, Cfg());
        Assert.Equal("OPEN", std.Claims.Single(x => x.Id == "MIX").Status);
    }

    [Fact]
    public void Paid_lines_of_written_off_claims_count_in_the_payment_history()
    {
        // 15 ordinary payments at $70 and 5 on written-off claims at $70: 20 in all, enough for the group.
        var h = Paid("Aetna", 15, "70").ToList();
        for (int i = 0; i < 5; i++)
        {
            var c = Claim("Aetna", status: "Fully Paid", billingStatus: "Paid (Written Off)", reason: "Non-collectible");
            h.Add((c, Line(c.ClaimId!, "70", posted: "2026-11-20", status: "Paid (Written Off)")));
        }
        var s = Map(h, [Claim("Aetna", id: "OPEN")], [Line("OPEN")], Cfg(writeOff: ["Paid (Written Off)"]));
        Assert.Equal(70, Expected(s, "OPEN"));
        Assert.Equal(5, s.Checks.Single(c => c.Key == SourceMapper.CheckWrittenOff).Count);
    }

    [Fact]
    public void Settings_are_validated()
    {
        Assert.Contains(new LabForecastConfig { LookbackWeeks = 0 }.Validate(), e => e.Contains("lookback_weeks"));
        Assert.Contains(new LabForecastConfig { MinPayments = 0 }.Validate(), e => e.Contains("min_payments"));
        Assert.Contains(new LabForecastConfig { LookbackDate = "received" }.Validate(), e => e.Contains("not available yet"));
        Assert.Contains(new LabForecastConfig { LookbackDate = "billed" }.Validate(), e => e.Contains("lookback_date"));
        Assert.Empty(Cfg(10, 30, "ingested", "Written Off").Validate());
        Assert.Equal(15, new LabForecastConfig().LookbackWeeksOrDefault);
        Assert.Equal(20, new LabForecastConfig().MinPaymentsOrDefault);
        Assert.Equal("dos", new LabForecastConfig().LookbackDateOrDefault);
    }

    [Theory]
    [InlineData("Aetna - FL (PPO)", "AETNA FL PPO")]
    [InlineData("  blue cross/blue shield of TX  ", "BLUE CROSS BLUE SHIELD OF TX")]
    [InlineData("BCBS-TX", "BCBS TX")]
    [InlineData("Médicare", "M DICARE")]
    [InlineData("", "")]
    public void Payer_key_matches_the_sql_function(string name, string key) => Assert.Equal(key, PayerGroupMap.Key(name));
}
