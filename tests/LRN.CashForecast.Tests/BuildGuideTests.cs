using LRN.CashForecast;
using Xunit;
using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Tests;

/// <summary>
/// "Insurance cash forecast: step-by-step build guide" (docs/Forecasting_Summary): every figure in its
/// "Check each step" section and its worked examples, on the sample data (as-of 2026-11-27).
/// Counts must match exactly and money to the cent.
/// </summary>
[Collection("golden")]
public class BuildGuideSampleTests(GoldenFixture g)
{
    private ForecastRun Live(ForecastParams? p = null) => ForecastEngine.Run(g.Std.Claims, g.AsOf, p ?? g.Params);
    private static double R2(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
    private static double R6(double v) => Math.Round(v, 6, MidpointRounding.AwayFromZero);

    [Fact]
    public void Steps_2_and_3_counts()
    {
        var R = Live();
        Assert.Equal(13_838, g.Std.Claims.Count);
        Assert.Equal(306, g.Std.Issues[Standardiser.IssuePaidNoDate]);
        Assert.Equal(12_474, R.ClaimsBilled);
        Assert.Equal(8_013, R.ClaimsInHistory);

        // 3.1 example: the only insurer that does not pay.
        var np = Assert.Single(R.NonpayingPayers);
        Assert.Equal("Medicaid Managed Care C", np.Payer);
        Assert.Equal(1_138, np.Claims);
        Assert.Equal(11, np.PaidClaims);
        Assert.Equal(468.50, R2(np.Paid));
        Assert.Equal(322_992.06, R2(np.Expected));
    }

    [Theory]
    [InlineData("In forecast", 1_878, 542_153.28)]
    [InlineData("Denial being worked", 224, 58_449.27)]
    [InlineData("Paid per billing company, not posted", 13, 4_085.50)]
    [InlineData("Excluded: payer does not pay", 782, 220_269.62)]
    [InlineData("Excluded: no expected amount", 19, 0.00)]
    [InlineData("Excluded: past timely filing", 1_301, 360_085.05)]
    [InlineData("Excluded: hard denial", 103, 30_498.32)]
    [InlineData("Excluded: patient responsibility", 34, 7_669.12)]
    [InlineData("Excluded: on hold", 55, 17_472.26)]
    public void Step_3_classes(string cls, int claims, double expected)
    {
        var row = Live().OpenClaimClasses.Single(x => x.ForecastClass == cls);
        Assert.Equal(claims, row.Claims);
        Assert.Equal(expected, R2(row.Expected));
    }

    [Theory]
    [InlineData("Blue Shield Plan A", 3_398, 1_838, 0.552855, 0.417759)]
    [InlineData("Medicare", 1_336, 911, 0.692258, 0.838896)]
    [InlineData("Commercial Health B", 1_071, 420, 0.398960, 0.183256)]
    [InlineData("Regional HMO D", 641, 171, 0.247029, 0.341952)]
    [InlineData(Pooled, 531, 169, 0.323072, 0.425016)]
    [InlineData("United Choice", 472, 209, 0.456417, 0.378212)]
    [InlineData("Aetna Select", 317, 127, 0.416914, 0.404817)]
    [InlineData("Cigna Open Access", 247, 79, 0.324618, 0.252569)]
    public void Steps_4_and_5_insurer_groups(string group, int history, int paid, double paidByWeek13, double yield)
    {
        var x = Live().Groups.Single(y => y.Group == group);
        Assert.Equal(history, x.Claims);
        Assert.Equal(paid, x.PaidClaims);
        Assert.Equal(paidByWeek13, R6(x.PaidByWeek13));
        Assert.Equal(yield, R6(x.YieldAll));
    }

    [Fact]
    public void Step_4_rate_examples()
    {
        var R = Live();
        var bsa = R.Groups.Single(x => x.Group == "Blue Shield Plan A").WeeklyRateByAgeBucket;
        Assert.Equal(660.0 / 2_955, bsa[2], 12);                        // 4.4: 660 payments ÷ 2,955 unpaid weeks
        Assert.Equal(1_235.0 / 7_043, R.PooledRate[2], 12);             // rule 1: all-insurer rate 17.5%
        Assert.Equal([0.223, 0.168, 0.109], bsa.Skip(2).Take(3).Select(v => Math.Round(v, 3)).ToArray());
        // Rule 2: Medicare has enough history in week 8 and no payments, so 0%, not the all-insurer 1.4%.
        Assert.Equal(0.0, R.Groups.Single(x => x.Group == "Medicare").WeeklyRateByAgeBucket[8]);
        Assert.Equal(0.014, Math.Round(R.PooledRate[8], 3));
    }

    [Fact]
    public void Step_5_yield_falls_back_to_the_group_when_a_category_has_too_few_paid_claims()
    {
        var R = Live();
        // 5.2: Blue Shield Plan A molecular, 122,380.91 of 292,655.81 = 0.418.
        Assert.Equal(0.418, Math.Round(R.RunRate.Single(r => r.Group == "Blue Shield Plan A" && r.TestCategory == "Molecular").Yield, 3));
        // 5.3: Cigna Open Access has 4 paid "Other" claims, so its overall 0.253 is used.
        var cigna = R.Detail.Where(d => d.Group == "Cigna Open Access" && d.TestCategory == "Other").ToList();
        Assert.NotEmpty(cigna);
        Assert.All(cigna, d => Assert.Equal(0.252569, R6(d.Yield)));
        Assert.False(R.YieldTooFewPaid);
    }

    [Fact]
    public void Step_6_claim_example()
    {
        var c = Live().Detail.Single(d => d.ClaimId == "SL-013326");
        Assert.Equal(18, c.AgeDays);
        Assert.Equal(253.68, R2(c.ExpectedIfPaid));
        Assert.Equal([56.66, 33.17, 17.78], c.Weekly.Take(3).Select(R2).ToArray());
        Assert.InRange(c.ChancePaid, 0.4965, 0.4975);                   // 1 − 50.3% still unpaid after week 13
    }

    [Fact]
    public void Step_6_week_labels_are_the_last_day_of_each_week()
    {
        var w = Live().Weekly;
        Assert.Equal(new DateOnly(2026, 12, 4), w[0].WeekEnding);
        Assert.Equal(new DateOnly(2026, 12, 18), w[2].WeekEnding);
        Assert.Equal(new DateOnly(2027, 2, 26), w[12].WeekEnding);
        Assert.Equal([6_040.34, 3_981.43, 2_309.94], w.Take(3).Select(x => R2(x.OpenClaims + x.DenialsWorking + x.PaidNotPosted)).ToArray());
    }

    [Fact]
    public void Step_7_normal_week_and_missing_amounts()
    {
        var R = Live();
        Assert.Equal(24, R.RunRate.Count);
        Assert.Equal(40_196.48, R2(ForecastEngine.Sum(R.RunRate.Select(r => r.ExpectedPerWeek))));
        Assert.Equal(16_899.09, R2(R.RunRate.Single(r => r.Group == "Blue Shield Plan A" && r.TestCategory == "Molecular").ExpectedPerWeek));

        double Missing(int month, int day) => R2(ForecastEngine.Sum(R.RecentShortfall
            .Where(r => r.DosWeekEnding == new DateOnly(2026, month, day)).Select(r => r.MissingExpected)));
        Assert.Equal(37_495.29, Missing(11, 27));
        Assert.Equal(21_269.67, Missing(11, 20));
        Assert.Equal(4_385.09, Missing(11, 13));

        // 7.2 example: Blue Shield Plan A molecular.
        var bsa = R.RecentShortfall.Where(r => r.Group == "Blue Shield Plan A" && r.TestCategory == "Molecular")
            .OrderByDescending(r => r.DosWeekEnding).ToList();
        Assert.Equal([15_925.17, 10_803.72, 1_121.40], bsa.Select(r => R2(r.MissingExpected)).ToArray());
        Assert.Equal(6_399.89, R2(ForecastEngine.Sum(bsa.Select(r => r.Cash))));
    }

    [Fact]
    public void Step_7_future_tests_pile_up_week_on_week()
    {
        var row = Live().RunRate.Single(r => r.Group == "Blue Shield Plan A" && r.TestCategory == "Molecular");
        Assert.Equal([45.78, 781.19, 2_185.07], row.Weekly.Take(3).Select(R2).ToArray());
    }

    [Fact]
    public void Step_7_streams_and_settings()
    {
        var t = Live().Totals;
        Assert.Equal(15_648.66, R2(t.OpenClaims));
        Assert.Equal(1_931.68, R2(t.DenialsWorkingUnadjusted));
        Assert.Equal(63.70, R2(t.PaidNotPostedUnadjusted));
        Assert.Equal(14_188.26, R2(t.RecentNotBilledUnadjusted));
        Assert.Equal(97_398.87, R2(t.NewBillingsUnadjusted));
        Assert.Equal(128_201.63, R2(t.Total));

        Assert.Equal(16_614.50, R2(Live(g.Params with { IncludeUnbilled = 0 }).Totals.Total));
        Assert.Equal(139_360.35, R2(Live(g.Params with { VolumeFactor = 1.1 }).Totals.Total));
    }
}

/// <summary>The guide's worked examples and the rules it says need their own test data (rules 3 to 5).</summary>
public class BuildGuideRuleTests
{
    private static readonly DateOnly A = new(2026, 11, 27);
    private int _n;

