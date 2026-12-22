/* Live CoreBio Production Summary objects backed up before 2026-12-22 logic deploy. */
/* Database: CoreBio */

/* ===== dbo.vw_CB_ProductionClaims ===== */
GO

CREATE   VIEW dbo.vw_CB_ProductionClaims
AS
SELECT
    NULLIF(LTRIM(RTRIM(c.ClaimID)), '')                                     AS ClaimID,
    ISNULL(NULLIF(LTRIM(RTRIM(c.Panelname)), ''), 'Unknown')                AS PanelName,
    ISNULL(NULLIF(LTRIM(RTRIM(c.PayerName_Raw)), ''), 'Unknown')            AS PayerName,
    TRY_CAST(c.DateofService   AS DATE)                                     AS DateOfService,
    TRY_CAST(c.FirstBilledDate AS DATE)                                     AS FirstBilledDate,
    ISNULL(TRY_CAST(c.ChargeAmount AS DECIMAL(18,2)), 0)                    AS ChargeAmount,
    CAST(CASE WHEN UPPER(LTRIM(RTRIM(ISNULL(c.BilledStatus, '')))) = 'BILLED'
              THEN 1 ELSE 0 END AS BIT)                                     AS IsBilled,
    CAST(CASE WHEN UPPER(LTRIM(RTRIM(ISNULL(c.BilledStatus, '')))) = 'UNBILLED'
              THEN 1 ELSE 0 END AS BIT)                                     AS IsUnbilled,
    ISNULL(NULLIF(LTRIM(RTRIM(c.AgingDOS)), ''), 'Unknown')                 AS AgingDOS,
    NULLIF(LTRIM(RTRIM(c.BilledWeek)), '')                                  AS BilledWeek
FROM dbo.ClaimLevelData c;

GO

/* ===== dbo.vw_CB_ProductionLines ===== */
GO

CREATE   VIEW dbo.vw_CB_ProductionLines
AS
SELECT
    NULLIF(LTRIM(RTRIM(l.ClaimID)), '')                                     AS ClaimID,
    LTRIM(RTRIM(l.CPTCode))                                                 AS CPTCode,
    ISNULL(NULLIF(LTRIM(RTRIM(l.PayerName_Raw)), ''), 'Unknown')            AS PayerName,
    TRY_CAST(l.DateofService   AS DATE)                                     AS DateOfService,
    TRY_CAST(l.FirstBilledDate AS DATE)                                     AS FirstBilledDate,
    ISNULL(TRY_CAST(l.Units        AS DECIMAL(18,2)), 0)                    AS Units,
    ISNULL(TRY_CAST(l.ChargeAmount AS DECIMAL(18,2)), 0)                    AS ChargeAmount
FROM dbo.LineLevelData l
WHERE NULLIF(LTRIM(RTRIM(l.CPTCode)), '') IS NOT NULL;

GO

/* ===== dbo.fn_CB_ProductionClaims ===== */
GO

CREATE   FUNCTION dbo.fn_CB_ProductionClaims
(
    @PayerNames      NVARCHAR(MAX),
    @PanelNames      NVARCHAR(MAX),
    @DosFrom         DATE,
    @DosTo           DATE,
    @FirstBillFrom   DATE,
    @FirstBillTo     DATE,
    @FirstBilledFrom DATE,
    @FirstBilledTo   DATE
)
RETURNS TABLE
AS
RETURN
    SELECT c.*
    FROM dbo.vw_CB_ProductionClaims c
    WHERE (NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
           OR c.PayerName IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@PayerNames, N'|')))
      AND (NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
           OR c.PanelName IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@PanelNames, N'|')))
      AND (@DosFrom         IS NULL OR c.DateOfService   >= @DosFrom)
      AND (@DosTo           IS NULL OR c.DateOfService   <= @DosTo)
      AND (@FirstBillFrom   IS NULL OR c.FirstBilledDate >= @FirstBillFrom)
      AND (@FirstBillTo     IS NULL OR c.FirstBilledDate <= @FirstBillTo)
      AND (@FirstBilledFrom IS NULL OR c.FirstBilledDate >= @FirstBilledFrom)
      AND (@FirstBilledTo   IS NULL OR c.FirstBilledDate <= @FirstBilledTo);

