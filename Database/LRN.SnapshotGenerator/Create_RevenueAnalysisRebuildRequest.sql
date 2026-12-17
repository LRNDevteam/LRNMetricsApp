/*
    LRNMaster: admin requests to rebuild one week's Revenue Analysis dashboard (LRN Metrics → Revenue Analysis →
    Rebuild). LRN.SnapshotGenerator picks a Pending row up on its next poll (RevenueAnalysisWeekly:PollMinutes).

    RegenerateInsights: 0 - build the page again and keep the week's stored AI Key Insights (no AI calls). The stored
                            insights are checked again against the rebuilt page; a page whose figures no longer
                            match shows its own insights.
                        1 - build the page again with new AI calls (the weekly token budget applies).
    Status: Pending  - waiting for the service (Attempts counts the tries so far)
            Done     - rebuilt; Message gives the AI insights outcome
            Skipped  - not rebuilt (lab switched off, week replaced by a newer run or no longer in the index)
            Failed   - the rebuild failed RevenueAnalysisWeekly:MaxAttempts times; the old page stays
    Message never holds figures, names or model text.

    A week has at most one Pending row: a second request updates it. Safe to run again.
*/
IF OBJECT_ID(N'dbo.RevenueAnalysisRebuildRequest', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.RevenueAnalysisRebuildRequest
    (
        RequestId           bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_RevenueAnalysisRebuildRequest PRIMARY KEY,
        SnapshotRunId       bigint          NOT NULL,      -- dbo.ReportSnapshotRun: the week's run
        LabId               int             NULL,
        LabName             nvarchar(100)   NOT NULL,
        RegenerateInsights  bit             NOT NULL CONSTRAINT DF_RevenueAnalysisRebuildRequest_Regenerate DEFAULT (0),
        RequestedBy         nvarchar(256)   NOT NULL,
        RequestedOn         datetime2(3)    NOT NULL CONSTRAINT DF_RevenueAnalysisRebuildRequest_RequestedOn DEFAULT (SYSUTCDATETIME()),
        Status              varchar(20)     NOT NULL CONSTRAINT DF_RevenueAnalysisRebuildRequest_Status DEFAULT ('Pending'),
        Attempts            int             NOT NULL CONSTRAINT DF_RevenueAnalysisRebuildRequest_Attempts DEFAULT (0),
        CompletedOn         datetime2(3)    NULL,
        Message             nvarchar(1000)  NULL
    );
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_RevenueAnalysisRebuildRequest_Pending' AND object_id = OBJECT_ID(N'dbo.RevenueAnalysisRebuildRequest'))
    CREATE UNIQUE INDEX UX_RevenueAnalysisRebuildRequest_Pending
        ON dbo.RevenueAnalysisRebuildRequest (SnapshotRunId) WHERE Status = 'Pending';
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_RevenueAnalysisRebuildRequest_Run' AND object_id = OBJECT_ID(N'dbo.RevenueAnalysisRebuildRequest'))
    CREATE INDEX IX_RevenueAnalysisRebuildRequest_Run
        ON dbo.RevenueAnalysisRebuildRequest (SnapshotRunId, RequestId) INCLUDE (Status, RegenerateInsights);
GO