    private StdClaim Claim(string payer, int ageDays, double expected = 100, int? paidOnDay = null, string ws = "NONE", DateOnly? asOf = null) => new()
    {
        Id = "T" + ++_n, Payer = payer, Type = "insurance", Dos = (asOf ?? A).AddDays(-ageDays), Submitted = true,
        Status = paidOnDay is null ? "OPEN" : "PAID", ExpectedAmount = expected, InsPaid = paidOnDay is null ? 0 : expected / 2,
        PaymentDate = paidOnDay is { } d ? (asOf ?? A).AddDays(-ageDays + d) : null, TestCategory = "All", WorkStatus = ws,
        SalesRep = NotSet, Clinic = NotSet, ReferringProvider = NotSet, Panel = NotSet,
    };

    private static IReadOnlyList<double> Rates(ForecastRun r, string group) => r.Groups.Single(x => x.Group == group).WeeklyRateByAgeBucket;

    [Fact]
    public void Unpaid_weeks_example_three_claims_40_days_old()
    {
        // A paid on day 18 (week 2), B not paid, C paid on day 38 (week 5, not finished, so not counted yet).
        var claims = new[] { Claim("X", 40, paidOnDay: 18), Claim("X", 40), Claim("X", 40, paidOnDay: 38) };
        var r = Rates(ForecastEngine.Run(claims, A, new ForecastParams { MinClaimsOwnPattern = 1, MinExposure = 1 }), "X");
        Assert.Equal([0, 0, 1.0 / 3, 0, 0], r.Take(5).ToArray());
        Assert.Equal(0.0, r[5]);                                         // week 5 is not counted; nobody has unpaid weeks there
    }

