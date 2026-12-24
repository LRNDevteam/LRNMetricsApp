/* =============================================================================
   CoreBio - Collection Summary (SP-only logic, WellHealth pattern)
   Database : CoreBio        Prefix : CB

   Every calculation, ranking, total and row order is done here. The dashboard
   and Excel export read usp_GetCB_CS_* and keep the SP row order.

     fn_CB_CS_Claims        claim-level base + dashboard filters
     usp_CB_CS_{X}_Compute  the logic (live, honours filters)
     CB_CS2_{X}             no-filter snapshot
     usp_GetCB_CS_{X}       snapshot when unfiltered, else compute
     usp_RefreshCB_CS_{X}   rebuilds the snapshot (claim-file ingest)

   Client sheet (Claim Level Data unless noted; sorted by claim count):
     1  Monthly                InsurancePayment > 0; PaymentPostedDate is a date;
                               Panelname + top 3 PayerName_Raw; PaymentPostedDate month
     2  Weekly                 InsurancePayment > 0; last 4 Wednesday-Tuesday weeks of
                               PaymentPostedDate, ending at the claim-file week-range end.
                               The sheet example Nov 6-Dec 15 2026 is not hardcoded.
     3  Top 5 Reimbursement %  InsurancePayment > 0; top 5 PayerName_Raw by claim count;
                               Payment % = Average(PaymentPercent)
     4  Top 5 Insurance by Payments  InsurancePayment > 0; top 5 by claim count;
                               Sum(InsurancePayment)
     5  No Response Vs Aging   ClaimStatus = No Response; BilledStatus Billed or
                               Billed - Self Pay, or FirstBilledDate is a date; AgingDOS
                               buckets; claim count + Sum(InsuranceBalance).
                               InsurancePayment > 0 is not on this row.
     6  Insurance vs Payment % InsurancePayment > 0; claim count + Average(PaymentPercent)
     7  Panel Vs Payment       InsurancePayment > 0 and PaymentPostedDate is a date;
                               Panelname; claim count + Sum(InsurancePayment)
     8  Insurance vs Payment   InsurancePayment > 0; claim count + Sum(InsurancePayment)
     9  CPT vs Payment (%)     Line Level Data; line InsurancePayment > 0; Sum(Units),
                               Sum(InsurancePayment) and Average(PaymentPercent); sorted by units
    10  Panel Averages         by Posted Date: PaymentPostedDate in the latest 6 months ending at
                               the week-range end date. by DOS: BilledStatus Billed or Billed - Self Pay
                               and DateofService in that window. Averages divide by all claims in the base.

   The dashboard Check Date filter applies to PaymentPostedDate.
   ============================================================================= */
SET NOCOUNT ON;
GO

IF DB_NAME() <> N'CoreBio'
BEGIN
    RAISERROR('Run 12_CoreBio_CollectionSummary.sql on the CoreBio database.', 16, 1);
    SET NOEXEC ON;
END
GO

/* =============================================================================
   Helpers
   ============================================================================= */
CREATE OR ALTER FUNCTION dbo.fn_CB_CS_HasFilter
(
    @PayerNames    NVARCHAR(MAX),
    @PanelNames    NVARCHAR(MAX),
    @DosFrom       DATE,
    @DosTo         DATE,
    @FirstBillFrom DATE,
    @FirstBillTo   DATE,
    @CheckDateFrom DATE,
    @CheckDateTo   DATE
)
RETURNS BIT
AS
BEGIN
    RETURN CASE
        WHEN NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NOT NULL THEN 1
        WHEN NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NOT NULL THEN 1
        WHEN @DosFrom       IS NOT NULL OR @DosTo       IS NOT NULL THEN 1
        WHEN @FirstBillFrom IS NOT NULL OR @FirstBillTo IS NOT NULL THEN 1
        WHEN @CheckDateFrom IS NOT NULL OR @CheckDateTo IS NOT NULL THEN 1
        ELSE 0
    END;
END
GO

