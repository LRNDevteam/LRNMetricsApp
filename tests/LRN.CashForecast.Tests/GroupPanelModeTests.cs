using System.Globalization;
using System.Text.Json;
using LRN.CashForecast;
using LRN.CashForecast.Source;
using Xunit;
using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Tests;

/// <summary>
/// expected_amount_method = group_panel_mode and the PNC reporting team's collectability rules
/// (docs/Forecasting_Summary/PNC_Forecasting). The full PNC parity run (149,129 claims, $1,262,989.76) is in the plan.
/// </summary>
public class GroupPanelModeTests
{
    private const string AsOf = "2026-12-17";
    private static readonly DateOnly A = new(2026, 12, 17);
    private int _n;

    /// <summary>Own group from 3 history claims (the real default is 200).</summary>
    private static LabForecastConfig Cfg(string groupCount = ForecastParams.GroupCountHistory, string[]? notCredentialed = null,
        List<WorkStatusRule>? rules = null) => new()
    {
        AsOf = AsOf, ExpectedAmountMethod = LabForecastConfig.ExpectedGroupPanelMode, WriteOffByReason = true, TestCategoryFromPanel = true,
        NotCredentialedPayers = notCredentialed?.ToList(), WorkStatusRules = rules,
        StatusMap = new() { ["Open"] = "OPEN", ["Paid"] = "OPEN" },
        PayerTypeMap = new() { ["Self Pay"] = "self_pay" },
        Params = new()
        {
            ["min_claims_own_pattern"] = JsonSerializer.SerializeToElement(3), ["group_count"] = JsonSerializer.SerializeToElement(groupCount),
            ["min_paid_for_yield"] = JsonSerializer.SerializeToElement(1),
        },
    };

    private SourceClaim Claim(string payer, string dos = "2026-11-01", string paid = "0", string? check = null, string panel = "UTI",
        string? reason = null, string? status = null, string? id = null, string? billed = "") => new()
    {
        ClaimId = id ?? $"C{++_n}", PayerName = payer, PayerType = "Commercial", DateOfService = dos,
        FirstBilledDate = billed == "" ? dos : billed, ClaimStatus = paid == "0" ? "Open" : "Paid", Status = status, WriteOffReason = reason,
        InsurancePayment = paid, CheckDate = check, PanelName = panel,
    };

    private static SourceLine Line(string id, string paid = "0", string cpt = "87798", string units = "1", string? check = null) =>
        new() { ClaimId = id, CptCode = cpt, Units = units, InsurancePayment = paid, CheckDate = check };

    /// <summary><paramref name="n"/> paid one-line claims at <paramref name="amount"/>.</summary>
    private IEnumerable<(SourceClaim C, SourceLine L)> Paid(string payer, int n, string amount, string dos = "2026-11-01",
        string check = "2026-11-20", string panel = "UTI", string? reason = null, string units = "1")
    {
        for (int i = 0; i < n; i++)
        {
            var c = Claim(payer, dos, amount, check, panel, reason);
            yield return (c, Line(c.ClaimId!, amount, units: units, check: check));
        }
    }

    private static SourceLoad Map(IEnumerable<(SourceClaim C, SourceLine L)> history, IEnumerable<SourceClaim> extra, IEnumerable<SourceLine> extraLines, LabForecastConfig cfg)
    {
        var h = history.ToList();
        return SourceMapper.Map(h.Select(x => x.C).Concat(extra), h.Select(x => x.L).Concat(extraLines), new Dictionary<string, decimal>(), cfg, false);
    }

    private static IReadOnlyDictionary<string, string?> Row(SourceLoad s, string id) => s.ClaimRows.Single(r => r["claim_id"] == id);
    private static double Expected(SourceLoad s, string id) => double.Parse(Row(s, id)["expected_amount"]!, CultureInfo.InvariantCulture);

    private static ForecastRun Run(SourceLoad s, LabForecastConfig cfg) =>
        ForecastEngine.Run(Standardiser.Standardise(s.ClaimRows, cfg).Claims, A, cfg.ResolveParams());

    [Fact]
    public void Mode_is_the_line_payment_by_group_panel_and_cpt_tie_to_the_higher()
    {
        // Aetna UTI: 70 twice, 35 twice (tie → 70). A 2-unit line counts its payment as paid (not per unit).
        var h = Paid("Aetna", 2, "70", units: "2").Concat(Paid("Aetna", 2, "35")).Concat(Paid("Aetna", 3, "20", panel: "Wound"));
        var s = Map(h, [Claim("Aetna", id: "OPEN"), Claim("Aetna", panel: "Wound", id: "WOUND")],
            [Line("OPEN", units: "5"), Line("WOUND")], Cfg());
        Assert.Equal(70, Expected(s, "OPEN"));   // not × 5 units
        Assert.Equal(20, Expected(s, "WOUND"));   // same payer and CPT, other panel
        Assert.Equal("Aetna", Row(s, "OPEN")["payer_group"]);
    }