GO

/* ===== dbo.fn_CB_ProductionLines ===== */
GO

CREATE   FUNCTION dbo.fn_CB_ProductionLines
(
    @PayerNames      NVARCHAR(MAX),
    @PanelNames      NVARCHAR(MAX),
    @DosFrom         DATE,
    @DosTo           DATE,
    @FirstBillFrom   DATE,
    @FirstBillTo     DATE,
    @FirstBilledFrom DATE,
    @FirstBilledTo   DATE
)
RETURNS TABLE
AS
RETURN
    SELECT l.*
    FROM dbo.vw_CB_ProductionLines l
    WHERE (NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
           OR l.PayerName IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@PayerNames, N'|')))
      AND (NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
           OR EXISTS (SELECT 1
                      FROM dbo.vw_CB_ProductionClaims c
                      WHERE c.ClaimID = l.ClaimID
                        AND c.PanelName IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@PanelNames, N'|'))))
      AND (@DosFrom         IS NULL OR l.DateOfService   >= @DosFrom)
      AND (@DosTo           IS NULL OR l.DateOfService   <= @DosTo)
      AND (@FirstBillFrom   IS NULL OR l.FirstBilledDate >= @FirstBillFrom)
      AND (@FirstBillTo     IS NULL OR l.FirstBilledDate <= @FirstBillTo)
      AND (@FirstBilledFrom IS NULL OR l.FirstBilledDate >= @FirstBilledFrom)
      AND (@FirstBilledTo   IS NULL OR l.FirstBilledDate <= @FirstBilledTo);

GO

/* ===== dbo.usp_GetCB_MonthlyBilledProductionSummary ===== */
GO

CREATE   PROCEDURE dbo.usp_GetCB_MonthlyBilledProductionSummary
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @FirstBilledFrom DATE          = NULL,
    @FirstBilledTo   DATE          = NULL,
    @ForceLive       BIT           = 0
AS
BEGIN
    SET NOCOUNT ON;

    IF @ForceLive = 0
       AND NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
       AND NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
       AND COALESCE(@DosFrom, @DosTo, @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo) IS NULL
    BEGIN
        ;WITH s AS
        (
            SELECT CAST(PanelType AS NVARCHAR(1000)) AS PanelName, PayerName, PayerRank,
                   BilledYearMonth, ClaimCount, TotalCharges
            FROM   dbo.CB_MonthlyBilledProductionSummary
        )
        SELECT PanelName, PayerName, PayerRank, BilledYearMonth, ClaimCount, TotalCharges
        FROM   s
        ORDER  BY SUM(CASE WHEN PayerRank = 0 THEN ClaimCount   ELSE 0 END) OVER (PARTITION BY PanelName) DESC,
                  SUM(CASE WHEN PayerRank = 0 THEN TotalCharges ELSE 0 END) OVER (PARTITION BY PanelName) DESC,
                  PanelName, PayerRank, BilledYearMonth;
        RETURN;
    END;

    ;WITH Base AS
    (
        SELECT PanelName, PayerName, ClaimID, ChargeAmount,
               FORMAT(FirstBilledDate, 'yyyy-MM') AS BilledYearMonth
        FROM   dbo.fn_CB_ProductionClaims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                           @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo)
        WHERE  IsBilled = 1
          AND  FirstBilledDate IS NOT NULL
          AND  UPPER(PayerName) NOT IN (
                   N'UHP MANAGEMENT',
                   N'PERENNIAL ADVANTAGE OF OHIO (MEDICARE)',
                   N'NORTH CAROLINA BLUE SHIELD')
    ),
    PayerRanks AS
    (
        SELECT PanelName, PayerName,
               ROW_NUMBER() OVER (PARTITION BY PanelName
                                  ORDER BY COUNT(DISTINCT ClaimID) DESC, SUM(ChargeAmount) DESC, PayerName) AS PayerRank
        FROM   Base
        GROUP  BY PanelName, PayerName
    ),
    PanelMonth AS
    (
        SELECT PanelName, BilledYearMonth,
               COUNT(DISTINCT ClaimID) AS ClaimCount, SUM(ChargeAmount) AS TotalCharges
        FROM   Base
        GROUP  BY PanelName, BilledYearMonth
    ),
    PayerMonth AS
    (
        SELECT PanelName, PayerName, BilledYearMonth,
               COUNT(DISTINCT ClaimID) AS ClaimCount, SUM(ChargeAmount) AS TotalCharges
        FROM   Base
        GROUP  BY PanelName, PayerName, BilledYearMonth
    ),
    PanelTotals AS
    (
        SELECT PanelName, COUNT(DISTINCT ClaimID) AS PanelClaims, SUM(ChargeAmount) AS PanelCharges
        FROM   Base
        GROUP  BY PanelName
    ),
    OutRows AS
    (
        SELECT PanelName, CAST(N'' AS NVARCHAR(500)) AS PayerName, CAST(0 AS TINYINT) AS PayerRank,
               BilledYearMonth, ClaimCount, TotalCharges
        FROM   PanelMonth
        UNION ALL
        SELECT pm.PanelName, pm.PayerName, CAST(r.PayerRank AS TINYINT),
               pm.BilledYearMonth, pm.ClaimCount, pm.TotalCharges
        FROM   PayerMonth pm
        JOIN   PayerRanks r ON r.PanelName = pm.PanelName AND r.PayerName = pm.PayerName
        WHERE  r.PayerRank <= 3
    )
    SELECT x.PanelName, x.PayerName, x.PayerRank, x.BilledYearMonth, x.ClaimCount, x.TotalCharges
    FROM   OutRows x
    JOIN   PanelTotals t ON t.PanelName = x.PanelName
    ORDER  BY t.PanelClaims DESC, t.PanelCharges DESC, x.PanelName, x.PayerRank, x.BilledYearMonth;