CREATE OR ALTER FUNCTION dbo.fn_CB_CS_Claims
(
    @PayerNames    NVARCHAR(MAX),
    @PanelNames    NVARCHAR(MAX),
    @DosFrom       DATE,
    @DosTo         DATE,
    @FirstBillFrom DATE,
    @FirstBillTo   DATE,
    @CheckDateFrom DATE,
    @CheckDateTo   DATE
)
RETURNS TABLE
AS
RETURN
    SELECT
        ClaimKey        = NULLIF(LTRIM(RTRIM(c.ClaimID)), N''),
        PayerName       = n.PayerName,
        PanelName       = n.PanelName,
        ClaimStatus     = LTRIM(RTRIM(c.ClaimStatus)),
        IsBilled        = CAST(CASE WHEN UPPER(LTRIM(RTRIM(ISNULL(c.BilledStatus, N'')))) = N'BILLED' THEN 1 ELSE 0 END AS BIT),
        IsProductionBilled = CAST(CASE WHEN n.BillStatusNorm IN (N'BILLED', N'BILLED SELF PAY')
                                         OR n.FirstBill IS NOT NULL THEN 1 ELSE 0 END AS BIT),
        IsExcludedPayer = CAST(CASE WHEN UPPER(n.PayerName) IN (N'UHP MANAGEMENT',
                                                                N'PERENNIAL ADVANTAGE OF OHIO (MEDICARE)',
                                                                N'NORTH CAROLINA BLUE SHIELD') THEN 1 ELSE 0 END AS BIT),
        Adjudicated     = LTRIM(RTRIM(c.Adjudicated)),
        Bucket30        = LTRIM(RTRIM(c.Bucket30)),
        Bucket60        = LTRIM(RTRIM(c.Bucket60)),
        Dos             = n.Dos,
        CheckDt         = n.CheckDt,
        PostedDt        = n.PostedDt,
        FirstBill       = n.FirstBill,
        ChargeEnteredDt = n.ChargeEnteredDt,
        DepositWeek     = NULLIF(LTRIM(RTRIM(c.DepositWeek)), N''),
        InsPay          = ISNULL(TRY_CAST(c.InsurancePayment AS DECIMAL(18,2)), 0),
        ChargeAmt       = ISNULL(TRY_CAST(c.ChargeAmount     AS DECIMAL(18,2)), 0),
        PaymentPct      = TRY_CAST(c.PaymentPercent AS DECIMAL(18,6)) * 100,
        InsBalance      = ISNULL(TRY_CAST(c.InsuranceBalance AS DECIMAL(18,2)), 0),
        AgingDOS        = NULLIF(LTRIM(RTRIM(c.AgingDOS)), N''),
        IsBilledOrSelfPay = CAST(CASE WHEN n.BillStatusNorm IN (N'BILLED', N'BILLED SELF PAY') THEN 1 ELSE 0 END AS BIT),
        FullyPaidAmt    = ISNULL(TRY_CAST(c.FullyPaidAmount AS DECIMAL(18,2)), 0),
        AdjudicatedAmt  = ISNULL(TRY_CAST(c.AdjudicatedAmount AS DECIMAL(18,2)), 0),
        Bucket30Amt     = ISNULL(TRY_CAST(c.Bucket30Amount AS DECIMAL(18,2)), 0),
        Bucket60Amt     = ISNULL(TRY_CAST(c.Bucket60Amount AS DECIMAL(18,2)), 0)
    FROM dbo.ClaimLevelData c
    CROSS APPLY (SELECT
        PayerName       = ISNULL(NULLIF(LTRIM(RTRIM(c.PayerName_Raw)), N''), N'Unknown'),
        PanelName       = ISNULL(NULLIF(LTRIM(RTRIM(c.Panelname)),     N''), N'Unknown'),
        CheckDt         = COALESCE(TRY_CONVERT(DATE, c.CheckDate,         101), TRY_CAST(c.CheckDate         AS DATE)),
        PostedDt        = COALESCE(TRY_CONVERT(DATE, c.PaymentPostedDate, 101), TRY_CAST(c.PaymentPostedDate AS DATE)),
        ChargeEnteredDt = COALESCE(TRY_CONVERT(DATE, c.ChargeEnteredDate, 101), TRY_CAST(c.ChargeEnteredDate AS DATE)),
        Dos             = COALESCE(TRY_CONVERT(DATE, c.DateofService,     101), TRY_CAST(c.DateofService     AS DATE)),
        FirstBill       = COALESCE(TRY_CONVERT(DATE, c.FirstBilledDate,   101), TRY_CAST(c.FirstBilledDate   AS DATE)),
        BillStatusNorm  = UPPER(LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(REPLACE(
                              ISNULL(CONVERT(NVARCHAR(200), c.BilledStatus), N''),
                              N'-', N' '), N'_', N' '), N'  ', N' '), N'  ', N' '))))) n
    WHERE (NULLIF(LTRIM(RTRIM(@PayerNames)), N'') IS NULL
           OR n.PayerName IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@PayerNames, N'|')))
      AND (NULLIF(LTRIM(RTRIM(@PanelNames)), N'') IS NULL
           OR n.PanelName IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@PanelNames, N'|')))
      AND (@DosFrom       IS NULL OR n.Dos       >= @DosFrom)
      AND (@DosTo         IS NULL OR n.Dos       <= @DosTo)
      AND (@FirstBillFrom IS NULL OR n.FirstBill >= @FirstBillFrom)
      AND (@FirstBillTo   IS NULL OR n.FirstBill <= @FirstBillTo)
      AND (@CheckDateFrom IS NULL OR n.PostedDt  >= @CheckDateFrom)
      AND (@CheckDateTo   IS NULL OR n.PostedDt  <= @CheckDateTo);
GO

/* =============================================================================
   Snapshot tables
   ============================================================================= */
DROP TABLE IF EXISTS dbo.CB_CS2_MonthlyClaimVolume;
CREATE TABLE dbo.CB_CS2_MonthlyClaimVolume (
    PanelName NVARCHAR(500) NOT NULL, PayerName NVARCHAR(500) NOT NULL, PayerRank INT NOT NULL,
    BillYear INT NOT NULL, BillMonth INT NOT NULL, NoOfClaims INT NOT NULL,
    InsurancePayment DECIMAL(18,2) NOT NULL, AveragePaidAmount DECIMAL(18,2) NULL, SortOrder INT NOT NULL);

DROP TABLE IF EXISTS dbo.CB_CS2_WeeklyClaimVolume;
CREATE TABLE dbo.CB_CS2_WeeklyClaimVolume (
    PanelName NVARCHAR(500) NOT NULL, PayerName NVARCHAR(500) NOT NULL, PayerRank INT NOT NULL,
    WeekKey INT NOT NULL, WeekStart DATE NOT NULL, WeekEnd DATE NOT NULL, NoOfClaims INT NOT NULL,
    InsurancePayment DECIMAL(18,2) NOT NULL, AveragePaidAmount DECIMAL(18,2) NULL, SortOrder INT NOT NULL);

DROP TABLE IF EXISTS dbo.CB_CS2_Top5ReimbursementPct;
CREATE TABLE dbo.CB_CS2_Top5ReimbursementPct (
    PayerRank INT NOT NULL, PayerName NVARCHAR(500) NOT NULL,
    SumInsurancePayment DECIMAL(18,2) NOT NULL, SumChargeAmount DECIMAL(18,2) NOT NULL,
    UniqueVisitCount INT NOT NULL, AvgPaymentPct DECIMAL(9,2) NOT NULL, TotalPaymentPct DECIMAL(9,2) NOT NULL);

DROP TABLE IF EXISTS dbo.CB_CS2_Top5ReimbursementPay;
CREATE TABLE dbo.CB_CS2_Top5ReimbursementPay (
    PayerRank INT NOT NULL, PayerName NVARCHAR(500) NOT NULL,
    TotalPayments DECIMAL(18,2) NOT NULL, UniqueVisitCount INT NOT NULL);

