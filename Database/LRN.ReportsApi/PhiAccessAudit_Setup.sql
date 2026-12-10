/*
    dbo.PhiAccessAudit - LRN.ReportsApi PHI access audit (HIPAA checklist API-07 / CC-17,
    45 CFR 164.312(b) audit controls).

    Run in: LRNMaster (the database ConnectionStrings:DefaultConnection points to).
    Safe to run more than once.

    One row per request to a PHI route of LRN.ReportsApi (Denial Workflow, Denial Dashboard,
    AR Workbench, Analytics, Report Board), written by Security/PhiAccessAudit.cs:
    who (user / API client, roles), which lab(s), which endpoint and record ids, the outcome
    (Allowed / Denied / Rejected / Error), when, and from which IP. Identifiers only: no names,
    search text or row values.

    Append-only: a trigger refuses UPDATE and DELETE, including from the application login.
    Retention: 6 years (HIPAA documentation retention, 45 CFR 164.316(b)(2)). Purging rows older
    than that is a DBA task: disable TR_PhiAccessAudit_AppendOnly, delete, re-enable, and record it.
*/
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.PhiAccessAudit', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PhiAccessAudit
    (
        AuditId        bigint IDENTITY(1,1) NOT NULL,
        OccurredUtc    datetime2(3)   NOT NULL,
        UserName       nvarchar(256)  NOT NULL,
        UserId         nvarchar(100)  NULL,
        ClientType     nvarchar(50)   NULL,
        Roles          nvarchar(400)  NULL,
        LabIds         nvarchar(200)  NULL,
        HttpMethod     varchar(10)    NOT NULL,
        Endpoint       nvarchar(400)  NOT NULL,
        RequestPath    nvarchar(1000) NOT NULL,
        RecordIds      nvarchar(1000) NULL,
        StatusCode     int            NOT NULL,
        Outcome        varchar(20)    NOT NULL,
        ClientIp       varchar(64)    NULL,
        CorrelationId  varchar(100)   NULL,
        DurationMs     int            NULL,
        InsertedUtc    datetime2(3)   NOT NULL CONSTRAINT DF_PhiAccessAudit_InsertedUtc DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_PhiAccessAudit PRIMARY KEY CLUSTERED (AuditId)
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PhiAccessAudit_OccurredUtc' AND object_id = OBJECT_ID(N'dbo.PhiAccessAudit'))
    CREATE NONCLUSTERED INDEX IX_PhiAccessAudit_OccurredUtc ON dbo.PhiAccessAudit (OccurredUtc) INCLUDE (UserName, LabIds, Outcome);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PhiAccessAudit_User' AND object_id = OBJECT_ID(N'dbo.PhiAccessAudit'))
    CREATE NONCLUSTERED INDEX IX_PhiAccessAudit_User ON dbo.PhiAccessAudit (UserName, OccurredUtc);
GO

CREATE OR ALTER TRIGGER dbo.TR_PhiAccessAudit_AppendOnly
ON dbo.PhiAccessAudit
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 51000, N'dbo.PhiAccessAudit is append-only. Rows cannot be updated or deleted (HIPAA audit trail).', 1;
END
GO

/* Example review query: who opened lab 13's claim data in the last 7 days.
SELECT OccurredUtc, UserName, ClientType, HttpMethod, Endpoint, RecordIds, Outcome, ClientIp
FROM dbo.PhiAccessAudit
WHERE OccurredUtc >= DATEADD(DAY, -7, SYSUTCDATETIME())
  AND (',' + LabIds + ',') LIKE '%,13,%'
ORDER BY OccurredUtc DESC;
*/
