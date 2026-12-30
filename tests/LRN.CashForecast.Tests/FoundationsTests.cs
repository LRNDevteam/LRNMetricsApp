using System.Text.Json;
using LRN.CashForecast;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>Part 1: constants, parameters, configuration and helpers.</summary>
public class FoundationsTests
{
    [Fact]
    public void Config_example_loads_with_maps_and_defaults()
    {
        var cfg = LabForecastConfig.Parse(File.ReadAllText(Golden.Path("client_config_example.json")));

        Assert.Equal("Sample Lab (fictional)", cfg.Client);
        Assert.Equal(new DateOnly(2026, 11, 27), cfg.AsOfDate());
        Assert.Equal("OPEN", cfg.StatusMap["No Response"]);
        Assert.Equal("HARD_DENIAL", cfg.WorkStatusMap["Denied - no auth"]);
        Assert.Equal("client_bill", cfg.PayerTypeMap["client bill - ordering clinic"]);
        Assert.Equal(new ForecastParams(), cfg.ResolveParams());
    }

    [Fact]
    public void Params_overrides_apply_by_snake_case_name()
    {
        var o = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            """{"denial_working_share":0.4,"history_start":"2025-09-01","run_rate_weeks":6,"unknown_key":1}""")!;
        var p = new ForecastParams().With(o);

        Assert.Equal(0.4, p.DenialWorkingShare);
        Assert.Equal(new DateOnly(2025, 9, 1), p.HistoryStart);
        Assert.Equal(6, p.RunRateWeeks);
        Assert.Equal(13, p.HorizonWeeks);
        Assert.Equal(ForecastParams.Names.Count, p.ToDictionary().Count);
    }

    [Fact]
    public void Params_reject_fractional_week_counts()
    {
        var o = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"horizon_weeks":12.5}""")!;
        Assert.Throws<FormatException>(() => new ForecastParams().With(o));
    }

    [Theory]
    [InlineData("2026-10-02", 2026, 10, 2)]
    [InlineData("2026-10-02 00:00:00", 2026, 10, 2)]
    [InlineData("10/2/2026", 2026, 10, 2)]
    [InlineData("10/02/2026 12:00:00 AM", 2026, 10, 2)]
    public void Dates_parse_iso_and_us_style(string s, int y, int m, int d)
    {
        Assert.True(DateUtil.TryParse(s, out var v));
        Assert.Equal(new DateOnly(y, m, d), v);
    }

    [Theory]
    [InlineData("2026-13-01")]
    [InlineData("02/30/2026")]
    [InlineData("not a date")]
    [InlineData("   ")]
    public void Invalid_dates_are_rejected(string s) => Assert.False(DateUtil.TryParse(s, out _));

    [Fact]
    public void Blank_date_is_valid_null()
    {
        Assert.True(DateUtil.TryParse("", out var v));
        Assert.Null(v);
    }

    [Fact]
    public void AddMonths_clips_to_month_end() =>
        Assert.Equal(new DateOnly(2026, 2, 28), DateUtil.AddMonths(new DateOnly(2025, 11, 30), 3));

    [Fact]
    public void Median_matches_reference()
    {
        Assert.Null(DateUtil.Median([]));
        Assert.Equal(3, DateUtil.Median([5, 1, 3]));
        Assert.Equal(2.5, DateUtil.Median([4, 1, 3, 2]));
    }

    [Fact]
    public void FloorDiv_rounds_toward_negative_infinity()
    {
        Assert.Equal(-1, DateUtil.FloorDiv(-1, 7));
        Assert.Equal(2, DateUtil.FloorDiv(14, 7));
    }

    [Fact]
    public void Buckets_cover_weeks_0_to_600()
    {
        Assert.Equal(18, CashForecastConstants.Buckets.Count);
        Assert.Equal("53+", CashForecastConstants.BucketLabels[^1]);
        Assert.Equal("13-17", CashForecastConstants.BucketLabels[13]);
    }

    [Fact]
    public void Csv_reader_handles_quotes_bom_and_short_rows()
    {
        var rows = CsvTable.Parse("﻿a,b,c\r\n1,\"x, \"\"y\"\"\",3\r\n4,5\r\n\r\n");
        Assert.Equal(2, rows.Count);
        Assert.Equal("x, \"y\"", rows[0]["b"]);
        Assert.Null(rows[1]["c"]);
    }

    [Fact]
    public void Sample_claims_csv_has_all_rows()
    {
        var rows = CsvTable.ReadFile(Golden.Path("sample_claims.csv"));
        Assert.Equal(13_838, rows.Count);
        Assert.Equal("SL-000001", rows[0]["claim_id"]);
    }
}

internal static class Golden
{
    public static string Path(string file) => System.IO.Path.Combine(AppContext.BaseDirectory, "Golden", file);
}