DROP TABLE IF EXISTS dbo.CB_CS2_InsuranceVsAging;
CREATE TABLE dbo.CB_CS2_InsuranceVsAging (
    PayerName NVARCHAR(500) NOT NULL, AgingBucket NVARCHAR(50) NOT NULL, VisitCount INT NOT NULL,
    InsuranceBalance DECIMAL(18,2) NOT NULL, SortOrder INT NOT NULL);

DROP TABLE IF EXISTS dbo.CB_CS2_InsuranceVsPaymentPct;
CREATE TABLE dbo.CB_CS2_InsuranceVsPaymentPct (
    PayerName NVARCHAR(500) NOT NULL, NoOfClaims INT NOT NULL, InsurancePayment DECIMAL(18,2) NOT NULL,
    AvgPaymentPct DECIMAL(9,2) NOT NULL, TotalPaymentPct DECIMAL(9,2) NOT NULL, SortOrder INT NOT NULL);

DROP TABLE IF EXISTS dbo.CB_CS2_PanelVsPayment;
CREATE TABLE dbo.CB_CS2_PanelVsPayment (
    PanelName NVARCHAR(500) NOT NULL, BillYear INT NOT NULL, BillMonth INT NOT NULL,
    BilledClaims INT NOT NULL, BilledCharges DECIMAL(18,2) NOT NULL,
    NoOfClaims INT NOT NULL, InsurancePayments DECIMAL(18,2) NOT NULL, SortOrder INT NOT NULL);

DROP TABLE IF EXISTS dbo.CB_CS2_InsuranceVsPayment;
CREATE TABLE dbo.CB_CS2_InsuranceVsPayment (
    PayerName NVARCHAR(500) NOT NULL, BillYear INT NOT NULL, BillMonth INT NOT NULL,
    NoOfPaidClaims INT NOT NULL, InsurancePayment DECIMAL(18,2) NOT NULL, PaymentPct DECIMAL(9,2) NOT NULL,
    TotalPaymentPct DECIMAL(9,2) NOT NULL, SortOrder INT NOT NULL);

DROP TABLE IF EXISTS dbo.CB_CS2_CptVsPaymentPct;
CREATE TABLE dbo.CB_CS2_CptVsPaymentPct (
    CPTCode NVARCHAR(500) NOT NULL, SumUnits DECIMAL(18,2) NOT NULL,
    PaidInsurancePayment DECIMAL(18,2) NOT NULL, PaidChargeAmount DECIMAL(18,2) NOT NULL,
    PaymentPct DECIMAL(9,2) NOT NULL, TotalPaymentPct DECIMAL(9,2) NOT NULL, SortOrder INT NOT NULL);
GO

