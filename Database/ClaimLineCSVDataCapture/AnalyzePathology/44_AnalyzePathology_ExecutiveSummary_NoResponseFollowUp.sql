/* =============================================================================
   Analyze Pathology - Executive Summary PMS follow-up under No Response
   Database : AnalyzePathology
   Requires : 41 (usp_AnP_ES_Compute) and 27 (usp_Refresh / usp_Get). This script
              replaces those procedures and usp_GetAnP_ExecutiveSummaryCellRows.
              Run this script on AnalyzePathology. It refreshes the summary at the end.

   PMS O3 "No. of No Response from Payor Claims" is unchanged:
     Bill Status IN (Billed, Billed - Self Pay) AND Claim Status = No Response
     on dbo.ClaimLevelData.

   Under O3, from dbo.NoResponseClaim (sheet "No Response Claim- Date (10206)"):
     O3.1     Claim Followed up
              Claim follow up breakdown = Claim Followed up
     O3.1.1   High Risk - More than 30 days exceeded since last follow up
     O3.1.2   Low Risk - Last followed up within 15 days
     O3.1.3   Medium Risk - More than 15 days since last follow up
              each also requires Claim follow up breakdown = Claim Followed up
     O3.2     Claim Not Followed Up
              Claim follow up breakdown = Claim Not Followed Up

   The month is DateofService (FirstBilledDate when the page is in billed-date
   mode), same as the other PMS rows. Comparison ignores case and repeated spaces.
   A risk value that starts with "High Risk" / "Low Risk" / "Medium Risk" counts
   in that risk row. dbo.NoResponseClaims is accepted if NoResponseClaim is absent.
   When the table is missing the five rows stay 0 and the rest of the summary
   still refreshes. When the table exists but the follow-up, risk, or date
   column cannot be resolved, the refresh fails with the column list.

   LIS F "Duplicates" = NewStatus IN (Duplicate, Duplicate - Sample in Spector,
   Duplicate - Sample Resulted in Spector).
   ============================================================================= */
SET NOCOUNT ON;
GO

IF DB_NAME() <> N'AnalyzePathology'
BEGIN
    RAISERROR('Run 44_AnalyzePathology_ExecutiveSummary_NoResponseFollowUp.sql on the AnalyzePathology database.', 16, 1);
    SET NOEXEC ON;
END
GO

/* SortOrder is what the page uses to keep these rows under O3. Script 27 adds it; repeat so this script stands alone. */
IF COL_LENGTH('dbo.AnP_ES_LIS',  'SortOrder') IS NULL ALTER TABLE dbo.AnP_ES_LIS  ADD SortOrder INT NULL;
IF COL_LENGTH('dbo.AnP_ES_PMS',  'SortOrder') IS NULL ALTER TABLE dbo.AnP_ES_PMS  ADD SortOrder INT NULL;
IF COL_LENGTH('dbo.AnP_ES_Cash', 'SortOrder') IS NULL ALTER TABLE dbo.AnP_ES_Cash ADD SortOrder INT NULL;
IF COL_LENGTH('dbo.AnP_ES_Avg',  'SortOrder') IS NULL ALTER TABLE dbo.AnP_ES_Avg  ADD SortOrder INT NULL;
GO

/* Caller creates #NrMeta and this inserts one row describing dbo.NoResponseClaim. */
CREATE OR ALTER PROCEDURE dbo.usp_AnP_ES_ResolveNoResponse
AS
BEGIN
    SET NOCOUNT ON;

    IF OBJECT_ID(N'tempdb..#NrMeta') IS NULL
    BEGIN
        RAISERROR('#NrMeta must be created by the caller.', 16, 1);
        RETURN;
    END

    DECLARE @obj INT = COALESCE(OBJECT_ID(N'dbo.NoResponseClaim'), OBJECT_ID(N'dbo.NoResponseClaims'));

    CREATE TABLE #NrCols (name SYSNAME NOT NULL, norm NVARCHAR(300) NOT NULL);
    IF @obj IS NOT NULL
        INSERT INTO #NrCols (name, norm)
        SELECT c.name,
               LOWER(REPLACE(REPLACE(REPLACE(REPLACE(c.name, N' ', N''), N'_', N''), N'-', N''), N'.', N''))
        FROM sys.columns c
        WHERE c.object_id = @obj;

    DECLARE @Follow SYSNAME, @Risk SYSNAME, @Dos SYSNAME, @Billed SYSNAME,
            @Panel SYSNAME, @Clinic SYSNAME, @Prov SYSNAME, @Rep SYSNAME, @List NVARCHAR(MAX);

    SELECT TOP (1) @Follow = name FROM #NrCols
    WHERE norm IN (N'claimfollowupbreakdown', N'followupbreakdown', N'claimfollowup')
       OR norm LIKE N'%follow%breakdown%'
    ORDER BY CASE norm
                 WHEN N'claimfollowupbreakdown' THEN 0
                 WHEN N'followupbreakdown' THEN 1
                 WHEN N'claimfollowup' THEN 2
                 ELSE 3 END, name;

    SELECT TOP (1) @Risk = name FROM #NrCols
    WHERE norm IN (N'risklevel', N'risk') OR norm LIKE N'%risklevel%'
    ORDER BY CASE norm WHEN N'risklevel' THEN 0 WHEN N'risk' THEN 1 ELSE 2 END, name;

    SELECT TOP (1) @Dos = name FROM #NrCols
    WHERE norm IN (N'dateofservice', N'dos', N'servicedate') OR norm LIKE N'%dateofservice%'
    ORDER BY CASE norm WHEN N'dateofservice' THEN 0 WHEN N'dos' THEN 1 ELSE 2 END, name;

    IF @Dos IS NULL
        SELECT TOP (1) @Dos = name FROM #NrCols
        WHERE norm IN (N'date', N'claimdate')
        ORDER BY CASE norm WHEN N'claimdate' THEN 0 ELSE 1 END, name;

    SELECT TOP (1) @Billed = name FROM #NrCols
    WHERE norm IN (N'firstbilleddate', N'billeddate', N'billdate')
    ORDER BY CASE norm WHEN N'firstbilleddate' THEN 0 ELSE 1 END, name;

    SELECT TOP (1) @Panel = name FROM #NrCols
    WHERE norm IN (N'panelname', N'panel')
    ORDER BY CASE norm WHEN N'panelname' THEN 0 ELSE 1 END, name;

    SELECT TOP (1) @Clinic = name FROM #NrCols WHERE norm = N'clinicname';
    SELECT TOP (1) @Prov = name FROM #NrCols WHERE norm = N'referringprovider';
    SELECT TOP (1) @Rep = name FROM #NrCols
    WHERE norm IN (N'salesrepname', N'salesrep')
    ORDER BY CASE norm WHEN N'salesrepname' THEN 0 ELSE 1 END, name;

    SELECT @List = STRING_AGG(name, N', ') WITHIN GROUP (ORDER BY name) FROM #NrCols;

    INSERT INTO #NrMeta (TableName, FollowCol, RiskCol, DosCol, BilledCol, PanelCol, ClinicCol, ProvCol, RepCol, ColumnList)
    SELECT CASE WHEN @obj IS NULL THEN NULL
                ELSE QUOTENAME(OBJECT_SCHEMA_NAME(@obj)) + N'.' + QUOTENAME(OBJECT_NAME(@obj)) END,
           @Follow, @Risk, @Dos, @Billed, @Panel, @Clinic, @Prov, @Rep, @List;
END
GO

/* Caller creates empty #EsNoResp
     (ESYear, ESMonth, Followed, HighRisk, LowRisk, MediumRisk, NotFollowed). */