    [Fact]
    public void Unpaid_weeks_example_week_range_13_to_17()
    {
        // Four claims old enough that week 17 has finished: never paid, paid in week 15, in week 13, in week 6.
        var claims = new[] { Claim("X", 140), Claim("X", 140, paidOnDay: 108), Claim("X", 140, paidOnDay: 93), Claim("X", 140, paidOnDay: 45) };
        var r = Rates(ForecastEngine.Run(claims, A, new ForecastParams { MinClaimsOwnPattern = 1, MinExposure = 1 }), "X");
        Assert.Equal(13, Buckets.ToList().FindIndex(b => b == (13, 17)));
        Assert.Equal(2.0 / 9, r[13], 12);                                // 2 payments ÷ 9 unpaid weeks, not 2 ÷ 3
    }

    [Fact]
    public void Rules_2_3_and_5_choose_the_rate_per_week_range()
    {
        // Big: 40 unpaid claims (enough history, no payments). Mid: 3 claims, its own group but too little history.
        // Small (pooled group): 2 claims paid in week 2. All 21 days old, so weeks 0 to 2 are finished.
        var claims = Enumerable.Range(0, 40).Select(_ => Claim("Big", 21))
            .Concat(Enumerable.Range(0, 3).Select(_ => Claim("Mid", 21)))
            .Concat([Claim("Small", 21, paidOnDay: 15), Claim("Small", 21, paidOnDay: 16)]).ToList();
        var R = ForecastEngine.Run(claims, A, new ForecastParams { MinClaimsOwnPattern = 3 });

        double pooled = 2.0 / 45;
        Assert.Equal(pooled, R.PooledRate[2], 12);                       // rule 1: every paying insurer together
        Assert.Equal(0.0, Rates(R, "Big")[2]);                           // rule 2: 40 unpaid weeks, own 0% kept
        Assert.Equal(pooled, Rates(R, "Mid")[2], 12);                    // rule 3: 3 unpaid weeks < 30
        Assert.Equal(pooled, Rates(R, Pooled)[2], 12);                   // the small-insurer group (2 unpaid weeks) also falls back
        Assert.All(new[] { "Big", "Mid", Pooled }, gname => Assert.Equal(0.0, Rates(R, gname)[3])); // rule 5: no unpaid weeks anywhere
        Assert.Equal(0.0, R.PooledRate[3]);
    }

