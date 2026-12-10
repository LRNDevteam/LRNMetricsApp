/* ============================================================================================
   AR Workbench - VERIFY every lab database on this server / managed instance   (read-only)

   Run in:  any database on the instance (e.g. master or LRNMaster). Changes nothing.
   Checks, per lab database (every ONLINE database that has dbo.ClaimLevelData, or @OnlyDatabases):
     Objects     every ARWB table, function, procedure, view and trigger of 2_RUN_IN_EACH_LAB_DB
     MasterData  every row the sync depends on, by key, from script 03:
                   ARWB_WorkflowTemplate      -> FK_ARWB_Claim_WorkflowTemplate on sync when missing
                   ARWB_ArQueue               -> FK_ARWB_Claim_ArQueue / ArSubQueue on sync when missing
                   ARWB_DenialCategoryTemplate, ARWB_WorkflowTemplateStage, ARWB_AppSetting,
                   ARWB_MasterListItem, ARWB_DenialCategoryAction, ARWB_TflThreshold
     Integrity   ARWB_Claim rows whose template / queue key has no master row; disabled or
                 untrusted ARWB foreign keys
     Version     ARWB_usp_LoadClaimsFromSource is the current build (has the 51005 pre-flight check)
     Columns     (only with @ReferenceDb) ARWB columns that exist in the reference lab but not here

   Fix for any FAIL: run 2_RUN_IN_EACH_LAB_DB_ARWB_Setup.sql in that database (idempotent, keeps
   data and Master File Maintenance edits), then run this script again.
   ============================================================================================ */
SET NOCOUNT ON;

DECLARE @OnlyDatabases nvarchar(max) = NULL;   -- e.g. N'PNC,InHealthDTRLRN'. NULL = every database with dbo.ClaimLevelData
DECLARE @ReferenceDb   sysname       = NULL;   -- a lab database known to be correct, for the column comparison. NULL = skip

IF OBJECT_ID(N'tempdb..#r')        IS NOT NULL DROP TABLE #r;
IF OBJECT_ID(N'tempdb..#expected') IS NOT NULL DROP TABLE #expected;
IF OBJECT_ID(N'tempdb..#seed')     IS NOT NULL DROP TABLE #seed;
IF OBJECT_ID(N'tempdb..#checks')   IS NOT NULL DROP TABLE #checks;
IF OBJECT_ID(N'tempdb..#dbs')      IS NOT NULL DROP TABLE #dbs;
IF OBJECT_ID(N'tempdb..#refcols')  IS NOT NULL DROP TABLE #refcols;

CREATE TABLE #r (DbName sysname NOT NULL, CheckGroup varchar(20) NOT NULL, CheckName nvarchar(300) NOT NULL, Ok bit NOT NULL, Detail nvarchar(4000) NULL);

