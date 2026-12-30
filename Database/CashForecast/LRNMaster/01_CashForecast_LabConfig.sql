-- Cash Forecast & Performance - LRNMaster 01: per-lab configuration tables.
-- Run on: LRNMaster. Order: 01 -> 02 -> 03 -> 04 (05 once the admin screen is deployed), then the lab's setup folder.
-- docs/Forecasting_Summary/Cash_Forecast_Design.md §6, Cash_Forecast_Plan.md Part 6.
--
-- dbo.CashForecastLabConfig         one row per lab (LabName = the dashboard's lab config key, e.g. PNC).
--                                   ConfigJson follows the reference engine's client_config schema (client,
--                                   as_of, status_map, work_status_map, payer_type_map, payer_alias, params)
--                                   plus the LRN keys: test_category_map, denial_code_work_status,
--                                   expected_amount_method, lookback_weeks, lookback_date, min_payments,
--                                   write_off_statuses.
-- dbo.CashForecastLabConfigHistory  every save, with the JSON as it was saved (audit + undo).
--
-- Version is bumped on each save; the dashboard saves with "WHERE Version = <the one it read>" so two
-- people editing the same lab cannot overwrite each other silently.
--
-- No lab is seeded here: each lab's first config comes from its own folder (Database/CashForecast/<Lab>/).
-- The page itself is also gated by EnableCashForecast in the lab's JSON config file (LabConfigFolder);
-- IsEnabled here only says the mapping is ready to be used.
--
-- Idempotent: safe to run more than once.
USE LRNMaster;
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

IF OBJECT_ID(N'dbo.CashForecastLabConfig', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashForecastLabConfig
    (
        LabName     NVARCHAR(100)  NOT NULL,
        ConfigJson  NVARCHAR(MAX)  NOT NULL,
        IsEnabled   BIT            NOT NULL CONSTRAINT DF_CashForecastLabConfig_IsEnabled DEFAULT (0),
        Version     INT            NOT NULL CONSTRAINT DF_CashForecastLabConfig_Version   DEFAULT (1),
        CreatedOn   DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastLabConfig_CreatedOn DEFAULT (SYSUTCDATETIME()),
        CreatedBy   NVARCHAR(256)  NULL,
        UpdatedOn   DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastLabConfig_UpdatedOn DEFAULT (SYSUTCDATETIME()),
        UpdatedBy   NVARCHAR(256)  NULL,
        CONSTRAINT PK_CashForecastLabConfig PRIMARY KEY CLUSTERED (LabName),
        CONSTRAINT CK_CashForecastLabConfig_Json    CHECK (ISJSON(ConfigJson) = 1),
        CONSTRAINT CK_CashForecastLabConfig_Version CHECK (Version >= 1)
    );
    PRINT 'Created dbo.CashForecastLabConfig.';
END
GO

IF OBJECT_ID(N'dbo.CashForecastLabConfigHistory', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CashForecastLabConfigHistory
    (
        HistoryId   BIGINT         IDENTITY(1,1) NOT NULL,
        LabName     NVARCHAR(100)  NOT NULL,
        Version     INT            NOT NULL,
        Action      VARCHAR(10)    NOT NULL,          -- CREATE / UPDATE
        ConfigJson  NVARCHAR(MAX)  NOT NULL,
        IsEnabled   BIT            NOT NULL,
        ChangedOn   DATETIME2(0)   NOT NULL CONSTRAINT DF_CashForecastLabConfigHistory_ChangedOn DEFAULT (SYSUTCDATETIME()),
        ChangedBy   NVARCHAR(256)  NULL,
        CONSTRAINT PK_CashForecastLabConfigHistory PRIMARY KEY CLUSTERED (HistoryId),
        CONSTRAINT CK_CashForecastLabConfigHistory_Action CHECK (Action IN ('CREATE', 'UPDATE'))
    );
    CREATE UNIQUE INDEX UX_CashForecastLabConfigHistory_LabVersion
        ON dbo.CashForecastLabConfigHistory (LabName, Version);
    PRINT 'Created dbo.CashForecastLabConfigHistory.';
END
GO

/* ----------------------------------------------------------------- Verify */
SELECT LabName, IsEnabled, Version, UpdatedOn, UpdatedBy, LEN(ConfigJson) AS JsonLength
FROM dbo.CashForecastLabConfig
ORDER BY LabName;
GO