END

GO

/* ===== dbo.usp_RefreshCB_MonthlyBilledProductionSummary ===== */
GO

CREATE   PROCEDURE dbo.usp_RefreshCB_MonthlyBilledProductionSummary
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Rows TABLE
    (
        PanelName       NVARCHAR(MAX), PayerName NVARCHAR(500), PayerRank TINYINT,
        BilledYearMonth NVARCHAR(7),   ClaimCount INT,          TotalCharges DECIMAL(18,2)
    );

    INSERT INTO @Rows
    EXEC dbo.usp_GetCB_MonthlyBilledProductionSummary @ForceLive = 1;

    TRUNCATE TABLE dbo.CB_MonthlyBilledProductionSummary;

    INSERT INTO dbo.CB_MonthlyBilledProductionSummary
        (PanelType, PayerName, PayerRank, BilledYearMonth, ClaimCount, TotalCharges, RefreshedAt)
    SELECT PanelName, PayerName, PayerRank, BilledYearMonth, ClaimCount, TotalCharges, GETDATE()
    FROM   @Rows;

    PRINT 'usp_RefreshCB_MonthlyBilledProductionSummary completed - ' + CAST(@@ROWCOUNT AS NVARCHAR(20)) + ' rows.';
END

GO

/* ===== dbo.usp_GetCB_WeeklyBilledProductionSummary ===== */
GO

CREATE   PROCEDURE dbo.usp_GetCB_WeeklyBilledProductionSummary
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @FirstBilledFrom DATE          = NULL,
    @FirstBilledTo   DATE          = NULL,
    @ForceLive       BIT           = 0