/* ---------- Objects created by 2_RUN_IN_EACH_LAB_DB_ARWB_Setup.sql ------------------------- */
CREATE TABLE #expected (ObjName sysname NOT NULL, ObjKind varchar(10) NOT NULL);
INSERT INTO #expected (ObjName, ObjKind) VALUES
 ('ARWB_AgentRequest','TABLE'),('ARWB_AppSetting','TABLE'),('ARWB_ArQueue','TABLE'),('ARWB_AssignmentBatch','TABLE'),
 ('ARWB_AssignmentBatchClaim','TABLE'),('ARWB_CipCase','TABLE'),('ARWB_CipCaseHistory','TABLE'),('ARWB_CipCaseLegacyMap','TABLE'),
 ('ARWB_Claim','TABLE'),('ARWB_ClaimActivity','TABLE'),('ARWB_ClaimDeniedCpt','TABLE'),('ARWB_ClaimFinancialHistory','TABLE'),
 ('ARWB_ClaimFollowUp','TABLE'),('ARWB_ClaimLine','TABLE'),('ARWB_ClaimLineDenial','TABLE'),('ARWB_ClaimQaReview','TABLE'),
 ('ARWB_CptFeeSchedule','TABLE'),('ARWB_DenialCategoryAction','TABLE'),('ARWB_DenialCategoryTemplate','TABLE'),
 ('ARWB_DenialCodeCategoryMap','TABLE'),('ARWB_DenialCodeRank','TABLE'),('ARWB_DenialInsight','TABLE'),('ARWB_DenialInsightClaim','TABLE'),
 ('ARWB_Document','TABLE'),('ARWB_DocumentAccessLog','TABLE'),('ARWB_FixResolutionByStatus','TABLE'),('ARWB_MasterListItem','TABLE'),
 ('ARWB_Notification','TABLE'),('ARWB_QueueSnapshot','TABLE'),('ARWB_RefreshRun','TABLE'),('ARWB_ReportingDenialMaster','TABLE'),
 ('ARWB_SavedView','TABLE'),('ARWB_StatusVerification','TABLE'),('ARWB_TflThreshold','TABLE'),('ARWB_WorkflowTemplate','TABLE'),
 ('ARWB_WorkflowTemplateStage','TABLE'),
 ('ARWB_tvf_CleanText','FUNCTION'),('ARWB_tvf_NormalizeDenialCode','FUNCTION'),('ARWB_tvf_ParseDate','FUNCTION'),('ARWB_tvf_ParseKeyList','FUNCTION'),
 ('ARWB_tvf_ParseMoney','FUNCTION'),('ARWB_tvf_Setting','FUNCTION'),('ARWB_tvf_SplitDenialCodes','FUNCTION'),
 ('ARWB_usp_BuildDenialInsights','PROCEDURE'),('ARWB_usp_ConvertLegacyEscalations','PROCEDURE'),('ARWB_usp_LoadClaimsFromSource','PROCEDURE'),
 ('ARWB_usp_MarkAdjustmentsPosted','PROCEDURE'),('ARWB_usp_PriceClaimLines','PROCEDURE'),('ARWB_usp_ProcessAutoAdjustments','PROCEDURE'),
 ('ARWB_usp_RecalculateClaimState','PROCEDURE'),('ARWB_usp_SnapshotQueues','PROCEDURE'),
 ('ARWB_vw_ClaimLineDetail','VIEW'),('ARWB_vw_ClaimWorklist','VIEW'),('ARWB_vw_DenialInsight','VIEW'),
 ('TR_ARWB_DocumentAccessLog_AppendOnly','TRIGGER');

/* ---------- Seed keys from 03_ARWB_MasterData_Seed.sql that the sync and the app rely on ---- */
CREATE TABLE #seed (TableName sysname NOT NULL, KeyCol sysname NOT NULL, KeyVal nvarchar(200) NOT NULL, WhyCritical nvarchar(200) NULL);
INSERT INTO #seed (TableName, KeyCol, KeyVal, WhyCritical)
SELECT 'ARWB_WorkflowTemplate', 'TemplateKey', v, N'FK_ARWB_Claim_WorkflowTemplate fails on sync'
FROM (VALUES ('doc_required'),('non_responded'),('coding_edit'),('partial_payment'),('denied')) x (v)
UNION ALL
SELECT 'ARWB_ArQueue', 'QueueId', v, N'FK_ARWB_Claim_ArQueue / ArSubQueue fails on sync'
FROM (VALUES ('submittedqa'),('statusverify'),('qarejected'),('autoadj'),('cipresponse'),('escalation'),('refollowup'),('denied'),
             ('partial'),('partialadj'),('nonresponded'),('unbilled'),('patientar'),('completed'),('closed'),
             ('autoadj_system'),('autoadj_writeoff'),('refollowup_unresolved'),('refollowup_newdenials'),('denied_collectible'),
             ('denied_noncollectible'),('partial_collectible'),('partial_noncollectible'),('partialadj_collectible'),
             ('nonresponded_collectible'),('closed_paid'),('closed_adjusted')) x (v)
UNION ALL
SELECT 'ARWB_DenialCategoryTemplate', 'DenialCategory', v, NULL
FROM (VALUES (N'Additional Documentation Required'),(N'Coding-Related Denials'),(N'Partially Paid Claims'),(N'Unresponsive Payers'),
             (N'Medical Necessity'),(N'Eligibility Issues'),(N'Authorization Required'),(N'Timely Filing'),(N'Duplicate Claims'),
             (N'Payer Processing Issues'),(N'Other')) x (v)
