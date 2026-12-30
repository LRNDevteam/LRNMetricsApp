using System;
using System.Collections.Generic;
using LabMetricsDashboard.Services.CashForecast;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>The Cash Forecast reader adapts to the lab's columns (PNC has no PanelType).</summary>
public class CashForecastSourceSqlTests
{
    private static readonly HashSet<string> Pnc = new(StringComparer.OrdinalIgnoreCase)
    {
        "ClaimLevelData.Status", "ClaimLevelData.WriteOffReason", "ClaimLevelData.InsertedDateTime",
        "LineLevelData.Status", "LineLevelData.PaymentPostedDate", "LineLevelData.CheckDate",
    };

    [Fact]
    public void Missing_columns_read_as_null_and_present_ones_are_read()
    {
        var sql = SqlCashForecastSourceRepository.ClaimSql(Pnc);
        Assert.Contains("CAST(NULL AS nvarchar(1)) AS PanelType", sql);
        Assert.Contains("CAST(Status AS nvarchar(max)) AS Status", sql);
        Assert.Contains("CONVERT(nvarchar(30), InsertedDateTime, 23) AS InsertedDateTime", sql);
        Assert.Contains("ORDER  BY dbo.ClaimLevelData.InsertedDateTime DESC, RecordId DESC", sql);   // the real datetime, not the text alias

        var lines = SqlCashForecastSourceRepository.LineSql(Pnc);
        Assert.Contains("CONVERT(nvarchar(30), PaymentPostedDate, 23) AS PaymentPostedDate", lines);
        Assert.Contains("CAST(CheckDate AS nvarchar(max)) AS CheckDate", lines);   // group_panel_mode: line check date
    }

    [Fact]
    public void A_lab_with_none_of_the_optional_columns_still_reads()
    {
        var empty = new HashSet<string>();
        var sql = SqlCashForecastSourceRepository.ClaimSql(empty);
        foreach (var c in new[] { "PanelType", "Status", "WriteOffReason", "InsertedDateTime" })
            Assert.Contains($"CAST(NULL AS nvarchar(1)) AS {c}", sql);
        Assert.Contains("ORDER  BY RecordId DESC", sql);
        Assert.Contains("CAST(NULL AS nvarchar(1)) AS PaymentPostedDate", SqlCashForecastSourceRepository.LineSql(empty));
        Assert.Contains("CAST(NULL AS nvarchar(1)) AS CheckDate", SqlCashForecastSourceRepository.LineSql(empty));
    }
}