AS
BEGIN
    SET NOCOUNT ON;

    IF @ForceLive = 0
       AND NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
       AND NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
       AND COALESCE(@DosFrom, @DosTo, @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo) IS NULL
    BEGIN
        ;WITH s AS
        (
            SELECT CAST(PanelType AS NVARCHAR(1000)) AS PanelName, PayerName, PayerRank,
                   WeekStart, WeekEnd, WeekLabel, ClaimCount, TotalCharges
            FROM   dbo.CB_WeeklyBilledProductionSummary
        )
        SELECT PanelName, PayerName, PayerRank, WeekStart, WeekEnd, WeekLabel, ClaimCount, TotalCharges
        FROM   s
        ORDER  BY SUM(CASE WHEN PayerRank = 0 THEN ClaimCount   ELSE 0 END) OVER (PARTITION BY PanelName) DESC,
                  SUM(CASE WHEN PayerRank = 0 THEN TotalCharges ELSE 0 END) OVER (PARTITION BY PanelName) DESC,
                  PanelName, PayerRank, WeekStart;
        RETURN;
    END;

    -- 2026-09-16 is a Wednesday. Week start is independent of DATEFIRST.
    DECLARE @Wednesday DATE = CONVERT(date, '20260916');

    DECLARE @LatestWeekStart DATE =
    (
        SELECT MAX(DATEADD(DAY, -((DATEDIFF(DAY, @Wednesday, FirstBilledDate) % 7 + 7) % 7), FirstBilledDate))
        FROM   dbo.fn_CB_ProductionClaims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                           @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo)
        WHERE  IsBilled = 1
          AND  BilledWeek IS NOT NULL
          AND  FirstBilledDate IS NOT NULL
    );

    ;WITH Weeks AS
    (
        SELECT w.WeekStart,
               DATEADD(DAY, 6, w.WeekStart) AS WeekEnd,
               CAST(CONVERT(NVARCHAR(10), w.WeekStart, 23) + N' - '
                    + CONVERT(NVARCHAR(10), DATEADD(DAY, 6, w.WeekStart), 23) AS NVARCHAR(32)) AS WeekLabel
        FROM  (VALUES (0), (1), (2), (3)) n(i)
        CROSS APPLY (SELECT DATEADD(WEEK, -n.i, @LatestWeekStart) AS WeekStart) w
        WHERE @LatestWeekStart IS NOT NULL
    ),
    Base AS
    (
        SELECT c.PanelName, c.PayerName, c.ClaimID, c.ChargeAmount, w.WeekStart, w.WeekEnd, w.WeekLabel
        FROM   dbo.fn_CB_ProductionClaims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                           @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo) c
        JOIN   Weeks w ON c.FirstBilledDate BETWEEN w.WeekStart AND w.WeekEnd
        WHERE  c.IsBilled = 1
          AND  c.BilledWeek IS NOT NULL
    ),
    PayerRanks AS
    (
        SELECT PanelName, PayerName,
               ROW_NUMBER() OVER (PARTITION BY PanelName
                                  ORDER BY COUNT(DISTINCT ClaimID) DESC, SUM(ChargeAmount) DESC, PayerName) AS PayerRank
        FROM   Base
        GROUP  BY PanelName, PayerName
    ),
    PanelWeek AS
    (
        SELECT PanelName, WeekStart, WeekEnd, WeekLabel,
               COUNT(DISTINCT ClaimID) AS ClaimCount, SUM(ChargeAmount) AS TotalCharges
        FROM   Base
        GROUP  BY PanelName, WeekStart, WeekEnd, WeekLabel
    ),
    PayerWeek AS
    (
        SELECT PanelName, PayerName, WeekStart, WeekEnd, WeekLabel,
               COUNT(DISTINCT ClaimID) AS ClaimCount, SUM(ChargeAmount) AS TotalCharges
        FROM   Base
        GROUP  BY PanelName, PayerName, WeekStart, WeekEnd, WeekLabel
    ),
    PanelTotals AS
    (
        SELECT PanelName, COUNT(DISTINCT ClaimID) AS PanelClaims, SUM(ChargeAmount) AS PanelCharges
        FROM   Base
        GROUP  BY PanelName
    ),
    OutRows AS
    (
        SELECT PanelName, CAST(N'' AS NVARCHAR(500)) AS PayerName, CAST(0 AS TINYINT) AS PayerRank,
               WeekStart, WeekEnd, WeekLabel, ClaimCount, TotalCharges
        FROM   PanelWeek
        UNION ALL
        SELECT pw.PanelName, pw.PayerName, CAST(r.PayerRank AS TINYINT),
               pw.WeekStart, pw.WeekEnd, pw.WeekLabel, pw.ClaimCount, pw.TotalCharges
        FROM   PayerWeek pw
        JOIN   PayerRanks r ON r.PanelName = pw.PanelName AND r.PayerName = pw.PayerName
        WHERE  r.PayerRank <= 3
    )
    SELECT x.PanelName, x.PayerName, x.PayerRank, x.WeekStart, x.WeekEnd, x.WeekLabel, x.ClaimCount, x.TotalCharges
    FROM   OutRows x
    JOIN   PanelTotals t ON t.PanelName = x.PanelName
    ORDER  BY t.PanelClaims DESC, t.PanelCharges DESC, x.PanelName, x.PayerRank, x.WeekStart;
