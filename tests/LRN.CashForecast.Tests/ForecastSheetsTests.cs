using LRN.CashForecast;
using LRN.CashForecast.Views;
using Xunit;
using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Tests;

/// <summary>The workbook's other sheets (ForecastSheets) reconcile with the forecast run they come from.</summary>
public class ForecastSheetsTests
{
    private static readonly DateOnly A = new(2026, 12, 17);
    private int _n;

    private StdClaim C(string payer, int daysAgo, double expected, double paid = 0, int? paidDaysAgo = null, bool nc = false,
        string ws = "NONE", string cat = "UTI") => new()
    {
        Id = $"C{++_n}", Payer = payer, Type = "insurance", Dos = A.AddDays(-daysAgo), Submitted = true, SubmittedDate = A.AddDays(-daysAgo + 3),
        Status = paid > 0 ? "PAID" : "OPEN", ExpectedAmount = expected, InsPaid = paid,
        PaymentDate = paid > 0 ? A.AddDays(-(paidDaysAgo ?? daysAgo - 21)) : null,
        TestCategory = cat, WorkStatus = ws, SalesRep = NotSet, Clinic = NotSet, ReferringProvider = NotSet, Panel = cat, NotCredentialed = nc,
    };

    /// <summary>Paid history every week for a year (two payers), open claims of every age, a not-credentialed payer.</summary>
    private List<StdClaim> Data()
    {
        var list = new List<StdClaim>();
        for (int d = 1; d <= 365; d += 2)
        {
            list.Add(C("Aetna", d, 100, d > 30 ? 90 : 0));
            list.Add(C("Cigna", d, 80, d > 45 ? 60 : 0, cat: d % 4 == 1 ? "Tox" : "UTI"));
            list.Add(C("Carelon", d, 120, d > 30 ? 110 : 0, nc: true));
            if (d % 10 == 1) list.Add(C("Aetna", d, 100, ws: "DENIAL_WORKING"));
        }
        return list;
    }

    private static PreparedLab Lab(List<StdClaim> claims) => new()
    {
        Lab = "T", Config = new LabForecastConfig { NotCredentialedPayers = ["carelon"] }, BaseParams = Params(), Claims = claims,
        Lines = new Dictionary<string, List<StdLine>>(), ClaimIssues = new Dictionary<string, int>(), LineIssues = new Dictionary<string, int>(),
        Checks = [], DefaultAsOf = A, AsOfFromData = false, LastDataDate = A, FirstDos = claims.Min(c => c.Dos), Dimensions = ["payer"],
    };

    private static ForecastParams Params() => new() { MinClaimsOwnPattern = 50, MinPaidForYield = 5, MinExposure = 5, VolumeFactor = 1.1 };

    [Fact]
    public void Not_yet_billed_rows_add_up_to_the_weekly_columns()
    {
        var claims = Data();
        var R = ForecastEngine.Run(claims, A, Params());
        var v = ForecastSheets.NotYetBilled(R);
        Assert.NotEmpty(v.Rows);
        for (int k = 0; k < R.Weekly.Count; k++)
        {
            Assert.Equal(R.Weekly[k].RecentNotBilled, v.Rows.Sum(r => r.Recent[k]), 6);
            Assert.Equal(R.Weekly[k].NewBillings, v.Rows.Sum(r => r.Future[k]), 6);
        }
        // Missing = normal week − billed, never below 0.
        foreach (var r in v.Rows)
            for (int j = 0; j < r.Billed.Count; j++)
                Assert.Equal(Math.Max(r.NormalWeek - r.Billed[j], 0), r.Missing[j], 6);
        Assert.Equal(3, v.RecentWeeks.Count);
        Assert.Equal(A, v.RecentWeeks[0].To);
    }

    [Fact]
    public void Payment_chance_gives_each_open_claims_cash()
    {
        var claims = Data();
        var R = ForecastEngine.Run(claims, A, Params());
        var d = R.Detail.First(x => x.ForecastClass == Classes[ClassInForecast] && x.AgeDays % 7 == 3);
        var (w, within) = ForecastSheets.Chance(ForecastSheets.RatesOf(R, d.Group), d.AgeDays / 7, R.Weekly.Count);
        for (int k = 0; k < w.Length; k++) Assert.Equal(d.Weekly[k], d.ExpectedIfPaid * w[k], 9);
        Assert.Equal(d.ChancePaid, within, 9);
        Assert.Equal(R.Groups.Count * ForecastSheets.ChanceAges, ForecastSheets.PaymentChance(R).Count);
    }