    [Fact]
    public void Only_payments_in_the_window_count_and_none_means_zero()
    {
        // DOS before as-of − 9 months (2026-03-17) and checks after as-of do not count.
        var h = Paid("Aetna", 3, "50").Concat(Paid("Aetna", 5, "99", dos: "2026-03-16")).Concat(Paid("Aetna", 5, "88", check: "2026-12-18"));
        var s = Map(h, [Claim("Aetna", id: "OPEN")], [Line("OPEN"), Line("OPEN", cpt: "87481")], Cfg());
        Assert.Equal(50, Expected(s, "OPEN"));   // 87481 has no payment: 0 for that line
        Assert.Equal(SourceMapper.NotePartlyPriced, Row(s, "OPEN")["expected_note"]);
    }

    [Fact]
    public void A_blank_as_of_ignores_dates_after_today_when_learning_the_amounts()
    {
        // Live PNC: 8 claims with a CheckDate of 12/31/2049 made the blank as-of 2049, so no payment fell in the
        // 9-month window and every expected amount was 0.
        var cfg = Cfg();
        cfg.AsOf = "";
        var h = Paid("Aetna", 3, "50", check: "2026-12-10").Concat(Paid("Aetna", 1, "50", check: "2049-12-31"));
        var hl = h.ToList();
        var s = SourceMapper.Map(hl.Select(x => x.C).Append(Claim("Aetna", id: "OPEN")), hl.Select(x => x.L).Append(Line("OPEN")),
            new Dictionary<string, decimal>(), cfg, false, today: A);
        Assert.Equal(50, Expected(s, "OPEN"));
    }

    [Fact]
    public void Small_payers_share_all_other_paying_payers_and_its_amount()
    {
        var h = Paid("Aetna", 3, "50").Concat(Paid("Tiny Plan", 1, "40")).Concat(Paid("Other Plan", 2, "30"));
        var s = Map(h, [Claim("Tiny Plan", id: "OPEN")], [Line("OPEN")], Cfg());
        Assert.Equal(Pooled, Row(s, "OPEN")["payer_group"]);
        Assert.Equal(30, Expected(s, "OPEN"));   // pooled mode: 30 twice beats 40 once
    }

    [Fact]
    public void Group_count_history_counts_claims_before_the_expected_amount()
    {
        // Payer X: 1 paid claim and 2 open claims of a CPT nobody was paid for (expected 0), plus the open claim:
        // 4 history claims, but only 2 with an expected amount. On history (PNC) it is its own group; on the
        // expected amount (the reference engine) it is pooled.
        var h = Paid("X", 1, "80").Concat(Paid("Y", 3, "10")).ToList();
        var zero = new[] { Claim("X", id: "Z1"), Claim("X", id: "Z2") };
        var open = Claim("X", id: "OPEN");
        SourceLine[] lines = [Line("Z1", cpt: "99999"), Line("Z2", cpt: "99999"), Line("OPEN")];
        var cfg = Cfg();
        var s = Map(h, [.. zero, open], lines, cfg);
        Assert.Equal("X", Row(s, "OPEN")["payer_group"]);
        Assert.Equal(80, Expected(s, "OPEN"));
        Assert.Equal(0, Expected(s, "Z1"));
        Assert.Contains(Run(s, cfg).Groups, g => g.Group == "X");

        var expectedBasis = Cfg(ForecastParams.GroupCountExpected);
        Assert.DoesNotContain(Run(Map(h, [.. zero, open], lines, expectedBasis), expectedBasis).Groups, g => g.Group == "X");
    }

