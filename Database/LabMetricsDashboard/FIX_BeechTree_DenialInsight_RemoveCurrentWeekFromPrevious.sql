/*
    Beech Tree - remove the Current Week workbook that was imported into Previous Week by mistake.
    Run against the BEECH TREE lab database (not LRNMaster).

    What happened: the current week's Denial Insight workbook was imported on the Previous Week tab
    (stamped WeekStart = the week before the current one), and then imported again, correctly, on
    the Current Week tab. Previous Week now shows the current week's rows as well.

    How the wrong rows are found: a Previous Week row in @PreviousWeekStart is treated as a copy of
    the current week's workbook when Current Week has a row with the same Denial Code and Payer AND
    the same counts and balances. Genuine previous-week rows carry last week's figures, so they do
    not match and are kept. @UploadedFromUtc / @UploadedToUtc can narrow it to the bad upload's time.

    Caveat: a Previous Week import APPENDS by upserting on (week, denial code, payer). A genuine
    previous-week row with the same code and payer was therefore overwritten by the bad upload, and
    this script deletes it too - its old content is already gone from the table. A Denial Summary
    snapshot taken before the bad upload (Report Snapshots) still has it.

    Safe by default: runs in a transaction and ROLLS BACK unless @Commit = 1. Run it once as-is,
    check the output, then set @Commit = 1 and run again.
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;

-- USE [<Beech Tree lab database>];

DECLARE @Commit BIT = 0;                     -- 1 = keep the delete

-- Beech_Tree weeks run Friday to Thursday (LabConfig:DenialSummaryWeekRange). The Current Week
-- start is the Friday on or before today; Previous Week is the Friday before that. Set either
-- explicitly if the bad upload happened in an earlier week.
DECLARE @CurrentWeekStart  DATE = DATEADD(DAY, -((DATEDIFF(DAY, '19000105', CAST(GETDATE() AS date)) % 7 + 7) % 7),
                                          CAST(GETDATE() AS date));   -- 1900-01-05 was a Friday
DECLARE @PreviousWeekStart DATE = DATEADD(DAY, -7, @CurrentWeekStart);

-- Optional: only rows written by the bad upload (UpdatedOn is UTC). Leave NULL to skip.
DECLARE @UploadedFromUtc DATETIME2(3) = NULL;  -- e.g. '2026-12-01 14:00'
DECLARE @UploadedToUtc   DATETIME2(3) = NULL;  -- e.g. '2026-12-01 14:10'

PRINT CONCAT('Current Week start : ', CONVERT(varchar(10), @CurrentWeekStart, 23));
PRINT CONCAT('Previous Week start: ', CONVERT(varchar(10), @PreviousWeekStart, 23));

-- 1. What is on each tab, grouped by who wrote it and when - the bad upload shows up as one group.
SELECT Bucket, WeekStart, UpdatedBy,
       MIN(UpdatedOn) AS FirstWriteUtc, MAX(UpdatedOn) AS LastWriteUtc, COUNT(1) AS Rows
FROM   dbo.DenialClaimLevelInsight
WHERE  Bucket IN ('Current', 'Previous')
  AND  WeekStart IN (@CurrentWeekStart, @PreviousWeekStart)
GROUP BY Bucket, WeekStart, UpdatedBy, CAST(UpdatedOn AS smalldatetime)
ORDER BY Bucket, WeekStart, FirstWriteUtc;

-- 2. The Previous Week rows that duplicate Current Week.
IF OBJECT_ID('tempdb..#ToDelete') IS NOT NULL DROP TABLE #ToDelete;

SELECT p.Id, p.DenialCode, p.PayerName, p.NoOfDenials, p.TotalBalance, p.InsuranceBalance,
       p.UpdatedBy, p.UpdatedOn, c.Id AS MatchingCurrentId
INTO   #ToDelete
FROM   dbo.DenialClaimLevelInsight AS p
JOIN   dbo.DenialClaimLevelInsight AS c
       ON  c.Bucket = 'Current'
       AND c.WeekStart = @CurrentWeekStart
       AND c.DenialCode = p.DenialCode
       AND ISNULL(c.PayerName, '') = ISNULL(p.PayerName, '')
       AND c.NoOfDenials = p.NoOfDenials
       AND c.TotalBalance = p.TotalBalance
       AND c.InsuranceNoOfDenials = p.InsuranceNoOfDenials
       AND c.InsuranceBalance = p.InsuranceBalance
WHERE  p.Bucket = 'Previous'
  AND  p.WeekStart = @PreviousWeekStart
  AND  (@UploadedFromUtc IS NULL OR p.UpdatedOn >= @UploadedFromUtc)
  AND  (@UploadedToUtc   IS NULL OR p.UpdatedOn <= @UploadedToUtc);

SELECT 'Will delete' AS [Action], * FROM #ToDelete ORDER BY DenialCode, PayerName;

-- 3. What stays on Previous Week for that week - should be last week's genuine rows only.
SELECT 'Kept' AS [Action], p.Id, p.DenialCode, p.PayerName, p.NoOfDenials, p.InsuranceBalance, p.UpdatedBy, p.UpdatedOn
FROM   dbo.DenialClaimLevelInsight AS p
WHERE  p.Bucket = 'Previous'
  AND  p.WeekStart = @PreviousWeekStart
  AND  p.Id NOT IN (SELECT Id FROM #ToDelete)
ORDER BY p.DenialCode, p.PayerName;

-- 4. Delete.
BEGIN TRANSACTION;

DELETE i
FROM   dbo.DenialClaimLevelInsight AS i
JOIN   #ToDelete AS d ON d.Id = i.Id
WHERE  i.Bucket = 'Previous';

PRINT CONCAT(@@ROWCOUNT, ' Previous Week row(s) deleted.');

IF @Commit = 1
BEGIN
    COMMIT TRANSACTION;
    PRINT 'COMMITTED.';
END
ELSE
BEGIN
    ROLLBACK TRANSACTION;
    PRINT 'Rolled back (dry run). Set @Commit = 1 to keep the delete.';
END

DROP TABLE #ToDelete;