UNION ALL
SELECT 'ARWB_DenialCategoryAction', 'DenialCategory', v, NULL
FROM (VALUES (N'Additional Documentation Required'),(N'Coding-Related Denials'),(N'Partially Paid Claims'),(N'Unresponsive Payers'),
             (N'Medical Necessity'),(N'Eligibility Issues'),(N'Authorization Required'),(N'Timely Filing'),(N'Duplicate Claims'),
             (N'Payer Processing Issues'),(N'Other')) x (v)
UNION ALL
SELECT 'ARWB_AppSetting', 'SettingKey', v, NULL
FROM (VALUES ('BalanceEpsilon'),('UntouchedDays'),('RefollowupDays'),('NextFollowUpDefaultDays'),('TflDefaultDays'),('TflRiskWindowDays'),
             ('PriorityHighAmount'),('PriorityMediumAmount'),('AgingBasis'),('PrimaryDenialSource'),('PrimaryDenialFallbackToLine'),
             ('AutoAdjustIncludesNonCollectible'),('AttachmentMaxBytes'),('AttachmentMaxFiles'),('AttachmentAllowedTypes'),
             ('DocumentBlobContainer'),('InsightWeeksShown'),('QueueSnapshotRetentionDays'),('SlaFirstFollowUpDays'),
             ('SlaFollowUpGraceDays'),('SlaQaDecisionDays'),('SlaCipApprovalDays'),('SlaClientResponseDays'),
             ('SlaCipResponseReviewDays'),('SlaTargetsConfirmed')) x (v)
UNION ALL
SELECT 'ARWB_TflThreshold', 'FinancialClass', v, NULL
FROM (VALUES (N'Commercial'),(N'CC - COMMERCIAL'),(N'Medicare'),(N'MC - MEDICARE'),(N'Medicaid'),(N'MD - MEDICAID'),(N'Self Pay'),(N'SP - SELF PAY')) x (v);

/* ---------- Lab databases ------------------------------------------------------------------ */
CREATE TABLE #dbs (DbName sysname NOT NULL PRIMARY KEY);
DECLARE @db sysname, @sql nvarchar(max), @has bit;

DECLARE cdb CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM sys.databases
    WHERE state_desc = 'ONLINE' AND database_id > 4
      AND (@OnlyDatabases IS NULL
           OR CHARINDEX(N',' + name + N',', N',' + REPLACE(@OnlyDatabases, N' ', N'') + N',') > 0)
    ORDER BY name;
OPEN cdb;
FETCH NEXT FROM cdb INTO @db;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @has = 0;
    BEGIN TRY
        SET @sql = N'SELECT @has = CASE WHEN OBJECT_ID(N''dbo.ClaimLevelData'', N''U'') IS NULL THEN 0 ELSE 1 END;';
        DECLARE @exec nvarchar(400) = QUOTENAME(@db) + N'.sys.sp_executesql';
        EXEC @exec @sql, N'@has bit OUTPUT', @has = @has OUTPUT;
    END TRY
    BEGIN CATCH
        INSERT INTO #r VALUES (@db, 'Access', N'Cannot open database', 0, ERROR_MESSAGE());
    END CATCH;
    IF @has = 1 INSERT INTO #dbs VALUES (@db);
    FETCH NEXT FROM cdb INTO @db;
END
CLOSE cdb; DEALLOCATE cdb;

/* ---------- Reference columns (optional) --------------------------------------------------- */
CREATE TABLE #refcols (TableName sysname NOT NULL, ColName sysname NOT NULL, TypeName sysname NOT NULL, MaxLen smallint NOT NULL);
IF @ReferenceDb IS NOT NULL
BEGIN
    SET @sql = N'INSERT INTO #refcols SELECT t.name, c.name, ty.name, c.max_length
FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE t.schema_id = SCHEMA_ID(N''dbo'') AND t.name LIKE N''ARWB[_]%'';';
    DECLARE @refexec nvarchar(400) = QUOTENAME(@ReferenceDb) + N'.sys.sp_executesql';
    EXEC @refexec @sql;
END