/* =============================================================================
   1. Monthly (PaymentPostedDate month)
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_MonthlyClaimVolume_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    WITH agg AS (
        SELECT PanelName, PayerName,
               YEAR(PostedDt)           AS BillYear,
               MONTH(PostedDt)          AS BillMonth,
               COUNT(DISTINCT ClaimKey) AS NoOfClaims,
               SUM(InsPay)              AS InsurancePayment
        FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                 @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
        WHERE InsPay > 0
          AND PostedDt IS NOT NULL
        GROUP BY PanelName, PayerName, YEAR(PostedDt), MONTH(PostedDt)
    ),
    payer AS (
        SELECT PanelName, PayerName,
               SUM(NoOfClaims)       AS PayerClaims,
               SUM(InsurancePayment) AS PayerPay
        FROM agg
        GROUP BY PanelName, PayerName
    ),
    ranked AS (
        SELECT PanelName, PayerName,
               ROW_NUMBER() OVER (PARTITION BY PanelName
                                  ORDER BY PayerClaims DESC, PayerPay DESC, PayerName) AS PayerRank,
               SUM(PayerClaims) OVER (PARTITION BY PanelName)                         AS PanelClaims,
               SUM(PayerPay)    OVER (PARTITION BY PanelName)                         AS PanelPay
        FROM payer
    )
    SELECT a.PanelName,
           a.PayerName,
           CAST(r.PayerRank AS INT)                                            AS PayerRank,
           a.BillYear,
           a.BillMonth,
           a.NoOfClaims,
           CAST(a.InsurancePayment AS DECIMAL(18,2))                           AS InsurancePayment,
           CAST(a.InsurancePayment / NULLIF(a.NoOfClaims, 0) AS DECIMAL(18,2)) AS AveragePaidAmount,
           CAST(ROW_NUMBER() OVER (ORDER BY r.PanelClaims DESC, r.PanelPay DESC, a.PanelName,
                                            r.PayerRank, a.BillYear, a.BillMonth) AS INT) AS SortOrder
    FROM agg a
    JOIN ranked r ON r.PanelName = a.PanelName AND r.PayerName = a.PayerName
    ORDER BY SortOrder;
END
GO

/* =============================================================================
   2. Weekly (PaymentPostedDate, Wednesday-Tuesday weeks)
      Last 4 weeks ending at the claim-file week-range end date.
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_WeeklyClaimVolume_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    -- 2026-09-16 was a Wednesday; ((n % 7) + 7) % 7 keeps the offset positive.
    DECLARE @Wednesday DATE = '20260916';

    SELECT PanelName, PayerName, ClaimKey, InsPay,
           WeekStart = DATEADD(DAY, -((DATEDIFF(DAY, @Wednesday, PostedDt) % 7 + 7) % 7), PostedDt)
    INTO #paid
    FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                             @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
    WHERE InsPay > 0
      AND PostedDt IS NOT NULL;

    DECLARE @WeekFolder NVARCHAR(200), @WeekEnd DATE;
    IF OBJECT_ID(N'dbo.LineClaimFileLogs', N'U') IS NOT NULL
        SELECT TOP 1 @WeekFolder = LTRIM(RTRIM(CAST(WeekFolder AS NVARCHAR(200))))
        FROM dbo.LineClaimFileLogs
        WHERE NULLIF(LTRIM(RTRIM(CAST(RunId AS NVARCHAR(50)))), '') IS NOT NULL
        ORDER BY FileLogId DESC;

    IF CHARINDEX('-', ISNULL(@WeekFolder, '')) > 0
        SET @WeekEnd = TRY_CONVERT(DATE,
            REPLACE(LTRIM(RTRIM(RIGHT(@WeekFolder, CHARINDEX('-', REVERSE(@WeekFolder)) - 1))), '.', '/'), 101);

    IF @WeekEnd IS NULL
        SET @WeekEnd = (SELECT MAX(PostedDt)
                        FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                                 @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
                        WHERE InsPay > 0 AND PostedDt IS NOT NULL);

    DECLARE @LastStart  DATE = DATEADD(DAY, -((DATEDIFF(DAY, @Wednesday, @WeekEnd) % 7 + 7) % 7), @WeekEnd);
    DECLARE @FirstStart DATE = DATEADD(DAY, -21, @LastStart);

    WITH wk AS (
        SELECT PanelName, PayerName, ClaimKey, InsPay,
               DATEDIFF(DAY, @FirstStart, WeekStart) / 7 + 1 AS WeekKey
        FROM #paid
        WHERE WeekStart BETWEEN @FirstStart AND @LastStart
    ),
    agg AS (
        SELECT PanelName, PayerName, WeekKey,
               COUNT(DISTINCT ClaimKey) AS NoOfClaims,
               SUM(InsPay)              AS InsurancePayment
        FROM wk
        GROUP BY PanelName, PayerName, WeekKey
    ),
    payer AS (
        SELECT PanelName, PayerName,
               SUM(NoOfClaims)       AS PayerClaims,
               SUM(InsurancePayment) AS PayerPay
        FROM agg
        GROUP BY PanelName, PayerName
    ),
    ranked AS (
        SELECT PanelName, PayerName,
               ROW_NUMBER() OVER (PARTITION BY PanelName
                                  ORDER BY PayerClaims DESC, PayerPay DESC, PayerName) AS PayerRank,
               SUM(PayerClaims) OVER (PARTITION BY PanelName)                         AS PanelClaims,
               SUM(PayerPay)    OVER (PARTITION BY PanelName)                         AS PanelPay
        FROM payer
    )
    SELECT a.PanelName,
           a.PayerName,
           CAST(r.PayerRank AS INT)                                            AS PayerRank,
           CAST(a.WeekKey AS INT)                                              AS WeekKey,
           DATEADD(DAY, 7 * (a.WeekKey - 1),     @FirstStart)                  AS WeekStart,
           DATEADD(DAY, 7 * (a.WeekKey - 1) + 6, @FirstStart)                  AS WeekEnd,
           a.NoOfClaims,
           CAST(a.InsurancePayment AS DECIMAL(18,2))                           AS InsurancePayment,
           CAST(a.InsurancePayment / NULLIF(a.NoOfClaims, 0) AS DECIMAL(18,2)) AS AveragePaidAmount,
           CAST(ROW_NUMBER() OVER (ORDER BY r.PanelClaims DESC, r.PanelPay DESC, a.PanelName,
                                            r.PayerRank, a.WeekKey) AS INT)    AS SortOrder
    FROM agg a
    JOIN ranked r ON r.PanelName = a.PanelName AND r.PayerName = a.PayerName
    ORDER BY SortOrder;
END
GO

/* =============================================================================
   3. Top 5 Reimbursement % vs Billed Charges
      Top 5 by claim count; TotalPaymentPct = Average(Payment %) over the 5 payers' claims.
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_Top5ReimbursementPct_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    WITH p AS (
        SELECT PayerName,
               COUNT(DISTINCT ClaimKey) AS Claims,
               SUM(InsPay)              AS InsPay,
               SUM(ChargeAmt)           AS Charge,
               AVG(PaymentPct)          AS AvgPct,
               SUM(PaymentPct)          AS PctSum,
               COUNT(PaymentPct)        AS PctCnt
        FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                 @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
        WHERE InsPay > 0
        GROUP BY PayerName
    ),
    top5 AS (
        SELECT TOP 5 *
        FROM p
        ORDER BY Claims DESC, InsPay DESC, PayerName
    )
    SELECT CAST(ROW_NUMBER() OVER (ORDER BY Claims DESC, InsPay DESC, PayerName) AS INT) AS PayerRank,
           PayerName,
           CAST(InsPay AS DECIMAL(18,2))                                     AS SumInsurancePayment,
           CAST(Charge AS DECIMAL(18,2))                                     AS SumChargeAmount,
           Claims                                                            AS UniqueVisitCount,
           CAST(ROUND(ISNULL(AvgPct, 0), 2) AS DECIMAL(9,2))                 AS AvgPaymentPct,
           CAST(ROUND(ISNULL(SUM(PctSum) OVER () / NULLIF(SUM(PctCnt) OVER (), 0), 0), 2)
                AS DECIMAL(9,2))                                             AS TotalPaymentPct
    FROM top5
    ORDER BY PayerRank;
END
GO

/* =============================================================================
   4. Top 5 Insurance by Payments (top 5 by claim count; Sum(InsurancePayment))
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_Top5ReimbursementPay_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    WITH p AS (
        SELECT PayerName,
               COUNT(DISTINCT ClaimKey) AS Claims,
               SUM(InsPay)              AS InsPay
        FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                 @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
        WHERE InsPay > 0
        GROUP BY PayerName
    ),
    top5 AS (
        SELECT TOP 5 *
        FROM p
        ORDER BY Claims DESC, InsPay DESC, PayerName
    )
    SELECT CAST(ROW_NUMBER() OVER (ORDER BY Claims DESC, InsPay DESC, PayerName) AS INT) AS PayerRank,
           PayerName,
           CAST(InsPay AS DECIMAL(18,2)) AS TotalPayments,
           Claims                        AS UniqueVisitCount
    FROM top5
    ORDER BY PayerRank;
END
GO

/* =============================================================================
   Panel Averages - by DOS / by Posted Date
   @LastMonths months ending at the week-range end date (latest LineClaimFileLogs.WeekFolder);
   latest date in that column when there is no week folder.
     Posted Date (@DateBasis = CheckDate): PaymentPostedDate in the window.
     DOS: BilledStatus Billed or Billed - Self Pay and DateofService in the window.
   Fully Paid: ClaimStatus = Fully Paid, Sum(FullyPaidAmount)
   Adjudicated: Adjudicated = Adjudicated, Sum(AdjudicatedAmount)
   30 Days: Bucket30 = 30 Bucket, Sum(Bucket30Amount)
   60 Days: Bucket60 = 60 Bucket, Sum(Bucket60Amount)
   Averages = section amount / all claims in the base window.
   Returns every payer; the page shows panel totals plus the top 3 payers by claim count.
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_AvgPayments_ClientLogic
    @PayerNames      NVARCHAR(MAX) = NULL,
    @PanelNames      NVARCHAR(MAX) = NULL,
    @DosFrom         DATE          = NULL,
    @DosTo           DATE          = NULL,
    @FirstBillFrom   DATE          = NULL,
    @FirstBillTo     DATE          = NULL,
    @CheckDateFrom   DATE          = NULL,
    @CheckDateTo     DATE          = NULL,
    @DateBasis       VARCHAR(10)   = 'DOS',
    @LastMonths      INT           = 6
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @UseCheckDate BIT = CASE WHEN @DateBasis = 'CheckDate' THEN 1 ELSE 0 END;
    IF @LastMonths IS NULL OR @LastMonths < 1 SET @LastMonths = 6;

    DECLARE @WeekFolder NVARCHAR(200), @WeekEnd DATE;
    IF OBJECT_ID(N'dbo.LineClaimFileLogs', N'U') IS NOT NULL
        SELECT TOP 1 @WeekFolder = LTRIM(RTRIM(CAST(WeekFolder AS NVARCHAR(200))))
        FROM dbo.LineClaimFileLogs
        WHERE NULLIF(LTRIM(RTRIM(CAST(RunId AS NVARCHAR(50)))), '') IS NOT NULL
        ORDER BY FileLogId DESC;

    IF CHARINDEX('-', ISNULL(@WeekFolder, '')) > 0
        SET @WeekEnd = TRY_CONVERT(DATE,
            REPLACE(LTRIM(RTRIM(RIGHT(@WeekFolder, CHARINDEX('-', REVERSE(@WeekFolder)) - 1))), '.', '/'), 101);

    SELECT PanelName, PayerName, ClaimKey, ChargeAmt, InsPay, ClaimStatus, Adjudicated, Bucket30, Bucket60,
           FullyPaidAmt, AdjudicatedAmt, Bucket30Amt, Bucket60Amt,
           BasisDt = CASE WHEN @UseCheckDate = 1 THEN PostedDt ELSE Dos END
    INTO #b
    FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                             @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
    WHERE @UseCheckDate = 1
       OR IsBilledOrSelfPay = 1;

    DECLARE @WindowTo DATE = ISNULL(@WeekEnd, (SELECT MAX(BasisDt) FROM #b));
    DECLARE @WindowFrom DATE = DATEADD(DAY, 1, DATEADD(MONTH, -@LastMonths, @WindowTo));

    SELECT PanelName,
           PayerName,
           CAST(COUNT(DISTINCT ClaimKey) AS INT)                                                        AS NoOfClaims,
           CAST(ISNULL(SUM(ChargeAmt), 0) AS DECIMAL(18,2))                                             AS TotalCharges,
           CAST(ISNULL(SUM(InsPay), 0) AS DECIMAL(18,2))                                                AS CarrierPayment,
           CAST(COUNT(DISTINCT CASE WHEN UPPER(ClaimStatus) = N'FULLY PAID' THEN ClaimKey END) AS INT)  AS FullyPaidCount,
           CAST(ISNULL(SUM(CASE WHEN UPPER(ClaimStatus) = N'FULLY PAID' THEN FullyPaidAmt END), 0) AS DECIMAL(18,2)) AS FullyPaidAmount,
           CAST(COUNT(DISTINCT CASE WHEN UPPER(Adjudicated) IN (N'ADJUDICATED', N'ADJUCTICATED') THEN ClaimKey END) AS INT) AS AdjudicatedCount,
           CAST(ISNULL(SUM(CASE WHEN UPPER(Adjudicated) IN (N'ADJUDICATED', N'ADJUCTICATED') THEN AdjudicatedAmt END), 0) AS DECIMAL(18,2)) AS AdjudicatedAmount,
           CAST(COUNT(DISTINCT CASE WHEN UPPER(Bucket30) IN (N'30 BUCKET', N'30BUCKET') THEN ClaimKey END) AS INT) AS Days30Count,
           CAST(ISNULL(SUM(CASE WHEN UPPER(Bucket30) IN (N'30 BUCKET', N'30BUCKET') THEN Bucket30Amt END), 0) AS DECIMAL(18,2)) AS Days30Amount,
           CAST(COUNT(DISTINCT CASE WHEN UPPER(Bucket60) IN (N'60 BUCKET', N'60BUCKET') THEN ClaimKey END) AS INT) AS Days60Count,
           CAST(ISNULL(SUM(CASE WHEN UPPER(Bucket60) IN (N'60 BUCKET', N'60BUCKET') THEN Bucket60Amt END), 0) AS DECIMAL(18,2)) AS Days60Amount,
           @WindowFrom                                                                                  AS WindowFrom,
           @WindowTo                                                                                    AS WindowTo
    FROM #b
    WHERE BasisDt BETWEEN @WindowFrom AND @WindowTo
    GROUP BY PanelName, PayerName
    ORDER BY PanelName, NoOfClaims DESC, PayerName;
END
GO

/* =============================================================================
   5. No Response Vs Aging (ClaimStatus = No Response; Billed / Billed - Self Pay
      or FirstBilledDate is a date; AgingDOS)
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_InsuranceVsAging_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    WITH agg AS (
        SELECT PayerName,
               ISNULL(AgingDOS, N'(blank)') AS AgingBucket,
               COUNT(DISTINCT ClaimKey)     AS VisitCount,
               SUM(InsBalance)              AS InsuranceBalance
        FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                 @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
        WHERE ClaimStatus = N'No Response'
          AND IsProductionBilled = 1
        GROUP BY PayerName, ISNULL(AgingDOS, N'(blank)')
    ),
    payer AS (
        SELECT PayerName,
               SUM(VisitCount)       AS PayerClaims,
               SUM(InsuranceBalance) AS PayerBalance
        FROM agg
        GROUP BY PayerName
    )
    SELECT a.PayerName,
           a.AgingBucket,
           a.VisitCount,
           CAST(a.InsuranceBalance AS DECIMAL(18,2)) AS InsuranceBalance,
           CAST(ROW_NUMBER() OVER (ORDER BY p.PayerClaims DESC, p.PayerBalance DESC, a.PayerName,
                CASE a.AgingBucket WHEN N'Current' THEN 1 WHEN N'30+' THEN 2 WHEN N'60+' THEN 3
                                   WHEN N'90+' THEN 4 WHEN N'120+' THEN 5 ELSE 6 END) AS INT) AS SortOrder
    FROM agg a
    JOIN payer p ON p.PayerName = a.PayerName
    ORDER BY SortOrder;
END
GO

/* =============================================================================
   6. Insurance vs Payment % (InsurancePayment > 0; sorted by claim count)
      TotalPaymentPct = Average(Payment %) over every claim in the result.
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_InsuranceVsPaymentPct_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    WITH p AS (
        SELECT PayerName,
               COUNT(DISTINCT ClaimKey) AS NoOfClaims,
               SUM(InsPay)              AS InsurancePayment,
               AVG(PaymentPct)          AS AvgPct,
               SUM(PaymentPct)          AS PctSum,
               COUNT(PaymentPct)        AS PctCnt
        FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                 @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
        WHERE InsPay > 0
        GROUP BY PayerName
    )
    SELECT PayerName,
           NoOfClaims,
           CAST(InsurancePayment AS DECIMAL(18,2))           AS InsurancePayment,
           CAST(ROUND(ISNULL(AvgPct, 0), 2) AS DECIMAL(9,2)) AS AvgPaymentPct,
           CAST(ROUND(ISNULL(SUM(PctSum) OVER () / NULLIF(SUM(PctCnt) OVER (), 0), 0), 2)
                AS DECIMAL(9,2))                             AS TotalPaymentPct,
           CAST(ROW_NUMBER() OVER (ORDER BY NoOfClaims DESC, InsurancePayment DESC, PayerName) AS INT) AS SortOrder
    FROM p
    ORDER BY SortOrder;
END
GO

/* =============================================================================
   7. Panel Vs Payment
      InsurancePayment > 0 and PaymentPostedDate is a date
      -> claim count, Sum(InsurancePayment); sorted by claim count
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_PanelVsPayment_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    SELECT PanelName,
           CAST(0 AS INT) AS BillYear,
           CAST(0 AS INT) AS BillMonth,
           CAST(0 AS INT) AS BilledClaims,
           CAST(0 AS DECIMAL(18,2)) AS BilledCharges,
           COUNT(DISTINCT ClaimKey) AS NoOfClaims,
           CAST(SUM(InsPay) AS DECIMAL(18,2)) AS InsurancePayments,
           CAST(ROW_NUMBER() OVER (ORDER BY COUNT(DISTINCT ClaimKey) DESC, SUM(InsPay) DESC, PanelName) AS INT) AS SortOrder
    FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                             @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
    WHERE InsPay > 0
      AND PostedDt IS NOT NULL
    GROUP BY PanelName
    ORDER BY SortOrder;
END
GO

/* =============================================================================
   8. Insurance vs Payment (InsurancePayment > 0; payer totals; sorted by claim count)
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_InsuranceVsPayment_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    WITH p AS (
        SELECT PayerName,
               COUNT(DISTINCT ClaimKey) AS NoOfPaidClaims,
               SUM(InsPay)              AS InsurancePayment,
               AVG(PaymentPct)          AS AvgPct,
               SUM(PaymentPct)          AS PctSum,
               COUNT(PaymentPct)        AS PctCnt
        FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                 @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
        WHERE InsPay > 0
        GROUP BY PayerName
    )
    SELECT PayerName,
           0                                                 AS BillYear,
           0                                                 AS BillMonth,
           NoOfPaidClaims,
           CAST(InsurancePayment AS DECIMAL(18,2))           AS InsurancePayment,
           CAST(ROUND(ISNULL(AvgPct, 0), 2) AS DECIMAL(9,2)) AS PaymentPct,
           CAST(ROUND(ISNULL(SUM(PctSum) OVER () / NULLIF(SUM(PctCnt) OVER (), 0), 0), 2)
                AS DECIMAL(9,2))                             AS TotalPaymentPct,
           CAST(ROW_NUMBER() OVER (ORDER BY NoOfPaidClaims DESC, InsurancePayment DESC, PayerName) AS INT) AS SortOrder
    FROM p
    ORDER BY SortOrder;
END
GO

/* =============================================================================
   9. CPT vs Payment (%) (Line Level Data; line InsurancePayment > 0)
      Sum(Units), Sum(InsurancePayment), Average(PaymentPercent); sorted by units. Dashboard filters apply
      through the line's claim. PaymentPercent is a ratio and is returned in points.
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_CB_CS_CptVsPaymentPct_Compute
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @HasFilter BIT = dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                                    @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo);

    CREATE TABLE #k (ClaimKey NVARCHAR(450) NOT NULL PRIMARY KEY);
    IF @HasFilter = 1
        INSERT INTO #k (ClaimKey)
        SELECT DISTINCT LEFT(ClaimKey, 450)
        FROM dbo.fn_CB_CS_Claims(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                                 @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo)
        WHERE ClaimKey IS NOT NULL;

    WITH l AS (
        SELECT CPTCode   = LTRIM(RTRIM(l.CPTCode)),
               Units     = ISNULL(TRY_CAST(l.Units            AS DECIMAL(18,2)), 0),
               InsPay    = ISNULL(TRY_CAST(l.InsurancePayment AS DECIMAL(18,2)), 0),
               ChargeAmt = ISNULL(TRY_CAST(l.ChargeAmount     AS DECIMAL(18,2)), 0),
               PaymentPct = TRY_CAST(l.PaymentPercent AS DECIMAL(18,6)) * 100
        FROM dbo.LineLevelData l
        WHERE NULLIF(LTRIM(RTRIM(l.CPTCode)), N'') IS NOT NULL
          AND (@HasFilter = 0
               OR EXISTS (SELECT 1 FROM #k k WHERE k.ClaimKey = LEFT(LTRIM(RTRIM(l.ClaimID)), 450)))
    ),
    paid AS (
        SELECT CPTCode, Units, InsPay, ChargeAmt, PaymentPct
        FROM l
        WHERE InsPay > 0
    ),
    tot AS (
        SELECT TotalPaymentPct = CAST(ROUND(ISNULL(AVG(PaymentPct), 0), 2) AS DECIMAL(9,2))
        FROM paid
    )
    SELECT CAST(p.CPTCode AS NVARCHAR(500))                AS CPTCode,
           CAST(SUM(p.Units) AS DECIMAL(18,2))             AS SumUnits,
           CAST(SUM(p.InsPay) AS DECIMAL(18,2))            AS PaidInsurancePayment,
           CAST(SUM(p.ChargeAmt) AS DECIMAL(18,2))         AS PaidChargeAmount,
           CAST(ROUND(ISNULL(AVG(p.PaymentPct), 0), 2) AS DECIMAL(9,2)) AS PaymentPct,
           MAX(t.TotalPaymentPct)                          AS TotalPaymentPct,
           CAST(ROW_NUMBER() OVER (ORDER BY SUM(p.Units) DESC, SUM(p.InsPay) DESC, p.CPTCode) AS INT) AS SortOrder
    FROM paid p
    CROSS JOIN tot t
    GROUP BY p.CPTCode
    ORDER BY SortOrder;
END
GO

/* =============================================================================
   Read SPs: snapshot when no filter and the snapshot has rows, else live compute.
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_MonthlyClaimVolume
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_MonthlyClaimVolume)
    BEGIN
        SELECT PanelName, PayerName, PayerRank, BillYear, BillMonth, NoOfClaims,
               InsurancePayment, AveragePaidAmount, SortOrder
        FROM dbo.CB_CS2_MonthlyClaimVolume
        ORDER BY SortOrder;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_MonthlyClaimVolume_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_WeeklyClaimVolume
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_WeeklyClaimVolume)
    BEGIN
        SELECT PanelName, PayerName, PayerRank, WeekKey, WeekStart, WeekEnd, NoOfClaims,
               InsurancePayment, AveragePaidAmount, SortOrder
        FROM dbo.CB_CS2_WeeklyClaimVolume
        ORDER BY SortOrder;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_WeeklyClaimVolume_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_Top5ReimbursementPct
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_Top5ReimbursementPct)
    BEGIN
        SELECT PayerRank, PayerName, SumInsurancePayment, SumChargeAmount, UniqueVisitCount,
               AvgPaymentPct, TotalPaymentPct
        FROM dbo.CB_CS2_Top5ReimbursementPct
        ORDER BY PayerRank;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_Top5ReimbursementPct_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_Top5ReimbursementPay
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_Top5ReimbursementPay)
    BEGIN
        SELECT PayerRank, PayerName, TotalPayments, UniqueVisitCount
        FROM dbo.CB_CS2_Top5ReimbursementPay
        ORDER BY PayerRank;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_Top5ReimbursementPay_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_InsuranceVsAging
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_InsuranceVsAging)
    BEGIN
        SELECT PayerName, AgingBucket, VisitCount, InsuranceBalance, SortOrder
        FROM dbo.CB_CS2_InsuranceVsAging
        ORDER BY SortOrder;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_InsuranceVsAging_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_InsuranceVsPaymentPct
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_InsuranceVsPaymentPct)
    BEGIN
        SELECT PayerName, NoOfClaims, InsurancePayment, AvgPaymentPct, TotalPaymentPct, SortOrder
        FROM dbo.CB_CS2_InsuranceVsPaymentPct
        ORDER BY SortOrder;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_InsuranceVsPaymentPct_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_PanelVsPayment
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_PanelVsPayment)
    BEGIN
        SELECT PanelName, BillYear, BillMonth, BilledClaims, BilledCharges,
               NoOfClaims, InsurancePayments, SortOrder
        FROM dbo.CB_CS2_PanelVsPayment
        ORDER BY SortOrder;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_PanelVsPayment_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_InsuranceVsPayment
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_InsuranceVsPayment)
    BEGIN
        SELECT PayerName, BillYear, BillMonth, NoOfPaidClaims, InsurancePayment, PaymentPct, TotalPaymentPct, SortOrder
        FROM dbo.CB_CS2_InsuranceVsPayment
        ORDER BY SortOrder;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_InsuranceVsPayment_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_GetCB_CS_CptVsPaymentPct
    @PayerNames NVARCHAR(MAX) = NULL, @PanelNames NVARCHAR(MAX) = NULL,
    @DosFrom DATE = NULL, @DosTo DATE = NULL,
    @FirstBillFrom DATE = NULL, @FirstBillTo DATE = NULL,
    @CheckDateFrom DATE = NULL, @CheckDateTo DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF dbo.fn_CB_CS_HasFilter(@PayerNames, @PanelNames, @DosFrom, @DosTo,
                              @FirstBillFrom, @FirstBillTo, @CheckDateFrom, @CheckDateTo) = 0
       AND EXISTS (SELECT 1 FROM dbo.CB_CS2_CptVsPaymentPct)
    BEGIN
        SELECT CPTCode, SumUnits, PaidInsurancePayment, PaidChargeAmount, PaymentPct, TotalPaymentPct, SortOrder
        FROM dbo.CB_CS2_CptVsPaymentPct
        ORDER BY SortOrder;
        RETURN;
    END;

    EXEC dbo.usp_CB_CS_CptVsPaymentPct_Compute
        @PayerNames = @PayerNames, @PanelNames = @PanelNames, @DosFrom = @DosFrom, @DosTo = @DosTo,
        @FirstBillFrom = @FirstBillFrom, @FirstBillTo = @FirstBillTo,
        @CheckDateFrom = @CheckDateFrom, @CheckDateTo = @CheckDateTo;
END
GO

/* =============================================================================
   Refresh SPs (run after claim-file ingest)
   ============================================================================= */
CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_MonthlyClaimVolume
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_MonthlyClaimVolume;
    INSERT INTO dbo.CB_CS2_MonthlyClaimVolume
        (PanelName, PayerName, PayerRank, BillYear, BillMonth, NoOfClaims, InsurancePayment, AveragePaidAmount, SortOrder)
    EXEC dbo.usp_CB_CS_MonthlyClaimVolume_Compute;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_WeeklyClaimVolume
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_WeeklyClaimVolume;
    INSERT INTO dbo.CB_CS2_WeeklyClaimVolume
        (PanelName, PayerName, PayerRank, WeekKey, WeekStart, WeekEnd, NoOfClaims, InsurancePayment, AveragePaidAmount, SortOrder)
    EXEC dbo.usp_CB_CS_WeeklyClaimVolume_Compute;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_Top5ReimbursementPct
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_Top5ReimbursementPct;
    INSERT INTO dbo.CB_CS2_Top5ReimbursementPct
        (PayerRank, PayerName, SumInsurancePayment, SumChargeAmount, UniqueVisitCount, AvgPaymentPct, TotalPaymentPct)
    EXEC dbo.usp_CB_CS_Top5ReimbursementPct_Compute;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_Top5ReimbursementPay
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_Top5ReimbursementPay;
    INSERT INTO dbo.CB_CS2_Top5ReimbursementPay (PayerRank, PayerName, TotalPayments, UniqueVisitCount)
    EXEC dbo.usp_CB_CS_Top5ReimbursementPay_Compute;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_InsuranceVsAging
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_InsuranceVsAging;
    INSERT INTO dbo.CB_CS2_InsuranceVsAging (PayerName, AgingBucket, VisitCount, InsuranceBalance, SortOrder)
    EXEC dbo.usp_CB_CS_InsuranceVsAging_Compute;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_InsuranceVsPaymentPct
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_InsuranceVsPaymentPct;
    INSERT INTO dbo.CB_CS2_InsuranceVsPaymentPct
        (PayerName, NoOfClaims, InsurancePayment, AvgPaymentPct, TotalPaymentPct, SortOrder)
    EXEC dbo.usp_CB_CS_InsuranceVsPaymentPct_Compute;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_PanelVsPayment
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_PanelVsPayment;
    INSERT INTO dbo.CB_CS2_PanelVsPayment
        (PanelName, BillYear, BillMonth, BilledClaims, BilledCharges, NoOfClaims, InsurancePayments, SortOrder)
    EXEC dbo.usp_CB_CS_PanelVsPayment_Compute;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_InsuranceVsPayment
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_InsuranceVsPayment;
    INSERT INTO dbo.CB_CS2_InsuranceVsPayment
        (PayerName, BillYear, BillMonth, NoOfPaidClaims, InsurancePayment, PaymentPct, TotalPaymentPct, SortOrder)
    EXEC dbo.usp_CB_CS_InsuranceVsPayment_Compute;
    COMMIT;