END

GO

/* ===== dbo.usp_RefreshCB_WeeklyBilledProductionSummary ===== */
GO

CREATE   PROCEDURE dbo.usp_RefreshCB_WeeklyBilledProductionSummary
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Rows TABLE
    (
        PanelName NVARCHAR(MAX), PayerName NVARCHAR(500), PayerRank TINYINT,
        WeekStart DATE, WeekEnd DATE, WeekLabel NVARCHAR(32), ClaimCount INT, TotalCharges DECIMAL(18,2)
    );

    INSERT INTO @Rows
    EXEC dbo.usp_GetCB_WeeklyBilledProductionSummary @ForceLive = 1;

    TRUNCATE TABLE dbo.CB_WeeklyBilledProductionSummary;

    INSERT INTO dbo.CB_WeeklyBilledProductionSummary
        (PanelType, PayerName, PayerRank, WeekStart, WeekEnd, WeekLabel, ClaimCount, TotalCharges, RefreshedAt)
    SELECT PanelName, PayerName, PayerRank, WeekStart, WeekEnd, WeekLabel, ClaimCount, TotalCharges, GETDATE()
    FROM   @Rows;

    PRINT 'usp_RefreshCB_WeeklyBilledProductionSummary completed - ' + CAST(@@ROWCOUNT AS NVARCHAR(20)) + ' rows.';
END

GO

/* ===== dbo.usp_GetCB_PayerBreakdown ===== */
GO

CREATE   PROCEDURE dbo.usp_GetCB_PayerBreakdown
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @FirstBilledFrom DATE          = NULL,
    @FirstBilledTo   DATE          = NULL,
    @ForceLive       BIT           = 0
AS
BEGIN
    SET NOCOUNT ON;

    IF @ForceLive = 0
       AND NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
       AND NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
       AND COALESCE(@DosFrom, @DosTo, @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo) IS NULL
    BEGIN
        SELECT PayerName, BilledYearMonth, ClaimCount, TotalCharges
        FROM   dbo.CB_PayerBreakdown
        ORDER  BY SUM(ClaimCount)   OVER (PARTITION BY PayerName) DESC,
                  SUM(TotalCharges) OVER (PARTITION BY PayerName) DESC,
                  PayerName, BilledYearMonth;
        RETURN;
    END;

    SELECT PayerName,
           FORMAT(FirstBilledDate, 'yyyy-MM') AS BilledYearMonth,
           COUNT(DISTINCT ClaimID)            AS ClaimCount,
           SUM(ChargeAmount)                  AS TotalCharges
    FROM   dbo.fn_CB_ProductionClaims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                       @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo)
    WHERE  IsBilled = 1
      AND  FirstBilledDate IS NOT NULL
    GROUP  BY PayerName, FORMAT(FirstBilledDate, 'yyyy-MM')
    ORDER  BY SUM(COUNT(DISTINCT ClaimID)) OVER (PARTITION BY PayerName) DESC,
              SUM(SUM(ChargeAmount))       OVER (PARTITION BY PayerName) DESC,
              PayerName, BilledYearMonth;
END

GO

/* ===== dbo.usp_RefreshCB_PayerBreakdown ===== */
GO

CREATE   PROCEDURE dbo.usp_RefreshCB_PayerBreakdown
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Rows TABLE (PayerName NVARCHAR(500), BilledYearMonth NVARCHAR(7), ClaimCount INT, TotalCharges DECIMAL(18,2));

    INSERT INTO @Rows
    EXEC dbo.usp_GetCB_PayerBreakdown @ForceLive = 1;

    TRUNCATE TABLE dbo.CB_PayerBreakdown;

    INSERT INTO dbo.CB_PayerBreakdown (PayerName, BilledYearMonth, ClaimCount, TotalCharges, RefreshedAt)
    SELECT PayerName, BilledYearMonth, ClaimCount, TotalCharges, GETDATE()
    FROM   @Rows;

    PRINT 'usp_RefreshCB_PayerBreakdown completed - ' + CAST(@@ROWCOUNT AS NVARCHAR(20)) + ' rows.';