    [Fact]
    public void Actual_deposits_leave_not_credentialed_payers_apart()
    {
        var claims = Data();
        var weeks = ForecastEngine.ActualWeekly(claims, A, weeks: 0, back: 13);
        double all = claims.Where(c => c.PaymentDate > A.AddDays(-91) && c.PaymentDate <= A).Sum(c => c.InsPaid);
        double nc = claims.Where(c => c.NotCredentialed && c.PaymentDate > A.AddDays(-91) && c.PaymentDate <= A).Sum(c => c.InsPaid);
        Assert.True(nc > 0);
        Assert.Equal(all - nc, weeks.Sum(w => w.Total), 6);
        Assert.Equal(nc, weeks.Sum(w => w.NotCredentialed), 6);
    }

    [Fact]
    public void Impact_compares_the_rule_with_a_run_that_credentials_everyone()
    {
        var claims = Data();
        var lab = Lab(claims);
        var R = ForecastEngine.Run(claims, A, Params());
        var all = ForecastSheets.AllCredentialed(claims);
        Assert.DoesNotContain(all, c => c.NotCredentialed);
        Assert.Contains(claims, c => c.NotCredentialed);   // the lab's own claims are not changed
        var without = ForecastEngine.Run(all, A, Params());
        var im = ForecastSheets.Impact(lab, R, without, [ForecastEngine.Backtest(all, A.AddDays(-91), Params())]);
        Assert.Equal(["Carelon"], im.Payers);
        Assert.True(im.TotalWithoutRule > im.TotalWithRule);
        Assert.True(im.PaidLast13Weeks > 0);
        Assert.Single(im.Backtests);
    }

    [Fact]
    public void Monthly_trend_splits_not_credentialed_payers()
    {
        var claims = Data();
        var rows = ForecastSheets.MonthlyTrend(claims, A);
        Assert.Equal(claims.Count(c => !c.NotCredentialed), rows.Sum(r => r.Claims));
        Assert.Equal(claims.Count(c => c.NotCredentialed), rows.Sum(r => r.NcClaims));
        Assert.Equal(claims.Where(c => c.NotCredentialed).Sum(c => c.InsPaid), rows.Sum(r => r.NcCollected), 6);
        Assert.Equal(rows.OrderBy(r => r.Month, StringComparer.Ordinal).Select(r => r.Month), rows.Select(r => r.Month));
    }

    [Fact]
    public void Claim_detail_pages_filter_and_apply_the_share()
    {
        var claims = Data();
        var lab = Lab(claims);
        var R = ForecastEngine.Run(claims, A, Params());
        var p = ForecastSheets.ClaimDetail(lab, R, 1, 10, null, null, null, null);
        Assert.Equal(R.Detail.Count, p.Total);
        Assert.Equal(10, p.Rows.Count);
        Assert.True(p.Rows[0].Total >= p.Rows[^1].Total);   // 13-week cash, largest first
        double share = R.Weekly.Sum(w => w.OpenClaims + w.DenialsWorking + w.PaidNotPosted);
        Assert.Equal(share, p.TotalCash, 6);

        var den = ForecastSheets.ClaimDetail(lab, R, 1, 500, null, Classes[ClassDenialWorking], null, null);
        Assert.All(den.Rows, r => Assert.Equal(R.Params.DenialWorkingShare, r.ShareCounted));
        Assert.Equal(R.Weekly.Sum(w => w.DenialsWorking), den.TotalCash, 6);

        var found = ForecastSheets.ClaimDetail(lab, R, 99, 10, "carel", null, null, "age");
        Assert.All(found.Rows, r => Assert.Equal("Carelon", r.Payer));
        Assert.Equal(Math.Max(1, (found.Total + 9) / 10), found.Page);   // past the last page: the last page
    }

    [Fact]
    public void Assumptions_list_the_live_settings_and_the_rule()
    {
        var claims = Data();
        var R = ForecastEngine.Run(claims, A, Params());
        var rows = ForecastSheets.Assumptions(Lab(claims), R);
        Assert.Contains(rows, r => r.Setting == "New-billing volume" && r.Value == "110%" && r.Live);
        Assert.Contains(rows, r => r.Setting.StartsWith("Payer given no value", StringComparison.Ordinal) && r.Value == "carelon" && !r.Live);
        Assert.Contains(rows, r => r.Setting == "Today date (as of)" && r.Value == "12/17/2026");
    }
}
