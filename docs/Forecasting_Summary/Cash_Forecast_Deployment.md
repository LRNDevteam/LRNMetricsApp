# Cash Forecast & Performance: deployment checklist

Plan: [Cash_Forecast_Plan.md](Cash_Forecast_Plan.md). This covers what is built so far: Parts 1–9 (the engine,
the per-lab config store, the lab data reader, the mapping screen and the forecast JSON API), Parts 10–11 (the
forecast page's Forecast and Performance tabs), Part 12 (downloads, menu row, access) and Part 13 (the weekly
workbook LRN.SnapshotGenerator stores per lab). The mapping screen is under **Master Values > Cash Forecast
Mapping** (full admins only). The forecast page is **Analytics > Cash Forecast** (`/CashForecast`); it shows
nothing to users until a lab is switched on (section 5). The weekly workbook is off until section 6.

## 1. What ships

| Piece | Where | Effect once deployed |
| --- | --- | --- |
| `LRN.CashForecast.dll` (engine) | Inside the LRN Metrics web app (project reference) | None until a page calls it |
| `Database\CashForecast\LRNMaster\01..05` | LRNMaster | Config tables, payer groups (shared by all labs), menu rows, report type. No lab is seeded here |
| `Database\CashForecast\PNC\01_LRNMaster_PNC_CashForecastConfig.sql` | LRNMaster | PNC's first config (pilot lab), not yet marked ready |
| `Database\CashForecast\LabDatabase\01_CashForecast_LabDb_ReadinessCheck.sql` | Each lab database | Read-only: shows whether the columns the forecast reads are there. Changes nothing |
| `ICashForecastConfigRepository`, `ICashForecastSourceRepository` | LRN Metrics web app (DI registrations) | None until a page calls them |
| `EnableCashForecast` lab flag | `LabCsvConfig` | Defaults to false; the mapping screen only displays it |
| Cash Forecast Mapping screen | `CashForecastConfigController`, `Views/CashForecastConfig`, `wwwroot/js/cash-forecast-config.js` | New admin screen under Master Values |
| Menu row | `LRNMaster\03_CashForecast_Menus.sql` (MenuItems, under Master Values) | Menu shows the screen to admins after the menu cache refreshes (up to 30 min, or recycle) |
| Forecast API | `CashForecastController` (POST `/CashForecast/Run`, `/Backtest`, `/Performance`, `/Drill`), `CashForecastService` | Signed-in users only, anti-forgery token required. Refuses a lab the user is not assigned (full admins: every lab but unassigned demo labs), and a lab unless `EnableCashForecast` is on and its mapping is marked ready (full admins can preview) |
| Forecast page | `/CashForecast` (`Views/CashForecast/Index.cshtml`, `wwwroot/css/cash-forecast.css`, `wwwroot/js/cash-forecast.js`, `cash-forecast-performance.js`, `cash-forecast-sheets.js`) | Shows the lab chosen in the lab menu at the top (no lab picker on the page). A lab not switched on shows a message listing the user's labs that are; admins can open any lab, with a "Preview" badge |
| Downloads | **Download Excel** button on the page: GET `/CashForecast/ExportExcel` (`Services/CashForecast/CashForecastExport.cs`). `/WeeklyCsv`, `/PerformanceCsv`, `/ClaimDetailCsv` still answer but the page no longer offers them | Same lab access as the API. The workbook has every tab of the page: Summary, Weekly, By insurer group, Open claims, Insurers that do not pay, Payment patterns, Back-test (two dates), Not yet billed, Weekly rates, Payment chance, Not credentialed, Monthly trend, Assumptions, How it works, Performance, plus **Claim detail** for users allowed claim-level data |
| AI key insights (optional) | POST `/CashForecast/AiInsights` (`Services/CashForecast/CashForecastAi.cs`, `wwwroot/js/cash-forecast-ai.js`, project reference to `LRN.Foundry.Shared`); settings `CashForecast:Ai:Enabled` (false) and the `Foundry` section in `appsettings.json` | Off: no boxes, no calls. On: a "Key insights (AI)" box at the top of every tab, written when the tab is opened from that tab's aggregates (no claim IDs or rows), with a loading state and a Hide / Show toggle remembered in the browser. Needs the key (section 4) |
| Claim-level role gate | Setting `CashForecast:ClaimExportRoles` (optional) | Full admins always may download claim detail; add role names here to allow others. Not set = full admins only |
| View-only roles | `ViewOnlyRoleFilter` default allow list | The seven read-only forecast POSTs are allowed for view-only roles (Lab User). If the server sets `ViewOnly:AllowedPosts`, that list replaces the defaults: add `cashforecast/run`, `cashforecast/backtest`, `cashforecast/performance`, `cashforecast/drill`, `cashforecast/sheets`, `cashforecast/claimrows`, `cashforecast/aiinsights` to it |
| Forecast menu row | `Database\CashForecast\LRNMaster\03_CashForecast_Menus.sql` (Analytics > Cash Forecast) | Shown only while the active lab has `EnableCashForecast` (both the database menu and the fallback navbar) |
| Report Board entry | `ReportCatalog` ("Cash Forecast", flag `EnableCashForecast`) | None until the report tracker returns a "Cash Forecast" column (section 6) |
| Stored weekly workbooks on the page | GET `/CashForecast/WeeklyWorkbooks`, `/WeeklyWorkbook` (`Services/CashForecast/CashForecastWeeklyWorkbooks.cs`, read-only on LRNMaster's snapshot index and the snapshot container) | The **Download** menu lists the lab's last 8 stored workbooks once there are any. Same lab access as the page. Uses the snapshot reader the site already has (`MasterDataSnapshot` settings) |
| Weekly workbook job | LRN.SnapshotGenerator: `CashForecast/` worker, section `CashForecastWeekly` (off), command `--cashforecast-once` | Off until section 6. Then, once per weekly load of each switched-on lab, it stores the page's workbook without claim detail in that week's snapshot run and writes "Cash Forecast" to the report tracker |
| Forecasting Summary retirement | `LabCsvConfig.ForecastingSummaryRetired` (no new setting) | None until a lab has `EnableForcast` false and `EnableCashForecast` true (section 7). Check before deploying: a lab already set that way shows only Cash Forecast |
| Report type row | `Database\CashForecast\LRNMaster\04_CashForecast_ReportType.sql` (LRNMaster `dbo.ReportTypeMaster`) | The Report Board gets a "Cash Forecast" column; the tracker accepts the job's status |

## 2. Before you start

- [ ] Commit the module files. Leave out:
  - `docs/Forecasting_Summary/Cash_Forecast_Developer_Package/__pycache__/` (a Python cache file)
  - the unrelated uncommitted changes elsewhere in the repo
- [ ] Commit the developer package itself (`Cash_Forecast_Developer_Package/*.csv, *.json`).
      `tests/LRN.CashForecast.Tests` links the golden files from there, so the tests do not build without it.
      The walkthrough `.mp4` (41 MB) is optional; leave it out if the repo should stay small.
- [ ] `dotnet test tests/LRN.CashForecast.Tests`: all tests pass (250 at the time of writing).
- [ ] LRNMaster compatibility level is 130 or higher (the scripts use `ISJSON` and `OPENJSON`):
      `SELECT compatibility_level FROM sys.databases WHERE name = 'LRNMaster';`

## 3. Database, first

All scripts are in `Database\CashForecast\`, split by where they run. Each is safe to run more than once.

```
Database\CashForecast\
  LRNMaster\      shared by every lab: run on LRNMaster, in order
    01_CashForecast_LabConfig.sql      config tables (no lab seeded)
    02_CashForecast_PayerGroups.sql    payer groups, rules, auto-assign procedure, groups the Lab Insurance Master payers
    03_CashForecast_Menus.sql          Analytics > Cash Forecast, Master Values > Cash Forecast Mapping
    04_CashForecast_ReportType.sql     "Cash Forecast" report type (Report Board, weekly workbook tracker)
    05_CashForecast_AdminMenu.sql      Admin > Forecasting Summary: ONLY once the admin screen is deployed
  LabDatabase\    run on a lab's own database, connected to it
    01_CashForecast_LabDb_ReadinessCheck.sql   read-only check; changes nothing
  PNC\            the pilot lab's initial setup
    01_LRNMaster_PNC_CashForecastConfig.sql    run on LRNMaster
```

LRNMaster (compatibility level 130 or higher; it is 160):

- [ ] `01_CashForecast_LabConfig.sql`. Expect `Created dbo.CashForecastLabConfig.` and `Created dbo.CashForecastLabConfigHistory.`
      (nothing on a re-run), then an empty result (no lab yet).
- [ ] `02_CashForecast_PayerGroups.sql`. Expect `Payer groups added: 17`, `Payer group rules added: 145` and
      `Payers grouped from the Lab Insurance Master: 4272` (about that: one per distinct payer name, from today's
      table), then payers per group. On a re-run all three are 0, and nothing an admin changed is touched.
- [ ] `03_CashForecast_Menus.sql`. Expect `Cash Forecast added under Analytics (MenuItemId n).` and
      `Cash Forecast Mapping added under Master Values (MenuItemId n).`, then the rows and the roles that can see the
      page: the roles that already have Forecasting Summary, plus Admin, Super Admin and LRN Admin. The forecast page
      appears in the menu only for a lab with `EnableCashForecast` (section 5), so running it now is safe. Change the
      roles afterwards in Admin > Role Menu Mapping if needed; a re-run does not undo that.
- [ ] `04_CashForecast_ReportType.sql`. Expect `1 report type(s) inserted` (0 on a re-run).
- [ ] `05_CashForecast_AdminMenu.sql` (Admin > Forecasting Summary): run it **after** the web app build of section 4 is
      deployed (the build of 2026-12-31 or later has the screen). Before that the menu row opens a 404. If it was run
      early, hide the row until then: `UPDATE dbo.MenuItems SET IsDeleted = 1 WHERE ControllerName = N'CashForecastAdmin';`
      (running 05 again shows it again, with the same roles). Then check the screen as an admin:
  1. **Calculation settings**: pick PNC; the method is the reporting team's, 9 months, any write-off reason. Press
     **List the lab's status values** to see the Status values; save only if something should change (a new config version).
  2. **Payer grouping**: about 4,272 payers are grouped. Search "BCBS" (Blue Cross / Anthem payers too) and "Aetna".
     Pick PNC under **Group a lab's new payers** to group PNC's payers not in the Lab Insurance Master (they are marked
     new until confirmed; PNC's forecast does not use the shared groups, so this changes no PNC number).
  3. As a Lab Admin or Lab User, `/lrnAnalytics/CashForecastAdmin` is refused.

PNC:

- [ ] On LRNMaster: `PNC\01_LRNMaster_PNC_CashForecastConfig.sql`. Expect `Created the PNC Cash Forecast config (version 1,
      mapping not yet marked ready).`, then the row: `group_panel_mode`, 9 months, `group_count` = `history`,
      write-off by reason, Carelon Behavioral Health not credentialed. This is the reporting team's method
      (`docs/Forecasting_Summary/PNC_Forecasting`): on their 12/23/2026 seed files, as of 12/17/2026, the engine gives
      their 13-week total of $1,262,989.76 and the same amount, group, class, yield and cash for every claim.
      If the earlier version of the script was already run (`payer_group_mode`, never saved on the mapping screen),
      it prints `Upgraded the PNC Cash Forecast config ... (version 2).` A re-run prints `PNC already has a Cash
      Forecast config (edited, or already on this version): left unchanged.`
- [ ] On the PNC database: `LabDatabase\01_CashForecast_LabDb_ReadinessCheck.sql`. Expect `READY`. PanelType shows as
      MISSING (optional: PNC has none; its config uses the panel as the test category). PNC's work status comes
      from the billing Status column (`work_status_rules`), so its AR Workbench queues are listed but not used.

Permissions: the login in the web app's `DefaultConnection` needs SELECT, INSERT and UPDATE on the new tables, and
EXECUTE on `dbo.usp_CashForecastPayerGroup_AutoAssign`. No action is needed for the tables if it is already
`db_datareader` + `db_datawriter` on LRNMaster; EXECUTE still has to be granted unless it is `db_owner`:
```sql
GRANT SELECT, INSERT, UPDATE ON dbo.CashForecastLabConfig         TO [<web app login>];
GRANT SELECT, INSERT         ON dbo.CashForecastLabConfigHistory  TO [<web app login>];
GRANT SELECT, INSERT, UPDATE ON dbo.CashForecastPayerGroup        TO [<web app login>];
GRANT SELECT                 ON dbo.CashForecastPayerGroupRule    TO [<web app login>];
GRANT SELECT, INSERT, UPDATE ON dbo.CashForecastPayerGroupMember  TO [<web app login>];
GRANT SELECT, INSERT         ON dbo.CashForecastPayerGroupAudit   TO [<web app login>];
GRANT EXECUTE ON dbo.usp_CashForecastPayerGroup_AutoAssign        TO [<web app login>];
```
The Master File Processor's login needs the same EXECUTE once its new-payer hook ships.

No lab database changes. The reader only runs SELECTs on `dbo.ClaimLevelData`, `dbo.LineLevelData` and
`dbo.ARWB_Claim`, which the lab connection string can already read. Columns a lab does not have (PNC: PanelType)
are read as blank.

## 4. Web app (LRN Metrics)

- [ ] Publish:
      ```powershell
      dotnet publish LabMetricsDashboard\LabMetricsDashboard.csproj -c Release -o "C:\LRN-Files\Deployments\DotNet\Release Patch\<date>\ToServer\LRNMetrics"
      ```
      The output must contain `LRN.CashForecast.dll`. It must not contain `appsettings.Local.json`.
- [ ] On the web server (site folder `...\Production_LRNAnalysitcs\LRNMetrics`, URL /lrnAnalytics):
  1. Put `app_offline.htm` in the site folder, or stop the app pool.
  2. Back up the site folder.
  3. Copy the output over it, keeping server-only files (`appsettings.Production.json`, `web.config` edits, `Logs\`).
  4. Remove `app_offline.htm`, or start the app pool.
- [ ] No new secrets. One optional setting, in `appsettings.Production.json`, only if roles other than full admins
      should download claim-level detail (role names are matched ignoring case and spaces):
      ```json
      "CashForecast": { "ClaimExportRoles": [ "Lab Admin" ] }
      ```
- [ ] If `appsettings.Production.json` sets `ViewOnly:AllowedPosts`, add the seven `cashforecast/...` entries listed
      in section 1 to it, or Lab Users get "view-only access" errors on the forecast page.
- [ ] Optional, the AI key insights: in `appsettings.Production.json` set `"CashForecast": { "Ai": { "Enabled": true } }`
      (merge with `ClaimExportRoles` if that is set), and make the Foundry key available to the site: Key Vault secret
      `lrn-foundry-api-key` in the vault named by the site's `KeyVault:Uri` (the site's app identity needs Get on secrets),
      or the `FOUNDRY_API_KEY` environment variable on the app pool. Leave it off and the page works without the insight boxes.
- [ ] Check: sign in and open two or three existing pages (Home, Collection Summary, Forecasting Summary).
      They behave exactly as before. The app log shows no startup error.
- [ ] Check the new screen: as an admin open Master Values > Cash Forecast Mapping, pick PNC,
      press **Check lab data**.
  - The first read can take a minute on a large lab. It reads ClaimLevelData, LineLevelData and ARWB_Claim
    once and keeps the rows in the web server's memory for 30 minutes, so watch the app pool's memory the
    first time.
  - If IIS cuts the request off, raise `requestTimeout` on the ASP.NET Core module for the site.
  - Once the forecast API is in use (Part 10), each lab also keeps its standardised claims and recent
    forecast runs in memory, for 30 minutes after their last use.
- [ ] Check PNC's mapping (its config came from section 3: the reporting team's rules):
  1. The unmapped count is 0. If the data has new ClaimStatus or PayerType values, map them; new billing Status
     values need no mapping (the rules match "Hold", "Paid…", "Denied…", "Draft…", "Missing Info").
  2. The data checks list 20 payers with their own group, the Carelon claims as not credentialed, and the
     written-off claims by reason.
  3. Compare the test forecast with the reporting team's latest workbook for the same as-of date, and check the
     payers listed as not paying with the billing team.
  4. Tick **Mapping ready** and **Save**.
- [ ] Check the forecast page as an admin: pick PNC in the lab menu at the top and open `/lrnAnalytics/CashForecast`.
      The page header shows PNC; switching the lab menu to a lab without Cash Forecast shows the "not switched on" message.
  1. The cards and weekly table load; the "Recent tests not yet billed" and Total rows of the insurer group table match the 13-week total.
  2. Back-test from two past dates at least 13 weeks before the data date (the default, as-of − 91 days, is one).
     Both should show **within ±10%** (Part 10's acceptance). Record the dates and differences in the plan.
  3. Open the Performance tab. The 13-week forecast card equals the Forecast tab's total for every view and
     breakdown, and clicking a row opens its detail.
  4. Amounts show in full ($1,264,207, not $1.26M). The Carelon note and the two back-tests appear on the Forecast tab.
     Open each new tab: Not yet billed, Rates & payment chance, Claim detail (admins / claim-export roles only),
     Not credentialed (PNC only), Monthly trend, Assumptions & how it works. Under How it works, every check shows Match.
     On Rates & payment chance the columns line up, the payer group column stays put when scrolling sideways.
  5. **Download Excel** opens in Excel with every sheet listed in section 1, including Claim detail
     (you are an admin). Its Weekly total equals the page's 13-week total; How it works shows Match four times.
  6. On the first load a grey skeleton shows until the cards appear; moving a what-if slider shows "Recalculating the
     forecast…" at the top until the numbers update.
  7. If the AI key insights are on: each tab opens with a **Key insights (AI)** box that shows a loading state, then a
     headline and 3 to 5 insights within a minute (the Forecast tab's quotes the page's 13-week total and a confidence).
     **Hide** collapses the box on every tab and stays hidden after a reload; **Show** brings it back.

## 5. Switch the page on for the pilot lab

Do this once the checks in section 4 pass and billing agrees with the numbers.

- [ ] Add `"EnableCashForecast": true` to PNC's lab config file in the server's LabConfigFolder.
- The menu row is already there (`03_CashForecast_Menus.sql`, section 3); the flag above is what shows it.
- [ ] Recycle the app pool, so the lab flag is read and the menu cache (30 minutes) is refreshed.
- [ ] Check as a non-admin user assigned PNC (for example a Lab User):
  1. With PNC picked, Analytics shows **Cash Forecast**; with another lab picked it does not.
  2. The page shows PNC (from the lab menu at the top), and the forecast, back-test and Performance tab work.
  3. **Download Excel** gives the workbook without a Claim detail sheet, and there is no Claim detail tab, unless
     their role is in `CashForecast:ClaimExportRoles`.

## 6. Weekly workbook (LRN.SnapshotGenerator)

Do this once the pilot lab is switched on (section 5). This job runs in LRN.SnapshotGenerator, not the
ReportWorker the plan first named: the ReportWorker has no schedule, keeps files 7 days and has no LRNMaster
connection. The SnapshotGenerator already builds the weekly Revenue Analysis page the same way.

- The report type row is already there (`04_CashForecast_ReportType.sql`, section 3).
- [ ] Permissions: the service's `DefaultConnection` login needs SELECT on `dbo.CashForecastLabConfig` and
      `dbo.FeeSchedule` (no action if it is `db_datareader` on LRNMaster). The lab databases are read with the
      connection strings the service already uses.
- [ ] PNC is **not** in the service's `ReportWorker:Labs` (the shipped appsettings.json lists PCRLabsofAmerica) and has no
      `Labs\PNC.json`. Add both on the server first: that list also drives the service's other weekly builds for the lab,
      and the lab file holds its connection details, so this is a deliberate step, not part of these scripts. The lab's `"EnableCashForecast": true` from section 5 is read
      from the same LabConfigFolder.
- [ ] Publish and deploy the service:
      ```powershell
      dotnet publish LRN.SnapshotGenerator\LRN.SnapshotGenerator.csproj -c Release -o "<release folder>\LRN.SnapshotGenerator"
      ```
      1. `Stop-Service "LRN - Snapshot Generator"`
      2. Back up the service folder.
      3. Copy the output over it, keeping the server's own `appsettings.json` edits and `Labs\*.json`.
      4. In the service folder's `appsettings.json`, add the `CashForecastWeekly` section from the shipped file if it is
         not there, and leave `"Enabled": false` for now.
- [ ] Try one pass by hand, in the service folder:
      ```powershell
      .\LRN.SnapshotGenerator.exe --cashforecast-once | Out-String
      ```
      Expect one line per switched-on lab. For example: `PNC: Built: run R… (week) - As of …: $… expected over 13
      weeks from … claims (mapping vN). Back-test from …: $… forecast vs $… paid.`
      - `Waiting: run … is not in the snapshot index yet`: the master file processor has not finished that week's
        snapshot; try after it has.
      - `Skipped: the mapping is not marked ready`: tick **Mapping ready** on the mapping screen.
      - Running it again prints `AlreadyBuilt`.
- [ ] Check the result:
  1. The Report Board shows a **Cash Forecast** column with Success for the pilot lab's run.
  2. On the Cash Forecast page, **Download** lists the week under "Stored weekly workbooks". It opens in Excel with
     8 sheets and **no Claim detail**. Its total equals the page's 13-week total at the same as-of, when no
     what-ifs are set.
- [ ] Switch it on: set `"CashForecastWeekly": { "Enabled": true }` and `Start-Service "LRN - Snapshot Generator"`.
      The log (`Logs\snapshotgenerator-<date>.log`) shows `Cash Forecast weekly build: checking the enabled labs
      every 30 minute(s).` about two minutes after start, then one line per poll.
- [ ] After the next weekly load, check that the new week was built without running anything (plan Part 13's
      acceptance) and record it in the plan.
- Adding a lab later: `EnableCashForecast` in its lab config, mapping marked ready, then restart the service (it
  reads the lab configs at start).

## 7. Retire Forecasting Summary, one lab at a time

Forecasting Summary stays as it is for every lab until its row below is signed. Retiring a lab is a config change and
can be undone; no code or data is deleted by it.

### Sign-off record

Part 10's acceptance: the back-test is within ±10% from two past dates on the lab's real data.

| Lab | Back-test 1 (date, difference) | Back-test 2 (date, difference) | Signed off by (billing) | Date | Retired on |
| --- | --- | --- | --- | --- | --- |
| PNC | | | | | |

### Retire a lab

- [ ] Its row above is signed, and users have been on Cash Forecast (section 5) long enough to raise problems.
- [ ] In the lab's file in the server's LabConfigFolder set `"EnableForcast": false` (the setting is spelled that way) and
      keep `"EnableCashForecast": true`. Recycle the app pool.
- [ ] Check with that lab picked:
  1. Analytics shows Cash Forecast and no Forecasting Summary.
  2. `/lrnAnalytics/Prediction/ForecastingSummary?lab=<lab>` opens Cash Forecast.
  3. The last card on Prediction Analysis reads "Open Cash Forecast".
  4. On the Report Board, the lab's Forecasting tile is greyed out.
- [ ] Check with a lab that is not retired: Forecasting Summary opens as before.
- [ ] Every role that used Forecasting Summary has Cash Forecast in Admin > Role Menu Mapping. The menu script copies
      them once, when it first adds the row, so roles added since then need it set by hand.

To undo: set `"EnableForcast": true` and recycle the app pool.

### Remove the old code (only when every lab is retired)

A lab that is not on Cash Forecast would lose its forecast page, so wait until no lab config has `"EnableForcast": true`.

Remove:
- `PredictionController`: `ForecastingSummary`, `ExportForecastingExcel`, `BuildForecastingViewModelAsync` and the private
  helpers only they use. Keep a `ForecastingSummary` action that redirects to Cash Forecast, for bookmarks.
- `Views/Prediction/ForecastingSummary.cshtml`, `Models/ForecastingSummaryViewModel.cs`,
  `Models/ForecastingSummaryDbModels.cs`, `Services/ForecastingExcelExportBuilder.cs`.
- `IPredictionDbRepository` / `SqlPredictionDbRepository`: `GetForecastRecordsAsync`, `TryGetForecastingSummaryAsync`.
- LRN.ReportWorker: `ForecastingSummaryReportGenerator` and its registration; the `forecastingsummary` case in
  `UserReportsController`; `ForecastingSummaryFilters`. Let queued jobs of that type finish first.
- The Forecasting Summary item in `_StaticMenuFallback.cshtml`, the old card in `Views/Prediction/Index.cshtml`, the
  "Forecasting" entry in `ReportCatalog`, and `EnableForcast` / `ForecastingSummaryRetired`.
- LRNMaster: `UPDATE dbo.MenuItems SET IsDeleted = 1 WHERE ControllerName = 'Prediction' AND ActionName = 'ForecastingSummary';`
  and hide the "Forecasting" report type (`dbo.ReportTypeMaster`), which PredictionAnalysisApp's logging still writes.
- Lab databases: `usp_GetForecastingSummaryByWeekRange` and `usp_GetForecastingRecords`.

Keep, because Prediction Analysis still uses them: `PredictionController` itself, `WeeklyForecastSummary` and
`BuildWeeklySummary`, `PredictionReportParserService`, PredictionAnalysisApp and its tables. Keep the `ForecastingSummary`
name in `ReportTypes` and in `_Layout.cshtml`: past downloads in the report queue still carry it.

## 8. Rollback

- Forecasting Summary: set `"EnableForcast": true` for the lab and recycle the app pool.
- Weekly workbook: set `CashForecastWeekly:Enabled` to `false` and restart the service. Workbooks already stored
  stay until their run's retention removes them. To hide the Report Board column:
  `UPDATE dbo.ReportTypeMaster SET IsActive = 0 WHERE ReportTypeName = 'Cash Forecast';`
- Web app: restore the backed-up site folder.
- Database: the tables are unused by anything else. To remove them:
  `DROP TABLE dbo.CashForecastLabConfigHistory; DROP TABLE dbo.CashForecastLabConfig;`
  `DROP PROCEDURE dbo.usp_CashForecastPayerGroup_AutoAssign; DROP TABLE dbo.CashForecastPayerGroupAudit;`
  `DROP TABLE dbo.CashForecastPayerGroupMember; DROP TABLE dbo.CashForecastPayerGroupRule; DROP TABLE dbo.CashForecastPayerGroup;`
  `DROP FUNCTION dbo.fn_CashForecastPayerKey;`
  and hide the menu rows: `UPDATE dbo.MenuItems SET IsDeleted = 1 WHERE ControllerName IN ('CashForecastConfig', 'CashForecast', 'CashForecastAdmin');`
- To take the page away from one lab only: set `"EnableCashForecast": false` (or remove it) in its lab config file
  and recycle the app pool. The menu item, page, API and downloads all follow the flag.
