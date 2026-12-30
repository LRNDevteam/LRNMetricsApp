-- Lab Mapping Manager 7: CoreBio headers renamed in the 12.09.2026 file: 'Charge Primary Payer Type' (both levels),
-- 'Adjudicated #' and 'Adjudicated $' (Claim Level). Run after script 06.
--
-- Saves the schema files as the next version and makes it Active. Skipped when the Active version is no
-- longer 5, so this is safe to run more than once.
USE LRNMaster;
GO
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
SET NOCOUNT ON;

DECLARE @Files TABLE (LabId INT, SchemaType VARCHAR(20), ExpectedVersionNo INT, Reason NVARCHAR(1000), MappingJson NVARCHAR(MAX));
INSERT @Files VALUES (28, 'ClaimLevel', 5, N'Added headers: Charge Primary Payer Type, Adjudicated # and Adjudicated $', N'{
	"SchemaName": "CoreBio_ClaimLevel",
	"HeaderRow": 1,
	"//": [
		"CoreBio ''Claim Level File'' sheet. Mapping per AveragesTable_AllAccounts_Field Mapping_V1.22.xlsx,",
		"ClaimLevelFactTable, column ''CoreBio''.",
		"V1.22: TotalAdjustments is the sheet''s ''Charge Total Adjustments''. The COMMON column is calculated,",
		"and a calculated column only takes a lab value through a composite, so it is pinned with one; the",
		"header is not consumed by it, so it still loads raw into ChargeTotalAdjustments as well.",
		"InsuranceBalance is ''Total Insurance Balance'' (was ''Total Ins Balance'', kept as an alias).",
		"PaymentPostedDate is the sheet''s ''Posted Date'', read through the COMMON alias (CheckDate stays on",
		"''Deposit Date'', which is declared). ''Posted Week'' (source ''Posted week'') loads into PostedWeek.",
		"''Charge Balance Due Pat'', ''Incorrect Ref #'' and ''Panel Names'' are new and have no SQL column yet,",
		"so they land in AdditionalFields.",
		"Each column is a source header; where it is not already a COMMON alias, Aliases names the COMMON",
		"column it feeds - a lab-only alias group, so ClaimLevel.schema.json is unchanged for other labs.",
		"At claim level DenialCode is the sheet''s ''Denial Code'' (V1.20). It is declared so it wins over",
		"''Claim Level Denial Code'', which the COMMON aliases list first; ''Claim Level Denial Code'' still",
		"fills the COMMON column of that name.",
		"ICDCode is pinned to ''Claim ICD List'' with a composite: ''Claim Level ICD'' is listed first in the",
		"COMMON ICDCode aliases, and the composite also leaves it unconsumed so it is appended raw.",
		"''Charge Balance Due Ins'' is appended raw (InsuranceBalance is the total insurance balance).",
		"''Facility Name'' is a COMMON ClinicName alias, so it fills ClinicName and is kept raw for Facility.",
		"''LIS Panel'' feeds the COMMON ''Panel Name LIS'' column.",
		"''CPT X MOD X UNITS'' feeds ''CPT Code X Units X Modifier Orginal''; the COMMON ''CPT Code X Units X",
		"Modifier'' is rebuilt from the line level after export (EnrichClaimLevelWithLineLevelCptSummary).",
		"''Charge Last Bill Date'' reaches ''Last Billed Date'' through the COMMON alias; it deliberately has NO",
		"alias here (the COMMON FirstBilledDate aliases include ''Last billed date'').",
		"''Total Balance'' is not read: the COMMON column is calculated (Insurance + Patient Balance).",
		"Dec 2026 layout (Sample/CoreBio_master.xlsx, sheet ''ClaimLevel'', headers on row 2 below a blank row,",
		"which the exporter skips): ''CPT X MOD X UNITS'', ''Denial Code'', ''Original Denial Code'', ''Line Level",
		"Denial Code'', ''Pat Balance'', ''T/F'', ''Charge CPT Description'', ''Charge CPT Code'', ''Charge Units'', ''Line",
		"Level Combination'', ''DOD Week'' and ''Claim Deleted?'' were dropped; they stay as optional entries for",
		"older files. ''CPT Code X Units X Modifier Orginal'' now reads ''Claim Level Combination'' (same CPT*units",
		"format) through an alias; KeepRaw keeps that header raw as well. Not a composite: a Name containing",
		"cpt/units/modifier is taken as the CPT summary target (ResolveClaimLevelCptSummaryColumnName).",
		"''Denial Code'' is now optional:",
		"when it is absent DenialCode falls to the COMMON aliases, which list ''Claim Level Denial Code'' first. It",
		"is deliberately not an alias of ''Denial Code'' - that group would also feed an older file''s ''Denial",
		"Code'' into the COMMON ''Claim Level Denial Code'' column.",
		"PatientBalance now reads ''Charge Balance Due Pat''; ''Pat Balance'' stays the anchor.",
		"12.09.2026 layout: ''Claim Level Combination'' is headed ''CPTs'', and ''Denial Code'' is back."
	],
	"Columns": [
		{ "Name": "Charge Claim ID", "Aliases": [ "ClaimID" ], "Required": true, "DataType": "string" },
		{ "Name": "T/F", "Required": false, "DataType": "string" },
		{ "Name": "Claim Reference #", "Aliases": [ "AccessionNumber" ], "Required": false, "DataType": "string" },
		{ "Name": "Panel Name", "Aliases": [ "Panelname" ], "Required": true, "DataType": "string" },
		{ "Name": "LIS Panel", "Aliases": [ "Panel Name LIS" ], "Required": false, "DataType": "string" },
		{ "Name": "Charge From Date", "Aliases": [ "DateofService" ], "Required": true, "DataType": "date" },
		{ "Name": "Charge To Date", "Required": false, "DataType": "date" },
		{ "Name": "Aging DOS", "Required": false, "DataType": "string" },
		{ "Name": "Charge Entered Date", "Aliases": [ "ChargeEnteredDate" ], "Required": false, "DataType": "date" },
		{ "Name": "Charge First Bill Date", "Aliases": [ "FirstBilledDate" ], "Required": true, "DataType": "date" },
		{ "Name": "Billed Week", "Required": false, "DataType": "string" },
		{ "Name": "Charge Last Bill Date", "Required": false, "DataType": "date" },
		{ "Name": "Claim Ordering Provider ID", "Required": false, "DataType": "string" },
		{ "Name": "Facility Name", "KeepRaw": true, "Required": false, "DataType": "string" },
		{ "Name": "LIS Facility Name", "Required": false, "DataType": "string" },
		{ "Name": "Referring Full Name", "Aliases": [ "ReferringProvider" ], "Required": false, "DataType": "string" },
		{ "Name": "Charge Panel Name", "Required": false, "DataType": "string" },
		{ "Name": "Charge Patient ID", "Aliases": [ "PatientID" ], "Required": false, "DataType": "string" },
		{ "Name": "Patient Full Name", "Required": false, "DataType": "string" },
		{ "Name": "Patient Birthday", "Aliases": [ "Patient DOB" ], "Required": false, "DataType": "date" },
		{ "Name": "Claim Primary Payer Name", "Aliases": [ "Charge Primary Payer Name", "PayerName_Raw" ], "Required": true, "DataType": "string" },
		{ "Name": "Claim Primary Payer Type", "Aliases": [ "Charge Primary Payer Type", "PayerType" ], "Required": false, "DataType": "string" },
		{ "Name": "Claim Primary Member ID", "Required": false, "DataType": "string" },
		{ "Name": "Charge CPT Description", "Required": false, "DataType": "string" },
		{ "Name": "Charge CPT Code", "Required": false, "DataType": "string" },
		{ "Name": "Charge Units", "Required": false, "DataType": "string" },
		{ "Name": "Charge Modifier List", "Required": false, "DataType": "string" },
		{ "Name": "CPT X MOD X UNITS", "Required": false, "DataType": "string" },
		{ "Name": "Line Level Combination", "Required": false, "DataType": "string" },
		{ "Name": "Claim Level Combination", "Aliases": [ "CPTs", "CPT Code X Units X Modifier Orginal" ], "KeepRaw": true, "Required": true, "DataType": "string" },
		{ "Name": "Charge Diagnosis Pointer List", "Aliases": [ "ICD Pointer" ], "Required": true, "DataType": "string" },
		{ "Name": "[Claim ICD List] {ICDCode}", "Required": false, "DataType": "string" },
		{ "Name": "Claim ICD List", "Required": true, "DataType": "string" },
		{ "Name": "Claim Level ICD", "Required": false, "DataType": "string" },
		{ "Name": "Deposit Date", "Aliases": [ "CheckDate" ], "Required": true, "DataType": "date" },
		{ "Name": "DOD Week", "Required": false, "DataType": "string" },
		{ "Name": "Posted Week", "Required": false, "DataType": "string" },
		{ "Name": "Denial Date", "Required": false, "DataType": "date" },
		{ "Name": "Original Denial Code", "Required": false, "DataType": "string" },
		{ "Name": "Denial Code", "Aliases": [ "DenialCode" ], "Required": false, "DataType": "string" },
		{ "Name": "Line Level Denial Code", "Required": false, "DataType": "string" },
		{ "Name": "Charge Amount", "Aliases": [ "ChargeAmount" ], "Required": true, "DataType": "decimal" },
		{ "Name": "Charge Insurance Payments", "Aliases": [ "InsurancePayment" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Patient Payments", "Aliases": [ "PatientPayment" ], "Required": false, "DataType": "decimal" },
		{ "Name": "[Charge Total Adjustments] {TotalAdjustments}", "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Total Adjustments", "Required": false, "DataType": "decimal" },
		{ "Name": "Total Insurance Balance", "Aliases": [ "InsuranceBalance", "Total Ins Balance" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Pat Balance", "Aliases": [ "PatientBalance", "Charge Balance Due Pat" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Balance Due Pat", "KeepRaw": true, "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Balance Due Ins", "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Balance At Collections", "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Balance Due Other", "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Insurance Adjustments", "Aliases": [ "InsuranceAdjustments" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Patient Adjustments", "Aliases": [ "PatientAdjustments" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Total Payments", "Required": false, "DataType": "decimal" },
		{ "Name": "Claim Deleted?", "Required": false, "DataType": "string" },
		{ "Name": "Payment %", "Required": false, "DataType": "decimal" },
		{ "Name": "Fully Paid #", "Required": false, "DataType": "string" },
		{ "Name": "Fully Paid $", "Required": false, "DataType": "decimal" },
		{ "Name": "Adjucticated #", "Aliases": [ "Adjudicated #" ], "Required": false, "DataType": "string" },
		{ "Name": "Adjucticated $", "Aliases": [ "Adjudicated $" ], "Required": false, "DataType": "decimal" },
		{ "Name": "30 Bucket #", "Required": false, "DataType": "string" },
		{ "Name": "30 Bucket $", "Required": false, "DataType": "decimal" },
		{ "Name": "60 Bucket #", "Required": false, "DataType": "string" },
		{ "Name": "60 Bucket $", "Required": false, "DataType": "decimal" },
		{ "Name": "Claim Status", "Aliases": [ "ClaimStatus" ], "Required": true, "DataType": "string" },
		{ "Name": "Bill Type", "Required": false, "DataType": "string" },
		{ "Name": "Incorrect Ref #", "Required": false, "DataType": "string" },
		{ "Name": "Panel Names", "Required": false, "DataType": "string" }
	]
}');

INSERT @Files VALUES (28, 'LineLevel', 5, N'Added header: Charge Primary Payer Type', N'{
	"SchemaName": "CoreBio_LineLevel",
	"HeaderRow": 1,
	"//": [
		"CoreBio ''Line Level File'' sheet. Mapping per AveragesTable_AllAccounts_Field Mapping_V1.22.xlsx,",
		"LineLevelFactTable, column ''CoreBio''.",
		"V1.22: CPTModifier is ''CPTMOD'' (was ''CPT X MOD X UNITS'', a different column); ''CPT Units'' is new",
		"(CptWithUnits); ''Total Insurance Balance'' replaces ''Total Ins Balance'' (old spelling kept as an",
		"alias); ''Charge Balance Due Pat'' is new and has no SQL column yet, so it lands in AdditionalFields.",
		"PaymentPostedDate is the sheet''s ''Posted Date''. It is deliberately NOT declared here: it reaches",
		"''Payment Posted Date'' through the COMMON alias, and declaring it would make it a lab alias of the",
		"COMMON ''Denial Date'' too, so a blank Denial Date would fall back onto the posting date.",
		"Each column is a source header; where it is not already a COMMON alias, Aliases names the COMMON",
		"column it feeds - a lab-only alias group, so LineLevel.schema.json is unchanged for other labs.",
		"DenialCode is the ORIGINAL denial code here (V1.20), while the sheet''s ''Denial Code'' is the updated",
		"one. ''Denial Code'' is a COMMON DenialCode alias, so DenialCode is pinned to ''Original Denial Code''",
		"with a composite (only the referenced header is read, with no fallback), and ''Denial Code'' is",
		"kept raw as ''Updated Denial'' - it cannot keep its own name, because the bulk loader binds CSV",
		"headers by normalized name and ''Denial Code'' would bind to the DenialCode column.",
		"''Claim Level ICD'' and ''Claim Level Denial Code'' fill the COMMON columns of the same name; they are",
		"deliberately NOT declared here, because declaring them would put them ahead of ''Claim ICD List'' /",
		"''Original Denial Code'' as the source of ICDCode / DenialCode.",
		"''Facility Name'' is a COMMON ClinicName alias, so it fills ClinicName and is kept raw for Facility.",
		"''Charge Last Bill Date'' reaches ''Last Billed Date'' through the COMMON alias; it deliberately has NO",
		"alias here (the COMMON FirstBilledDate aliases include ''Last billed date'').",
		"''Total Balance'' is not read: the COMMON column is calculated (Insurance + Patient Balance).",
		"The sheet has no Claim Status; it is copied from the claim sheet (ShouldCopyClaimStatusToLineLevel).",
		"Dec 2026 layout (Sample/CoreBio_master.xlsx, sheet ''LineLevel''): ''Original Denial Code'', ''Denial Code'',",
		"''Pat Balance'' and ''Line Level Combination'' were dropped. DenialCode is now pinned to ''Line Level",
		"Denial Code'' (KeepRaw keeps it as its own column too, since a composite consumes the headers it reads);",
		"''Claim Level Denial Code'' is not",
		"a fallback, since the COMMON aliases would rank it first. PatientBalance now reads ''Charge Balance Due",
		"Pat'' (the twin of ''Charge Balance Due Ins'' -> InsuranceBalance); ''Pat Balance'' stays the anchor so an",
		"older file still loads. The dropped columns are kept as optional entries for older files.",
		"12.09.2026 layout: the payer is ''Charge Primary Payer Name'', the CPT list is ''CPTs'' and the only denial column is",
		"''Denial Code''. It is an alias of ''Line Level Denial Code'' (so no longer of ''Updated Denial''), and that group feeds",
		"DenialCode through the COMMON ''Denial Code'' alias. The ''[Line Level Denial Code] {DenialCode}'' composite was removed:",
		"a composite reads only the header it names, never its aliases, so DenialCode would have loaded blank."
	],
	"Columns": [
		{ "Name": "Charge Claim ID", "Aliases": [ "ClaimID" ], "Required": true, "DataType": "string" },
		{ "Name": "T/F", "Required": false, "DataType": "string" },
		{ "Name": "UID", "Required": false, "DataType": "string" },
		{ "Name": "Claim Reference #", "Aliases": [ "AccessionNumber" ], "Required": true, "DataType": "string" },
		{ "Name": "Panel Name", "Aliases": [ "Panelname" ], "Required": true, "DataType": "string" },
		{ "Name": "LIS Panel", "Required": false, "DataType": "string" },
		{ "Name": "Charge From Date", "Aliases": [ "DateofService" ], "Required": true, "DataType": "date" },
		{ "Name": "Charge To Date", "Required": false, "DataType": "date" },
		{ "Name": "Aging DOS", "Required": false, "DataType": "string" },
		{ "Name": "Charge Entered Date", "Aliases": [ "ChargeEnteredDate" ], "Required": false, "DataType": "date" },
		{ "Name": "Charge First Bill Date", "Aliases": [ "FirstBilledDate" ], "Required": true, "DataType": "date" },
		{ "Name": "Charge Last Bill Date", "Required": false, "DataType": "date" },
		{ "Name": "Claim Ordering Provider ID", "Required": false, "DataType": "string" },
		{ "Name": "Facility Name", "KeepRaw": true, "Required": false, "DataType": "string" },
		{ "Name": "LIS Facility Name", "Required": false, "DataType": "string" },
		{ "Name": "Referring Full Name", "Aliases": [ "ReferringProvider" ], "Required": false, "DataType": "string" },
		{ "Name": "Charge Panel Name", "Required": false, "DataType": "string" },
		{ "Name": "Charge Patient ID", "Aliases": [ "PatientID" ], "Required": false, "DataType": "string" },
		{ "Name": "Patient Full Name", "Required": false, "DataType": "string" },
		{ "Name": "Patient Birthday", "Aliases": [ "Patient DOB" ], "Required": true, "DataType": "date" },
		{ "Name": "Claim Primary Payer Name", "Aliases": [ "Charge Primary Payer Name", "PayerName_Raw" ], "Required": true, "DataType": "string" },
		{ "Name": "Claim Primary Payer Type", "Aliases": [ "Charge Primary Payer Type", "PayerType" ], "Required": false, "DataType": "string" },
		{ "Name": "Claim Primary Member ID", "Required": false, "DataType": "string" },
		{ "Name": "Charge CPT Description", "Required": false, "DataType": "string" },
		{ "Name": "Charge CPT Code", "Aliases": [ "CPTCode" ], "Required": true, "DataType": "string" },
		{ "Name": "Charge Units", "Aliases": [ "Units" ], "Required": true, "DataType": "int" },
		{ "Name": "Charge Modifier List", "Aliases": [ "Modifier" ], "Required": true, "DataType": "string" },
		{ "Name": "CPT Units", "Required": false, "DataType": "string" },
		{ "Name": "CPTMOD", "Required": false, "DataType": "string" },
		{ "Name": "Line Level Combination", "Required": false, "DataType": "string" },
		{ "Name": "Claim Level Combination", "Aliases": [ "CPTs" ], "Required": false, "DataType": "string" },
		{ "Name": "Charge Diagnosis Pointer List", "Aliases": [ "ICD Pointer" ], "Required": true, "DataType": "string" },
		{ "Name": "Claim ICD List", "Aliases": [ "ICDCode" ], "Required": true, "DataType": "string" },
		{ "Name": "Deposit Date", "Aliases": [ "CheckDate" ], "Required": false, "DataType": "date" },
		{ "Name": "Denial Date", "Required": false, "DataType": "date" },
		{ "Name": "Original Denial Code", "Required": false, "DataType": "string" },
		{ "Name": "Updated Denial", "KeepRaw": true, "Required": false, "DataType": "string" },
		{ "Name": "Line Level Denial Code", "Aliases": [ "Denial Code" ], "KeepRaw": true, "Required": true, "DataType": "string" },
		{ "Name": "Charge Amount", "Aliases": [ "ChargeAmount" ], "Required": true, "DataType": "decimal" },
		{ "Name": "Charge Insurance Payments", "Aliases": [ "InsurancePayment" ], "Required": true, "DataType": "decimal" },
		{ "Name": "Charge Patient Payments", "Aliases": [ "PatientPayment" ], "Required": true, "DataType": "decimal" },
		{ "Name": "Charge Total Adjustments", "Required": false, "DataType": "decimal" },
		{ "Name": "Total Insurance Balance", "Aliases": [ "Total Ins Balance" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Pat Balance", "Aliases": [ "PatientBalance", "Charge Balance Due Pat" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Balance Due Pat", "KeepRaw": true, "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Balance Due Ins", "Aliases": [ "InsuranceBalance" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Balance At Collections", "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Balance Due Other", "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Insurance Adjustments", "Aliases": [ "InsuranceAdjustments" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Patient Adjustments", "Aliases": [ "PatientAdjustments" ], "Required": false, "DataType": "decimal" },
		{ "Name": "Charge Total Payments", "Required": false, "DataType": "decimal" },
		{ "Name": "Claim Deleted?", "Required": false, "DataType": "string" },
		{ "Name": "Payment %", "Required": false, "DataType": "decimal" }
	]
}');

DECLARE @By NVARCHAR(200) = N'SYSTEM_MIGRATION', @Now DATETIME2(3) = SYSUTCDATETIME();
DECLARE @New TABLE (VersionId INT, LabId INT, SchemaType VARCHAR(20));
DECLARE @Todo TABLE (LabId INT, SchemaType VARCHAR(20), BaseVersionId INT, Reason NVARCHAR(1000), MappingJson NVARCHAR(MAX));

BEGIN TRANSACTION;

INSERT @Todo
SELECT f.LabId, f.SchemaType, v.VersionId, f.Reason, f.MappingJson
FROM   @Files f
JOIN   dbo.LabMappingSchema m WITH (UPDLOCK, HOLDLOCK) ON m.LabId = f.LabId AND m.SchemaType = f.SchemaType
JOIN   dbo.LabMappingSchemaVersion v ON v.VersionId = m.ActiveVersionId AND v.VersionNo = f.ExpectedVersionNo;

UPDATE v SET Status = 'Archived'
FROM   dbo.LabMappingSchemaVersion v JOIN @Todo t ON t.BaseVersionId = v.VersionId;

INSERT dbo.LabMappingSchemaVersion (LabId, SchemaType, VersionNo, BaseVersionId, MappingJson, Status, ChangeReason, CreatedBy, CreatedOn, ApprovedBy, ApprovedOn)
OUTPUT inserted.VersionId, inserted.LabId, inserted.SchemaType INTO @New
SELECT t.LabId, t.SchemaType,
       (SELECT MAX(x.VersionNo) + 1 FROM dbo.LabMappingSchemaVersion x WHERE x.LabId = t.LabId AND x.SchemaType = t.SchemaType),
       t.BaseVersionId, t.MappingJson, 'Active', t.Reason, @By, @Now, @By, @Now
FROM   @Todo t;

UPDATE m SET ActiveVersionId = n.VersionId, ModifiedBy = @By, ModifiedOn = @Now
FROM   dbo.LabMappingSchema m JOIN @New n ON n.LabId = m.LabId AND n.SchemaType = m.SchemaType;

INSERT dbo.LabMappingAuditLog (VersionId, LabId, SchemaType, Action, ChangedBy, ChangedOn)
SELECT VersionId, LabId, SchemaType, 'Activated', @By, @Now FROM @New;

COMMIT TRANSACTION;

SELECT f.LabId, f.SchemaType, v.VersionNo AS ActiveVersionNo,
       CASE WHEN n.VersionId IS NULL THEN 'SKIPPED - Active version is not ' + CAST(f.ExpectedVersionNo AS VARCHAR(10)) ELSE 'SAVED' END AS Result
FROM   @Files f
LEFT JOIN @New n ON n.LabId = f.LabId AND n.SchemaType = f.SchemaType
LEFT JOIN dbo.LabMappingSchema m ON m.LabId = f.LabId AND m.SchemaType = f.SchemaType
LEFT JOIN dbo.LabMappingSchemaVersion v ON v.VersionId = m.ActiveVersionId
ORDER  BY f.LabId, f.SchemaType;
GO