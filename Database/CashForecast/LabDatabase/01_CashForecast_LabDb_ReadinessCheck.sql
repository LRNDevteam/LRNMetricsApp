-- Cash Forecast & Performance - lab database 01: readiness check. READ-ONLY: changes nothing.
-- Run on: the lab's own database (e.g. PNC), connected to it (no USE: the same script serves every lab).
--
-- The Cash Forecast only reads a lab database: dbo.ClaimLevelData, dbo.LineLevelData and, when the lab is on the
-- AR Workbench, dbo.ARWB_Claim (LabMetricsDashboard SqlCashForecastSourceRepository). It needs no table, view or
-- index of its own in the lab database. This script shows whether the columns it reads are there:
--   Required  the forecast cannot read the lab without them (the result says NOT READY).
--   Optional  read when present: PanelType (blank = map panels with test_category_map); Status, WriteOffReason
--             (write-offs; Status also drives work_status_rules); InsertedDateTime (the "ingested" lookback
--             date); line Status and PaymentPostedDate (line write-offs, most recent amount on a tie); line
--             CheckDate (group_panel_mode: payments checked by the as-of date; blank = the claim's CheckDate).
-- Then the counts the lab's config is built from: claim statuses, write-off statuses, AR Workbench queues.
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

DECLARE @cols TABLE (TableName SYSNAME, ColumnName SYSNAME, Need VARCHAR(10), UsedFor NVARCHAR(200));
INSERT INTO @cols VALUES
    ('ClaimLevelData', 'ClaimID',           'Required', N'claim key'),
    ('ClaimLevelData', 'PayerName',         'Required', N'payer, payer group'),
    ('ClaimLevelData', 'PayerName_Raw',     'Required', N'payer when PayerName is blank'),
    ('ClaimLevelData', 'PayerType',         'Required', N'payer_type_map'),
    ('ClaimLevelData', 'DateofService',     'Required', N'aging, lookback (dos)'),
    ('ClaimLevelData', 'FirstBilledDate',   'Required', N'billed / not billed'),
    ('ClaimLevelData', 'ClaimStatus',       'Required', N'status_map'),
    ('ClaimLevelData', 'InsurancePayment',  'Required', N'paid amount'),
    ('ClaimLevelData', 'CheckDate',         'Required', N'payment timing'),
    ('ClaimLevelData', 'Panelname',         'Required', N'panel, test_category_map'),
    ('ClaimLevelData', 'DenialCode',        'Required', N'denial_code_work_status'),
    ('ClaimLevelData', 'SalesRepname',      'Required', N'performance by sales rep'),
    ('ClaimLevelData', 'ClinicName',        'Required', N'performance by clinic'),
    ('ClaimLevelData', 'ReferringProvider', 'Required', N'performance by provider'),
    ('ClaimLevelData', 'RecordId',          'Required', N'latest row of a repeated ClaimID'),
    ('ClaimLevelData', 'PanelType',         'Optional', N'test category (blank = test_category_map)'),
    ('ClaimLevelData', 'InsertedDateTime',  'Optional', N'latest row; lookback (ingested)'),
    ('ClaimLevelData', 'Status',            'Optional', N'write_off_statuses'),
    ('ClaimLevelData', 'WriteOffReason',    'Optional', N'write-off reason shown'),
    ('LineLevelData',  'ClaimID',           'Required', N'claim key'),
    ('LineLevelData',  'CPTCode',           'Required', N'expected payment per CPT'),
    ('LineLevelData',  'Units',             'Required', N'expected payment per unit'),
    ('LineLevelData',  'InsurancePayment',  'Required', N'paid amounts (payment history)'),
    ('LineLevelData',  'ChargeAmount',      'Required', N'charges'),
    ('LineLevelData',  'Status',            'Optional', N'line write-offs'),
    ('LineLevelData',  'PaymentPostedDate', 'Optional', N'most recent amount on a tie'),
    ('LineLevelData',  'CheckDate',         'Optional', N'group_panel_mode: line check date');

SELECT c.Need, c.TableName, c.ColumnName,
       CASE WHEN COL_LENGTH(N'dbo.' + c.TableName, c.ColumnName) IS NULL THEN 'MISSING' ELSE 'ok' END AS Present,
       c.UsedFor
FROM @cols c
ORDER BY CASE WHEN COL_LENGTH(N'dbo.' + c.TableName, c.ColumnName) IS NULL THEN 0 ELSE 1 END, c.Need DESC, c.TableName, c.ColumnName;

DECLARE @missing INT = (SELECT COUNT(*) FROM @cols WHERE Need = 'Required' AND COL_LENGTH(N'dbo.' + TableName, ColumnName) IS NULL);
DECLARE @arwb BIT = CASE WHEN OBJECT_ID(N'dbo.ARWB_Claim', N'U') IS NOT NULL
                          AND COL_LENGTH(N'dbo.ARWB_Claim', N'ArQueueId') IS NOT NULL
                          AND COL_LENGTH(N'dbo.ARWB_Claim', N'ArSubQueueId') IS NOT NULL THEN 1 ELSE 0 END;
SELECT DB_NAME() AS LabDatabase,
       CASE WHEN @missing = 0 THEN 'READY' ELSE CONCAT('NOT READY: ', @missing, ' required column(s) missing') END AS Result,
       CASE WHEN @arwb = 1 THEN 'yes: work status from AR Workbench queues' ELSE 'no: work status from denial codes' END AS ArWorkbench;

IF @missing > 0 RETURN;

/* --------------------------------------------------- What the config is built from */
-- Dynamic SQL, so the script still compiles in a lab without the optional columns.
DECLARE @sql NVARCHAR(MAX) = N'
SELECT COUNT(*) AS Claims, COUNT(DISTINCT ClaimID) AS DistinctClaims,
       MIN(TRY_CONVERT(date, DateofService)) AS FirstDos, MAX(TRY_CONVERT(date, DateofService)) AS LastDos,
       SUM(CASE WHEN TRY_CONVERT(date, DateofService) IS NULL THEN 1 ELSE 0 END) AS UnreadableDos
FROM dbo.ClaimLevelData;

SELECT ClaimStatus AS [ClaimStatus (status_map)], COUNT(*) AS Claims
FROM dbo.ClaimLevelData GROUP BY ClaimStatus ORDER BY Claims DESC;

SELECT PayerType AS [PayerType (payer_type_map)], COUNT(*) AS Claims
FROM dbo.ClaimLevelData GROUP BY PayerType ORDER BY Claims DESC;

SELECT COUNT(*) AS Lines,
       SUM(CASE WHEN TRY_CONVERT(money, InsurancePayment) > 0 THEN 1 ELSE 0 END) AS PaidLines,
       SUM(CASE WHEN NULLIF(LTRIM(RTRIM(CPTCode)), '''') IS NULL THEN 1 ELSE 0 END) AS LinesWithoutCpt
FROM dbo.LineLevelData;';
EXEC sys.sp_executesql @sql;

IF COL_LENGTH(N'dbo.ClaimLevelData', N'Status') IS NOT NULL
BEGIN
    SET @sql = N'
SELECT Status AS [Status (write_off_statuses: pick the written-off ones)], COUNT(*) AS Claims'
        + CASE WHEN COL_LENGTH(N'dbo.ClaimLevelData', N'WriteOffReason') IS NOT NULL
               THEN N', SUM(CASE WHEN NULLIF(LTRIM(RTRIM(WriteOffReason)), '''') IS NULL THEN 1 ELSE 0 END) AS WithoutReason' ELSE N'' END + N'
FROM dbo.ClaimLevelData GROUP BY Status ORDER BY Claims DESC;';
    EXEC sys.sp_executesql @sql;
END

IF COL_LENGTH(N'dbo.LineLevelData', N'PaymentPostedDate') IS NOT NULL
    EXEC sys.sp_executesql N'
SELECT SUM(CASE WHEN TRY_CONVERT(money, InsurancePayment) > 0 THEN 1 ELSE 0 END) AS PaidLines,
       SUM(CASE WHEN TRY_CONVERT(money, InsurancePayment) > 0 AND TRY_CONVERT(date, PaymentPostedDate) IS NOT NULL THEN 1 ELSE 0 END) AS PaidLinesWithPostedDate
FROM dbo.LineLevelData;';

IF @arwb = 1
    EXEC sys.sp_executesql N'
SELECT N''ARWB:'' + COALESCE(ArSubQueueId, ArQueueId) AS [Queue (work_status_map)], COUNT(*) AS Claims
FROM dbo.ARWB_Claim
WHERE COALESCE(ArSubQueueId, ArQueueId) IS NOT NULL
GROUP BY COALESCE(ArSubQueueId, ArQueueId)
ORDER BY Claims DESC;';