    [Fact]
    public void Written_off_claims_keep_their_amount_stay_in_history_and_are_excluded()
    {
        var h = Paid("Aetna", 3, "50").Concat(Paid("Aetna", 2, "50", reason: "ERA Paid — residual auto write-off"));
        var wo = Claim("Aetna", reason: "Non-collectible", id: "WO");
        var cfg = Cfg();
        var s = Map(h, [wo], [Line("WO")], cfg);
        Assert.Equal(50, Expected(s, "WO"));
        Assert.Equal("Y", Row(s, "WO")["written_off"]);
        Assert.Equal(SourceMapper.NoteWrittenOff, Row(s, "WO")["expected_note"]);

        var R = Run(s, cfg);
        var d = R.Detail.Single(x => x.ClaimId == "WO");
        Assert.Equal(Classes[ClassWrittenOff], d.ForecastClass);
        Assert.All(d.Weekly, w => Assert.Equal(0, w));
        Assert.Equal(6, R.ClaimsInHistory);   // the paid write-offs and the open one are history claims
        Assert.Contains(R.OpenClaimClasses, c => c.ForecastClass == Classes[ClassWrittenOff] && c.Claims == 1);
    }

    [Fact]
    public void Not_credentialed_payer_is_excluded_out_of_history_and_new_tests()
    {
        var h = Paid("Aetna", 3, "50").Concat(Paid("Carelon Behavioral Health", 5, "60", dos: "2026-10-20"));
        var cfg = Cfg(notCredentialed: ["carelon behavioral health"]);
        var s = Map(h, [Claim("Carelon Behavioral Health", id: "CAR")], [Line("CAR")], cfg);
        Assert.Equal(60, Expected(s, "CAR"));   // own amounts, shown but never forecast

        var R = Run(s, cfg);
        Assert.Equal(Classes[ClassNotCredentialed], R.Detail.Single(x => x.ClaimId == "CAR").ForecastClass);
        Assert.Equal("Carelon Behavioral Health", R.Detail.Single(x => x.ClaimId == "CAR").Group);
        Assert.Equal(3, R.ClaimsInHistory);
        Assert.DoesNotContain(R.RunRate, r => r.Group.Contains("Carelon"));
        Assert.DoesNotContain(R.Groups, g => g.Group.Contains("Carelon"));
    }

    [Fact]
    public void A_payment_checked_after_as_of_is_finished_not_forecast()
    {
        var h = Paid("Aetna", 3, "50");
        var late = Claim("Aetna", paid: "50", check: "2026-12-31", id: "LATE");
        var cfg = Cfg();
        var s = Map(h, [late], [Line("LATE", "50", check: "2026-12-31")], cfg);
        Assert.Equal("PAID", Row(s, "LATE")["status_override"]);
        Assert.DoesNotContain(Run(s, cfg).Detail, x => x.ClaimId == "LATE");
    }

    [Fact]
    public void Panel_is_the_test_category_and_rules_set_the_work_status()
    {
        var rules = new List<WorkStatusRule>
        {
            new() { Field = "status", Match = "contains", Value = "hold", WorkStatus = "ON_HOLD" },
            new() { Field = "status", Match = "starts_with", Value = "Draft", WorkStatus = "DENIAL_WORKING" },
        };
        var cfg = Cfg(rules: rules);
        var s = Map(Paid("Aetna", 3, "50"), [Claim("Aetna", status: "Draft", id: "D"), Claim("Aetna", status: "Denied (Hold)", id: "H"),
            Claim("Aetna", status: "Accepted", id: "N")], [Line("D"), Line("H"), Line("N")], cfg);
        Assert.Equal("UTI", Row(s, "D")["test_category"]);
        Assert.Equal("DENIAL_WORKING", Row(s, "D")["work_status"]);
        Assert.Equal("ON_HOLD", Row(s, "H")["work_status"]);
        Assert.Equal("NONE", Row(s, "N")["work_status"]);

        var R = Run(s, cfg);
        Assert.Equal(Classes[ClassDenialWorking], R.Detail.Single(x => x.ClaimId == "D").ForecastClass);
        Assert.Equal(Classes[ClassOnHold], R.Detail.Single(x => x.ClaimId == "H").ForecastClass);
        Assert.Equal(Classes[ClassInForecast], R.Detail.Single(x => x.ClaimId == "N").ForecastClass);
    }

    [Fact]
    public void Config_validation_covers_the_new_settings()
    {
        var cfg = Cfg(rules: [new() { Field = "billing", Match = "like", Value = "", WorkStatus = "MAYBE" }]);
        cfg.LookbackMonths = 0;
        var errors = cfg.Validate();
        Assert.Contains(errors, e => e.StartsWith("lookback_months"));
        Assert.Contains(errors, e => e.Contains("field 'billing'"));
        Assert.Contains(errors, e => e.Contains("match 'like'"));
        Assert.Contains(errors, e => e.Contains("no value"));
        Assert.Contains(errors, e => e.Contains("work_status 'MAYBE'"));
        Assert.Empty(Cfg().Validate());
    }
}
