-- Cash Forecast & Performance - LRNMaster 02: payer groups for the expected payment.
-- Run on: LRNMaster, after 01.
-- docs/Forecasting_Summary/Cash_Forecast_Plan.md, "Expected payment by payer group" (2026-12-24).
--
-- The expected payment of a CPT is the most frequent paid amount for its payer GROUP. Groups are
-- shared by all labs; the settings (lookback, minimum payments, write-off statuses) are per lab, in
-- dbo.CashForecastLabConfig.
--
--   dbo.fn_CashForecastPayerKey          payer name -> matching key. MUST stay the same as the C#
--                                        LRN.CashForecast.Source.PayerGroupMap.Key: a-z folded to A-Z,
--                                        every character other than A-Z / 0-9 a space, spaces collapsed.
--   dbo.CashForecastPayerGroup           the groups. "Other Payers" (IsSystem) takes every payer that
--                                        fits no group, and is the fallback when a group has too few payments.
--   dbo.CashForecastPayerGroupRule       phrases that auto-group a payer: a whole-word match on the key.
--                                        Lowest Priority first, then the longest phrase.
--   dbo.CashForecastPayerGroupMember     one row per payer key. Source Seed / Auto (this script, the Master
--                                        File Processor or the dashboard) until an admin confirms or moves
--                                        it (Source Admin, IsConfirmed 1).
--   dbo.CashForecastPayerGroupAudit      every change.
--   dbo.usp_CashForecastPayerGroup_AutoAssign
--                                        groups payer names not seen before. INSERT ONLY: a payer that already
--                                        has a row is never changed, so an admin's grouping is never overwritten.
--
-- Idempotent: safe to run more than once. Rules and groups are only added when missing (an admin's edits
-- stay). The last step groups every payer name in dbo.LabInsuranceMaster that is not grouped yet.
USE LRNMaster;
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