END

GO

/* ===== dbo.usp_GetCB_PayerByPanel ===== */
GO

CREATE   PROCEDURE dbo.usp_GetCB_PayerByPanel
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @FirstBilledFrom DATE          = NULL,
    @FirstBilledTo   DATE          = NULL,
    @ForceLive       BIT           = 0
AS
BEGIN
    SET NOCOUNT ON;

    IF @ForceLive = 0
       AND NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
       AND NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
       AND COALESCE(@DosFrom, @DosTo, @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo) IS NULL
    BEGIN
        SELECT PayerName, PanelType AS PanelName, ClaimCount, TotalCharges
        FROM   dbo.CB_PayerByPanel
        ORDER  BY ClaimCount DESC, TotalCharges DESC, PayerName, PanelName;
        RETURN;
    END;

    SELECT PayerName,
           PanelName,
           COUNT(DISTINCT ClaimID) AS ClaimCount,
           SUM(ChargeAmount)       AS TotalCharges
    FROM   dbo.fn_CB_ProductionClaims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                       @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo)
    GROUP  BY PayerName, PanelName
    ORDER  BY SUM(COUNT(DISTINCT ClaimID)) OVER (PARTITION BY PayerName) DESC,
              PayerName, PanelName;
END

GO

/* ===== dbo.usp_RefreshCB_PayerByPanel ===== */
GO

CREATE   PROCEDURE dbo.usp_RefreshCB_PayerByPanel
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Rows TABLE (PayerName NVARCHAR(500), PanelName NVARCHAR(MAX), ClaimCount INT, TotalCharges DECIMAL(18,2));

    INSERT INTO @Rows
    EXEC dbo.usp_GetCB_PayerByPanel @ForceLive = 1;

    TRUNCATE TABLE dbo.CB_PayerByPanel;

    INSERT INTO dbo.CB_PayerByPanel (PayerName, PanelType, ClaimCount, TotalCharges, RefreshedAt)
    SELECT PayerName, PanelName, ClaimCount, TotalCharges, GETDATE()
    FROM   @Rows;

    PRINT 'usp_RefreshCB_PayerByPanel completed - ' + CAST(@@ROWCOUNT AS NVARCHAR(20)) + ' rows.';
END

GO

/* ===== dbo.usp_GetCB_UnbilledAging ===== */
GO

CREATE   PROCEDURE dbo.usp_GetCB_UnbilledAging
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @FirstBilledFrom DATE          = NULL,
    @FirstBilledTo   DATE          = NULL,
    @ForceLive       BIT           = 0
AS
BEGIN
    SET NOCOUNT ON;

    IF @ForceLive = 0
       AND NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
       AND NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
       AND COALESCE(@DosFrom, @DosTo, @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo) IS NULL
    BEGIN
        SELECT PayerName, AgingBucket, ClaimCount, TotalCharges
        FROM   dbo.CB_UnbilledAging
        ORDER  BY SUM(ClaimCount) OVER (PARTITION BY PayerName) DESC, PayerName, AgingBucket;
        RETURN;
    END;

    SELECT CAST(PayerName AS NVARCHAR(500)) AS PayerName,
           CAST(AgingDOS  AS NVARCHAR(100)) AS AgingBucket,
           COUNT(DISTINCT ClaimID)          AS ClaimCount,
           SUM(ChargeAmount)                AS TotalCharges
    FROM   dbo.fn_CB_ProductionClaims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                       @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo)
    WHERE  IsUnbilled = 1
    GROUP  BY PayerName, AgingDOS
    ORDER  BY SUM(COUNT(DISTINCT ClaimID)) OVER (PARTITION BY PayerName) DESC, PayerName, AgingBucket;
END

GO

/* ===== dbo.usp_RefreshCB_UnbilledAging ===== */
GO

