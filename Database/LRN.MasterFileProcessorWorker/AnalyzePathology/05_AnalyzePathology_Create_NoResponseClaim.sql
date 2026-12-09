/*
    Analyze Pathology - dbo.NoResponseClaim.
    Run against the ANALYZE PATHOLOGY lab database (AnalyzePathology_LRN), not LRNMaster.
    Run it BEFORE deploying the worker build that sets "NoResponseClaimSheetPrefix" for the lab:
    the import refuses to load into a table that does not exist.

    Source: the "No Response Claim- Date (NNNNN)" sheet of the Production Report master workbook - the
    same workbook as the claim sheet ("Master") and the line sheet ("Line Level"). One row per claim.
    The worker (step 86) TRUNCATEs and reloads this table on every run of the lab, so it always holds
    the latest weekly file's No Response claims.

    Column names match SQLColName in
    LRN.MasterFileProcessorWorker/Schemas/AnalyzePathology_NoResponseClaim.schema.json. The importer loads by
    destination column, so a column missing here is skipped without an error and a sheet column the
    schema does not name lands in AdditionalFields as JSON.

    Typed columns (DATE / DECIMAL / INT), as dbo.LIMSMaster. Identifiers stay text so ClaimID joins to
    dbo.ClaimLevelData.ClaimID without a cast.

    Re-runnable: the table is created only when missing and every column is added only when missing.
*/

SET NOCOUNT ON;
GO

