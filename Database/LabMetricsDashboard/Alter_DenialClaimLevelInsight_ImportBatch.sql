/*
    dbo.DenialClaimLevelInsight - "Delete last import".
    Run against EACH LAB database (not LRNMaster).

    ImportBatchId                      the import that last wrote the row (NULL for rows imported
                                       before this change, copied rows and rows only edited by hand).
    dbo.DenialClaimLevelInsightImport  one row per workbook import: tab, week, mode, file, who, when,
                                       and UndoneOn/UndoneBy once it has been deleted again.

    The Denial Insight tab's "Delete last import" button deletes the rows of the newest import on the
    open tab that are still on that tab. Imports made before this change are not logged, so they
    cannot be undone from the page.

    Re-runnable. LabMetricsDashboard also creates these itself on first use, so this script is for
    deploying ahead of the app.
*/

SET NOCOUNT ON;
GO

IF OBJECT_ID('dbo.DenialClaimLevelInsight', 'U') IS NOT NULL
   AND COL_LENGTH('dbo.DenialClaimLevelInsight', 'ImportBatchId') IS NULL
BEGIN
    ALTER TABLE dbo.DenialClaimLevelInsight
        ADD ImportBatchId UNIQUEIDENTIFIER NULL;
    PRINT 'Added ImportBatchId.';
END
GO

IF OBJECT_ID('dbo.DenialClaimLevelInsight', 'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = 'IX_DenialClaimLevelInsight_ImportBatchId'
                     AND object_id = OBJECT_ID('dbo.DenialClaimLevelInsight'))
BEGIN
    CREATE INDEX IX_DenialClaimLevelInsight_ImportBatchId
        ON dbo.DenialClaimLevelInsight (ImportBatchId, Bucket)
        WHERE ImportBatchId IS NOT NULL;
    PRINT 'Created IX_DenialClaimLevelInsight_ImportBatchId.';
END
GO

IF OBJECT_ID('dbo.DenialClaimLevelInsightImport', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.DenialClaimLevelInsightImport
    (
        Id          BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_DenialClaimLevelInsightImport PRIMARY KEY,
        BatchId     UNIQUEIDENTIFIER NOT NULL,
        Bucket      NVARCHAR(20)     NOT NULL,
        WeekStart   DATE             NOT NULL,
        Mode        NVARCHAR(20)     NOT NULL,   -- replace | roll (Current), append | override (Previous)
        FileName    NVARCHAR(260)    NULL,
        [RowCount]  INT              NOT NULL,
        ImportedBy  NVARCHAR(200)    NULL,
        ImportedOn  DATETIME2(3)     NOT NULL,   -- UTC
        UndoneBy    NVARCHAR(200)    NULL,
        UndoneOn    DATETIME2(3)     NULL        -- UTC
    );

    CREATE INDEX IX_DenialClaimLevelInsightImport_Bucket_ImportedOn
        ON dbo.DenialClaimLevelInsightImport (Bucket, ImportedOn DESC);

    PRINT 'Created dbo.DenialClaimLevelInsightImport.';
END
GO