CREATE   PROCEDURE dbo.usp_RefreshCB_UnbilledAging
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Rows TABLE (PayerName NVARCHAR(500), AgingBucket NVARCHAR(100), ClaimCount INT, TotalCharges DECIMAL(18,2));

    INSERT INTO @Rows
    EXEC dbo.usp_GetCB_UnbilledAging @ForceLive = 1;

    TRUNCATE TABLE dbo.CB_UnbilledAging;

    INSERT INTO dbo.CB_UnbilledAging (PayerName, AgingBucket, ClaimCount, TotalCharges, RefreshedAt)
    SELECT PayerName, AgingBucket, ClaimCount, TotalCharges, GETDATE()
    FROM   @Rows;

    PRINT 'usp_RefreshCB_UnbilledAging completed - ' + CAST(@@ROWCOUNT AS NVARCHAR(20)) + ' rows.';
END

GO

/* ===== dbo.usp_GetCB_CPTBreakdown ===== */
GO

CREATE   PROCEDURE dbo.usp_GetCB_CPTBreakdown
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @FirstBilledFrom DATE          = NULL,
    @FirstBilledTo   DATE          = NULL,
    @ForceLive       BIT           = 0
AS
BEGIN
    SET NOCOUNT ON;

    IF @ForceLive = 0
       AND NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
       AND NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
       AND COALESCE(@DosFrom, @DosTo, @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo) IS NULL
    BEGIN
        SELECT CPTCode, BilledYearMonth, CPTCount, BilledUnits, TotalCharges
        FROM   dbo.CB_CPTBreakdown
        ORDER  BY CPTCode, BilledYearMonth;
        RETURN;
    END;

    SELECT CAST(CPTCode AS NVARCHAR(200))   AS CPTCode,
           FORMAT(DateOfService, 'yyyy-MM') AS BilledYearMonth,
           COUNT(DISTINCT ClaimID)          AS CPTCount,
           SUM(Units)                       AS BilledUnits,
           SUM(ChargeAmount)                AS TotalCharges
    FROM   dbo.fn_CB_ProductionLines(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                      @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo)
    WHERE  DateOfService IS NOT NULL
    GROUP  BY CPTCode, FORMAT(DateOfService, 'yyyy-MM')
    ORDER  BY CPTCode, BilledYearMonth;
END

GO

/* ===== dbo.usp_RefreshCB_CPTBreakdown ===== */
GO

CREATE   PROCEDURE dbo.usp_RefreshCB_CPTBreakdown
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Rows TABLE
    (
        CPTCode NVARCHAR(200), BilledYearMonth NVARCHAR(7), CPTCount INT,
        BilledUnits DECIMAL(18,2), TotalCharges DECIMAL(18,2)
    );

    INSERT INTO @Rows
    EXEC dbo.usp_GetCB_CPTBreakdown @ForceLive = 1;

    TRUNCATE TABLE dbo.CB_CPTBreakdown;

    INSERT INTO dbo.CB_CPTBreakdown (CPTCode, BilledYearMonth, CPTCount, BilledUnits, TotalCharges, RefreshedAt)
    SELECT CPTCode, BilledYearMonth, CPTCount, BilledUnits, TotalCharges, GETDATE()
    FROM   @Rows;

    PRINT 'usp_RefreshCB_CPTBreakdown completed - ' + CAST(@@ROWCOUNT AS NVARCHAR(20)) + ' rows.';
END

GO

/* ===== dbo.usp_GetCB_CPTBreakdownTotals ===== */
GO

CREATE   PROCEDURE dbo.usp_GetCB_CPTBreakdownTotals
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @FirstBilledFrom DATE          = NULL,
    @FirstBilledTo   DATE          = NULL