/* ---------- Checks: each runs on its own so one broken object does not hide the rest ------- */
CREATE TABLE #checks (Seq int NOT NULL PRIMARY KEY, Name nvarchar(100) NOT NULL, Body nvarchar(max) NOT NULL);

INSERT INTO #checks VALUES (1, N'Objects', N'
INSERT INTO #r (DbName, CheckGroup, CheckName, Ok, Detail)
SELECT @db, ''Objects'', e.ObjKind + N'' dbo.'' + e.ObjName, 0, N''Missing''
FROM #expected e
WHERE NOT EXISTS (SELECT 1 FROM sys.objects o
                  WHERE o.schema_id = SCHEMA_ID(N''dbo'') AND o.name = e.ObjName COLLATE DATABASE_DEFAULT
                    AND ((e.ObjKind = ''TABLE'' AND o.type = ''U'') OR (e.ObjKind = ''PROCEDURE'' AND o.type = ''P'')
                      OR (e.ObjKind = ''VIEW'' AND o.type = ''V'') OR (e.ObjKind = ''TRIGGER'' AND o.type = ''TR'')
                      OR (e.ObjKind = ''FUNCTION'' AND o.type IN (''FN'', ''IF'', ''TF''))));
IF @@ROWCOUNT = 0
    INSERT INTO #r VALUES (@db, ''Objects'', N''All '' + CONVERT(nvarchar(10), (SELECT COUNT(*) FROM #expected)) + N'' ARWB objects present'', 1, NULL);');

-- Seed keys: one dynamic statement per table, built from #seed.
INSERT INTO #checks (Seq, Name, Body)
SELECT 100 + ROW_NUMBER() OVER (ORDER BY s.TableName), N'Seed ' + s.TableName, N'
IF OBJECT_ID(N''dbo.' + s.TableName + N''', N''U'') IS NULL
    INSERT INTO #r VALUES (@db, ''MasterData'', N''' + s.TableName + N''', 0, N''Table missing'');