    [Fact]
    public void Rule_4_an_insurer_without_history_uses_the_all_insurer_rate()
    {
        // History starts 30 days back, so New's 45-day-old claim is not history, and no small insurer has any:
        // New falls into "All other paying payers", which has no rates of its own.
        var claims = Enumerable.Range(0, 40).Select(_ => Claim("Big", 21, paidOnDay: 10)).Append(Claim("New", 45)).ToList();
        var R = ForecastEngine.Run(claims, A, new ForecastParams { MinClaimsOwnPattern = 3, MinPaidForYield = 1, HistoryStart = A.AddDays(-30) });

        Assert.DoesNotContain(R.Groups, x => x.Group == Pooled);
        var c = R.Detail.Single(d => d.Payer == "New");
        Assert.Equal(Pooled, c.Group);
        double s = 1;
        for (int k = 0; k < 13; k++)
        {
            int week = (45 + 7 * k) / 7;
            s *= 1 - R.PooledRate[Buckets.ToList().FindIndex(b => b.From <= week && week <= b.To)];
        }
        Assert.Equal(1 - s, c.ChancePaid, 12);
    }

    [Fact]
    public void Class_rules_run_top_to_bottom_and_365_days_still_counts()
    {
        var claims = new[]
        {
            Claim("X", 400, ws: "HARD_DENIAL"),                          // older than timely filing: reported as that
            Claim("X", 365), Claim("X", 366), Claim("X", 30, expected: 0, ws: "HARD_DENIAL"),
            Claim("X", 30, ws: "DENIAL_WORKING"), Claim("X", 30, ws: "PAID_NOT_POSTED"), Claim("X", 30, ws: "ON_HOLD"),
        };
        var cls = ForecastEngine.Run(claims, A).Detail.Select(d => d.ForecastClass).ToArray();
        Assert.Equal(new[]
        {
            "Excluded: past timely filing", "In forecast", "Excluded: past timely filing", "Excluded: no expected amount",
            "Denial being worked", "Paid per billing company, not posted", "Excluded: on hold",
        }, cls);
    }

    [Theory]
    [InlineData(2026, 11, 27, 2026, 2, 27)]
    [InlineData(2026, 11, 30, 2026, 2, 28)]                              // "February 30" does not exist
    [InlineData(2026, 7, 31, 2025, 10, 31)]
    public void Yield_cut_off_is_9_calendar_months_back(int y, int m, int d, int cy, int cm, int cd) =>
        Assert.Equal(new DateOnly(cy, cm, cd), DateUtil.AddMonths(new DateOnly(y, m, d), -9));

    [Fact]
    public void Yield_counts_a_test_done_exactly_on_the_cut_off_date()
    {
        var asOf = new DateOnly(2026, 11, 30);
        var onCutOff = Claim("X", asOf.DayNumber - new DateOnly(2026, 2, 28).DayNumber, paidOnDay: 30, asOf: asOf);   // pays half
        var dayBefore = Claim("X", asOf.DayNumber - new DateOnly(2026, 2, 27).DayNumber, paidOnDay: 30, asOf: asOf);
        dayBefore = new StdClaim
        {
            Id = dayBefore.Id, Payer = "X", Type = "insurance", Dos = dayBefore.Dos, Submitted = true, Status = "PAID",
            ExpectedAmount = 100, InsPaid = 100, PaymentDate = dayBefore.PaymentDate, TestCategory = "All", WorkStatus = "NONE",
            SalesRep = NotSet, Clinic = NotSet, ReferringProvider = NotSet, Panel = NotSet,
        };
        var R = ForecastEngine.Run([onCutOff, dayBefore], asOf, new ForecastParams { MinPaidForYield = 1 });
        Assert.Equal(0.5, R.YieldOverall);                               // only the claim on the cut-off date
        Assert.Equal(1, R.YieldPaidClaims);
    }

    [Fact]
    public void Too_few_paid_claims_for_any_yield_is_flagged_and_forecasts_nothing()
    {
        var claims = Enumerable.Range(0, 5).Select(_ => Claim("X", 50, paidOnDay: 20)).Append(Claim("X", 20)).ToList();
        var R = ForecastEngine.Run(claims, A);
        Assert.True(R.YieldTooFewPaid);
        Assert.Equal(5, R.YieldPaidClaims);
        Assert.Equal(0.0, R.YieldOverall);
        Assert.Equal(0.0, R.Totals.Total);
    }
}
