/*
    LRNMaster: the AI calls of the weekly Revenue Analysis Key Insights (LRN.SnapshotGenerator), one row per call.
    Used for the weekly token budget and failure alerts. ErrorText holds failure kinds and counts only
    (for example "figures:2, blocker_id:1" or "Http 429"), never figures, names or model text.

    Status: ok       - the answer passed the checks and is published
            retry    - it failed the checks; the page was asked again with the problems listed
            fallback - it failed the checks on the last try; the page shows its own (rule-based) insights
            error    - the call failed (HTTP, timeout, refusal, cut off)
            skipped  - not called (for example the account summary when no page passed)
    PageId: overview, trends, payer, service, cpt, provider_clinic, provider_referring, claimstatus, denial,
            or account_summary.

    Safe to run again.
*/
IF OBJECT_ID(N'dbo.RevenueInsightRun', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.RevenueInsightRun
    (
        Id                  bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_RevenueInsightRun PRIMARY KEY,
        SnapshotRunId       bigint          NULL,      -- dbo.ReportSnapshotRun; NULL for a run outside the service
        LabName             nvarchar(100)   NOT NULL,
        WeekFolder          nvarchar(100)   NOT NULL,
        PageId              varchar(40)     NOT NULL,
        Attempt             int             NOT NULL,
        Status              varchar(20)     NOT NULL,
        Model               nvarchar(100)   NOT NULL,
        PromptVersion       varchar(40)     NOT NULL,
        PromptTokens        int             NOT NULL CONSTRAINT DF_RevenueInsightRun_PromptTokens DEFAULT (0),
        CachedPromptTokens  int             NOT NULL CONSTRAINT DF_RevenueInsightRun_CachedPromptTokens DEFAULT (0),
        CompletionTokens    int             NOT NULL CONSTRAINT DF_RevenueInsightRun_CompletionTokens DEFAULT (0),
        ReasoningTokens     int             NOT NULL CONSTRAINT DF_RevenueInsightRun_ReasoningTokens DEFAULT (0),
        DurationMs          bigint          NOT NULL CONSTRAINT DF_RevenueInsightRun_DurationMs DEFAULT (0),
        ErrorText           nvarchar(1000)  NULL,
        CreatedOn           datetime2(3)    NOT NULL CONSTRAINT DF_RevenueInsightRun_CreatedOn DEFAULT (SYSUTCDATETIME())
    );
END;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_RevenueInsightRun_CreatedOn' AND object_id = OBJECT_ID(N'dbo.RevenueInsightRun'))
    CREATE INDEX IX_RevenueInsightRun_CreatedOn ON dbo.RevenueInsightRun (CreatedOn) INCLUDE (PromptTokens, CompletionTokens, Status);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_RevenueInsightRun_SnapshotRunId' AND object_id = OBJECT_ID(N'dbo.RevenueInsightRun'))
    CREATE INDEX IX_RevenueInsightRun_SnapshotRunId ON dbo.RevenueInsightRun (SnapshotRunId, PageId);
GO