ELSE
BEGIN
    DECLARE @missing nvarchar(4000), @n int, @total int;
    SELECT @n = COUNT(*), @missing = LEFT(STRING_AGG(CONVERT(nvarchar(max), k.KeyVal), N'', ''), 3500)
    FROM #seed k
    WHERE k.TableName = N''' + s.TableName + N'''
      AND NOT EXISTS (SELECT 1 FROM dbo.' + QUOTENAME(s.TableName) + N' t WHERE t.' + QUOTENAME(s.KeyCol) + N' = k.KeyVal COLLATE DATABASE_DEFAULT);
    SELECT @total = COUNT(*) FROM #seed WHERE TableName = N''' + s.TableName + N''';
    INSERT INTO #r VALUES (@db, ''MasterData'', N''' + s.TableName + N' ('' + CONVERT(nvarchar(10), @total - @n) + N''/'' + CONVERT(nvarchar(10), @total) + N'' seed rows)'',
        CASE WHEN @n = 0 THEN 1 ELSE 0 END,
        CASE WHEN @n = 0 THEN NULL ELSE N''Missing: '' + @missing' + ISNULL(N' + N''  ->  ' + MAX(s.WhyCritical) + N'''', N'') + N' END);
END'
FROM #seed s
GROUP BY s.TableName, s.KeyCol;

INSERT INTO #checks VALUES (200, N'Seed counts', N'
DECLARE @t sysname, @min int, @n int, @q nvarchar(400);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT t, m FROM (VALUES (N''ARWB_WorkflowTemplateStage'', 42), (N''ARWB_MasterListItem'', 100), (N''ARWB_FixResolutionByStatus'', 25),
                             (N''ARWB_DenialCodeCategoryMap'', 1)) v (t, m);
OPEN c; FETCH NEXT FROM c INTO @t, @min;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF OBJECT_ID(N''dbo.'' + @t, N''U'') IS NULL
        INSERT INTO #r VALUES (@db, ''MasterData'', @t, 0, N''Table missing'');
    ELSE
    BEGIN
        SET @q = N''SELECT @n = COUNT(*) FROM dbo.'' + QUOTENAME(@t) + N'';'';
        EXEC sys.sp_executesql @q, N''@n int OUTPUT'', @n = @n OUTPUT;
        INSERT INTO #r VALUES (@db, ''MasterData'', @t + N'' ('' + CONVERT(nvarchar(10), @n) + N'' rows, seed has '' + CONVERT(nvarchar(10), @min) + N'')'',
            CASE WHEN @n >= @min THEN 1 ELSE 0 END, CASE WHEN @n >= @min THEN NULL ELSE N''Fewer rows than the seed'' END);
    END
    FETCH NEXT FROM c INTO @t, @min;
END
CLOSE c; DEALLOCATE c;');

INSERT INTO #checks VALUES (300, N'Orphan claim keys', N'
IF OBJECT_ID(N''dbo.ARWB_Claim'', N''U'') IS NOT NULL AND OBJECT_ID(N''dbo.ARWB_WorkflowTemplate'', N''U'') IS NOT NULL AND OBJECT_ID(N''dbo.ARWB_ArQueue'', N''U'') IS NOT NULL
BEGIN
    DECLARE @o1 int = (SELECT COUNT(*) FROM dbo.ARWB_Claim c WHERE c.WorkflowTemplateKey IS NOT NULL
                       AND NOT EXISTS (SELECT 1 FROM dbo.ARWB_WorkflowTemplate t WHERE t.TemplateKey = c.WorkflowTemplateKey));
    DECLARE @o2 int = (SELECT COUNT(*) FROM dbo.ARWB_Claim c
                       WHERE (c.ArQueueId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.ARWB_ArQueue q WHERE q.QueueId = c.ArQueueId))
                          OR (c.ArSubQueueId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.ARWB_ArQueue q WHERE q.QueueId = c.ArSubQueueId)));
    DECLARE @claims int = (SELECT COUNT(*) FROM dbo.ARWB_Claim);
    INSERT INTO #r VALUES (@db, ''Integrity'', N''ARWB_Claim keys without a master row ('' + CONVERT(nvarchar(20), @claims) + N'' claims loaded)'',
        CASE WHEN @o1 + @o2 = 0 THEN 1 ELSE 0 END,
        CASE WHEN @o1 + @o2 = 0 THEN NULL ELSE CONVERT(nvarchar(20), @o1) + N'' template, '' + CONVERT(nvarchar(20), @o2) + N'' queue (loaded with FKs off?)'' END);
END');

INSERT INTO #checks VALUES (310, N'Foreign keys', N'
INSERT INTO #r (DbName, CheckGroup, CheckName, Ok, Detail)
SELECT @db, ''Integrity'', N''FK '' + fk.name, 0,
       CASE WHEN fk.is_disabled = 1 THEN N''Disabled'' ELSE N''Not trusted (created / re-enabled WITH NOCHECK)'' END
FROM sys.foreign_keys fk
WHERE OBJECT_NAME(fk.parent_object_id) LIKE N''ARWB[_]%'' AND (fk.is_disabled = 1 OR fk.is_not_trusted = 1);
INSERT INTO #r (DbName, CheckGroup, CheckName, Ok, Detail)
SELECT @db, ''Integrity'', N''ARWB foreign keys ('' + CONVERT(nvarchar(10), COUNT(*)) + N'') enabled and trusted'', 1, NULL
FROM sys.foreign_keys fk
WHERE OBJECT_NAME(fk.parent_object_id) LIKE N''ARWB[_]%''
HAVING SUM(CASE WHEN fk.is_disabled = 1 OR fk.is_not_trusted = 1 THEN 1 ELSE 0 END) = 0;');

INSERT INTO #checks VALUES (400, N'Procedure version', N'
INSERT INTO #r VALUES (@db, ''Version'', N''ARWB_usp_LoadClaimsFromSource is the current build'',
    CASE WHEN OBJECT_DEFINITION(OBJECT_ID(N''dbo.ARWB_usp_LoadClaimsFromSource'')) LIKE N''%51005%'' THEN 1 ELSE 0 END,
    CASE WHEN OBJECT_DEFINITION(OBJECT_ID(N''dbo.ARWB_usp_LoadClaimsFromSource'')) LIKE N''%51005%'' THEN NULL ELSE N''Older or missing procedure'' END);');

IF @ReferenceDb IS NOT NULL
    INSERT INTO #checks VALUES (500, N'Columns vs reference', N'
INSERT INTO #r (DbName, CheckGroup, CheckName, Ok, Detail)
SELECT @db, ''Columns'', N''dbo.'' + rc.TableName + N''.'' + rc.ColName, 0,
       CASE WHEN c.name IS NULL THEN N''Missing column'' ELSE N''Type '' + ty.name + N''('' + CONVERT(nvarchar(10), c.max_length) + N''), reference '' + rc.TypeName + N''('' + CONVERT(nvarchar(10), rc.MaxLen) + N'')'' END
FROM #refcols rc
LEFT JOIN sys.columns c ON c.object_id = OBJECT_ID(N''dbo.'' + QUOTENAME(rc.TableName)) AND c.name = rc.ColName COLLATE DATABASE_DEFAULT
LEFT JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE OBJECT_ID(N''dbo.'' + QUOTENAME(rc.TableName)) IS NOT NULL
  AND (c.name IS NULL OR ty.name <> rc.TypeName COLLATE DATABASE_DEFAULT OR c.max_length <> rc.MaxLen);
IF @@ROWCOUNT = 0
    INSERT INTO #r VALUES (@db, ''Columns'', N''ARWB columns match '' + @ref, 1, NULL);');

/* ---------- Run every check in every lab database ------------------------------------------ */
DECLARE @name nvarchar(100), @body nvarchar(max), @dbexec nvarchar(400);
DECLARE cdb2 CURSOR LOCAL FAST_FORWARD FOR SELECT DbName FROM #dbs ORDER BY DbName;
OPEN cdb2;
FETCH NEXT FROM cdb2 INTO @db;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @dbexec = QUOTENAME(@db) + N'.sys.sp_executesql';
    DECLARE cchk CURSOR LOCAL FAST_FORWARD FOR SELECT Name, Body FROM #checks ORDER BY Seq;
    OPEN cchk;
    FETCH NEXT FROM cchk INTO @name, @body;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        BEGIN TRY
            EXEC @dbexec @body, N'@db sysname, @ref sysname', @db = @db, @ref = @ReferenceDb;
        END TRY
        BEGIN CATCH
            INSERT INTO #r VALUES (@db, 'Error', @name, 0, ERROR_MESSAGE());
        END CATCH;
        FETCH NEXT FROM cchk INTO @name, @body;
    END
    CLOSE cchk; DEALLOCATE cchk;
    FETCH NEXT FROM cdb2 INTO @db;
END
CLOSE cdb2; DEALLOCATE cdb2;

/* ---------- Results ------------------------------------------------------------------------ */
-- 1. One line per lab database
SELECT d.DbName,
       CASE WHEN SUM(CASE WHEN r.Ok = 0 THEN 1 ELSE 0 END) = 0 THEN 'PASS' ELSE 'FAIL - run 2_RUN_IN_EACH_LAB_DB_ARWB_Setup.sql here' END AS Result,
       SUM(CASE WHEN r.Ok = 0 THEN 1 ELSE 0 END) AS FailedChecks,
       SUM(CASE WHEN r.Ok = 0 AND r.CheckGroup = 'Objects'    THEN 1 ELSE 0 END) AS MissingObjects,
       SUM(CASE WHEN r.Ok = 0 AND r.CheckGroup = 'MasterData' THEN 1 ELSE 0 END) AS MasterDataGaps,
       SUM(CASE WHEN r.Ok = 0 AND r.CheckGroup = 'Integrity'  THEN 1 ELSE 0 END) AS IntegrityIssues
FROM #dbs d
LEFT JOIN #r r ON r.DbName = d.DbName
GROUP BY d.DbName
ORDER BY CASE WHEN SUM(CASE WHEN r.Ok = 0 THEN 1 ELSE 0 END) = 0 THEN 1 ELSE 0 END, d.DbName;

-- 2. Every failed check
SELECT DbName, CheckGroup, CheckName, Detail
FROM #r WHERE Ok = 0
ORDER BY DbName, CheckGroup, CheckName;

-- 3. Everything (uncomment for the full report)
-- SELECT * FROM #r ORDER BY DbName, CheckGroup, CheckName;