IF OBJECT_ID('dbo.NoResponseClaim', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.NoResponseClaim
    (
        NoResponseClaimId      BIGINT          NOT NULL IDENTITY(1,1) CONSTRAINT PK_NoResponseClaim PRIMARY KEY,
        ClaimID                NVARCHAR(100)   NULL,   -- Charge Claim ID (joins to ClaimLevelData.ClaimID)
        TodayDate              DATE            NULL,   -- Today Date (report date)
        ClaimFollowUpBreakdown NVARCHAR(100)   NULL,   -- Claim follow up breakdown
        RiskLevel              NVARCHAR(255)   NULL,   -- Risk Level
        FollowUpDate           DATE            NULL,   -- Follow up date
        FollowUpNotes          NVARCHAR(MAX)   NULL,   -- Follow up Notes
        DaysSinceLastFollowUp  INT             NULL,   -- As of <date> - # of days since last follow up
        PanelName              NVARCHAR(255)   NULL,   -- Panel Name
        PayerName              NVARCHAR(255)   NULL,   -- Charge Primary Payer Name
        OrderingProviderID     NVARCHAR(50)    NULL,   -- Claim Ordering Provider ID
        AccessionNumber        NVARCHAR(100)   NULL,   -- Claim Reference #
        PatientFullName        NVARCHAR(255)   NULL,   -- Patient Full Name
        PatientDOB             DATE            NULL,   -- Patient Birthday
        PrimaryMemberID        NVARCHAR(100)   NULL,   -- Claim Primary Member ID
        PatientID              NVARCHAR(50)    NULL,   -- Charge Patient ID
        DateofService          DATE            NULL,   -- Charge From Date
        ChargeToDate           DATE            NULL,   -- Charge To Date
        AgingDOS               NVARCHAR(50)    NULL,   -- Aging DOS
        ChargeEnteredDate      DATE            NULL,   -- Charge Entered Date
        FirstBilledDate        DATE            NULL,   -- Charge First Bill Date
        LastBilledDate         DATE            NULL,   -- Charge Last Bill Date
        BilledWeek             NVARCHAR(50)    NULL,   -- Billed Week
        CPTCodes               NVARCHAR(1000)  NULL,   -- CPTs
        POS                    NVARCHAR(20)    NULL,   -- Charge POS Code
        ModifierList           NVARCHAR(100)   NULL,   -- Charge Modifier List
        ICDPointer             NVARCHAR(100)   NULL,   -- Charge Diagnosis Pointer List
        ICDCodes               NVARCHAR(1000)  NULL,   -- Claim ICD List
        PayerType              NVARCHAR(255)   NULL,   -- Charge Primary Payer Type
        FacilityName           NVARCHAR(255)   NULL,   -- Facility Name
        ReferringProvider      NVARCHAR(255)   NULL,   -- Referring Full Name
        DenialDate             DATE            NULL,   -- Denial Date
        DenialCode             NVARCHAR(500)   NULL,   -- Denial Code
        CheckDate              DATE            NULL,   -- Deposit Date
        PostedDate             DATE            NULL,   -- Posted Date
        PostedWeek             NVARCHAR(50)    NULL,   -- Posted Week
        ChargeAmount           DECIMAL(18,2)   NULL,   -- Charge Amount
        TotalPayments          DECIMAL(18,2)   NULL,   -- Charge Total Payments
        InsurancePayment       DECIMAL(18,2)   NULL,   -- Charge Insurance Payments
        PatientPayment         DECIMAL(18,2)   NULL,   -- Charge Patient Payments
        TotalAdjustments       DECIMAL(18,2)   NULL,   -- Charge Total Adjustments
        InsuranceAdjustments   DECIMAL(18,2)   NULL,   -- Charge Insurance Adjustments
        PatientAdjustments     DECIMAL(18,2)   NULL,   -- Charge Patient Adjustments
        PatientBalance         DECIMAL(18,2)   NULL,   -- Charge Balance Due Pat
        TotalInsuranceBalance  DECIMAL(18,2)   NULL,   -- Total Insurance Balance
        InsuranceBalance       DECIMAL(18,2)   NULL,   -- Charge Balance Due Ins
        OtherBalance           DECIMAL(18,2)   NULL,   -- Charge Balance Due Other
        PaymentPercent         DECIMAL(18,6)   NULL,   -- Payment %
        BillStatus             NVARCHAR(50)    NULL,   -- Bill Status
        FullyPaidCount         NVARCHAR(50)    NULL,   -- Fully Paid #
        FullyPaidAmount        DECIMAL(18,2)   NULL,   -- Fully Paid $
        AdjudicatedCount       NVARCHAR(50)    NULL,   -- Adjucticated #
        AdjudicatedAmount      DECIMAL(18,2)   NULL,   -- Adjucticated $
        Bucket30Count          NVARCHAR(50)    NULL,   -- 30 Bucket #
        Bucket30Amount         DECIMAL(18,2)   NULL,   -- 30 Bucket $
        Bucket60Count          NVARCHAR(50)    NULL,   -- 60 Bucket #
        Bucket60Amount         DECIMAL(18,2)   NULL,   -- 60 Bucket $
        ClaimStatus            NVARCHAR(100)   NULL,   -- Claim Status
        -- filled by the importer, not the sheet
        LabId                  INT             NULL,
        LabName                NVARCHAR(200)   NULL,
        SourceFile             NVARCHAR(260)   NULL,
        RunId                  VARCHAR(30)     NULL,
        AdditionalFields       NVARCHAR(MAX)   NULL,
        CreatedOn              DATETIME        NOT NULL CONSTRAINT DF_NoResponseClaim_CreatedOn DEFAULT (GETDATE())
    );
    PRINT 'Created dbo.NoResponseClaim.';
END
GO

-- Columns added after the first release go here, one IF COL_LENGTH ... ALTER per column, e.g.
-- IF COL_LENGTH('dbo.NoResponseClaim', 'NewColumn') IS NULL ALTER TABLE dbo.NoResponseClaim ADD NewColumn NVARCHAR(255) NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.NoResponseClaim') AND name = 'IX_NoResponseClaim_ClaimID')
    CREATE NONCLUSTERED INDEX IX_NoResponseClaim_ClaimID ON dbo.NoResponseClaim (ClaimID);
GO

PRINT 'dbo.NoResponseClaim is up to date.';
GO
