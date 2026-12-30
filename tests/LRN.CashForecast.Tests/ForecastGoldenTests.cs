using System.Text.Json;
using LRN.CashForecast;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>Part 3 (live run) and Part 4 (back-test) against expected_output_sample.json.</summary>
[Collection("golden")]
public class ForecastGoldenTests(GoldenFixture g)
{
    private ForecastRun Live() => ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);

    [Fact]
    public void Live_totals_and_counts_match()
    {
        var R = Live();
        var e = g.Expected.GetProperty("live");
        var d = new Diffs();
        d.Eq(DateUtil.Iso(R.AsOf), e.GetProperty("as_of").GetString(), "as_of");
        var t = e.GetProperty("totals");
        d.Money(R.Totals.OpenClaims, t.GetProperty("open_claims"), "totals.open_claims");
        d.Money(R.Totals.DenialsWorkingUnadjusted, t.GetProperty("denials_working_unadjusted"), "totals.denials_working_unadjusted");
        d.Money(R.Totals.PaidNotPostedUnadjusted, t.GetProperty("paid_not_posted_unadjusted"), "totals.paid_not_posted_unadjusted");
        d.Money(R.Totals.RecentNotBilledUnadjusted, t.GetProperty("recent_not_billed_unadjusted"), "totals.recent_not_billed_unadjusted");
        d.Money(R.Totals.NewBillingsUnadjusted, t.GetProperty("new_billings_unadjusted"), "totals.new_billings_unadjusted");
        d.Money(R.Totals.Total, t.GetProperty("total"), "totals.total");
        d.Eq(R.ClaimsBilled, e.GetProperty("claims_billed").GetInt32(), "claims_billed");
        d.Eq(R.ClaimsInHistory, e.GetProperty("claims_in_history").GetInt32(), "claims_in_history");
        d.Eq(string.Join("|", R.NonpayingPayers.Select(x => x.Payer)),
             string.Join("|", e.GetProperty("nonpaying_payers").EnumerateArray().Select(x => x.GetString())), "nonpaying_payers");
        d.AssertNone();

        // headline numbers from the spec's validation table
        Assert.Equal(128_201.63, Math.Round(R.Totals.Total, 2));
        Assert.Equal(15_648.66, Math.Round(R.Totals.OpenClaims, 2));
    }

    [Fact]
    public void Live_weekly_rows_match()
    {
        var R = Live();
        var rows = g.Expected.GetProperty("live").GetProperty("weekly").EnumerateArray().ToList();
        Assert.Equal(rows.Count, R.Weekly.Count);
        var d = new Diffs();
        for (int i = 0; i < rows.Count; i++)
        {
            var (a, e) = (R.Weekly[i], rows[i]);
            var p = $"weekly[{i}]";
            d.Eq(a.Week, e.GetProperty("week").GetInt32(), p + ".week");
            d.Eq(DateUtil.Iso(a.WeekEnding), e.GetProperty("week_ending").GetString(), p + ".week_ending");
            d.Money(a.OpenClaims, e.GetProperty("open_claims"), p + ".open_claims");
            d.Money(a.DenialsWorking, e.GetProperty("denials_working"), p + ".denials_working");
            d.Money(a.PaidNotPosted, e.GetProperty("paid_not_posted"), p + ".paid_not_posted");
            d.Money(a.RecentNotBilled, e.GetProperty("recent_not_billed"), p + ".recent_not_billed");
            d.Money(a.NewBillings, e.GetProperty("new_billings"), p + ".new_billings");
            d.Money(a.Total, e.GetProperty("total"), p + ".total");
        }
        d.AssertNone();
    }

    [Fact]
    public void Live_open_claim_classes_match()
    {
        var R = Live();
        var rows = g.Expected.GetProperty("live").GetProperty("open_claim_classes").EnumerateArray().ToList();
        Assert.Equal(rows.Count, R.OpenClaimClasses.Count);
        var d = new Diffs();
        for (int i = 0; i < rows.Count; i++)
        {
            var (a, e) = (R.OpenClaimClasses[i], rows[i]);
            d.Eq(a.ForecastClass, e.GetProperty("forecast_class").GetString(), $"classes[{i}].forecast_class");
            d.Eq(a.Claims, e.GetProperty("claims").GetInt32(), $"classes[{i}].claims");
            d.Money(a.Expected, e.GetProperty("expected"), $"classes[{i}].expected");
        }
        d.AssertNone();
        Assert.Equal(1_878, R.OpenClaimClasses[0].Claims);
    }

    [Fact]
    public void Live_payer_groups_match()
    {
        var R = Live();
        var rows = g.Expected.GetProperty("live").GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(rows.Count, R.Groups.Count);
        var d = new Diffs();
        for (int i = 0; i < rows.Count; i++)
        {
            var (a, e) = (R.Groups[i], rows[i]);
            var p = $"groups[{i}]";
            d.Eq(a.Group, e.GetProperty("group").GetString(), p + ".group");
            d.Eq(a.Claims, e.GetProperty("claims").GetInt32(), p + ".claims");
            d.Eq(a.PaidClaims, e.GetProperty("paid_claims").GetInt32(), p + ".paid_claims");
            d.Six(a.YieldAll, e.GetProperty("yield_all"), p + ".yield_all");
            d.Six(a.PaidByWeek13, e.GetProperty("paid_by_week_13"), p + ".paid_by_week_13");
        }
        d.AssertNone();
    }

    [Fact]
    public void Live_claim_detail_first_rows_match()
    {
        var R = Live();
        var rows = g.Expected.GetProperty("detail_check").EnumerateArray().ToList();
        var d = new Diffs();
        for (int i = 0; i < rows.Count; i++)
        {
            var (a, e) = (R.Detail[i], rows[i]);
            var p = $"detail[{i}]";
            d.Eq(a.ClaimId, e.GetProperty("claim_id").GetString(), p + ".claim_id");
            d.Eq(a.Payer, e.GetProperty("payer").GetString(), p + ".payer");
            d.Eq(a.Group, e.GetProperty("group").GetString(), p + ".group");
            d.Eq(a.TestCategory, e.GetProperty("test_category").GetString(), p + ".test_category");
            d.Eq(DateUtil.Iso(a.Dos), e.GetProperty("dos").GetString(), p + ".dos");
            d.Eq(a.AgeDays, e.GetProperty("age_days").GetInt32(), p + ".age_days");
            d.Eq(a.WorkStatus, e.GetProperty("work_status").GetString(), p + ".work_status");
            d.Eq(a.ForecastClass, e.GetProperty("forecast_class").GetString(), p + ".forecast_class");
            d.Money(a.ExpectedAmount, e.GetProperty("expected_amount"), p + ".expected_amount");
            d.Six(a.Yield, e.GetProperty("yield_"), p + ".yield_");
            d.Six(a.ExpectedIfPaid, e.GetProperty("expected_if_paid"), p + ".expected_if_paid");
            d.Six(a.ChancePaid, e.GetProperty("chance_paid"), p + ".chance_paid");
            d.Six(a.Weekly.Sum(), e.GetProperty("weekly_total"), p + ".weekly_total");
        }
        d.AssertNone();
    }

    [Fact]
    public void Weekly_rows_add_up_to_total_with_shares_applied()
    {
        var p = g.Params with { DenialWorkingShare = 0.25, PaidNotPostedShare = 1, VolumeFactor = 1.1 };
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, p);
        var expected = R.Totals.OpenClaims + 0.25 * R.Totals.DenialsWorkingUnadjusted + R.Totals.PaidNotPostedUnadjusted
                     + 1.1 * (R.Totals.RecentNotBilledUnadjusted + R.Totals.NewBillingsUnadjusted);
        Assert.Equal(expected, R.Totals.Total, 6);
    }

    // ------------------------------------------------------------------ Part 4

    [Fact]
    public void Backtest_matches_golden()
    {
        var e = g.Expected.GetProperty("backtest");
        var asOf = DateOnly.Parse(e.GetProperty("as_of").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        var B = ForecastEngine.Backtest(g.Std.Claims, asOf, g.Params);
        var d = new Diffs();
        d.Money(B.ForecastTotal, e.GetProperty("forecast_total"), "backtest.forecast_total");
        d.Money(B.ActualTotal, e.GetProperty("actual_total"), "backtest.actual_total");
        var rows = e.GetProperty("weekly").EnumerateArray().ToList();
        d.Eq(B.Weekly.Count, rows.Count, "backtest.weekly.count");
        for (int i = 0; i < Math.Min(rows.Count, B.Weekly.Count); i++)
        {
            d.Eq(DateUtil.Iso(B.Weekly[i].WeekEnding), rows[i].GetProperty("week_ending").GetString(), $"bt[{i}].week_ending");
            d.Money(B.Weekly[i].Forecast, rows[i].GetProperty("forecast"), $"bt[{i}].forecast");
            d.Money(B.Weekly[i].Actual, rows[i].GetProperty("actual"), $"bt[{i}].actual");
        }
        d.AssertNone();
        Assert.Equal(-0.089, Math.Round(B.DifferencePct!.Value, 3));   // spec: Sample Lab −8.9%
    }

    [Fact]
    public void Actual_weekly_splits_old_and_new_claims()
    {
        var weeks = ForecastEngine.ActualWeekly(g.Std.Claims, g.AsOf, weeks: 0, back: 13);
        Assert.Equal(13, weeks.Count);
        Assert.Equal(g.AsOf, weeks[^1].WeekEnding);
        Assert.All(weeks, w => Assert.Equal(w.FromClaimsBilledByAsOf + w.FromLaterClaims, w.Total, 9));
    }
}
