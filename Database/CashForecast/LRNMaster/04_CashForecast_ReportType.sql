-- Cash Forecast & Performance - LRNMaster 04: register the weekly report in dbo.ReportTypeMaster (plan Part 13).
-- Run on: LRNMaster, after 03.
--
-- LRN.SnapshotGenerator's weekly Cash Forecast workbook writes one dbo.ReportsWorkflowTracker row per lab + RunId,
-- ReportName 'Cash Forecast' (CashForecastWeekly:TrackerReportName): Success / Failed, RowCount = claims in the
-- forecast, Remarks = the week's as-of, expected total and back-test (aggregates only).
-- dbo.usp_ReportsWorkflowTracker_Upsert rejects a name that is not active here, so run this before switching
-- CashForecastWeekly:Enabled on, or every tracker write is logged as a warning (the workbooks themselves are not affected).
-- Once the row exists, the Report Board shows a "Cash Forecast" column, and its cells link to the Cash Forecast page
-- (ReportCatalog: "Cash Forecast", shown for labs with EnableCashForecast).
--
-- ReportTypeId is IDENTITY and never supplied; DisplayOrder goes after the existing rows.
-- Idempotent - safe to re-run. Re-running also reactivates the row if it was set IsActive = 0.
USE LRNMaster;
GO

DECLARE @Name VARCHAR(200) = 'Cash Forecast';

INSERT INTO dbo.ReportTypeMaster (ReportTypeName, IsActive, CreatedOn, DisplayOrder)
SELECT @Name, 1, SYSDATETIME(), ISNULL((SELECT MAX(DisplayOrder) FROM dbo.ReportTypeMaster), 0) + 1
WHERE NOT EXISTS (SELECT 1 FROM dbo.ReportTypeMaster WHERE ReportTypeName = @Name);
PRINT CONCAT(@@ROWCOUNT, ' report type(s) inserted');

UPDATE dbo.ReportTypeMaster SET IsActive = 1 WHERE ReportTypeName = @Name AND IsActive = 0;
PRINT CONCAT(@@ROWCOUNT, ' report type(s) reactivated');
GO

/* --------------------------------------------------------------------- Verify */
SELECT ReportTypeId, ReportTypeName, IsActive, DisplayOrder
FROM   dbo.ReportTypeMaster
WHERE  ReportTypeName = 'Cash Forecast';
GO
