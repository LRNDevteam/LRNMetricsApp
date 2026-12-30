-- Cash Forecast & Performance - PNC initial setup 01: the lab's configuration.
-- Run on: LRNMaster, after Database/CashForecast/LRNMaster/01..04. Then run
-- Database/CashForecast/LabDatabase/01_CashForecast_LabDb_ReadinessCheck.sql on the PNC database (read-only).
--
-- Matches the PNC reporting team's forecast (docs/Forecasting_Summary/PNC_Forecasting, 12/17/2026 workbook and the
-- 12/23/2026 claim and line files). Run on their seed files with as-of 12/17/2026 the engine gives their figures:
-- 13-week total $1,262,989.76, and the same expected amount, payer group, class, yield and weekly cash per claim.
--   expected payment  group_panel_mode: per forecast payer group + panel + CPT, the most frequent line payment on
--                     lines paid in the last 9 months by date of service (check date on or before the as-of date);
--                     tie = the higher amount; no payment = 0. A payer with 200+ history claims is its own group
--                     (counted before the expected-amount test: params.group_count = history), the rest share
--                     "All other paying payers".
--   test category     the panel (test_category_from_panel): yield and new-test run-rate by payer group + panel.
--   write-offs        any WriteOffReason (write_off_by_reason). The claim keeps its expected amount and stays in the
--                     payment history; while unpaid it is "Excluded: written off".
--   not credentialed  Carelon Behavioral Health: unpaid claims excluded, out of the history, new tests at $0.
--   work status       from the billing Status column (work_status_rules, first match wins): Hold -> on hold;
--                     Paid* (nothing posted) -> paid not posted (0%); Denied*, Rejected, ClaimStatus Fully /
--                     Partially Denied, Draft*, *Missing Info* -> worked at 50% (denial_working_share); else 100%.
--                     The AR Workbench queues are not used, as in the reporting team's model.
--   status_map        Fully Adjusted -> ADJUSTED, Pat Responsibility / Patient Payment -> PATIENT_RESP, the rest OPEN.
--                     Any claim with an insurance payment is finished (the mapper marks it PAID).
--   payer_type_map    by payer name: Self Pay and Missing Info -> self_pay, CLIENT BILL -> client_bill; every
--                     PayerType value -> insurance (the reporting team does not use the Payer Type column).
--
-- IsEnabled = 0: full admins can open the page for PNC to check it (Master Values > Cash Forecast Mapping, then
-- Analytics > Cash Forecast); switch "mapping ready" on there once checked. The menu shows the page to other
-- users only when PNC's lab config file also has "EnableCashForecast": true.
--
-- Insert only, except one case: a PNC config created by the earlier version of this script (payer_group_mode,
-- never saved by a person: UpdatedBy = 'system') is upgraded to this one as a new version, with a history row.
-- A config edited on the mapping screen is left as it is.
USE LRNMaster;
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.CashForecastLabConfig', N'U') IS NULL
    THROW 50001, 'dbo.CashForecastLabConfig is missing: run Database/CashForecast/LRNMaster/01_CashForecast_LabConfig.sql first.', 1;
GO