/* --------------------------------------------------------------- Key function */
CREATE OR ALTER FUNCTION dbo.fn_CashForecastPayerKey (@Name NVARCHAR(400))
RETURNS NVARCHAR(400)
WITH SCHEMABINDING, RETURNS NULL ON NULL INPUT
AS
BEGIN
    DECLARE @out NVARCHAR(400) = N'', @i INT = 1, @n INT = LEN(@Name), @c INT, @space BIT = 0;
    WHILE @i <= @n
    BEGIN
        SET @c = UNICODE(SUBSTRING(@Name, @i, 1));
        IF @c BETWEEN 97 AND 122 SET @c = @c - 32;                 -- a-z -> A-Z (ASCII only, as in C#)
        IF @c BETWEEN 65 AND 90 OR @c BETWEEN 48 AND 57
        BEGIN
            IF @space = 1 AND LEN(@out) > 0 SET @out = @out + N' ';
            SET @out = @out + NCHAR(@c);
            SET @space = 0;
        END
        ELSE SET @space = 1;
        SET @i = @i + 1;
    END
    RETURN @out;
END
GO

/* --------------------------------------------------------------------- Tables */
IF OBJECT_ID(N'dbo.CashForecastPayerGroup', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashForecastPayerGroup
    (
        PayerGroupId INT            IDENTITY(1,1) NOT NULL,
        GroupName    NVARCHAR(100)  NOT NULL,
        Description  NVARCHAR(400)  NULL,
        SortOrder    INT            NOT NULL CONSTRAINT DF_CashForecastPayerGroup_SortOrder DEFAULT (500),
        IsSystem     BIT            NOT NULL CONSTRAINT DF_CashForecastPayerGroup_IsSystem  DEFAULT (0),
        IsActive     BIT            NOT NULL CONSTRAINT DF_CashForecastPayerGroup_IsActive  DEFAULT (1),
        CreatedOn    DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastPayerGroup_CreatedOn DEFAULT (SYSUTCDATETIME()),
        CreatedBy    NVARCHAR(256)  NULL,
        ModifiedOn   DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastPayerGroup_ModifiedOn DEFAULT (SYSUTCDATETIME()),
        ModifiedBy   NVARCHAR(256)  NULL,
        CONSTRAINT PK_CashForecastPayerGroup PRIMARY KEY CLUSTERED (PayerGroupId),
        CONSTRAINT UX_CashForecastPayerGroup_Name UNIQUE (GroupName)
    );
    PRINT 'Created dbo.CashForecastPayerGroup.';
END
GO

IF OBJECT_ID(N'dbo.CashForecastPayerGroupRule', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashForecastPayerGroupRule
    (
        RuleId       INT            IDENTITY(1,1) NOT NULL,
        PayerGroupId INT            NOT NULL CONSTRAINT FK_CashForecastPayerGroupRule_Group REFERENCES dbo.CashForecastPayerGroup (PayerGroupId),
        Phrase       NVARCHAR(200)  NOT NULL,      -- in key form: "BLUE CROSS", "UNITEDHEALTHCARE"
        Priority     INT            NOT NULL CONSTRAINT DF_CashForecastPayerGroupRule_Priority DEFAULT (50),
        IsActive     BIT            NOT NULL CONSTRAINT DF_CashForecastPayerGroupRule_IsActive DEFAULT (1),
        Notes        NVARCHAR(400)  NULL,
        CreatedOn    DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastPayerGroupRule_CreatedOn DEFAULT (SYSUTCDATETIME()),
        CreatedBy    NVARCHAR(256)  NULL,
        CONSTRAINT PK_CashForecastPayerGroupRule PRIMARY KEY CLUSTERED (RuleId),
        CONSTRAINT UX_CashForecastPayerGroupRule_Phrase UNIQUE (Phrase),
        CONSTRAINT CK_CashForecastPayerGroupRule_Phrase CHECK (LEN(Phrase) > 0)
    );
    PRINT 'Created dbo.CashForecastPayerGroupRule.';
END
GO

IF OBJECT_ID(N'dbo.CashForecastPayerGroupMember', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashForecastPayerGroupMember
    (
        PayerKey      NVARCHAR(400)  NOT NULL,     -- dbo.fn_CashForecastPayerKey(PayerName)
        PayerName     NVARCHAR(400)  NOT NULL,     -- the first spelling seen, for display
        PayerGroupId  INT            NOT NULL CONSTRAINT FK_CashForecastPayerGroupMember_Group REFERENCES dbo.CashForecastPayerGroup (PayerGroupId),
        Source        VARCHAR(10)    NOT NULL,     -- Seed / Auto / Admin
        MatchedPhrase NVARCHAR(200)  NULL,         -- the rule that grouped it (NULL: no rule, so Other Payers)
        IsConfirmed   BIT            NOT NULL CONSTRAINT DF_CashForecastPayerGroupMember_IsConfirmed DEFAULT (0),
        ConfirmedBy   NVARCHAR(256)  NULL,
        ConfirmedOn   DATETIME2(0)   NULL,
        FirstSeenLab  NVARCHAR(100)  NULL,
        CreatedOn     DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastPayerGroupMember_CreatedOn DEFAULT (SYSUTCDATETIME()),
        CreatedBy     NVARCHAR(256)  NULL,
        ModifiedOn    DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastPayerGroupMember_ModifiedOn DEFAULT (SYSUTCDATETIME()),
        ModifiedBy    NVARCHAR(256)  NULL,
        CONSTRAINT PK_CashForecastPayerGroupMember PRIMARY KEY CLUSTERED (PayerKey),
        CONSTRAINT CK_CashForecastPayerGroupMember_Source CHECK (Source IN ('Seed', 'Auto', 'Admin')),
        CONSTRAINT CK_CashForecastPayerGroupMember_Key CHECK (LEN(PayerKey) > 0)
    );
    CREATE INDEX IX_CashForecastPayerGroupMember_Group ON dbo.CashForecastPayerGroupMember (PayerGroupId) INCLUDE (PayerName, IsConfirmed);
    PRINT 'Created dbo.CashForecastPayerGroupMember.';
END
GO

IF OBJECT_ID(N'dbo.CashForecastPayerGroupAudit', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashForecastPayerGroupAudit
    (
        AuditId      BIGINT         IDENTITY(1,1) NOT NULL,
        PayerKey     NVARCHAR(400)  NULL,          -- NULL for a change to a group itself
        PayerGroupId INT            NULL,
        OldGroupId   INT            NULL,
        Action       VARCHAR(20)    NOT NULL,      -- AUTO / SEED / MOVE / CONFIRM / GROUP_ADD / GROUP_EDIT
        Detail       NVARCHAR(400)  NULL,
        ChangedOn    DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastPayerGroupAudit_ChangedOn DEFAULT (SYSUTCDATETIME()),
        ChangedBy    NVARCHAR(256)  NULL,
        CONSTRAINT PK_CashForecastPayerGroupAudit PRIMARY KEY CLUSTERED (AuditId)
    );
    PRINT 'Created dbo.CashForecastPayerGroupAudit.';
END
GO

/* ------------------------------------------------------------- Groups (seed) */
-- Medicaid plans of a carrier go with the carrier (Aetna Better Health -> Aetna, Healthy Blue -> Blue Cross
-- Blue Shield), except Anthem's Medicaid brands Amerigroup / Wellpoint / Simply, kept apart. Medicare is
-- one group; a carrier's Medicare Advantage plan goes with the carrier (rules are checked in priority order).
DECLARE @g TABLE (GroupName NVARCHAR(100), SortOrder INT, IsSystem BIT, Description NVARCHAR(400));
INSERT INTO @g VALUES
    (N'Aetna',                        10, 0, N'Aetna, Aetna Better Health (Medicaid), Meritain, Innovation Health, Coventry'),
    (N'Blue Cross Blue Shield',       20, 0, N'Every BCBS licensee: Anthem, Highmark, CareFirst, Horizon, Regence, Wellmark, Premera, Excellus, Florida Blue, Independence, Capital, Healthy Blue'),
    (N'UnitedHealthcare',             30, 0, N'UHC, AARP, Oxford, Golden Rule, Surest, UMR, All Savers, Optum, WellMed'),
    (N'Cigna',                        40, 0, N'Cigna, HealthSpring, CHLIC'),
    (N'Humana',                       50, 0, N'Humana, CarePlus (not Humana Military: Tricare / VA)'),
    (N'Molina',                       60, 0, N'Molina, Passport by Molina'),
    (N'Centene / Wellcare',           70, 0, N'Centene, Wellcare, Ambetter, Health Net, Fidelis, Meridian and the Centene state Medicaid brands'),
    (N'Amerigroup / Wellpoint',       80, 0, N'Anthem Medicaid brands: Amerigroup, Wellpoint, Simply Healthcare, Clear Health Alliance'),
    (N'Kaiser Permanente',            90, 0, NULL),
    (N'AmeriHealth / Caritas',       100, 0, N'AmeriHealth, AmeriHealth Caritas, Keystone First'),
    (N'Carelon Behavioral Health',   110, 0, N'Carelon (formerly Beacon Health Options)'),
    (N'Medicare',                    200, 0, N'Medicare Part A/B and its contractors (Novitas, Palmetto, Noridian, ...); Railroad Medicare'),
    (N'Medicaid',                    210, 0, N'State Medicaid programs (NJ FamilyCare, Medi-Cal, TennCare, ...)'),
    (N'Tricare / VA',                220, 0, N'Tricare, CHAMPVA, Veterans Affairs, US Family Health Plan, Humana Military'),
    (N'Workers Comp / Auto',         230, 0, N'Workers compensation and auto / property and casualty carriers'),
    (N'Self Pay / Client Bill',      240, 0, N'Not insurance: kept out of Other Payers so it does not set the fallback amount'),
    (N'Other Payers',                999, 1, N'Every payer that fits no group; also the fallback when a group has too few payments for a CPT');

INSERT INTO dbo.CashForecastPayerGroup (GroupName, SortOrder, IsSystem, Description, CreatedBy, ModifiedBy)
SELECT g.GroupName, g.SortOrder, g.IsSystem, g.Description, N'system', N'system'
FROM @g g
WHERE NOT EXISTS (SELECT 1 FROM dbo.CashForecastPayerGroup x WHERE x.GroupName = g.GroupName);
PRINT CONCAT('Payer groups added: ', @@ROWCOUNT);
GO

/* -------------------------------------------------------------- Rules (seed) */
-- From LRNMaster.dbo.PayerFamilyRule (Payer Matching Engine) plus Medicare / Medicaid / Tricare / WC rules.
-- Phrases are whole words of the key. Priority: 10 specific brands that must win over a carrier word in the
-- same name, 20 workers comp, 50 carriers, 900 the generic MEDICARE / MEDICAID words.
DECLARE @r TABLE (GroupName NVARCHAR(100), Phrase NVARCHAR(200), Priority INT, Notes NVARCHAR(400));
INSERT INTO @r VALUES
    (N'Aetna', N'AETNA', 50, NULL), (N'Aetna', N'MERITAIN', 50, N'Aetna-owned TPA'), (N'Aetna', N'INNOVATION HEALTH', 50, N'Aetna / Inova'),
    (N'Aetna', N'COVENTRY', 50, NULL),
    (N'Blue Cross Blue Shield', N'BLUE CROSS', 50, NULL), (N'Blue Cross Blue Shield', N'BLUE SHIELD', 50, NULL),
    (N'Blue Cross Blue Shield', N'BLUECROSS', 50, NULL), (N'Blue Cross Blue Shield', N'BLUESHIELD', 50, NULL),
    (N'Blue Cross Blue Shield', N'BCBS', 50, NULL), (N'Blue Cross Blue Shield', N'BCBSF', 50, N'BCBS Florida'),
    (N'Blue Cross Blue Shield', N'ANTHEM', 50, NULL), (N'Blue Cross Blue Shield', N'HIGHMARK', 50, NULL),
    (N'Blue Cross Blue Shield', N'CAREFIRST', 50, NULL), (N'Blue Cross Blue Shield', N'REGENCE', 50, NULL),
    (N'Blue Cross Blue Shield', N'WELLMARK', 50, NULL), (N'Blue Cross Blue Shield', N'PREMERA', 50, NULL),
    (N'Blue Cross Blue Shield', N'EXCELLUS', 50, NULL), (N'Blue Cross Blue Shield', N'FLORIDA BLUE', 50, NULL),
    (N'Blue Cross Blue Shield', N'FL BLUE', 50, NULL), (N'Blue Cross Blue Shield', N'AZ BLUE', 50, NULL),
    (N'Blue Cross Blue Shield', N'BLUE CARE NETWORK', 50, NULL), (N'Blue Cross Blue Shield', N'BLUE MEDICARE', 50, NULL),
    (N'Blue Cross Blue Shield', N'HEALTHY BLUE', 50, N'Anthem / BCBS Medicaid brand'), (N'Blue Cross Blue Shield', N'HMSA', 50, N'Hawaii'),
    (N'Blue Cross Blue Shield', N'HORIZON BLUE', 50, NULL), (N'Blue Cross Blue Shield', N'HORIZON BCBS', 50, NULL),
    (N'Blue Cross Blue Shield', N'HORIZON NJ HEALTH', 50, N'Horizon Medicaid'), (N'Blue Cross Blue Shield', N'HORIZON NEW JERSEY HEALTH', 50, N'Horizon Medicaid'),
    (N'Blue Cross Blue Shield', N'BRAVEN HEALTH', 50, N'Horizon Medicare Advantage'),
    (N'Blue Cross Blue Shield', N'KEYSTONE HEALTH PLAN EAST', 50, N'Independence Blue Cross HMO'),
    (N'Blue Cross Blue Shield', N'PERSONAL CHOICE', 50, N'Independence Blue Cross PPO'),
    (N'UnitedHealthcare', N'UNITEDHEALTHCARE', 50, NULL), (N'UnitedHealthcare', N'UNITED HEALTHCARE', 50, NULL),
    (N'UnitedHealthcare', N'UNITED HEALTH CARE', 50, NULL), (N'UnitedHealthcare', N'UHC', 50, NULL),
    (N'UnitedHealthcare', N'AARP', 50, N'UHC-underwritten'), (N'UnitedHealthcare', N'OXFORD', 50, NULL),
    (N'UnitedHealthcare', N'GOLDEN RULE', 50, NULL), (N'UnitedHealthcare', N'SUREST', 50, NULL),
    (N'UnitedHealthcare', N'UMR', 50, N'UHC-owned TPA'), (N'UnitedHealthcare', N'UNITED MEDICAL RESOURCES', 50, N'UMR'),
    (N'UnitedHealthcare', N'ALL SAVERS', 50, NULL), (N'UnitedHealthcare', N'OPTUM', 50, NULL),
    (N'UnitedHealthcare', N'OPTUMHEALTH', 50, NULL), (N'UnitedHealthcare', N'WELLMED', 50, NULL),
    (N'UnitedHealthcare', N'PREFERRED CARE PARTNERS', 50, NULL), (N'UnitedHealthcare', N'HEALTH PLAN OF NEVADA', 50, NULL),
    (N'Cigna', N'CIGNA', 50, NULL), (N'Cigna', N'HEALTHSPRING', 50, NULL), (N'Cigna', N'CHLIC', 50, N'Cigna Health and Life'),
    (N'Humana', N'HUMANA', 50, NULL), (N'Humana', N'CAREPLUS', 50, NULL),
    (N'Molina', N'MOLINA', 50, NULL),
    (N'Centene / Wellcare', N'CENTENE', 50, NULL), (N'Centene / Wellcare', N'WELLCARE', 50, NULL),
    (N'Centene / Wellcare', N'AMBETTER', 50, NULL), (N'Centene / Wellcare', N'ALLWELL', 50, NULL),
    (N'Centene / Wellcare', N'HEALTH NET', 50, NULL), (N'Centene / Wellcare', N'HEALTHNET', 50, NULL),
    (N'Centene / Wellcare', N'FIDELIS', 50, NULL), (N'Centene / Wellcare', N'MERIDIAN', 50, NULL),
    (N'Centene / Wellcare', N'SUPERIOR HEALTH', 50, NULL), (N'Centene / Wellcare', N'SUNSHINE HEALTH', 50, NULL),
    (N'Centene / Wellcare', N'PEACH STATE', 50, NULL), (N'Centene / Wellcare', N'BUCKEYE', 50, N'Ohio'),
    (N'Centene / Wellcare', N'HOME STATE HEALTH', 50, NULL), (N'Centene / Wellcare', N'MAGNOLIA HEALTH', 50, NULL),
    (N'Centene / Wellcare', N'NEBRASKA TOTAL CARE', 50, NULL), (N'Centene / Wellcare', N'ARKANSAS TOTAL CARE', 50, NULL),
    (N'Centene / Wellcare', N'ABSOLUTE TOTAL CARE', 50, NULL), (N'Centene / Wellcare', N'SILVER SUMMIT', 50, NULL),
    (N'Centene / Wellcare', N'SUNFLOWER HEALTH', 50, NULL), (N'Centene / Wellcare', N'WESTERN SKY', 50, NULL),
    (N'Centene / Wellcare', N'LOUISIANA HEALTHCARE CONNECTIONS', 50, NULL), (N'Centene / Wellcare', N'PA HEALTH WELLNESS', 50, NULL),
    (N'Centene / Wellcare', N'AZ COMPLETE HEALTH', 50, NULL), (N'Centene / Wellcare', N'ARIZONA COMPLETE HEALTH', 50, NULL),
    (N'Centene / Wellcare', N'MANAGED HEALTH SERVICES', 50, N'MHS Indiana'), (N'Centene / Wellcare', N'NH HEALTHY FAMILIES', 50, NULL),
    (N'Amerigroup / Wellpoint', N'AMERIGROUP', 10, NULL), (N'Amerigroup / Wellpoint', N'WELLPOINT', 10, NULL),
    (N'Amerigroup / Wellpoint', N'SIMPLY HEALTHCARE', 10, NULL), (N'Amerigroup / Wellpoint', N'CLEAR HEALTH ALLIANCE', 10, NULL),
    (N'Kaiser Permanente', N'KAISER', 50, NULL),
    (N'AmeriHealth / Caritas', N'AMERIHEALTH', 50, NULL), (N'AmeriHealth / Caritas', N'KEYSTONE FIRST', 50, N'AmeriHealth Caritas PA'),
    (N'Carelon Behavioral Health', N'CARELON', 50, NULL), (N'Carelon Behavioral Health', N'BEACON HEALTH OPTIONS', 50, NULL),
    (N'Medicare', N'MEDICARE', 900, N'Generic: a carrier word in the same name wins'), (N'Medicare', N'NOVITAS', 50, NULL),
    (N'Medicare', N'PALMETTO GBA', 50, NULL), (N'Medicare', N'NORIDIAN', 50, NULL), (N'Medicare', N'FIRST COAST SERVICE', 50, NULL),
    (N'Medicare', N'NATIONAL GOVERNMENT SERVICES', 50, NULL), (N'Medicare', N'CGS ADMINISTRATORS', 50, NULL),
    (N'Medicare', N'RAILROAD MEDICARE', 50, NULL), (N'Medicare', N'MEDICARE RAILROAD', 50, NULL), (N'Medicare', N'CMS', 50, NULL),
    (N'Medicaid', N'MEDICAID', 900, N'Generic: a carrier word in the same name wins'), (N'Medicaid', N'NJ FAMILYCARE', 50, NULL),
    (N'Medicaid', N'MEDI CAL', 50, NULL), (N'Medicaid', N'TENNCARE', 50, NULL), (N'Medicaid', N'AHCCCS', 50, NULL),
    (N'Medicaid', N'MASSHEALTH', 50, NULL), (N'Medicaid', N'SOONERCARE', 50, NULL), (N'Medicaid', N'HUSKY', 50, NULL),
    (N'Medicaid', N'BADGERCARE', 50, NULL), (N'Medicaid', N'INDIANA HEALTH COVERAGE PROGRAM', 50, NULL),
    (N'Tricare / VA', N'TRICARE', 10, NULL), (N'Tricare / VA', N'CHAMPVA', 10, NULL), (N'Tricare / VA', N'CHAMPUS', 10, NULL),
    (N'Tricare / VA', N'VETERANS AFFAIRS', 10, N'Wins over "Optum Serve"'), (N'Tricare / VA', N'USFHP', 10, NULL),
    (N'Tricare / VA', N'US FAMILY HEALTH PLAN', 10, NULL), (N'Tricare / VA', N'U S FAMILY HEALTH PLAN', 10, NULL),
    (N'Tricare / VA', N'HUMANA MILITARY', 10, N'Wins over Humana'),
    (N'Workers Comp / Auto', N'WORKERS COMPENSATION', 20, NULL), (N'Workers Comp / Auto', N'WORKER COMPENSATION', 20, NULL),
    (N'Workers Comp / Auto', N'WORKERS COMP', 20, NULL), (N'Workers Comp / Auto', N'WORK COMP', 20, NULL),
    (N'Workers Comp / Auto', N'WC', 20, NULL), (N'Workers Comp / Auto', N'SEDGWICK', 20, NULL),
    (N'Workers Comp / Auto', N'GALLAGHER BASSETT', 20, NULL), (N'Workers Comp / Auto', N'BROADSPIRE', 20, NULL),
    (N'Workers Comp / Auto', N'ESIS', 20, NULL), (N'Workers Comp / Auto', N'CCMSI', 20, NULL), (N'Workers Comp / Auto', N'CORVEL', 20, NULL),
    (N'Workers Comp / Auto', N'TRAVELERS', 20, NULL), (N'Workers Comp / Auto', N'STATE FARM', 20, NULL),
    (N'Workers Comp / Auto', N'PROGRESSIVE', 20, NULL), (N'Workers Comp / Auto', N'ALLSTATE', 20, NULL),
    (N'Workers Comp / Auto', N'USAA', 20, NULL), (N'Workers Comp / Auto', N'GEICO', 20, NULL), (N'Workers Comp / Auto', N'ZURICH', 20, NULL),
    (N'Workers Comp / Auto', N'LIBERTY MUTUAL', 20, NULL), (N'Workers Comp / Auto', N'HARTFORD INSURANCE', 20, NULL),
    (N'Workers Comp / Auto', N'HELMSMAN', 20, NULL), (N'Workers Comp / Auto', N'AMTRUST', 20, NULL),
    (N'Workers Comp / Auto', N'NEW JERSEY MANUFACTURING', 20, NULL), (N'Workers Comp / Auto', N'U S DEPARTMENT OF LABOR', 20, NULL),
    (N'Self Pay / Client Bill', N'SELF PAY', 20, NULL), (N'Self Pay / Client Bill', N'SELFPAY', 20, NULL),
    (N'Self Pay / Client Bill', N'PATIENT PAY', 20, NULL), (N'Self Pay / Client Bill', N'CLIENT BILL', 20, NULL),
    (N'Self Pay / Client Bill', N'CLIENT BILLING', 20, NULL);

INSERT INTO dbo.CashForecastPayerGroupRule (PayerGroupId, Phrase, Priority, Notes, CreatedBy)
SELECT g.PayerGroupId, dbo.fn_CashForecastPayerKey(r.Phrase), r.Priority, r.Notes, N'system'
FROM @r r
JOIN dbo.CashForecastPayerGroup g ON g.GroupName = r.GroupName
WHERE NOT EXISTS (SELECT 1 FROM dbo.CashForecastPayerGroupRule x WHERE x.Phrase = dbo.fn_CashForecastPayerKey(r.Phrase));
PRINT CONCAT('Payer group rules added: ', @@ROWCOUNT);
GO

/* ------------------------------------------------------------ Auto-assign */
-- @PayerNames: a JSON array of payer names, e.g. ["Aetna","BCBS of Texas"]. Groups each name whose key has no
-- row yet (best rule, else Other Payers) and returns the rows it added. Never changes an existing row.
CREATE OR ALTER PROCEDURE dbo.usp_CashForecastPayerGroup_AutoAssign
    @PayerNames NVARCHAR(MAX),
    @LabName    NVARCHAR(100) = NULL,
    @ChangedBy  NVARCHAR(256) = N'system',
    @Source     VARCHAR(10)   = 'Auto'
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @Source NOT IN ('Seed', 'Auto') THROW 50001, 'Source must be Seed or Auto.', 1;
    IF ISJSON(@PayerNames) <> 1 THROW 50002, '@PayerNames must be a JSON array of names.', 1;

    DECLARE @other INT = (SELECT PayerGroupId FROM dbo.CashForecastPayerGroup WHERE IsSystem = 1 AND GroupName = N'Other Payers');
    IF @other IS NULL THROW 50003, 'The Other Payers group is missing: run Database/CashForecast/LRNMaster/02_CashForecast_PayerGroups.sql.', 1;

    -- Distinct keys, each with its first spelling.
    CREATE TABLE #n (PayerKey NVARCHAR(400) NOT NULL PRIMARY KEY, PayerName NVARCHAR(400) NOT NULL);
    INSERT INTO #n (PayerKey, PayerName)
    SELECT k.PayerKey, MIN(k.PayerName)
    FROM (SELECT dbo.fn_CashForecastPayerKey(LEFT(LTRIM(RTRIM(j.value)), 400)) AS PayerKey, LEFT(LTRIM(RTRIM(j.value)), 400) AS PayerName
          FROM OPENJSON(@PayerNames) j WHERE j.type = 1) k
    WHERE LEN(k.PayerKey) > 0
    GROUP BY k.PayerKey;

    DELETE n FROM #n n WHERE EXISTS (SELECT 1 FROM dbo.CashForecastPayerGroupMember m WHERE m.PayerKey = n.PayerKey);

    CREATE TABLE #a (PayerKey NVARCHAR(400) NOT NULL PRIMARY KEY, PayerName NVARCHAR(400) NOT NULL, PayerGroupId INT NOT NULL, MatchedPhrase NVARCHAR(200) NULL);
    INSERT INTO #a (PayerKey, PayerName, PayerGroupId, MatchedPhrase)
    SELECT n.PayerKey, n.PayerName, COALESCE(best.PayerGroupId, @other), best.Phrase
    FROM #n n
    OUTER APPLY (SELECT TOP (1) r.PayerGroupId, r.Phrase
                 FROM dbo.CashForecastPayerGroupRule r
                 JOIN dbo.CashForecastPayerGroup g ON g.PayerGroupId = r.PayerGroupId AND g.IsActive = 1
                 WHERE r.IsActive = 1 AND N' ' + n.PayerKey + N' ' LIKE N'% ' + r.Phrase + N' %'
                 ORDER BY r.Priority, LEN(r.Phrase) DESC, g.SortOrder, r.RuleId) best;

    BEGIN TRANSACTION;
    -- UPDLOCK/HOLDLOCK: two loads grouping the same new payer at once cannot both insert it.
    INSERT INTO dbo.CashForecastPayerGroupMember (PayerKey, PayerName, PayerGroupId, Source, MatchedPhrase, IsConfirmed, FirstSeenLab, CreatedBy, ModifiedBy)
    OUTPUT inserted.PayerKey, inserted.PayerGroupId, CASE WHEN @Source = 'Seed' THEN 'SEED' ELSE 'AUTO' END,
           CONCAT(N'Rule: ', COALESCE(inserted.MatchedPhrase, N'(none)'), COALESCE(N'; lab ' + inserted.FirstSeenLab, N'')), @ChangedBy
      INTO dbo.CashForecastPayerGroupAudit (PayerKey, PayerGroupId, Action, Detail, ChangedBy)
    SELECT a.PayerKey, a.PayerName, a.PayerGroupId, @Source, a.MatchedPhrase, 0, @LabName, @ChangedBy, @ChangedBy
    FROM #a a
    WHERE NOT EXISTS (SELECT 1 FROM dbo.CashForecastPayerGroupMember m WITH (UPDLOCK, HOLDLOCK) WHERE m.PayerKey = a.PayerKey);
    COMMIT TRANSACTION;

    SELECT a.PayerKey, a.PayerName, g.GroupName, a.MatchedPhrase
    FROM #a a JOIN dbo.CashForecastPayerGroup g ON g.PayerGroupId = a.PayerGroupId
    ORDER BY g.SortOrder, a.PayerName;
END
GO

/* ------------------------------------------------- Initial grouping (seed) */
-- Every payer name in the Lab Insurance Master (raw and normalized), so the existing payers are grouped
-- before anyone opens the admin screen. Lab payers not in it (e.g. PNC's) are grouped by the dashboard and
-- the Master File Processor the first time they are seen.
IF OBJECT_ID(N'dbo.LabInsuranceMaster', N'U') IS NOT NULL
BEGIN
    DECLARE @names NVARCHAR(MAX) =
        (SELECT N'[' + STRING_AGG(CAST(N'"' + STRING_ESCAPE(x.Name, 'json') + N'"' AS NVARCHAR(MAX)), N',') + N']'
         FROM (SELECT DISTINCT LTRIM(RTRIM(n.Name)) AS Name
               FROM dbo.LabInsuranceMaster l
               CROSS APPLY (VALUES (l.PayerNameRaw), (l.PayerNameNormalized)) n(Name)
               WHERE NULLIF(LTRIM(RTRIM(n.Name)), N'') IS NOT NULL) x);
    IF @names IS NOT NULL
    BEGIN
        DECLARE @added TABLE (PayerKey NVARCHAR(400), PayerName NVARCHAR(400), GroupName NVARCHAR(100), MatchedPhrase NVARCHAR(200));
        INSERT INTO @added EXEC dbo.usp_CashForecastPayerGroup_AutoAssign @PayerNames = @names, @LabName = N'(Lab Insurance Master)', @Source = 'Seed';
        DECLARE @count INT = (SELECT COUNT(*) FROM @added);
        PRINT CONCAT('Payers grouped from the Lab Insurance Master: ', @count);
    END
END
GO

/* ----------------------------------------------------------------- Verify */
SELECT g.GroupName, COUNT(m.PayerKey) AS Payers, SUM(CASE WHEN m.IsConfirmed = 0 THEN 1 ELSE 0 END) AS ToConfirm
FROM dbo.CashForecastPayerGroup g
LEFT JOIN dbo.CashForecastPayerGroupMember m ON m.PayerGroupId = g.PayerGroupId
GROUP BY g.GroupName, g.SortOrder
ORDER BY g.SortOrder;
GO