CREATE OR ALTER PROCEDURE dbo.usp_AnP_ES_LoadNoResponse
(
    @UseBilledDate BIT           = 0,
    @From          DATE          = NULL,
    @To            DATE          = NULL,
    @YearFrom      INT           = NULL,
    @YearTo        INT           = NULL,
    @MonthFrom     INT           = NULL,
    @MonthTo       INT           = NULL,
    @Panels        NVARCHAR(MAX) = NULL,
    @Clinics       NVARCHAR(MAX) = NULL,
    @Providers     NVARCHAR(MAX) = NULL,
    @Reps          NVARCHAR(MAX) = NULL
)
AS
BEGIN
    SET NOCOUNT ON;

    IF OBJECT_ID(N'tempdb..#EsNoResp') IS NULL
    BEGIN
        RAISERROR('#EsNoResp must be created by the caller.', 16, 1);
        RETURN;
    END

    CREATE TABLE #NrMeta
    (
        TableName  NVARCHAR(300) NULL,
        FollowCol  SYSNAME NULL, RiskCol SYSNAME NULL, DosCol SYSNAME NULL, BilledCol SYSNAME NULL,
        PanelCol   SYSNAME NULL, ClinicCol SYSNAME NULL, ProvCol SYSNAME NULL, RepCol SYSNAME NULL,
        ColumnList NVARCHAR(MAX) NULL
    );
    EXEC dbo.usp_AnP_ES_ResolveNoResponse;

    DECLARE @Table NVARCHAR(300), @Follow SYSNAME, @Risk SYSNAME, @Dos SYSNAME, @Billed SYSNAME,
            @Panel SYSNAME, @Clinic SYSNAME, @Prov SYSNAME, @Rep SYSNAME, @List NVARCHAR(MAX);
    SELECT @Table = TableName, @Follow = FollowCol, @Risk = RiskCol, @Dos = DosCol, @Billed = BilledCol,
           @Panel = PanelCol, @Clinic = ClinicCol, @Prov = ProvCol, @Rep = RepCol, @List = ColumnList
    FROM #NrMeta;

    IF @Table IS NULL
    BEGIN
        PRINT 'usp_AnP_ES_LoadNoResponse: dbo.NoResponseClaim was not found; follow-up rows are 0.';
        RETURN;
    END
    IF @Follow IS NULL OR @Risk IS NULL OR @Dos IS NULL
    BEGIN
        RAISERROR('dbo.NoResponseClaim needs a claim follow-up breakdown column, a risk level column, and a date of service column. Columns present: %s', 16, 1, @List);
        RETURN;
    END

    CREATE TABLE #NrFilters (Dim VARCHAR(10) NOT NULL, Val NVARCHAR(300) COLLATE DATABASE_DEFAULT NOT NULL);
    INSERT INTO #NrFilters (Dim, Val)
    SELECT f.Dim, LTRIM(RTRIM(s.value))
    FROM (VALUES ('Panel', @Panels), ('Clinic', @Clinics), ('Provider', @Providers), ('Rep', @Reps)) f(Dim, Vals)
    CROSS APPLY STRING_SPLIT(ISNULL(f.Vals, N''), N',') s
    WHERE LTRIM(RTRIM(s.value)) <> N'';

    DECLARE @HasPanel BIT = CASE WHEN EXISTS (SELECT 1 FROM #NrFilters WHERE Dim = 'Panel') THEN 1 ELSE 0 END;
    DECLARE @HasClinic BIT = CASE WHEN EXISTS (SELECT 1 FROM #NrFilters WHERE Dim = 'Clinic') THEN 1 ELSE 0 END;
    DECLARE @HasProvider BIT = CASE WHEN EXISTS (SELECT 1 FROM #NrFilters WHERE Dim = 'Provider') THEN 1 ELSE 0 END;
    DECLARE @HasRep BIT = CASE WHEN EXISTS (SELECT 1 FROM #NrFilters WHERE Dim = 'Rep') THEN 1 ELSE 0 END;

    DECLARE @PeriodExpr NVARCHAR(400) =
        CASE WHEN @UseBilledDate = 1 AND @Billed IS NOT NULL
             THEN N'TRY_CAST(n.' + QUOTENAME(@Billed) + N' AS DATE)'
             ELSE N'TRY_CAST(n.' + QUOTENAME(@Dos) + N' AS DATE)' END;
    /* N'' / N'  ' / N' ' built from one quote character so the dynamic SQL collapses repeated spaces. */
    DECLARE @Quote NCHAR(1) = N'''';
    DECLARE @SqlEmpty NVARCHAR(10) = N'N' + @Quote + @Quote;
    DECLARE @SqlTwo   NVARCHAR(10) = N'N' + @Quote + N'  ' + @Quote;
    DECLARE @SqlOne   NVARCHAR(10) = N'N' + @Quote + N' ' + @Quote;
    DECLARE @FollowExpr NVARCHAR(600) =
        N'LOWER(LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(ISNULL(CONVERT(NVARCHAR(400), n.'
        + QUOTENAME(@Follow) + N'), ' + @SqlEmpty + N'), ' + @SqlTwo + N', ' + @SqlOne
        + N'), ' + @SqlTwo + N', ' + @SqlOne + N'), ' + @SqlTwo + N', ' + @SqlOne + N'))))';
    DECLARE @RiskExpr NVARCHAR(600) =
        N'LOWER(LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(ISNULL(CONVERT(NVARCHAR(400), n.'
        + QUOTENAME(@Risk) + N'), ' + @SqlEmpty + N'), ' + @SqlTwo + N', ' + @SqlOne
        + N'), ' + @SqlTwo + N', ' + @SqlOne + N'), ' + @SqlTwo + N', ' + @SqlOne + N'))))';

    /* Keep these predicates in step with usp_AnP_ES_NoResponseCellRows. */
    DECLARE @Followed NVARCHAR(500) = N'(f.Norm = N''claim followed up'' OR (f.Norm LIKE N''claim followed up%'' AND f.Norm NOT LIKE N''claim not followed%''))';
    DECLARE @NotFollowed NVARCHAR(300) = N'(f.Norm = N''claim not followed up'' OR f.Norm LIKE N''claim not followed%'')';
    DECLARE @High NVARCHAR(300) = N'(r.Norm = N''high risk - more than 30 days exceeded since last follow up'' OR r.Norm LIKE N''high risk%'')';
    DECLARE @Low NVARCHAR(300) = N'(r.Norm = N''low risk - last followed up within 15 days'' OR r.Norm LIKE N''low risk%'')';
    DECLARE @Med NVARCHAR(300) = N'(r.Norm = N''medium risk - more than 15 days since last follow up'' OR r.Norm LIKE N''medium risk%'')';

    DECLARE @Pred NVARCHAR(MAX) = N'';
    IF @Panel IS NOT NULL
        SET @Pred += N' AND (@HasPanel = 0 OR LTRIM(RTRIM(ISNULL(CONVERT(NVARCHAR(300), n.' + QUOTENAME(@Panel) + N'), N''''))) IN (SELECT Val FROM #NrFilters WHERE Dim = N''Panel''))';
    IF @Clinic IS NOT NULL
        SET @Pred += N' AND (@HasClinic = 0 OR LTRIM(RTRIM(ISNULL(CONVERT(NVARCHAR(300), n.' + QUOTENAME(@Clinic) + N'), N''''))) IN (SELECT Val FROM #NrFilters WHERE Dim = N''Clinic''))';
    IF @Prov IS NOT NULL
        SET @Pred += N' AND (@HasProvider = 0 OR LTRIM(RTRIM(ISNULL(CONVERT(NVARCHAR(300), n.' + QUOTENAME(@Prov) + N'), N''''))) IN (SELECT Val FROM #NrFilters WHERE Dim = N''Provider''))';
    IF @Rep IS NOT NULL
        SET @Pred += N' AND (@HasRep = 0 OR LTRIM(RTRIM(ISNULL(CONVERT(NVARCHAR(300), n.' + QUOTENAME(@Rep) + N'), N''''))) IN (SELECT Val FROM #NrFilters WHERE Dim = N''Rep''))';

    DECLARE @sql NVARCHAR(MAX) = N'
INSERT INTO #EsNoResp (ESYear, ESMonth, Followed, HighRisk, LowRisk, MediumRisk, NotFollowed)
SELECT YEAR(d.PeriodDate), MONTH(d.PeriodDate),
       SUM(CASE WHEN ' + @Followed + N' THEN 1 ELSE 0 END),
       SUM(CASE WHEN ' + @Followed + N' AND ' + @High + N' THEN 1 ELSE 0 END),
       SUM(CASE WHEN ' + @Followed + N' AND ' + @Low + N' THEN 1 ELSE 0 END),
       SUM(CASE WHEN ' + @Followed + N' AND ' + @Med + N' THEN 1 ELSE 0 END),
       SUM(CASE WHEN ' + @NotFollowed + N' THEN 1 ELSE 0 END)
FROM ' + @Table + N' n
CROSS APPLY (SELECT ' + @PeriodExpr + N' AS PeriodDate) d
CROSS APPLY (SELECT ' + @FollowExpr + N' AS Norm) f
CROSS APPLY (SELECT ' + @RiskExpr + N' AS Norm) r
WHERE d.PeriodDate IS NOT NULL
  AND (@From IS NULL OR d.PeriodDate >= @From)
  AND (@To IS NULL OR d.PeriodDate <= @To)
  AND (@YearFrom IS NULL OR YEAR(d.PeriodDate) >= @YearFrom)
  AND (@YearTo IS NULL OR YEAR(d.PeriodDate) <= @YearTo)
  AND (@MonthFrom IS NULL OR MONTH(d.PeriodDate) >= @MonthFrom)
  AND (@MonthTo IS NULL OR MONTH(d.PeriodDate) <= @MonthTo)
  ' + @Pred + N'
GROUP BY YEAR(d.PeriodDate), MONTH(d.PeriodDate)
OPTION (RECOMPILE);';

    EXEC sys.sp_executesql @sql,
        N'@From DATE, @To DATE, @YearFrom INT, @YearTo INT, @MonthFrom INT, @MonthTo INT,
          @HasPanel BIT, @HasClinic BIT, @HasProvider BIT, @HasRep BIT',
        @From = @From, @To = @To, @YearFrom = @YearFrom, @YearTo = @YearTo,
        @MonthFrom = @MonthFrom, @MonthTo = @MonthTo,
        @HasPanel = @HasPanel, @HasClinic = @HasClinic, @HasProvider = @HasProvider, @HasRep = @HasRep;
END
GO

/* Value-popup page for O3.1 .. O3.2. Result sets: summary, then one page of source rows. */
CREATE OR ALTER PROCEDURE dbo.usp_AnP_ES_NoResponseCellRows
(
    @RowCode       NVARCHAR(20),
    @Year          INT,
    @Month         INT,
    @UseBilledDate BIT,
    @From          DATE,
    @To            DATE,
    @YearFrom      INT,
    @YearTo        INT,
    @MonthFrom     INT,
    @MonthTo       INT,
    @Panels        NVARCHAR(MAX),
    @Clinics       NVARCHAR(MAX),
    @Providers     NVARCHAR(MAX),
    @Reps          NVARCHAR(MAX),
    @Skip          INT,
    @Take          INT
)
AS
BEGIN
    SET NOCOUNT ON;

    CREATE TABLE #NrMeta
    (
        TableName  NVARCHAR(300) NULL,
        FollowCol  SYSNAME NULL, RiskCol SYSNAME NULL, DosCol SYSNAME NULL, BilledCol SYSNAME NULL,
        PanelCol   SYSNAME NULL, ClinicCol SYSNAME NULL, ProvCol SYSNAME NULL, RepCol SYSNAME NULL,
        ColumnList NVARCHAR(MAX) NULL
    );
    EXEC dbo.usp_AnP_ES_ResolveNoResponse;

    DECLARE @Table NVARCHAR(300), @Follow SYSNAME, @Risk SYSNAME, @Dos SYSNAME, @Billed SYSNAME,
            @Panel SYSNAME, @Clinic SYSNAME, @Prov SYSNAME, @Rep SYSNAME, @List NVARCHAR(MAX);
    SELECT @Table = TableName, @Follow = FollowCol, @Risk = RiskCol, @Dos = DosCol, @Billed = BilledCol,
           @Panel = PanelCol, @Clinic = ClinicCol, @Prov = ProvCol, @Rep = RepCol, @List = ColumnList
    FROM #NrMeta;

    IF @Table IS NULL
    BEGIN
        SELECT CAST(NULL AS NVARCHAR(300)) AS SourceTable, N'Count of claims' AS Measure,
               CAST(NULL AS NVARCHAR(100)) AS AmountColumn, 0 AS TotalRows,
               CAST(0 AS DECIMAL(18,2)) AS TotalAmount, CAST(0 AS BIT) AS IsFormula;
        SELECT CAST(NULL AS NVARCHAR(200)) AS Note WHERE 1 = 0;
        RETURN;
    END
    IF @Follow IS NULL OR @Risk IS NULL OR @Dos IS NULL
    BEGIN
        RAISERROR('dbo.NoResponseClaim needs a claim follow-up breakdown column, a risk level column, and a date of service column. Columns present: %s', 16, 1, @List);
        RETURN;
    END

    CREATE TABLE #NrFilters (Dim VARCHAR(10) NOT NULL, Val NVARCHAR(300) COLLATE DATABASE_DEFAULT NOT NULL);
    INSERT INTO #NrFilters (Dim, Val)
    SELECT f.Dim, LTRIM(RTRIM(s.value))
    FROM (VALUES ('Panel', @Panels), ('Clinic', @Clinics), ('Provider', @Providers), ('Rep', @Reps)) f(Dim, Vals)
    CROSS APPLY STRING_SPLIT(ISNULL(f.Vals, N''), N',') s
    WHERE LTRIM(RTRIM(s.value)) <> N'';

    DECLARE @HasPanel BIT = CASE WHEN EXISTS (SELECT 1 FROM #NrFilters WHERE Dim = 'Panel') THEN 1 ELSE 0 END;
    DECLARE @HasClinic BIT = CASE WHEN EXISTS (SELECT 1 FROM #NrFilters WHERE Dim = 'Clinic') THEN 1 ELSE 0 END;
    DECLARE @HasProvider BIT = CASE WHEN EXISTS (SELECT 1 FROM #NrFilters WHERE Dim = 'Provider') THEN 1 ELSE 0 END;
    DECLARE @HasRep BIT = CASE WHEN EXISTS (SELECT 1 FROM #NrFilters WHERE Dim = 'Rep') THEN 1 ELSE 0 END;

    DECLARE @PeriodExpr NVARCHAR(400) =
        CASE WHEN @UseBilledDate = 1 AND @Billed IS NOT NULL
             THEN N'TRY_CAST(n.' + QUOTENAME(@Billed) + N' AS DATE)'
             ELSE N'TRY_CAST(n.' + QUOTENAME(@Dos) + N' AS DATE)' END;
    /* N'' / N'  ' / N' ' built from one quote character so the dynamic SQL collapses repeated spaces. */
    DECLARE @Quote NCHAR(1) = N'''';
    DECLARE @SqlEmpty NVARCHAR(10) = N'N' + @Quote + @Quote;
    DECLARE @SqlTwo   NVARCHAR(10) = N'N' + @Quote + N'  ' + @Quote;
    DECLARE @SqlOne   NVARCHAR(10) = N'N' + @Quote + N' ' + @Quote;
    DECLARE @FollowExpr NVARCHAR(600) =
        N'LOWER(LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(ISNULL(CONVERT(NVARCHAR(400), n.'
        + QUOTENAME(@Follow) + N'), ' + @SqlEmpty + N'), ' + @SqlTwo + N', ' + @SqlOne
        + N'), ' + @SqlTwo + N', ' + @SqlOne + N'), ' + @SqlTwo + N', ' + @SqlOne + N'))))';
    DECLARE @RiskExpr NVARCHAR(600) =
        N'LOWER(LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(ISNULL(CONVERT(NVARCHAR(400), n.'
        + QUOTENAME(@Risk) + N'), ' + @SqlEmpty + N'), ' + @SqlTwo + N', ' + @SqlOne
        + N'), ' + @SqlTwo + N', ' + @SqlOne + N'), ' + @SqlTwo + N', ' + @SqlOne + N'))))';
    DECLARE @Followed NVARCHAR(500) = N'(f.Norm = N''claim followed up'' OR (f.Norm LIKE N''claim followed up%'' AND f.Norm NOT LIKE N''claim not followed%''))';
    DECLARE @NotFollowed NVARCHAR(300) = N'(f.Norm = N''claim not followed up'' OR f.Norm LIKE N''claim not followed%'')';
    DECLARE @High NVARCHAR(300) = N'(r.Norm = N''high risk - more than 30 days exceeded since last follow up'' OR r.Norm LIKE N''high risk%'')';
    DECLARE @Low NVARCHAR(300) = N'(r.Norm = N''low risk - last followed up within 15 days'' OR r.Norm LIKE N''low risk%'')';
    DECLARE @Med NVARCHAR(300) = N'(r.Norm = N''medium risk - more than 15 days since last follow up'' OR r.Norm LIKE N''medium risk%'')';
    DECLARE @Bucket NVARCHAR(800) =
        CASE @RowCode
            WHEN N'O3.1'   THEN @Followed
            WHEN N'O3.2'   THEN @NotFollowed
            WHEN N'O3.1.1' THEN @Followed + N' AND ' + @High
            WHEN N'O3.1.2' THEN @Followed + N' AND ' + @Low
            WHEN N'O3.1.3' THEN @Followed + N' AND ' + @Med
            ELSE N'1 = 0'
        END;

    DECLARE @Pred NVARCHAR(MAX) = N'';
    IF @Panel IS NOT NULL
        SET @Pred += N' AND (@HasPanel = 0 OR LTRIM(RTRIM(ISNULL(CONVERT(NVARCHAR(300), n.' + QUOTENAME(@Panel) + N'), N''''))) IN (SELECT Val FROM #NrFilters WHERE Dim = N''Panel''))';
    IF @Clinic IS NOT NULL
        SET @Pred += N' AND (@HasClinic = 0 OR LTRIM(RTRIM(ISNULL(CONVERT(NVARCHAR(300), n.' + QUOTENAME(@Clinic) + N'), N''''))) IN (SELECT Val FROM #NrFilters WHERE Dim = N''Clinic''))';
    IF @Prov IS NOT NULL
        SET @Pred += N' AND (@HasProvider = 0 OR LTRIM(RTRIM(ISNULL(CONVERT(NVARCHAR(300), n.' + QUOTENAME(@Prov) + N'), N''''))) IN (SELECT Val FROM #NrFilters WHERE Dim = N''Provider''))';
    IF @Rep IS NOT NULL
        SET @Pred += N' AND (@HasRep = 0 OR LTRIM(RTRIM(ISNULL(CONVERT(NVARCHAR(300), n.' + QUOTENAME(@Rep) + N'), N''''))) IN (SELECT Val FROM #NrFilters WHERE Dim = N''Rep''))';

    /* #NrHit is created inside this batch, so the summary and the page have to be read there too. */
    DECLARE @Ord NVARCHAR(MAX) =
          N'CASE c.name WHEN ' + QUOTENAME(N'ClaimID', '''') + N' THEN 1'
        + N' WHEN ' + QUOTENAME(N'AccessionNumber', '''') + N' THEN 2'
        + N' WHEN ' + QUOTENAME(N'DateofService', '''') + N' THEN 3'
        + N' WHEN ' + QUOTENAME(N'Date of Service', '''') + N' THEN 3'
        + N' WHEN ' + QUOTENAME(N'FirstBilledDate', '''') + N' THEN 4'
        + N' WHEN ' + QUOTENAME(@Follow, '''') + N' THEN 5'
        + N' WHEN ' + QUOTENAME(@Risk, '''') + N' THEN 6'
        + N' WHEN ' + QUOTENAME(N'BilledStatus', '''') + N' THEN 7'
        + N' WHEN ' + QUOTENAME(N'ClaimStatus', '''') + N' THEN 8'
        + N' WHEN ' + QUOTENAME(N'Panelname', '''') + N' THEN 9'
        + N' ELSE 1000 END';

    DECLARE @sql NVARCHAR(MAX) = N'
SELECT d.PeriodDate AS EsNrPeriodDate, n.*
INTO #NrHit
FROM ' + @Table + N' n
CROSS APPLY (SELECT ' + @PeriodExpr + N' AS PeriodDate) d
CROSS APPLY (SELECT ' + @FollowExpr + N' AS Norm) f
CROSS APPLY (SELECT ' + @RiskExpr + N' AS Norm) r
WHERE d.PeriodDate IS NOT NULL
  AND (@From IS NULL OR d.PeriodDate >= @From)
  AND (@To IS NULL OR d.PeriodDate <= @To)
  AND (@YearFrom IS NULL OR YEAR(d.PeriodDate) >= @YearFrom)
  AND (@YearTo IS NULL OR YEAR(d.PeriodDate) <= @YearTo)
  AND (@MonthFrom IS NULL OR MONTH(d.PeriodDate) >= @MonthFrom)
  AND (@MonthTo IS NULL OR MONTH(d.PeriodDate) <= @MonthTo)
  AND (@Year = 0 OR YEAR(d.PeriodDate) = @Year)
  AND (@Month = 0 OR MONTH(d.PeriodDate) = @Month)
  AND (' + @Bucket + N')
  ' + @Pred + N'
OPTION (RECOMPILE);

SELECT @Source AS SourceTable, N''Count of claims'' AS Measure,
       CAST(NULL AS NVARCHAR(100)) AS AmountColumn,
       COUNT(*) AS TotalRows, CAST(0 AS DECIMAL(18,2)) AS TotalAmount, CAST(0 AS BIT) AS IsFormula
FROM #NrHit;

DECLARE @Cols NVARCHAR(MAX);
SELECT @Cols = STRING_AGG(CAST(QUOTENAME(c.name) AS NVARCHAR(MAX)), N'', '')
               WITHIN GROUP (ORDER BY ' + @Ord + N', c.column_id)
FROM tempdb.sys.columns c
WHERE c.object_id = OBJECT_ID(N''tempdb..#NrHit'')
  AND c.name <> N''EsNrPeriodDate'';

DECLARE @page NVARCHAR(MAX) = N''SELECT '' + @Cols + N'' FROM #NrHit ORDER BY EsNrPeriodDate OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;'';
EXEC sys.sp_executesql @page, N''@Skip INT, @Take INT'', @Skip = @Skip, @Take = @Take;';

    EXEC sys.sp_executesql @sql,
        N'@From DATE, @To DATE, @YearFrom INT, @YearTo INT, @MonthFrom INT, @MonthTo INT,
          @Year INT, @Month INT, @HasPanel BIT, @HasClinic BIT, @HasProvider BIT, @HasRep BIT,
          @Skip INT, @Take INT, @Source NVARCHAR(300)',
        @From = @From, @To = @To, @YearFrom = @YearFrom, @YearTo = @YearTo,
        @MonthFrom = @MonthFrom, @MonthTo = @MonthTo, @Year = @Year, @Month = @Month,
        @HasPanel = @HasPanel, @HasClinic = @HasClinic, @HasProvider = @HasProvider, @HasRep = @HasRep,
        @Skip = @Skip, @Take = @Take, @Source = @Table;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_AnP_ES_Compute
AS
BEGIN
	SET NOCOUNT ON;

	DROP TABLE IF EXISTS #LisM;
	SELECT
		ISNULL(ESYear, 0) AS Y,
		CASE WHEN GROUPING(ESMonth) = 1 THEN 0 ELSE ESMonth END AS M,
		ISNULL(SUM(Cnt), 0) AS L_A,
		ISNULL(SUM(CASE WHEN NewStatus = N'Billable' THEN Cnt END), 0) AS L_B,
		ISNULL(SUM(CASE WHEN NewStatus = N'Billable' AND BillCategory = N'Billed' THEN Cnt END), 0) AS L_C,
		ISNULL(SUM(CASE WHEN NewStatus = N'Billable' AND BillCategory IN (N'Unbilled', N'Not Billed') THEN Cnt END), 0) AS L_D,
		ISNULL(SUM(CASE WHEN NewStatus = N'Billable' AND BillCategory IN (N'Unbilled', N'Not Billed')
						 AND SubStatus = N'Ready to Bill' THEN Cnt END), 0) AS L_D1,
		ISNULL(SUM(CASE WHEN NewStatus = N'Billable' AND BillCategory IN (N'Unbilled', N'Not Billed')
						 AND SubStatus IN (N'Entered Not Submitted', N'Entered Not Billed') THEN Cnt END), 0) AS L_D2,
		ISNULL(SUM(CASE WHEN NewStatus <> N'Billable' THEN Cnt END), 0) AS L_E,
		ISNULL(SUM(CASE WHEN NewStatus IN (N'Duplicate', N'Duplicate - Sample in Spector', N'Duplicate - Sample Resulted in Spector') THEN Cnt END), 0) AS L_F,
		ISNULL(SUM(CASE WHEN NewStatus = N'System Test' THEN Cnt END), 0) AS L_G,
		ISNULL(SUM(CASE WHEN NewStatus IN (N'Yet to Be Validate', N'Yet to be validated', N'Yet be validated')
						 AND SubStatus <> N'Entered Not Submitted' THEN Cnt END), 0) AS L_H
	INTO #LisM
	FROM #EsLis
	GROUP BY GROUPING SETS ((ESYear, ESMonth), (ESYear), ());

	DROP TABLE IF EXISTS #ClmM;
	SELECT
		ISNULL(ESYear, 0) AS Y,
		CASE WHEN GROUPING(ESMonth) = 1 THEN 0 ELSE ESMonth END AS M,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay')
						 AND ClaimStatus <> N'0 Billed Amount' THEN ClaimCnt END), 0) AS P_F,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Unbilled', N'Unbilled - Self Pay')
						 AND ClaimStatus <> N'0 Billed Amount' THEN ClaimCnt END), 0) AS P_G,
		ISNULL(SUM(CASE WHEN BillStatus = N'Unbilled' AND ClaimStatus <> N'0 Billed Amount' THEN ClaimCnt END), 0) AS P_G1,
		ISNULL(SUM(CASE WHEN BillStatus = N'Unbilled - Self Pay' AND ClaimStatus <> N'0 Billed Amount' THEN ClaimCnt END), 0) AS P_G2,
		ISNULL(SUM(CASE WHEN ClaimStatus = N'0 Billed Amount' THEN ClaimCnt END), 0) AS P_G3,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Fully Paid' THEN ClaimCnt END), 0) AS P_I,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Patient Responsibility' THEN ClaimCnt END), 0) AS P_J,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Fully Adjusted' THEN ClaimCnt END), 0) AS P_K,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Partially Adjusted' THEN ClaimCnt END), 0) AS P_L,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Partially Paid' THEN ClaimCnt END), 0) AS P_M,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Patient Payment' THEN ClaimCnt END), 0) AS P_N,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay')
						 AND ClaimStatus IN (N'Fully Denied', N'No Response', N'Partially Denied') THEN ClaimCnt END), 0) AS P_O,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Fully Denied' THEN ClaimCnt END), 0) AS P_O1,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Partially Denied' THEN ClaimCnt END), 0) AS P_O2,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'No Response' THEN ClaimCnt END), 0) AS P_O3,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') THEN ChargeAmount END), 0) AS C_P,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Unbilled', N'Unbilled - Self Pay') THEN ChargeAmount END), 0) AS C_Q,
		ISNULL(SUM(CASE WHEN BillStatus = N'Unbilled' THEN ChargeAmount END), 0) AS C_Q1,
		ISNULL(SUM(CASE WHEN BillStatus = N'Unbilled - Self Pay' THEN ChargeAmount END), 0) AS C_Q2,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Fully Paid' THEN InsurancePayment END), 0) AS C_R,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') THEN PatientBalance END), 0) AS C_S,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') THEN TotalAdjustments END), 0) AS C_T,
		ISNULL(SUM(CASE WHEN ClaimStatus IN (N'Fully Adjusted', N'Partially Adjusted', N'Partially Denied', N'Partially Paid')
						 THEN InsurancePayment END), 0) AS C_U,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') THEN PatientPayment END), 0) AS C_V,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') THEN TotalInsuranceBalance END), 0) AS C_W,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'Fully Denied'
						 THEN TotalInsuranceBalance END), 0) AS C_W1,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus NOT IN (N'Fully Denied', N'No Response')
						 THEN TotalInsuranceBalance END), 0) AS C_W2,
		ISNULL(SUM(CASE WHEN BillStatus IN (N'Billed', N'Billed - Self Pay') AND ClaimStatus = N'No Response'
						 THEN TotalInsuranceBalance END), 0) AS C_W3
	INTO #ClmM
	FROM #EsClaims
	GROUP BY GROUPING SETS ((ESYear, ESMonth), (ESYear), ());

		DROP TABLE IF EXISTS #NrM;
	CREATE TABLE #NrM
	(
		Y INT NOT NULL, M INT NOT NULL,
		Followed INT NOT NULL, HighRisk INT NOT NULL, LowRisk INT NOT NULL,
		MediumRisk INT NOT NULL, NotFollowed INT NOT NULL
	);
	IF OBJECT_ID(N'tempdb..#EsNoResp') IS NOT NULL
		INSERT INTO #NrM (Y, M, Followed, HighRisk, LowRisk, MediumRisk, NotFollowed)
		SELECT ISNULL(ESYear, 0),
			   CASE WHEN GROUPING(ESMonth) = 1 THEN 0 ELSE ESMonth END,
			   ISNULL(SUM(Followed), 0), ISNULL(SUM(HighRisk), 0), ISNULL(SUM(LowRisk), 0),
			   ISNULL(SUM(MediumRisk), 0), ISNULL(SUM(NotFollowed), 0)
		FROM #EsNoResp
		GROUP BY GROUPING SETS ((ESYear, ESMonth), (ESYear), ());