END
GO

CREATE OR ALTER PROCEDURE dbo.usp_RefreshCB_CS_CptVsPaymentPct
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRAN;
    DELETE FROM dbo.CB_CS2_CptVsPaymentPct;
    INSERT INTO dbo.CB_CS2_CptVsPaymentPct (CPTCode, SumUnits, PaidInsurancePayment, PaidChargeAmount, PaymentPct, TotalPaymentPct, SortOrder)
    EXEC dbo.usp_CB_CS_CptVsPaymentPct_Compute;
    COMMIT;
END
GO

/* =============================================================================
   Build the no-filter snapshots
   ============================================================================= */
EXEC dbo.usp_RefreshCB_CS_MonthlyClaimVolume;
EXEC dbo.usp_RefreshCB_CS_WeeklyClaimVolume;
EXEC dbo.usp_RefreshCB_CS_Top5ReimbursementPct;
EXEC dbo.usp_RefreshCB_CS_Top5ReimbursementPay;
EXEC dbo.usp_RefreshCB_CS_InsuranceVsAging;
EXEC dbo.usp_RefreshCB_CS_InsuranceVsPaymentPct;
EXEC dbo.usp_RefreshCB_CS_PanelVsPayment;
EXEC dbo.usp_RefreshCB_CS_InsuranceVsPayment;
EXEC dbo.usp_RefreshCB_CS_CptVsPaymentPct;
GO

PRINT '12_CoreBio_CollectionSummary.sql completed.';
GO