AS
BEGIN
    SET NOCOUNT ON;

    ;WITH d AS
    (
        SELECT CAST(CPTCode AS NVARCHAR(200))                        AS CPTCode,
               COUNT(DISTINCT ClaimID)                               AS ClaimCount,
               CAST(ISNULL(SUM(Units), 0) AS DECIMAL(18,2))          AS TotalUnits,
               CAST(ISNULL(SUM(ChargeAmount), 0) AS DECIMAL(18,2))   AS TotalCharges
        FROM   dbo.fn_CB_ProductionLines(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                          @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo)
        GROUP  BY CPTCode
    ),
    g AS
    (
        SELECT 'D' AS RowType, CPTCode, ClaimCount, TotalUnits, TotalCharges FROM d
        UNION ALL
        SELECT 'T', N'',
               ISNULL(SUM(ClaimCount), 0),
               CAST(ISNULL(SUM(TotalUnits), 0) AS DECIMAL(18,2)),
               CAST(ISNULL(SUM(TotalCharges), 0) AS DECIMAL(18,2))
        FROM d
    )
    SELECT RowType,
           CASE WHEN RowType = 'T' THEN N'Grand Total' ELSE CPTCode END AS CPTCode,
           ClaimCount,
           TotalCharges,
           ROW_NUMBER() OVER (ORDER BY CASE WHEN RowType = 'T' THEN 1 ELSE 0 END,
                                       ClaimCount DESC, TotalCharges DESC, CPTCode) AS SortOrder,
           TotalUnits
    FROM   g
    ORDER  BY SortOrder;
END

GO

/* ===== dbo.usp_GetCB_PanelBreakdownWithPayers ===== */
GO

CREATE   PROCEDURE dbo.usp_GetCB_PanelBreakdownWithPayers
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @FirstBilledFrom DATE          = NULL,
    @FirstBilledTo   DATE          = NULL,
    @ForceLive       BIT           = 0
AS
BEGIN
    SET NOCOUNT ON;

    IF @ForceLive = 0
       AND NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
       AND NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
       AND COALESCE(@DosFrom, @DosTo, @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo) IS NULL
    BEGIN
        SELECT PanelName, PayerName, BilledYearMonth, ClaimCount, TotalCharges
        FROM   dbo.CB_PanelBreakdownWithPayers
        ORDER  BY SUM(ClaimCount)   OVER (PARTITION BY PanelName) DESC,
                  SUM(TotalCharges) OVER (PARTITION BY PanelName) DESC,
                  PanelName, PayerName, BilledYearMonth;
        RETURN;
    END;

    SELECT CAST(PanelName AS NVARCHAR(500)) AS PanelName,
           CAST(PayerName AS NVARCHAR(500)) AS PayerName,
           FORMAT(FirstBilledDate, 'yyyy-MM') AS BilledYearMonth,
           COUNT(DISTINCT ClaimID)            AS ClaimCount,
           SUM(ChargeAmount)                  AS TotalCharges
    FROM   dbo.fn_CB_ProductionClaims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                       @FirstBillFrom, @FirstBillTo, @FirstBilledFrom, @FirstBilledTo)
    WHERE  IsBilled = 1
      AND  FirstBilledDate IS NOT NULL
    GROUP  BY PanelName, PayerName, FORMAT(FirstBilledDate, 'yyyy-MM')
    ORDER  BY SUM(COUNT(DISTINCT ClaimID)) OVER (PARTITION BY PanelName) DESC,
              SUM(SUM(ChargeAmount))       OVER (PARTITION BY PanelName) DESC,
              PanelName, PayerName, BilledYearMonth;
END

GO

/* ===== dbo.usp_RefreshCB_PanelBreakdownWithPayers ===== */
GO

CREATE   PROCEDURE dbo.usp_RefreshCB_PanelBreakdownWithPayers
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Rows TABLE
    (
        PanelName NVARCHAR(500), PayerName NVARCHAR(500), BilledYearMonth NVARCHAR(7),
        ClaimCount INT, TotalCharges DECIMAL(18,2)
    );

    INSERT INTO @Rows
    EXEC dbo.usp_GetCB_PanelBreakdownWithPayers @ForceLive = 1;

    TRUNCATE TABLE dbo.CB_PanelBreakdownWithPayers;

    INSERT INTO dbo.CB_PanelBreakdownWithPayers (PanelName, PayerName, BilledYearMonth, ClaimCount, TotalCharges, RefreshedAt)
    SELECT PanelName, PayerName, BilledYearMonth, ClaimCount, TotalCharges, GETDATE()
    FROM   @Rows;

    PRINT 'usp_RefreshCB_PanelBreakdownWithPayers completed - ' + CAST(@@ROWCOUNT AS NVARCHAR(20)) + ' rows.';
END

GO