DROP TABLE IF EXISTS #Base;
	SELECT
		COALESCE(l.Y, c.Y) AS Y, COALESCE(l.M, c.M) AS M,
		ISNULL(l.L_A, 0) L_A, ISNULL(l.L_B, 0) L_B, ISNULL(l.L_C, 0) L_C, ISNULL(l.L_D, 0) L_D,
		ISNULL(l.L_D1, 0) L_D1, ISNULL(l.L_D2, 0) L_D2, ISNULL(l.L_E, 0) L_E, ISNULL(l.L_F, 0) L_F,
		ISNULL(l.L_G, 0) L_G, ISNULL(l.L_H, 0) L_H,
		ISNULL(c.P_F, 0) P_F, ISNULL(c.P_G, 0) P_G, ISNULL(c.P_G1, 0) P_G1, ISNULL(c.P_G2, 0) P_G2,
		ISNULL(c.P_G3, 0) P_G3, ISNULL(c.P_I, 0) P_I, ISNULL(c.P_J, 0) P_J, ISNULL(c.P_K, 0) P_K,
		ISNULL(c.P_L, 0) P_L, ISNULL(c.P_M, 0) P_M, ISNULL(c.P_N, 0) P_N, ISNULL(c.P_O, 0) P_O,
		ISNULL(c.P_O1, 0) P_O1, ISNULL(c.P_O2, 0) P_O2, ISNULL(c.P_O3, 0) P_O3,
		ISNULL(c.C_P, 0) C_P, ISNULL(c.C_Q, 0) C_Q, ISNULL(c.C_Q1, 0) C_Q1, ISNULL(c.C_Q2, 0) C_Q2,
		ISNULL(c.C_R, 0) C_R, ISNULL(c.C_S, 0) C_S, ISNULL(c.C_T, 0) C_T, ISNULL(c.C_U, 0) C_U,
		ISNULL(c.C_V, 0) C_V, ISNULL(c.C_W, 0) C_W, ISNULL(c.C_W1, 0) C_W1, ISNULL(c.C_W2, 0) C_W2,
		ISNULL(c.C_W3, 0) C_W3
	INTO #Base
	FROM #LisM l
	FULL OUTER JOIN #ClmM c ON c.Y = l.Y AND c.M = l.M;

	DROP TABLE IF EXISTS #Per;
	SELECT
		COALESCE(b.Y, n.Y) AS Y, COALESCE(b.M, n.M) AS M,
		ISNULL(b.L_A, 0) L_A, ISNULL(b.L_B, 0) L_B, ISNULL(b.L_C, 0) L_C, ISNULL(b.L_D, 0) L_D,
		ISNULL(b.L_D1, 0) L_D1, ISNULL(b.L_D2, 0) L_D2, ISNULL(b.L_E, 0) L_E, ISNULL(b.L_F, 0) L_F,
		ISNULL(b.L_G, 0) L_G, ISNULL(b.L_H, 0) L_H,
		ISNULL(b.P_F, 0) P_F, ISNULL(b.P_G, 0) P_G, ISNULL(b.P_G1, 0) P_G1, ISNULL(b.P_G2, 0) P_G2,
		ISNULL(b.P_G3, 0) P_G3, ISNULL(b.P_I, 0) P_I, ISNULL(b.P_J, 0) P_J, ISNULL(b.P_K, 0) P_K,
		ISNULL(b.P_L, 0) P_L, ISNULL(b.P_M, 0) P_M, ISNULL(b.P_N, 0) P_N, ISNULL(b.P_O, 0) P_O,
		ISNULL(b.P_O1, 0) P_O1, ISNULL(b.P_O2, 0) P_O2, ISNULL(b.P_O3, 0) P_O3,
		ISNULL(b.C_P, 0) C_P, ISNULL(b.C_Q, 0) C_Q, ISNULL(b.C_Q1, 0) C_Q1, ISNULL(b.C_Q2, 0) C_Q2,
		ISNULL(b.C_R, 0) C_R, ISNULL(b.C_S, 0) C_S, ISNULL(b.C_T, 0) C_T, ISNULL(b.C_U, 0) C_U,
		ISNULL(b.C_V, 0) C_V, ISNULL(b.C_W, 0) C_W, ISNULL(b.C_W1, 0) C_W1, ISNULL(b.C_W2, 0) C_W2,
		ISNULL(b.C_W3, 0) C_W3,
		ISNULL(n.Followed, 0) NrFollowed, ISNULL(n.HighRisk, 0) NrHigh, ISNULL(n.LowRisk, 0) NrLow,
		ISNULL(n.MediumRisk, 0) NrMed, ISNULL(n.NotFollowed, 0) NrNot
	INTO #Per
	FROM #Base b
	FULL OUTER JOIN #NrM n ON n.Y = b.Y AND n.M = b.M;

	INSERT INTO #EsOut (Category, RowCode, Description, SortOrder, ESYear, ESMonth, MetricValue, ClaimCount)
	SELECT r.Category, r.RowCode, r.Description, r.SortOrder, p.Y, p.M,
		   CAST(r.MetricValue AS DECIMAL(18,2)), r.ClaimCount
	FROM #Per p
	CROSS APPLY (
		SELECT
			CAST(p.P_I + p.P_M AS DECIMAL(38,6)) AS PaidClaims,
			CAST(p.P_I + p.P_M + p.P_J + p.P_K + p.P_L + p.P_N + p.P_O1 + p.P_O2 AS DECIMAL(38,6)) AS AdjudicatedClaims
	) d
	CROSS APPLY (VALUES
		-- LIS Breakdown
		('LIS', 'A',  N'Total Samples',                     10, CAST(p.L_A  AS DECIMAL(38,6)), p.L_A),
		('LIS', 'B',  N'Billable Samples',                  20, p.L_B,  p.L_B),
		('LIS', 'C',  N'  Billed',                          30, p.L_C,  p.L_C),
		('LIS', 'C1', N'    Billed via CMD',                40, p.L_C,  p.L_C),
		('LIS', 'D',  N'  Unbilled',                        50, p.L_D,  p.L_D),
		('LIS', 'D1', N'    Ready to bill',                 60, p.L_D1, p.L_D1),
		('LIS', 'D2', N'    Entered Not Submitted',         70, p.L_D2, p.L_D2),
		('LIS', 'E',  N'Other Samples',                     80, p.L_E,  p.L_E),
		('LIS', 'F',  N'  Duplicates',                      90, p.L_F,  p.L_F),
		('LIS', 'G',  N'  System Test',                    100, p.L_G,  p.L_G),
		('LIS', 'H',  N'  Yet to be validated',            110, p.L_H,  p.L_H),
		-- PMS Breakdown
		('PMS', 'F',  N'No. of Billed Claims',                                           210, p.P_F,  p.P_F),
		('PMS', 'F1', N'  Claim Submitted in Collaborate MD',                            220, p.P_F,  p.P_F),
		('PMS', 'G',  N'No. of Unbilled Claims',                                         230, p.P_G,  p.P_G),
		('PMS', 'G1', N'  Unbilled',                                                     240, p.P_G1, p.P_G1),
		('PMS', 'G2', N'  Unbilled - Self Pay',                                          250, p.P_G2, p.P_G2),
		('PMS', 'G3', N'  Billed amount 0',                                              260, p.P_G3, p.P_G3),
		('PMS', 'H',  N'Billed Mismatches - Other samples billed / LIS Accessions NA',   270, p.P_F - p.L_C, p.P_F - p.L_C),
		('PMS', 'I',  N'No. of Fully Paid Claims',                                       280, p.P_I,  p.P_I),
		('PMS', 'J',  N'No. of Fully Patient Responsibility Claims',                     290, p.P_J,  p.P_J),
		('PMS', 'K',  N'No. of Adjusted/Written Off Claims',                             300, p.P_K,  p.P_K),
		('PMS', 'L',  N'No. of Partially Adjusted Claim',                                310, p.P_L,  p.P_L),
		('PMS', 'M',  N'No. of Partially Paid Claims',                                   320, p.P_M,  p.P_M),
		('PMS', 'N',  N'No. of Patient Paid Claims',                                     330, p.P_N,  p.P_N),
		('PMS', 'O',  N'No. of Insurance Balance Claims',                                340, p.P_O,  p.P_O),
		('PMS', 'O1', N'  No. of Fully Denied Claims',                                   350, p.P_O1, p.P_O1),
		('PMS', 'O2', N'  No. of Partially Denied Claims',                               360, p.P_O2, p.P_O2),
		('PMS', 'O3', N'  No. of No Response from Payor Claims',                         370, p.P_O3, p.P_O3),
		('PMS', 'O3.1',   N'    Claim Followed up',                                                    372, p.NrFollowed, p.NrFollowed),
		('PMS', 'O3.1.1', N'      High Risk - More than 30 days exceeded since last follow up',        374, p.NrHigh,     p.NrHigh),
		('PMS', 'O3.1.2', N'      Low Risk - Last followed up within 15 days',                         376, p.NrLow,      p.NrLow),
		('PMS', 'O3.1.3', N'      Medium Risk - More than 15 days since last follow up',               378, p.NrMed,      p.NrMed),
		('PMS', 'O3.2',   N'    Claim Not Followed Up',                                                 380, p.NrNot,      p.NrNot),
		-- Cash Breakdown
		('Cash', 'P',  N'Total Billed ($)',                     410, p.C_P,  0),
		('Cash', 'P1', N'  Claim Submitted in Collaborate MD',  420, p.C_P,  0),
		('Cash', 'Q',  N'Total Unbilled ($)',                   430, p.C_Q,  0),
		('Cash', 'Q1', N'  Unbilled',                           440, p.C_Q1, 0),
		('Cash', 'Q2', N'  Unbilled - Self Pay',                450, p.C_Q2, 0),
		('Cash', 'R',  N'Insurance Payment ($)',                460, p.C_R,  0),
		('Cash', 'S',  N'Patient Responsibility ($)',           470, p.C_S,  0),
		('Cash', 'T',  N'Adjustments / Write Off ($)',          480, p.C_T,  0),
		('Cash', 'U',  N'Partially Paid ($)',                   490, p.C_U,  0),
		('Cash', 'V',  N'Patient Paid ($)',                     500, p.C_V,  0),
		('Cash', 'W',  N'Insurance Balance ($)',                510, p.C_W,  0),
		('Cash', 'W1', N'  Fully Denials',                      520, p.C_W1, 0),
		('Cash', 'W2', N'  Partially Denied',                   530, p.C_W2, 0),
		('Cash', 'W3', N'  No Response from Payor',             540, p.C_W3, 0),
		-- Average Payment Per Claim
		('Avg', 'X', N'Average Payment ($) - Total Pay/Billed Claims',      610,
			ISNULL(ROUND((p.C_R + p.C_U) / NULLIF(CAST(p.P_F AS DECIMAL(38,6)), 0), 2), 0), p.P_F),
		('Avg', 'Y', N'Average Payment ($) - Total Pay/Paid Claims',        620,
			ISNULL(ROUND((p.C_R + p.C_U) / NULLIF(d.PaidClaims, 0), 2), 0), CAST(d.PaidClaims AS INT)),
		('Avg', 'Z', N'Average Payment ($) - Total Pay/Adjudicated Claims', 630,
			ISNULL(ROUND((p.C_R + p.C_U) / NULLIF(d.AdjudicatedClaims, 0), 2), 0), CAST(d.AdjudicatedClaims AS INT))
	) r(Category, RowCode, Description, SortOrder, MetricValue, ClaimCount);
