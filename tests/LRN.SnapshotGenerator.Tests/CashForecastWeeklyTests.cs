using LabMetricsDashboard.Services.CashForecast;
using LRN.SnapshotGenerator.CashForecast;
using Xunit;

namespace LRN.SnapshotGenerator.Tests;

/// <summary>Plan Part 13: the weekly Cash Forecast workbook's index entry and Report Board remarks.</summary>
public class CashForecastWeeklyTests
{
    private static readonly CashForecastWeeklyInfo Info = new()
    {
        LabKey = "PCRLabsofAmerica", RunId = "R20261127PCR0001", WeekFolder = "11.21.2026 - 11.27.2026",
        AsOf = new DateOnly(2026, 11, 27), ConfigVersion = 3, HorizonWeeks = 13, Claims = 4409, ExpectedTotal = 128201.63m,
        BacktestAsOf = new DateOnly(2026, 8, 28), BacktestForecast = 110931.08m, BacktestActual = 121765.33m,
        DataReadAtUtc = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc), BuiltOnUtc = new DateTime(2026, 12, 18, 9, 1, 0, DateTimeKind.Utc),
        Seconds = 6.2, AppVersion = "1.0.0",
    };

    [Fact]
    public void Info_round_trips_through_the_index_json()
    {
        Assert.Equal(Info, CashForecastWeeklyInfo.Parse(Info.ToJson()));
        Assert.Null(CashForecastWeeklyInfo.Parse(null));
        Assert.Null(CashForecastWeeklyInfo.Parse("{not json"));
    }

    [Fact]
    public void Stored_file_sits_under_the_run_prefix()
    {
        Assert.Equal("CASHFORECAST", CashForecastWeeklyInfo.ReportCode);
        Assert.Equal("Sample/R1_11.21.2026-11.27.2026_CASHFORECAST.xlsx", "Sample/R1_11.21.2026-11.27.2026" + CashForecastWeeklyInfo.FileSuffix);
        Assert.Equal("PCRLabsofAmerica_cash_forecast_weekly_2026-11-27.xlsx", CashForecastWeeklyInfo.DownloadFileName("PCRLabsofAmerica", Info.AsOf));
    }

    [Fact]
    public void Remarks_give_the_total_and_back_test_in_dollars()
    {
        Assert.Equal("As of 2026-11-27: $128,202 expected over 13 weeks from 4,409 claims (mapping v3). " +
                     "Back-test from 2026-08-28: $110,931 forecast vs $121,765 paid.", CashForecastWeeklyService.Remarks(Info));
    }

    [Fact]
    public void Remarks_carry_the_back_test_note_when_it_was_not_run()
    {
        var noBacktest = Info with { BacktestAsOf = null, BacktestForecast = null, BacktestActual = null,
            BacktestNote = "The back-test was not run: the date is outside the lab's data." };
        Assert.EndsWith("(mapping v3). The back-test was not run: the date is outside the lab's data.", CashForecastWeeklyService.Remarks(noBacktest));
    }
}