DECLARE @json NVARCHAR(MAX) = N'{
  "client": "PNC",
  "as_of": "",
  "status_map": {
    "Fully Paid": "OPEN",
    "Partially Paid": "OPEN",
    "Fully Adjusted": "ADJUSTED",
    "Partially Adjusted": "OPEN",
    "No Response": "OPEN",
    "Fully Denied": "OPEN",
    "Partially Denied": "OPEN",
    "Unbilled": "OPEN",
    "Pat Responsibility": "PATIENT_RESP",
    "Patient Payment": "PATIENT_RESP"
  },
  "work_status_map": {},
  "payer_type_map": {
    "Commercial": "insurance",
    "Medicaid": "insurance",
    "Medicare FFS": "insurance",
    "Medicare Advantage": "insurance",
    "Blue Cross Blue Shield": "insurance",
    "Tricare": "insurance",
    "VA / CHAMPVA": "insurance",
    "Workers Comp": "insurance",
    "Other": "insurance",
    "Self-Pay": "insurance",
    "Self Pay": "self_pay",
    "Missing Info": "self_pay",
    "CLIENT BILL": "client_bill"
  },
  "payer_alias": {},
  "params": {
    "group_count": "history"
  },
  "test_category_map": {},
  "denial_code_work_status": {},
  "expected_amount_method": "group_panel_mode",
  "lookback_months": 9,
  "write_off_by_reason": true,
  "not_credentialed_payers": [
    "Carelon Behavioral Health"
  ],
  "test_category_from_panel": true,
  "work_status_rules": [
    { "field": "status", "match": "contains", "value": "Hold", "work_status": "ON_HOLD" },
    { "field": "status", "match": "starts_with", "value": "Paid", "work_status": "PAID_NOT_POSTED" },
    { "field": "status", "match": "starts_with", "value": "Denied", "work_status": "DENIAL_WORKING" },
    { "field": "status", "match": "equals", "value": "Rejected", "work_status": "DENIAL_WORKING" },
    { "field": "claim_status", "match": "equals", "value": "Fully Denied", "work_status": "DENIAL_WORKING" },
    { "field": "claim_status", "match": "equals", "value": "Partially Denied", "work_status": "DENIAL_WORKING" },
    { "field": "status", "match": "starts_with", "value": "Draft", "work_status": "DENIAL_WORKING" },
    { "field": "status", "match": "contains", "value": "Missing Info", "work_status": "DENIAL_WORKING" }
  ]
}';
-- The engine tests parse and validate this JSON too (PncSetupConfigTests).
IF ISJSON(@json) <> 1 THROW 50002, 'The PNC config JSON is not valid.', 1;

DECLARE @version INT, @method NVARCHAR(50), @by NVARCHAR(128), @enabled BIT;
SELECT @version = Version, @method = JSON_VALUE(ConfigJson, '$.expected_amount_method'), @by = UpdatedBy, @enabled = IsEnabled
FROM dbo.CashForecastLabConfig WHERE LabName = N'PNC';

IF @version IS NULL
BEGIN
    BEGIN TRANSACTION;
    INSERT INTO dbo.CashForecastLabConfig (LabName, ConfigJson, IsEnabled, Version, CreatedBy, UpdatedBy)
    VALUES (N'PNC', @json, 0, 1, N'system', N'system');

    INSERT INTO dbo.CashForecastLabConfigHistory (LabName, Version, Action, ConfigJson, IsEnabled, ChangedBy)
    VALUES (N'PNC', 1, 'CREATE', @json, 0, N'system');
    COMMIT TRANSACTION;

    PRINT 'Created the PNC Cash Forecast config (version 1, mapping not yet marked ready).';
END
ELSE IF @method = N'payer_group_mode' AND @by = N'system'
BEGIN
    BEGIN TRANSACTION;
    UPDATE dbo.CashForecastLabConfig
    SET    ConfigJson = @json, Version = @version + 1, UpdatedBy = N'system', UpdatedOn = SYSUTCDATETIME()
    WHERE  LabName = N'PNC' AND Version = @version;

    INSERT INTO dbo.CashForecastLabConfigHistory (LabName, Version, Action, ConfigJson, IsEnabled, ChangedBy)
    VALUES (N'PNC', @version + 1, 'UPDATE', @json, @enabled, N'system');
    COMMIT TRANSACTION;

    PRINT CONCAT('Upgraded the PNC Cash Forecast config from the earlier seed to the reporting team''s method (version ', @version + 1, ').');
END
ELSE
    PRINT 'PNC already has a Cash Forecast config (edited, or already on this version): left unchanged.';
GO

/* ----------------------------------------------------------------- Verify */
SELECT LabName, IsEnabled, Version, UpdatedOn, UpdatedBy,
       JSON_VALUE(ConfigJson, '$.expected_amount_method') AS ExpectedAmountMethod,
       JSON_VALUE(ConfigJson, '$.lookback_months')        AS LookbackMonths,
       JSON_VALUE(ConfigJson, '$.params.group_count')     AS GroupCount,
       JSON_VALUE(ConfigJson, '$.write_off_by_reason')    AS WriteOffByReason,
       JSON_QUERY(ConfigJson, '$.not_credentialed_payers') AS NotCredentialedPayers
FROM dbo.CashForecastLabConfig
WHERE LabName = N'PNC';
GO