END;
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetAnP_ExecutiveSummaryCellRows
(
    @Category   VARCHAR(10),
    @RowCode    NVARCHAR(100),
    @Year       INT           = 0,
    @Month      INT           = 0,
    @YearFrom   INT           = NULL,
    @YearTo     INT           = NULL,
    @MonthFrom  INT           = NULL,
    @MonthTo    INT           = NULL,
    @DosFrom    DATE          = NULL,
    @DosTo      DATE          = NULL,
    @BilledFrom DATE          = NULL,
    @BilledTo   DATE          = NULL,
    @Panels     NVARCHAR(MAX) = NULL,
    @Clinics    NVARCHAR(MAX) = NULL,
    @Providers  NVARCHAR(MAX) = NULL,
    @Reps       NVARCHAR(MAX) = NULL,
    @Page       INT           = 1,
    @PageSize   INT           = 100
)
AS
BEGIN
    SET NOCOUNT ON;

    SET @Category = LTRIM(RTRIM(ISNULL(@Category, '')));
    SET @RowCode  = UPPER(LTRIM(RTRIM(ISNULL(@RowCode, N''))));
    SET @Year     = ISNULL(@Year, 0);
    SET @Month    = ISNULL(@Month, 0);
    IF ISNULL(@Page, 0) < 1 SET @Page = 1;
    IF @PageSize IS NULL OR @PageSize < 0 SET @PageSize = 100;

    /* ---- Page filters (as usp_GetAnP_ExecutiveSummary) ---------------------- */
    DECLARE @UseBilledDate BIT = CASE WHEN (@BilledFrom IS NOT NULL OR @BilledTo IS NOT NULL)
                                        AND @DosFrom IS NULL AND @DosTo IS NULL THEN 1 ELSE 0 END;
    DECLARE @From DATE = CASE WHEN @UseBilledDate = 1 THEN @BilledFrom ELSE @DosFrom END;
    DECLARE @To   DATE = CASE WHEN @UseBilledDate = 1 THEN @BilledTo   ELSE @DosTo   END;

    CREATE TABLE #Filters (Dim VARCHAR(10) NOT NULL, Val NVARCHAR(300) COLLATE DATABASE_DEFAULT NOT NULL);
    INSERT INTO #Filters (Dim, Val)
    SELECT f.Dim, LTRIM(RTRIM(s.value))
    FROM (VALUES ('Panel', @Panels), ('Clinic', @Clinics), ('Provider', @Providers), ('Rep', @Reps)) f(Dim, Vals)
    CROSS APPLY STRING_SPLIT(ISNULL(f.Vals, N''), N',') s
    WHERE LTRIM(RTRIM(s.value)) <> N'';

    DECLARE @HasPanel    BIT = CASE WHEN EXISTS (SELECT 1 FROM #Filters WHERE Dim = 'Panel')    THEN 1 ELSE 0 END;
    DECLARE @HasClinic   BIT = CASE WHEN EXISTS (SELECT 1 FROM #Filters WHERE Dim = 'Clinic')   THEN 1 ELSE 0 END;
    DECLARE @HasProvider BIT = CASE WHEN EXISTS (SELECT 1 FROM #Filters WHERE Dim = 'Provider') THEN 1 ELSE 0 END;
    DECLARE @HasRep      BIT = CASE WHEN EXISTS (SELECT 1 FROM #Filters WHERE Dim = 'Rep')      THEN 1 ELSE 0 END;

    /* ---- Row definitions (as usp_AnP_ES_Compute) ---------------------------- */
    DECLARE @Billed   NVARCHAR(100) = N'Bill Status IN (Billed, Billed - Self Pay)';
    DECLARE @Unbilled NVARCHAR(100) = N'Bill Status IN (Unbilled, Unbilled - Self Pay)';
    DECLARE @Def TABLE
    (
        Category  VARCHAR(10)    NOT NULL,
        RowCode   NVARCHAR(20)   NOT NULL,
        RuleText  NVARCHAR(1000) NOT NULL,
        AmountCol NVARCHAR(100)  NULL,
        IsFormula BIT            NOT NULL
    );
    INSERT INTO @Def (Category, RowCode, RuleText, AmountCol, IsFormula) VALUES
        ('LIS', 'A',  N'Every sample (no status filter)', NULL, 0),
        ('LIS', 'B',  N'NewStatus = Billable', NULL, 0),
        ('LIS', 'C',  N'NewStatus = Billable AND BillCategory = Billed', NULL, 0),
        ('LIS', 'C1', N'NewStatus = Billable AND BillCategory = Billed', NULL, 0),
        ('LIS', 'D',  N'NewStatus = Billable AND BillCategory IN (Unbilled, Not Billed)', NULL, 0),
        ('LIS', 'D1', N'NewStatus = Billable AND BillCategory IN (Unbilled, Not Billed) AND SubStatus = Ready to Bill', NULL, 0),
        ('LIS', 'D2', N'NewStatus = Billable AND BillCategory IN (Unbilled, Not Billed) AND SubStatus IN (Entered Not Submitted, Entered Not Billed)', NULL, 0),
        ('LIS', 'E',  N'NewStatus <> Billable (blank included)', NULL, 0),
        ('LIS', 'F',  N'NewStatus IN (Duplicate, Duplicate - Sample in Spector, Duplicate - Sample Resulted in Spector)', NULL, 0),
        ('LIS', 'G',  N'NewStatus = System Test', NULL, 0),
        ('LIS', 'H',  N'NewStatus IN (Yet to Be Validate, Yet to be validated, Yet be validated) AND SubStatus <> Entered Not Submitted', NULL, 0),
        ('PMS', 'F',  @Billed + N' AND Claim Status <> 0 Billed Amount', NULL, 0),
        ('PMS', 'F1', @Billed + N' AND Claim Status <> 0 Billed Amount', NULL, 0),
        ('PMS', 'G',  @Unbilled + N' AND Claim Status <> 0 Billed Amount', NULL, 0),
        ('PMS', 'G1', N'Bill Status = Unbilled AND Claim Status <> 0 Billed Amount', NULL, 0),
        ('PMS', 'G2', N'Bill Status = Unbilled - Self Pay AND Claim Status <> 0 Billed Amount', NULL, 0),
        ('PMS', 'G3', N'Claim Status = 0 Billed Amount (any Bill Status)', NULL, 0),
        ('PMS', 'H',  N'Formula: No. of Billed Claims (PMS F) - LIS Billed samples (LIS C), for the same period', NULL, 1),
        ('PMS', 'I',  @Billed + N' AND Claim Status = Fully Paid', NULL, 0),
        ('PMS', 'J',  @Billed + N' AND Claim Status = Patient Responsibility', NULL, 0),
        ('PMS', 'K',  @Billed + N' AND Claim Status = Fully Adjusted', NULL, 0),
        ('PMS', 'L',  @Billed + N' AND Claim Status = Partially Adjusted', NULL, 0),
        ('PMS', 'M',  @Billed + N' AND Claim Status = Partially Paid', NULL, 0),
        ('PMS', 'N',  @Billed + N' AND Claim Status = Patient Payment', NULL, 0),
        ('PMS', 'O',  @Billed + N' AND Claim Status IN (Fully Denied, No Response, Partially Denied)', NULL, 0),
        ('PMS', 'O1', @Billed + N' AND Claim Status = Fully Denied', NULL, 0),
        ('PMS', 'O2', @Billed + N' AND Claim Status = Partially Denied', NULL, 0),
        ('PMS', 'O3', @Billed + N' AND Claim Status = No Response', NULL, 0),
        ('PMS', 'O3.1', N'No Response Claim sheet: Claim follow up breakdown = Claim Followed up', NULL, 0),
        ('PMS', 'O3.1.1', N'Claim follow up breakdown = Claim Followed up AND Risk Level = High Risk - More than 30 days exceeded since last follow up', NULL, 0),
        ('PMS', 'O3.1.2', N'Claim follow up breakdown = Claim Followed up AND Risk Level = Low Risk - Last followed up within 15 days', NULL, 0),
        ('PMS', 'O3.1.3', N'Claim follow up breakdown = Claim Followed up AND Risk Level = Medium Risk - More than 15 days since last follow up', NULL, 0),
        ('PMS', 'O3.2', N'No Response Claim sheet: Claim follow up breakdown = Claim Not Followed Up', NULL, 0),
        ('Cash', 'P',  @Billed, N'ChargeAmount', 0),
        ('Cash', 'P1', @Billed, N'ChargeAmount', 0),
        ('Cash', 'Q',  @Unbilled, N'ChargeAmount', 0),
        ('Cash', 'Q1', N'Bill Status = Unbilled', N'ChargeAmount', 0),
        ('Cash', 'Q2', N'Bill Status = Unbilled - Self Pay', N'ChargeAmount', 0),
        ('Cash', 'R',  @Billed + N' AND Claim Status = Fully Paid', N'InsurancePayment', 0),
        ('Cash', 'S',  @Billed, N'PatientBalance', 0),
        ('Cash', 'T',  @Billed, N'TotalAdjustments', 0),
        ('Cash', 'U',  N'Claim Status IN (Fully Adjusted, Partially Adjusted, Partially Denied, Partially Paid) (any Bill Status)', N'InsurancePayment', 0),
        ('Cash', 'V',  @Billed, N'PatientPayment', 0),
        ('Cash', 'W',  @Billed, N'TotalInsuranceBalance', 0),
        ('Cash', 'W1', @Billed + N' AND Claim Status = Fully Denied', N'TotalInsuranceBalance', 0),
        ('Cash', 'W2', @Billed + N' AND Claim Status NOT IN (Fully Denied, No Response)', N'TotalInsuranceBalance', 0),
        ('Cash', 'W3', @Billed + N' AND Claim Status = No Response', N'TotalInsuranceBalance', 0),
        ('Avg', 'X',  N'Formula: (Insurance Payment $ + Partially Paid $) / No. of Billed Claims (PMS F)', NULL, 1),
        ('Avg', 'Y',  N'Formula: (Insurance Payment $ + Partially Paid $) / (Fully Paid + Partially Paid claims)', NULL, 1),
        ('Avg', 'Z',  N'Formula: (Insurance Payment $ + Partially Paid $) / (Fully Paid + Partially Paid + Patient Responsibility + Adjusted + Partially Adjusted + Patient Paid + Fully Denied + Partially Denied claims)', NULL, 1);

    DECLARE @RuleText NVARCHAR(1000), @AmountCol NVARCHAR(100), @IsFormula BIT;
    SELECT @RuleText = RuleText, @AmountCol = AmountCol, @IsFormula = IsFormula
    FROM @Def WHERE Category = @Category AND RowCode = @RowCode;

    IF @RuleText IS NULL
    BEGIN
        RAISERROR(N'usp_GetAnP_ExecutiveSummaryCellRows: unknown row %s / %s.', 16, 1, @Category, @RowCode);
        RETURN;
    END;

    DECLARE @IsLis BIT = CASE WHEN @Category = 'LIS' THEN 1 ELSE 0 END;
    DECLARE @PeriodCol NVARCHAR(60) =
        CASE WHEN @IsLis = 1 THEN CASE WHEN @UseBilledDate = 1 THEN N'BilledDate' ELSE N'RequestCollectDate' END
             ELSE CASE WHEN @UseBilledDate = 1 THEN N'FirstBilledDate' ELSE N'DateofService' END END;
    DECLARE @PeriodText NVARCHAR(200) =
        CASE WHEN @Year = 0 THEN N'all periods (Grand Total)'
             WHEN @Month = 0 THEN N'year ' + CAST(@Year AS NVARCHAR(4)) + N' (Year Total)'
             ELSE DATENAME(MONTH, DATEFROMPARTS(@Year, @Month, 1)) + N' ' + CAST(@Year AS NVARCHAR(4)) END;

    /* ---- 1. Rules ----------------------------------------------------------- */
    DECLARE @Rules TABLE (RuleOrder INT IDENTITY(1,1), RuleGroup NVARCHAR(40), RuleText NVARCHAR(2000));
    DECLARE @IsNoResp BIT = CASE WHEN @RowCode IN (N'O3.1', N'O3.1.1', N'O3.1.2', N'O3.1.3', N'O3.2') THEN 1 ELSE 0 END;

    INSERT INTO @Rules (RuleGroup, RuleText)
    SELECT N'Source', CASE WHEN @IsLis = 1 THEN N'dbo.LIMSMaster - one row per sample'
                           WHEN @IsNoResp = 1 THEN N'dbo.NoResponseClaim - one row per claim from the No Response Claim sheet'
                           ELSE N'dbo.ClaimLevelData - one row per claim' END
    WHERE @IsFormula = 0;
    INSERT INTO @Rules (RuleGroup, RuleText)
    SELECT N'Base filter', @PeriodCol + N' is a valid date; Bill Status with doubled spaces collapsed'
    WHERE @IsFormula = 0 AND @IsLis = 0 AND @IsNoResp = 0;
    INSERT INTO @Rules (RuleGroup, RuleText)
    SELECT N'Base filter', N'Follow-up and risk text compared with extra spaces collapsed, not case sensitive'
    WHERE @IsNoResp = 1;
    INSERT INTO @Rules (RuleGroup, RuleText)
    SELECT N'Base filter', @PeriodCol + N' is a valid date; blank NewStatus / BillCategory / SubStatus = empty text'
    WHERE @IsFormula = 0 AND @IsLis = 1;
    INSERT INTO @Rules (RuleGroup, RuleText)
    SELECT N'Period', @PeriodCol + N' in ' + @PeriodText;
    INSERT INTO @Rules (RuleGroup, RuleText) VALUES (CASE WHEN @IsFormula = 1 THEN N'Formula' ELSE N'Row rule' END, @RuleText);
    INSERT INTO @Rules (RuleGroup, RuleText)
    SELECT N'Measure', CASE WHEN @AmountCol IS NOT NULL THEN N'Sum of ' + @AmountCol
                            WHEN @IsLis = 1 THEN N'Count of samples (rows)'
                            ELSE N'Count of claims (rows)' END
    WHERE @IsFormula = 0;

    INSERT INTO @Rules (RuleGroup, RuleText)
    SELECT N'Page filter', v.Txt
    FROM (VALUES
        (CASE WHEN @From IS NOT NULL OR @To IS NOT NULL
              THEN (CASE WHEN @UseBilledDate = 1 THEN N'Billed Date' ELSE N'DOS' END) + N' from '
                   + ISNULL(CONVERT(NVARCHAR(10), @From, 101), N'(any)') + N' to ' + ISNULL(CONVERT(NVARCHAR(10), @To, 101), N'(any)') END),
        (CASE WHEN @YearFrom IS NOT NULL OR @YearTo IS NOT NULL
              THEN N'Year ' + ISNULL(CAST(@YearFrom AS NVARCHAR(4)), N'(any)') + N' - ' + ISNULL(CAST(@YearTo AS NVARCHAR(4)), N'(any)') END),
        (CASE WHEN @MonthFrom IS NOT NULL OR @MonthTo IS NOT NULL
              THEN N'Month ' + ISNULL(CAST(@MonthFrom AS NVARCHAR(2)), N'(any)') + N' - ' + ISNULL(CAST(@MonthTo AS NVARCHAR(2)), N'(any)') END),
        (CASE WHEN @HasPanel = 1    THEN (CASE WHEN @IsLis = 1 THEN N'PanelName' ELSE N'Panelname' END) + N' IN (' + @Panels + N')' END),
        (CASE WHEN @HasClinic = 1   THEN N'ClinicName IN (' + @Clinics + N')' END),
        (CASE WHEN @HasProvider = 1 THEN N'ReferringProvider IN (' + @Providers + N')' END),
        (CASE WHEN @HasRep = 1 AND @IsLis = 0 THEN N'SalesRepname IN (' + @Reps + N')' END)
    ) v(Txt)
    WHERE v.Txt IS NOT NULL;

    /* ---- Formula rows: components from the Executive Summary itself ---------- */
    IF @IsFormula = 1
    BEGIN
        CREATE TABLE #Es
        (
            RowCode NVARCHAR(20) COLLATE DATABASE_DEFAULT NOT NULL,
            Category VARCHAR(10) NOT NULL,
            Description NVARCHAR(300) COLLATE DATABASE_DEFAULT NOT NULL,
            BillYear INT NOT NULL, BillMonth INT NOT NULL,
            MetricValue DECIMAL(18,2) NOT NULL,
            SortOrder INT NOT NULL
        );
        INSERT INTO #Es
        EXEC dbo.usp_GetAnP_ExecutiveSummary
            @YearFrom = @YearFrom, @YearTo = @YearTo, @MonthFrom = @MonthFrom, @MonthTo = @MonthTo,
            @DosFrom = @DosFrom, @DosTo = @DosTo, @BilledFrom = @BilledFrom, @BilledTo = @BilledTo,
            @Panels = @Panels, @Clinics = @Clinics, @Providers = @Providers, @Reps = @Reps;

        DECLARE @Comp TABLE
        (
            Seq INT NOT NULL, Section NVARCHAR(20) NOT NULL, Op NVARCHAR(4) NOT NULL,
            Category VARCHAR(10) NULL, RowCode NVARCHAR(20) NULL, Label NVARCHAR(200) NULL,
            IsMoney BIT NOT NULL, IsTotal BIT NOT NULL
        );
        IF @RowCode = N'H'
            INSERT INTO @Comp VALUES
                (1, N'Calculation', N'',  'PMS', N'F', NULL, 0, 0),
                (2, N'Calculation', N'-', 'LIS', N'C', NULL, 0, 0),
                (9, N'Result',      N'=', 'PMS', N'H', NULL, 0, 1);
        ELSE
        BEGIN
            INSERT INTO @Comp VALUES
                (1, N'Numerator', N'',  'Cash', N'R', NULL, 1, 0),
                (2, N'Numerator', N'+', 'Cash', N'U', NULL, 1, 0),
                (4, N'Numerator', N'=', NULL, NULL, N'Total Payments ($)', 1, 1);
            IF @RowCode = N'X'
                INSERT INTO @Comp VALUES (11, N'Denominator', N'', 'PMS', N'F', NULL, 0, 0);
            ELSE IF @RowCode = N'Y'
                INSERT INTO @Comp VALUES
                    (11, N'Denominator', N'',  'PMS', N'I', NULL, 0, 0),
                    (12, N'Denominator', N'+', 'PMS', N'M', NULL, 0, 0);
            ELSE
                INSERT INTO @Comp VALUES
                    (11, N'Denominator', N'',  'PMS', N'I',  NULL, 0, 0),
                    (12, N'Denominator', N'+', 'PMS', N'M',  NULL, 0, 0),
                    (13, N'Denominator', N'+', 'PMS', N'J',  NULL, 0, 0),
                    (14, N'Denominator', N'+', 'PMS', N'K',  NULL, 0, 0),
                    (15, N'Denominator', N'+', 'PMS', N'L',  NULL, 0, 0),
                    (16, N'Denominator', N'+', 'PMS', N'N',  NULL, 0, 0),
                    (17, N'Denominator', N'+', 'PMS', N'O1', NULL, 0, 0),
                    (18, N'Denominator', N'+', 'PMS', N'O2', NULL, 0, 0);
            IF @RowCode <> N'X'
                INSERT INTO @Comp VALUES (19, N'Denominator', N'=', NULL, NULL,
                    CASE @RowCode WHEN N'Y' THEN N'Paid claims' ELSE N'Adjudicated claims' END, 0, 1);
            INSERT INTO @Comp VALUES (29, N'Result', N'=', 'Avg', @RowCode, NULL, 1, 1);
        END;

        DROP TABLE IF EXISTS #CompV;
        SELECT c.Seq, c.Section, c.Op, c.Category, c.RowCode, c.IsMoney, c.IsTotal,
               COALESCE(c.Label, LTRIM(RTRIM(e.Description))) AS Component,
               e.MetricValue AS Value
        INTO #CompV
        FROM @Comp c
        LEFT JOIN #Es e ON e.Category = c.Category AND e.RowCode = c.RowCode
                       AND e.BillYear = @Year AND e.BillMonth = @Month;

        -- Subtotal lines = sum of their section's components.
        UPDATE t SET Value = s.Total
        FROM #CompV t
        CROSS APPLY (SELECT SUM(ISNULL(x.Value, 0)) AS Total FROM #CompV x
                     WHERE x.Section = t.Section AND x.IsTotal = 0) s
        WHERE t.IsTotal = 1 AND t.RowCode IS NULL;

        UPDATE #CompV SET Value = ISNULL(Value, 0);

        DECLARE @Result DECIMAL(18,2) = (SELECT Value FROM #CompV WHERE Section = N'Result');
        DECLARE @Calc NVARCHAR(1000);
        IF @RowCode = N'H'
            SELECT @Calc = FORMAT(MAX(CASE WHEN RowCode = N'F' THEN Value END), 'N0') + N' - '
                         + FORMAT(MAX(CASE WHEN RowCode = N'C' THEN Value END), 'N0') + N' = '
                         + FORMAT(@Result, 'N0')
            FROM #CompV;
        ELSE
            SELECT @Calc = N'$' + FORMAT(MAX(CASE WHEN Section = N'Numerator' AND IsTotal = 1 THEN Value END), 'N2') + N' / '
                         + FORMAT(MAX(CASE WHEN Section = N'Denominator' AND (IsTotal = 1 OR @RowCode = N'X') THEN Value END), 'N0')
                         + N' = $' + FORMAT(@Result, 'N2')
            FROM #CompV;

        INSERT INTO @Rules (RuleGroup, RuleText) VALUES (N'Calculation', @Calc);
        SELECT RuleOrder, RuleGroup, RuleText FROM @Rules ORDER BY RuleOrder;

        SELECT CAST(NULL AS NVARCHAR(100)) AS SourceTable, N'Formula' AS Measure, CAST(NULL AS NVARCHAR(100)) AS AmountColumn,
               0 AS TotalRows, @Result AS TotalAmount, CAST(1 AS BIT) AS IsFormula;

        SELECT Section, Op AS [Operator], Component, Category, RowCode, Value, IsMoney, IsTotal
        FROM #CompV
        ORDER BY Seq;
        RETURN;
    END;

    IF @IsNoResp = 1
    BEGIN
        SELECT RuleOrder, RuleGroup, RuleText FROM @Rules ORDER BY RuleOrder;

        DECLARE @SkipNr INT = CASE WHEN @PageSize = 0 THEN 0 ELSE (@Page - 1) * @PageSize END;
        DECLARE @TakeNr INT = CASE WHEN @PageSize = 0 THEN 2147483647 ELSE @PageSize END;
        EXEC dbo.usp_AnP_ES_NoResponseCellRows
            @RowCode = @RowCode, @Year = @Year, @Month = @Month, @UseBilledDate = @UseBilledDate,
            @From = @From, @To = @To, @YearFrom = @YearFrom, @YearTo = @YearTo,
            @MonthFrom = @MonthFrom, @MonthTo = @MonthTo,
            @Panels = @Panels, @Clinics = @Clinics, @Providers = @Providers, @Reps = @Reps,
            @Skip = @SkipNr, @Take = @TakeNr;
        RETURN;
    END;

    SELECT RuleOrder, RuleGroup, RuleText FROM @Rules ORDER BY RuleOrder;

    DECLARE @Skip INT = CASE WHEN @PageSize = 0 THEN 0 ELSE (@Page - 1) * @PageSize END;
    DECLARE @Take INT = CASE WHEN @PageSize = 0 THEN 2147483647 ELSE @PageSize END;
    DECLARE @Cols NVARCHAR(MAX), @Sql NVARCHAR(MAX);
    DECLARE @Lead TABLE (Ord INT NOT NULL, Name SYSNAME NOT NULL);

    /* ---- LIS samples -------------------------------------------------------- */
    IF @IsLis = 1
    BEGIN
        -- LIMSMaster has no unique key (Accession repeats), so the rows are copied whole.
        SELECT d.PeriodDate AS EsPeriodDate, l.*
        INTO #L
        FROM dbo.LIMSMaster l
        CROSS APPLY (SELECT CASE WHEN @UseBilledDate = 1 THEN TRY_CAST(l.BilledDate AS DATE)
                                 ELSE TRY_CAST(l.RequestCollectDate AS DATE) END AS PeriodDate) d
        CROSS APPLY (SELECT ISNULL(LTRIM(RTRIM(l.NewStatus)), N'')    AS NS,
                            ISNULL(LTRIM(RTRIM(l.BillCategory)), N'') AS BC,
                            ISNULL(LTRIM(RTRIM(l.SubStatus)), N'')    AS SS) n
        WHERE d.PeriodDate IS NOT NULL
          AND (@From      IS NULL OR d.PeriodDate >= @From)
          AND (@To        IS NULL OR d.PeriodDate <= @To)
          AND (@YearFrom  IS NULL OR YEAR(d.PeriodDate)  >= @YearFrom)
          AND (@YearTo    IS NULL OR YEAR(d.PeriodDate)  <= @YearTo)
          AND (@MonthFrom IS NULL OR MONTH(d.PeriodDate) >= @MonthFrom)
          AND (@MonthTo   IS NULL OR MONTH(d.PeriodDate) <= @MonthTo)
          AND (@Year  = 0 OR YEAR(d.PeriodDate)  = @Year)
          AND (@Month = 0 OR MONTH(d.PeriodDate) = @Month)
          AND (@HasPanel    = 0 OR LTRIM(RTRIM(ISNULL(l.PanelName, N'')))         IN (SELECT Val FROM #Filters WHERE Dim = 'Panel'))
          AND (@HasClinic   = 0 OR LTRIM(RTRIM(ISNULL(l.ClinicName, N'')))        IN (SELECT Val FROM #Filters WHERE Dim = 'Clinic'))
          AND (@HasProvider = 0 OR LTRIM(RTRIM(ISNULL(l.ReferringProvider, N''))) IN (SELECT Val FROM #Filters WHERE Dim = 'Provider'))
          AND (   @RowCode = N'A'
               OR (@RowCode = N'B'  AND n.NS = N'Billable')
               OR (@RowCode IN (N'C', N'C1') AND n.NS = N'Billable' AND n.BC = N'Billed')
               OR (@RowCode = N'D'  AND n.NS = N'Billable' AND n.BC IN (N'Unbilled', N'Not Billed'))
               OR (@RowCode = N'D1' AND n.NS = N'Billable' AND n.BC IN (N'Unbilled', N'Not Billed') AND n.SS = N'Ready to Bill')
               OR (@RowCode = N'D2' AND n.NS = N'Billable' AND n.BC IN (N'Unbilled', N'Not Billed')
                                    AND n.SS IN (N'Entered Not Submitted', N'Entered Not Billed'))
               OR (@RowCode = N'E'  AND n.NS <> N'Billable')
               OR (@RowCode = N'F'  AND n.NS IN (N'Duplicate', N'Duplicate - Sample in Spector', N'Duplicate - Sample Resulted in Spector'))
               OR (@RowCode = N'G'  AND n.NS = N'System Test')
               OR (@RowCode = N'H'  AND n.NS IN (N'Yet to Be Validate', N'Yet to be validated', N'Yet be validated')
                                    AND n.SS <> N'Entered Not Submitted'))
        OPTION (RECOMPILE);

        SELECT N'dbo.LIMSMaster' AS SourceTable, N'Count of samples' AS Measure, CAST(NULL AS NVARCHAR(100)) AS AmountColumn,
               COUNT(*) AS TotalRows, CAST(0 AS DECIMAL(18,2)) AS TotalAmount, CAST(0 AS BIT) AS IsFormula
        FROM #L;

        INSERT INTO @Lead (Ord, Name) VALUES
            (1, N'Accession'), (2, N'RequestCollectDate'), (3, N'BilledDate'), (4, N'NewStatus'),
            (5, N'BillCategory'), (6, N'SubStatus'), (7, N'ResultStatus'), (8, N'PanelName'),
            (9, N'ClinicName'), (10, N'ReferringProvider'), (11, N'PrimaryInsurance');

        SELECT @Cols = STRING_AGG(CAST(QUOTENAME(c.name) AS NVARCHAR(MAX)), N', ')
                       WITHIN GROUP (ORDER BY ISNULL(ld.Ord, 1000), c.column_id)
        FROM sys.columns c
        LEFT JOIN @Lead ld ON ld.Name = c.name COLLATE DATABASE_DEFAULT
        WHERE c.object_id = OBJECT_ID(N'dbo.LIMSMaster');

        SET @Sql = N'SELECT ' + @Cols + N' FROM #L ORDER BY EsPeriodDate, Accession
                     OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;';
        EXEC sys.sp_executesql @Sql, N'@Skip INT, @Take INT', @Skip = @Skip, @Take = @Take;
        RETURN;
    END;

    /* ---- Claims (PMS / Cash) ------------------------------------------------ */
    SELECT
        c.RecordId,
        c.ClaimID, c.AccessionNumber,
        TRY_CAST(c.DateofService AS DATE)   AS DateofService,
        TRY_CAST(c.FirstBilledDate AS DATE) AS FirstBilledDate,
        c.PayerName_Raw, c.Panelname, c.ClinicName, c.ReferringProvider, c.SalesRepname,
        n.BillStatus AS BilledStatus, n.ClaimStatus,
        v.ChargeAmount, v.InsurancePayment, v.PatientPayment, v.PatientBalance, v.TotalAdjustments, v.TotalInsuranceBalance,
        CASE @AmountCol
            WHEN N'ChargeAmount'          THEN v.ChargeAmount
            WHEN N'InsurancePayment'      THEN v.InsurancePayment
            WHEN N'PatientPayment'        THEN v.PatientPayment
            WHEN N'PatientBalance'        THEN v.PatientBalance
            WHEN N'TotalAdjustments'      THEN v.TotalAdjustments
            WHEN N'TotalInsuranceBalance' THEN v.TotalInsuranceBalance
        END AS Amount,
        d.PeriodDate
    INTO #C
    FROM dbo.ClaimLevelData c
    CROSS APPLY (SELECT CASE WHEN @UseBilledDate = 1 THEN TRY_CAST(c.FirstBilledDate AS DATE)
                             ELSE TRY_CAST(c.DateofService AS DATE) END AS PeriodDate) d
    CROSS APPLY (SELECT
        LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(ISNULL(c.BilledStatus, N''), N'  ', N' '), N'  ', N' '), N'  ', N' '))) AS BillStatus,
        ISNULL(LTRIM(RTRIM(c.ClaimStatus)), N'') AS ClaimStatus) n
    CROSS APPLY (SELECT
        ISNULL(TRY_CAST(c.ChargeAmount          AS DECIMAL(18,2)), 0) AS ChargeAmount,
        ISNULL(TRY_CAST(c.InsurancePayment      AS DECIMAL(18,2)), 0) AS InsurancePayment,
        ISNULL(TRY_CAST(c.PatientPayment        AS DECIMAL(18,2)), 0) AS PatientPayment,
        ISNULL(TRY_CAST(c.PatientBalance        AS DECIMAL(18,2)), 0) AS PatientBalance,
        ISNULL(TRY_CAST(c.TotalAdjustments      AS DECIMAL(18,2)), 0) AS TotalAdjustments,
        ISNULL(TRY_CAST(c.TotalInsuranceBalance AS DECIMAL(18,2)), 0) AS TotalInsuranceBalance) v
    CROSS APPLY (SELECT CASE WHEN n.BillStatus IN (N'Billed', N'Billed - Self Pay') THEN 1 ELSE 0 END AS IsBilled,
                        CASE WHEN n.BillStatus IN (N'Unbilled', N'Unbilled - Self Pay') THEN 1 ELSE 0 END AS IsUnbilled) b
    WHERE d.PeriodDate IS NOT NULL
      AND (@From      IS NULL OR d.PeriodDate >= @From)
      AND (@To        IS NULL OR d.PeriodDate <= @To)
      AND (@YearFrom  IS NULL OR YEAR(d.PeriodDate)  >= @YearFrom)
      AND (@YearTo    IS NULL OR YEAR(d.PeriodDate)  <= @YearTo)
      AND (@MonthFrom IS NULL OR MONTH(d.PeriodDate) >= @MonthFrom)
      AND (@MonthTo   IS NULL OR MONTH(d.PeriodDate) <= @MonthTo)
      AND (@Year  = 0 OR YEAR(d.PeriodDate)  = @Year)
      AND (@Month = 0 OR MONTH(d.PeriodDate) = @Month)
      AND (@HasPanel    = 0 OR LTRIM(RTRIM(ISNULL(c.Panelname, N'')))         IN (SELECT Val FROM #Filters WHERE Dim = 'Panel'))
      AND (@HasClinic   = 0 OR LTRIM(RTRIM(ISNULL(c.ClinicName, N'')))        IN (SELECT Val FROM #Filters WHERE Dim = 'Clinic'))
      AND (@HasProvider = 0 OR LTRIM(RTRIM(ISNULL(c.ReferringProvider, N''))) IN (SELECT Val FROM #Filters WHERE Dim = 'Provider'))
      AND (@HasRep      = 0 OR LTRIM(RTRIM(ISNULL(c.SalesRepname, N'')))      IN (SELECT Val FROM #Filters WHERE Dim = 'Rep'))
      AND (   (@RowCode IN (N'F', N'F1') AND b.IsBilled = 1 AND n.ClaimStatus <> N'0 Billed Amount')
           OR (@RowCode = N'G'  AND b.IsUnbilled = 1 AND n.ClaimStatus <> N'0 Billed Amount')
           OR (@RowCode = N'G1' AND n.BillStatus = N'Unbilled' AND n.ClaimStatus <> N'0 Billed Amount')
           OR (@RowCode = N'G2' AND n.BillStatus = N'Unbilled - Self Pay' AND n.ClaimStatus <> N'0 Billed Amount')
           OR (@RowCode = N'G3' AND n.ClaimStatus = N'0 Billed Amount')
           OR (@RowCode IN (N'I', N'R') AND b.IsBilled = 1 AND n.ClaimStatus = N'Fully Paid')
           OR (@RowCode = N'J'  AND b.IsBilled = 1 AND n.ClaimStatus = N'Patient Responsibility')
           OR (@RowCode = N'K'  AND b.IsBilled = 1 AND n.ClaimStatus = N'Fully Adjusted')
           OR (@RowCode = N'L'  AND b.IsBilled = 1 AND n.ClaimStatus = N'Partially Adjusted')
           OR (@RowCode = N'M'  AND b.IsBilled = 1 AND n.ClaimStatus = N'Partially Paid')
           OR (@RowCode = N'N'  AND b.IsBilled = 1 AND n.ClaimStatus = N'Patient Payment')
           OR (@RowCode = N'O'  AND b.IsBilled = 1 AND n.ClaimStatus IN (N'Fully Denied', N'No Response', N'Partially Denied'))
           OR (@RowCode = N'O1' AND b.IsBilled = 1 AND n.ClaimStatus = N'Fully Denied')
           OR (@RowCode = N'O2' AND b.IsBilled = 1 AND n.ClaimStatus = N'Partially Denied')
           OR (@RowCode = N'O3' AND b.IsBilled = 1 AND n.ClaimStatus = N'No Response')
           OR (@RowCode IN (N'P', N'P1', N'S', N'T', N'V', N'W') AND b.IsBilled = 1)
           OR (@RowCode = N'Q'  AND b.IsUnbilled = 1)
           OR (@RowCode = N'Q1' AND n.BillStatus = N'Unbilled')
           OR (@RowCode = N'Q2' AND n.BillStatus = N'Unbilled - Self Pay')
           OR (@RowCode = N'U'  AND n.ClaimStatus IN (N'Fully Adjusted', N'Partially Adjusted', N'Partially Denied', N'Partially Paid'))
           OR (@RowCode = N'W1' AND b.IsBilled = 1 AND n.ClaimStatus = N'Fully Denied')
           OR (@RowCode = N'W2' AND b.IsBilled = 1 AND n.ClaimStatus NOT IN (N'Fully Denied', N'No Response'))
           OR (@RowCode = N'W3' AND b.IsBilled = 1 AND n.ClaimStatus = N'No Response'))
    OPTION (RECOMPILE);

    SELECT N'dbo.ClaimLevelData' AS SourceTable,
           CASE WHEN @AmountCol IS NULL THEN N'Count of claims' ELSE N'Sum of ' + @AmountCol END AS Measure,
           @AmountCol AS AmountColumn,
           COUNT(*) AS TotalRows,
           CAST(ISNULL(SUM(Amount), 0) AS DECIMAL(18,2)) AS TotalAmount,
           CAST(0 AS BIT) AS IsFormula
    FROM #C;

    -- Analyze Pathology mandatory ClaimLevelData columns, in order (LabClaimLineColumnCatalog ["AnalyzePathology"]);
    -- $ rows lead with the measured Amount. p = #C (dates as DATE, Bill Status normalised, amounts as numbers).
    SET @Cols = CASE WHEN @AmountCol IS NULL THEN N'' ELSE N'p.Amount, ' END + N'c.LabID, c.LabName, p.ClaimID, p.AccessionNumber, p.PayerName_Raw, c.PayerType,
               p.ReferringProvider, c.BillingProvider, p.ClinicName, c.PatientID, c.PatientName, c.PatientDOB,
               c.SubscriberId, p.DateofService, c.ChargeEnteredDate, p.FirstBilledDate, c.LastBilledDate, c.BilledWeek,
               p.BilledStatus, p.Panelname, c.CPTCodeXUnitsXModifier, c.CPTCodeList, c.UnitsList, c.ModifierList,
               c.POS, p.ChargeAmount, p.InsurancePayment, p.PatientPayment, c.TotalPayments, c.InsuranceAdjustments,
               c.PatientAdjustments, p.TotalAdjustments, c.InsuranceBalance, p.PatientBalance, c.TotalBalance, p.TotalInsuranceBalance,
               c.OtherBalance, c.ChargeToDate, c.ChargeTotalPayments, c.ChargeTotalAdjustments, c.CheckDate, c.PaymentPostedDate,
               c.PostedWeek, p.ClaimStatus, c.DenialCode, c.DenialCodeNormalized, c.DenialDescription, c.DenialDate,
               c.ICDCode, c.ICDPointer, c.AgingDOS, c.PaymentPercent, c.FullyPaidCount, c.FullyPaidAmount,
               c.Adjudicated, c.AdjudicatedAmount, c.Bucket30, c.Bucket30Amount, c.Bucket60, c.Bucket60Amount,
               c.Facility, c.OrderingProviderID, c.DaystoDOS, c.RollingDays, c.DaystoBill, c.DaystoPost';

    SET @Sql = N'SELECT ' + @Cols + N'
                 FROM #C p
                 JOIN dbo.ClaimLevelData c ON c.RecordId = p.RecordId
                 ORDER BY p.PeriodDate, p.ClaimID, p.RecordId
                 OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;';
    EXEC sys.sp_executesql @Sql, N'@Skip INT, @Take INT', @Skip = @Skip, @Take = @Take;
END;
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshAnP_ExecutiveSummary
AS
BEGIN
	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	CREATE TABLE #EsLis
	(
		ESYear       INT           NOT NULL,
		ESMonth      INT           NOT NULL,
		NewStatus    NVARCHAR(100) COLLATE DATABASE_DEFAULT NOT NULL,
		BillCategory NVARCHAR(100) COLLATE DATABASE_DEFAULT NOT NULL,
		SubStatus    NVARCHAR(100) COLLATE DATABASE_DEFAULT NOT NULL,
		Cnt          INT           NOT NULL
	);
	CREATE TABLE #EsClaims
	(
		ESYear                INT           NOT NULL,
		ESMonth               INT           NOT NULL,
		BillStatus            NVARCHAR(200) COLLATE DATABASE_DEFAULT NOT NULL,
		ClaimStatus           NVARCHAR(200) COLLATE DATABASE_DEFAULT NOT NULL,
		ClaimCnt              INT           NOT NULL,
		ChargeAmount          DECIMAL(18,2) NOT NULL,
		InsurancePayment      DECIMAL(18,2) NOT NULL,
		PatientPayment        DECIMAL(18,2) NOT NULL,
		PatientBalance        DECIMAL(18,2) NOT NULL,
		TotalAdjustments      DECIMAL(18,2) NOT NULL,
		TotalInsuranceBalance DECIMAL(18,2) NOT NULL
	);
	CREATE TABLE #EsNoResp
	(
		ESYear      INT NOT NULL,
		ESMonth     INT NOT NULL,
		Followed    INT NOT NULL,
		HighRisk    INT NOT NULL,
		LowRisk     INT NOT NULL,
		MediumRisk  INT NOT NULL,
		NotFollowed INT NOT NULL
	);
	CREATE TABLE #EsOut
	(
		Category    VARCHAR(10)   NOT NULL,
		RowCode     NVARCHAR(20)  COLLATE DATABASE_DEFAULT NOT NULL,
		Description NVARCHAR(300) COLLATE DATABASE_DEFAULT NOT NULL,
		SortOrder   INT           NOT NULL,
		ESYear      INT           NOT NULL,
		ESMonth     INT           NOT NULL,
		MetricValue DECIMAL(18,2) NOT NULL,
		ClaimCount  INT           NOT NULL
	);

	INSERT INTO #EsLis (ESYear, ESMonth, NewStatus, BillCategory, SubStatus, Cnt)
	SELECT YEAR(d.Dos), MONTH(d.Dos),
		   ISNULL(LTRIM(RTRIM(l.NewStatus)), N''),
		   ISNULL(LTRIM(RTRIM(l.BillCategory)), N''),
		   ISNULL(LTRIM(RTRIM(l.SubStatus)), N''),
		   COUNT(*)
	FROM dbo.LIMSMaster l
	CROSS APPLY (SELECT TRY_CAST(l.RequestCollectDate AS DATE) AS Dos) d
	WHERE d.Dos IS NOT NULL
	GROUP BY YEAR(d.Dos), MONTH(d.Dos),
			 ISNULL(LTRIM(RTRIM(l.NewStatus)), N''),
			 ISNULL(LTRIM(RTRIM(l.BillCategory)), N''),
			 ISNULL(LTRIM(RTRIM(l.SubStatus)), N'');

	INSERT INTO #EsClaims (ESYear, ESMonth, BillStatus, ClaimStatus, ClaimCnt, ChargeAmount, InsurancePayment,
						   PatientPayment, PatientBalance, TotalAdjustments, TotalInsuranceBalance)
	SELECT YEAR(d.Dos), MONTH(d.Dos), n.BillStatus, n.ClaimStatus, COUNT(*),
		   SUM(ISNULL(TRY_CAST(c.ChargeAmount          AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.InsurancePayment      AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.PatientPayment        AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.PatientBalance        AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.TotalAdjustments      AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.TotalInsuranceBalance AS DECIMAL(18,2)), 0))
	FROM dbo.ClaimLevelData c
	CROSS APPLY (SELECT TRY_CAST(c.DateofService AS DATE) AS Dos) d
	CROSS APPLY (SELECT
		LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(ISNULL(c.BilledStatus, N''), N'  ', N' '), N'  ', N' '), N'  ', N' '))) AS BillStatus,
		ISNULL(LTRIM(RTRIM(c.ClaimStatus)), N'') AS ClaimStatus) n
	WHERE d.Dos IS NOT NULL
	GROUP BY YEAR(d.Dos), MONTH(d.Dos), n.BillStatus, n.ClaimStatus;

	EXEC dbo.usp_AnP_ES_LoadNoResponse;

	EXEC dbo.usp_AnP_ES_Compute;

	BEGIN TRANSACTION;
		TRUNCATE TABLE dbo.AnP_ES_LIS;
		TRUNCATE TABLE dbo.AnP_ES_PMS;
		TRUNCATE TABLE dbo.AnP_ES_Cash;
		TRUNCATE TABLE dbo.AnP_ES_Avg;

		INSERT INTO dbo.AnP_ES_LIS (RoleID, Description, ESYear, ESMonth, ESMonthClaimCount, ESMonthChargeAmount, SortOrder, RefreshedAt)
		SELECT RowCode, Description, ESYear, ESMonth, ClaimCount, 0, SortOrder, GETDATE() FROM #EsOut WHERE Category = 'LIS';

		INSERT INTO dbo.AnP_ES_PMS (RoleID, Description, ESYear, ESMonth, ESMonthClaimCount, ESMonthChargeAmount, SortOrder, RefreshedAt)
		SELECT RowCode, Description, ESYear, ESMonth, ClaimCount, 0, SortOrder, GETDATE() FROM #EsOut WHERE Category = 'PMS';

		INSERT INTO dbo.AnP_ES_Cash (RoleID, Description, ESYear, ESMonth, ESMonthClaimCount, ESMonthChargeAmount, SortOrder, RefreshedAt)
		SELECT RowCode, Description, ESYear, ESMonth, 0, MetricValue, SortOrder, GETDATE() FROM #EsOut WHERE Category = 'Cash';

		INSERT INTO dbo.AnP_ES_Avg (RoleID, Description, ESYear, ESMonth, ESMonthClaimCount, ESMonthChargeAmount, SortOrder, RefreshedAt)
		SELECT RowCode, Description, ESYear, ESMonth, ClaimCount, MetricValue, SortOrder, GETDATE() FROM #EsOut WHERE Category = 'Avg';
	COMMIT TRANSACTION;

	/* LIS Summary aggregate (script 26) follows the same LIMSMaster load, whichever
	   process runs this refresh. */
	IF OBJECT_ID(N'dbo.usp_RefreshAnP_LISSummary', N'P') IS NOT NULL
		EXEC dbo.usp_RefreshAnP_LISSummary;

	PRINT 'usp_RefreshAnP_ExecutiveSummary completed.';
END;
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetAnP_ExecutiveSummary
(
	@YearFrom   INT           = NULL,
	@YearTo     INT           = NULL,
	@MonthFrom  INT           = NULL,
	@MonthTo    INT           = NULL,
	@DosFrom    DATE          = NULL,
	@DosTo      DATE          = NULL,
	@BilledFrom DATE          = NULL,
	@BilledTo   DATE          = NULL,
	@Panels     NVARCHAR(MAX) = NULL,
	@Clinics    NVARCHAR(MAX) = NULL,
	@Providers  NVARCHAR(MAX) = NULL,
	@Reps       NVARCHAR(MAX) = NULL
)
AS
BEGIN
	SET NOCOUNT ON;

	DECLARE @Filters TABLE (Dim VARCHAR(10) NOT NULL, Val NVARCHAR(300) COLLATE DATABASE_DEFAULT NOT NULL);
	INSERT INTO @Filters (Dim, Val)
	SELECT f.Dim, LTRIM(RTRIM(s.value))
	FROM (VALUES ('Panel', @Panels), ('Clinic', @Clinics), ('Provider', @Providers), ('Rep', @Reps)) f(Dim, Vals)
	CROSS APPLY STRING_SPLIT(ISNULL(f.Vals, N''), N',') s
	WHERE LTRIM(RTRIM(s.value)) <> N'';

	DECLARE @HasPanel    BIT = CASE WHEN EXISTS (SELECT 1 FROM @Filters WHERE Dim = 'Panel')    THEN 1 ELSE 0 END;
	DECLARE @HasClinic   BIT = CASE WHEN EXISTS (SELECT 1 FROM @Filters WHERE Dim = 'Clinic')   THEN 1 ELSE 0 END;
	DECLARE @HasProvider BIT = CASE WHEN EXISTS (SELECT 1 FROM @Filters WHERE Dim = 'Provider') THEN 1 ELSE 0 END;
	DECLARE @HasRep      BIT = CASE WHEN EXISTS (SELECT 1 FROM @Filters WHERE Dim = 'Rep')      THEN 1 ELSE 0 END;

	IF @YearFrom IS NULL AND @YearTo IS NULL AND @MonthFrom IS NULL AND @MonthTo IS NULL
	   AND @DosFrom IS NULL AND @DosTo IS NULL AND @BilledFrom IS NULL AND @BilledTo IS NULL
	   AND @HasPanel = 0 AND @HasClinic = 0 AND @HasProvider = 0 AND @HasRep = 0
	BEGIN
		SELECT RowCode, Category, Description, BillYear, BillMonth, MetricValue, SortOrder
		FROM
		(
			SELECT RoleID AS RowCode, 'LIS' AS Category, Description, ESYear AS BillYear, ESMonth AS BillMonth,
				   CAST(ESMonthClaimCount AS DECIMAL(18,2)) AS MetricValue, ISNULL(SortOrder, 9999) AS SortOrder
			FROM dbo.AnP_ES_LIS
			UNION ALL
			SELECT RoleID, 'PMS', Description, ESYear, ESMonth, CAST(ESMonthClaimCount AS DECIMAL(18,2)), ISNULL(SortOrder, 9999)
			FROM dbo.AnP_ES_PMS
			UNION ALL
			SELECT RoleID, 'Cash', Description, ESYear, ESMonth, ESMonthChargeAmount, ISNULL(SortOrder, 9999)
			FROM dbo.AnP_ES_Cash
			UNION ALL
			SELECT RoleID, 'Avg', Description, ESYear, ESMonth, ESMonthChargeAmount, ISNULL(SortOrder, 9999)
			FROM dbo.AnP_ES_Avg
		) t
		ORDER BY SortOrder, BillYear, BillMonth;
		RETURN;
	END;

	DECLARE @UseBilledDate BIT = CASE WHEN (@BilledFrom IS NOT NULL OR @BilledTo IS NOT NULL)
										AND @DosFrom IS NULL AND @DosTo IS NULL THEN 1 ELSE 0 END;
	DECLARE @From DATE = CASE WHEN @UseBilledDate = 1 THEN @BilledFrom ELSE @DosFrom END;
	DECLARE @To   DATE = CASE WHEN @UseBilledDate = 1 THEN @BilledTo   ELSE @DosTo   END;

	CREATE TABLE #EsLis
	(
		ESYear       INT           NOT NULL,
		ESMonth      INT           NOT NULL,
		NewStatus    NVARCHAR(100) COLLATE DATABASE_DEFAULT NOT NULL,
		BillCategory NVARCHAR(100) COLLATE DATABASE_DEFAULT NOT NULL,
		SubStatus    NVARCHAR(100) COLLATE DATABASE_DEFAULT NOT NULL,
		Cnt          INT           NOT NULL
	);
	CREATE TABLE #EsClaims
	(
		ESYear                INT           NOT NULL,
		ESMonth               INT           NOT NULL,
		BillStatus            NVARCHAR(200) COLLATE DATABASE_DEFAULT NOT NULL,
		ClaimStatus           NVARCHAR(200) COLLATE DATABASE_DEFAULT NOT NULL,
		ClaimCnt              INT           NOT NULL,
		ChargeAmount          DECIMAL(18,2) NOT NULL,
		InsurancePayment      DECIMAL(18,2) NOT NULL,
		PatientPayment        DECIMAL(18,2) NOT NULL,
		PatientBalance        DECIMAL(18,2) NOT NULL,
		TotalAdjustments      DECIMAL(18,2) NOT NULL,
		TotalInsuranceBalance DECIMAL(18,2) NOT NULL
	);
	CREATE TABLE #EsNoResp
	(
		ESYear      INT NOT NULL,
		ESMonth     INT NOT NULL,
		Followed    INT NOT NULL,
		HighRisk    INT NOT NULL,
		LowRisk     INT NOT NULL,
		MediumRisk  INT NOT NULL,
		NotFollowed INT NOT NULL
	);
	CREATE TABLE #EsOut
	(
		Category    VARCHAR(10)   NOT NULL,
		RowCode     NVARCHAR(20)  COLLATE DATABASE_DEFAULT NOT NULL,
		Description NVARCHAR(300) COLLATE DATABASE_DEFAULT NOT NULL,
		SortOrder   INT           NOT NULL,
		ESYear      INT           NOT NULL,
		ESMonth     INT           NOT NULL,
		MetricValue DECIMAL(18,2) NOT NULL,
		ClaimCount  INT           NOT NULL
	);

	INSERT INTO #EsLis (ESYear, ESMonth, NewStatus, BillCategory, SubStatus, Cnt)
	SELECT YEAR(d.PeriodDate), MONTH(d.PeriodDate),
		   ISNULL(LTRIM(RTRIM(l.NewStatus)), N''),
		   ISNULL(LTRIM(RTRIM(l.BillCategory)), N''),
		   ISNULL(LTRIM(RTRIM(l.SubStatus)), N''),
		   COUNT(*)
	FROM dbo.LIMSMaster l
	CROSS APPLY (SELECT CASE WHEN @UseBilledDate = 1 THEN TRY_CAST(l.BilledDate AS DATE)
							 ELSE TRY_CAST(l.RequestCollectDate AS DATE) END AS PeriodDate) d
	WHERE d.PeriodDate IS NOT NULL
	  AND (@From      IS NULL OR d.PeriodDate >= @From)
	  AND (@To        IS NULL OR d.PeriodDate <= @To)
	  AND (@YearFrom  IS NULL OR YEAR(d.PeriodDate)  >= @YearFrom)
	  AND (@YearTo    IS NULL OR YEAR(d.PeriodDate)  <= @YearTo)
	  AND (@MonthFrom IS NULL OR MONTH(d.PeriodDate) >= @MonthFrom)
	  AND (@MonthTo   IS NULL OR MONTH(d.PeriodDate) <= @MonthTo)
	  AND (@HasPanel    = 0 OR LTRIM(RTRIM(ISNULL(l.PanelName, N'')))         IN (SELECT Val FROM @Filters WHERE Dim = 'Panel'))
	  AND (@HasClinic   = 0 OR LTRIM(RTRIM(ISNULL(l.ClinicName, N'')))        IN (SELECT Val FROM @Filters WHERE Dim = 'Clinic'))
	  AND (@HasProvider = 0 OR LTRIM(RTRIM(ISNULL(l.ReferringProvider, N''))) IN (SELECT Val FROM @Filters WHERE Dim = 'Provider'))
	GROUP BY YEAR(d.PeriodDate), MONTH(d.PeriodDate),
			 ISNULL(LTRIM(RTRIM(l.NewStatus)), N''),
			 ISNULL(LTRIM(RTRIM(l.BillCategory)), N''),
			 ISNULL(LTRIM(RTRIM(l.SubStatus)), N'')
	OPTION (RECOMPILE);

	INSERT INTO #EsClaims (ESYear, ESMonth, BillStatus, ClaimStatus, ClaimCnt, ChargeAmount, InsurancePayment,
						   PatientPayment, PatientBalance, TotalAdjustments, TotalInsuranceBalance)
	SELECT YEAR(d.PeriodDate), MONTH(d.PeriodDate), n.BillStatus, n.ClaimStatus, COUNT(*),
		   SUM(ISNULL(TRY_CAST(c.ChargeAmount          AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.InsurancePayment      AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.PatientPayment        AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.PatientBalance        AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.TotalAdjustments      AS DECIMAL(18,2)), 0)),
		   SUM(ISNULL(TRY_CAST(c.TotalInsuranceBalance AS DECIMAL(18,2)), 0))
	FROM dbo.ClaimLevelData c
	CROSS APPLY (SELECT CASE WHEN @UseBilledDate = 1 THEN TRY_CAST(c.FirstBilledDate AS DATE)
							 ELSE TRY_CAST(c.DateofService AS DATE) END AS PeriodDate) d
	CROSS APPLY (SELECT
		LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(ISNULL(c.BilledStatus, N''), N'  ', N' '), N'  ', N' '), N'  ', N' '))) AS BillStatus,
		ISNULL(LTRIM(RTRIM(c.ClaimStatus)), N'') AS ClaimStatus) n
	WHERE d.PeriodDate IS NOT NULL
	  AND (@From      IS NULL OR d.PeriodDate >= @From)
	  AND (@To        IS NULL OR d.PeriodDate <= @To)
	  AND (@YearFrom  IS NULL OR YEAR(d.PeriodDate)  >= @YearFrom)
	  AND (@YearTo    IS NULL OR YEAR(d.PeriodDate)  <= @YearTo)
	  AND (@MonthFrom IS NULL OR MONTH(d.PeriodDate) >= @MonthFrom)
	  AND (@MonthTo   IS NULL OR MONTH(d.PeriodDate) <= @MonthTo)
	  AND (@HasPanel    = 0 OR LTRIM(RTRIM(ISNULL(c.Panelname, N'')))         IN (SELECT Val FROM @Filters WHERE Dim = 'Panel'))
	  AND (@HasClinic   = 0 OR LTRIM(RTRIM(ISNULL(c.ClinicName, N'')))        IN (SELECT Val FROM @Filters WHERE Dim = 'Clinic'))
	  AND (@HasProvider = 0 OR LTRIM(RTRIM(ISNULL(c.ReferringProvider, N''))) IN (SELECT Val FROM @Filters WHERE Dim = 'Provider'))
	  AND (@HasRep      = 0 OR LTRIM(RTRIM(ISNULL(c.SalesRepname, N'')))      IN (SELECT Val FROM @Filters WHERE Dim = 'Rep'))
	GROUP BY YEAR(d.PeriodDate), MONTH(d.PeriodDate), n.BillStatus, n.ClaimStatus
	OPTION (RECOMPILE);

	EXEC dbo.usp_AnP_ES_LoadNoResponse
		@UseBilledDate = @UseBilledDate, @From = @From, @To = @To,
		@YearFrom = @YearFrom, @YearTo = @YearTo, @MonthFrom = @MonthFrom, @MonthTo = @MonthTo,
		@Panels = @Panels, @Clinics = @Clinics, @Providers = @Providers, @Reps = @Reps;
	EXEC dbo.usp_AnP_ES_Compute;

	SELECT RowCode, Category, Description, ESYear AS BillYear, ESMonth AS BillMonth,
		   CASE WHEN Category IN ('Cash', 'Avg') THEN MetricValue ELSE CAST(ClaimCount AS DECIMAL(18,2)) END AS MetricValue,
		   SortOrder
	FROM #EsOut
	ORDER BY SortOrder, ESYear, ESMonth;
END;
GO

IF OBJECT_ID(N'dbo.LisDrillRowDef', N'U') IS NOT NULL
    UPDATE dbo.LisDrillRowDef SET Op1 = N'IN', Val1 = N'Duplicate,Duplicate - Sample in Spector,Duplicate - Sample Resulted in Spector'
    WHERE LabPrefix = N'AnP' AND Source = N'LIS' AND RowCode = N'F';
GO

EXEC dbo.usp_RefreshAnP_ExecutiveSummary;
GO

SET NOEXEC OFF;
GO

PRINT '44_AnalyzePathology_ExecutiveSummary_NoResponseFollowUp.sql completed.';
GO