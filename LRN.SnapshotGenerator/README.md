# LRN.SnapshotGenerator

Windows service ("LRN - Snapshot Generator") that keeps a weekly Parquet snapshot of each lab's
LRN Metrics page reports, so earlier weeks stay readable after the lab's tables move on.

| Report | ReportCode | Captured when ReportsWorkflowTracker shows Success for |
| --- | --- | --- |
| Executive Summary | `EXECSUMMARY` | `Executive Summary` |
| LIS Summary | `LISSUMMARY` | `LIS Summary` |
| Production Summary | `PRODSUMMARY` | `Production Summary` |
| Collection Summary | `COLLSUMMARY` | `Collection Summary` |
| Denial Summary | `DENIALSUMMARY` | `Denial Report` |
| Denial Insight tab (uploaded) | `DENIALINSIGHT` | no tracker report: each Denial Insight import, row edit, delete or copy |

The Line Level, Claim Level and LIMS tables are snapshotted by the master file processor (step 88);
both services write into the same run folder and the same LRNMaster index.

## What each report holds

- **Executive Summary:** the main grid. For labs with highlight tabs, those tabs are the Production,
  Collection, LIMS and Denial pages of the same run, showing only some of their tabs. They are captured
  as those reports (`PRODSUMMARY`, ...) with the Executive Summary, unless already captured for the run.
  The Executive Summary display copy lists them under `HighlightTabs`. The tab list comes from
  `ExecutiveSummaryHighlightsExcel.HighlightTabs`, which the page itself also uses.
- **LIS Summary:** the summary pivot and key metrics only. The line-level LIMS data is the master data
  snapshot (`LIMS`), so it is not repeated.
- **Denial Summary:** tiles, Monthly, Weekly and the Denial List / Plan Type / Facility tabs, with the
  lab's own week start, date and balance column (`LabConfig` in appsettings.json). The Denial Insight
  rows are left out: they are the client's upload, so they are `DENIALINSIGHT`.
- **Denial Insight:** the Current Week and Previous Week rows. LabMetricsDashboard writes a request to
  `dbo.ReportSnapshotRequest` on every import, row edit, delete and Copy to Previous Week. The tab is
  captured for the run the lab database holds once the request has been quiet for
  `RequestSettleSeconds`, so a burst of edits is one snapshot. The latest capture of the week replaces
  the earlier one.
- **Key Insights (`LISINSIGHT`, `PRODINSIGHT`, `COLLINSIGHT`):** the LIS, Production and Collection pages'
  Key Insights & Highlights panel: the loaded week's active insights and the report's templates
  (`ReportInsightsSnapshotModel`). Users write them in the live report, so they are captured the Denial
  Insight way: `NotesController` files a request on every insight save or delete, and the panel is
  captured for the run the lab database holds once it has been quiet. The capture only reads; it never
  archives earlier weeks' insights as the page does.

## Re-running a week

- **A re-run gets a new RunId.** After the new run's master data snapshot succeeds, retention deletes
  the earlier run of the same week: all of its files in the container, then its index rows. The
  generated reports are captured again for the new RunId when they show Success.
  - The Denial Insight snapshot is the client's upload and is not regenerated. So before the old run
    is deleted, a request is filed and the tab is captured again under the new run.
  - If the new run's snapshot fails, the earlier run is kept.
- **The same RunId again:** every file under the run's prefix is deleted before the new files are
  written, so nothing stale or unindexed is left in the container.

## Report logic changes

Each report's display copy records the logic it was produced with:
- the LRN Metrics build;
- every stored procedure, view and function of the lab database the report ran, found from SqlClient's
  own events, plus what those call, five levels deep, each with a SHA-256 of its definition.

The next week's snapshot is compared with it. A difference is logged as a warning and shown on the
snapshot page, e.g. `Changed: dbo.usp_GetTD_LisSummary (modified 2026-11-04 09:12 UTC)`.

A snapshot is never recomputed. When a report gains a new split, the snapshots from then on have it and
the earlier ones keep the data and logic version they were taken with.

## Display copy (for showing a past week in the page's own UI)

`<RunId>_<WeekRange>_<REPORTCODE>_PageModel.json.gz` (ResultSetName `PageModel`) is the page's own view
model as gzip JSON:
- `ModelType` names the .NET type, e.g. `LabMetricsDashboard.Models.PhiExecutiveSummaryViewModel`.
- `Model` binds back to that type, so the page's existing views can render it.
- The envelope also carries the run, the trigger, `Logic`, `LogicChanges` and `HighlightTabs`.

Enums are written as names. A view model property added later is absent in older files and binds as its
default. Views must treat such a property as "not in that week's report", not as zero.

The JSON settings (`ReportSnapshotJson.Options`, including value tuples such as the Executive Summary's
`(Year, Month)` columns) and the Denial Insight model live in LabMetricsDashboard, so the writer and the
viewer cannot drift apart.

## Viewing a snapshot

LRN Metrics, **Master Values > Report Snapshots**, lists the runs by lab. Open a run, then any file opens
in a new window (`ReportSnapshotViewerController`):
- **Open report** (the PageModel file): the report's own page views, bound to that week's view model, in
  snapshot mode. Shown read-only, with no menu, filters or exports, the Key Insights as captured for the
  week (never the live notes), and a banner with the lab,
  week, Run ID and capture time. The lazy tabs load from the snapshot, never from the lab database, and
  any other request from the page is blocked.
  - The Executive Summary's highlight tabs frame the same run's Production, Collection, LIS and Denial
    snapshots.
  - The Denial Summary shows the run's Denial Insight snapshot as its Denial Insight tab. It has no
    Claim Level tab, because that is live claim data.
- **Open data** (any Parquet file, report sections and Line Level / Claim Level / LIMS alike): a paged
  table, 500 rows per page.

Only these view model types are bound (`ReportPageSnapshotReader`); a file naming another type is refused.

The page is for the labs' own users as well as LRN staff: the lab chosen in the header's lab selector, its
last 6 weeks, the latest run of a re-run week only, scoped to the user's assigned labs. **Master Data
Snapshots** stays the full log (every run and file, Parquet included) for the snapshot admins.

- **Data columns** (Line Level, Claim Level, LIS Data): the week's master data files as paged tables. These
  three are open to the lab's own users; the report sections' Parquet files stay admin-only.
- **Key Insights** (the lightbulb in a LIS / Production / Collection cell): the week's saved insights on their
  own. The report snapshot itself shows the same insights in its Key Insights panel. Both are read-only: no
  Add Insight, edit, delete or archive, and the live notes are never read. A week without a capture shows
  "No insights were saved for this week".

- **Compare** (a row's Compare button, `MasterValues/ReportSnapshotCompare`): two weeks of one report side by
  side, each the real report page, with the two kept on the same tab and scroll position. **Changes** lists every
  table of the report with the rows matched by label, the change and %, and a paired bar chart per table.
  Headline totals show above both views. The tables come from the view models (`ReportSnapshotComparer`), so a
  column a report gains later is compared too.
- **Download** (a report's download button): queued as `ReportSnapshot` in the lab's report queue and built
  by LRN.ReportWorker with the report's own Excel builder from the snapshot. The file appears in the Reports
  panel like any other download. Summary sheets only: the raw extracts are the master data snapshots, and the
  Insights sheet, the Executive Summary highlight tabs and the Denial claim-level sheet read today's data, so
  they are left out.

**LRN.ReportWorker needs** (for downloads): `KeyVault:VaultUri` in its appsettings.json, with the server's managed
identity granted **Key Vault Secrets User** on that vault and **Storage Blob Data Reader** on the container. The
worker loads only the `MasterDataSnapshot--*` secrets from it, never the connection strings.

**The web app needs:**
- the same Key Vault secrets as this service, `MasterDataSnapshot--BlobServiceUri` and
  `MasterDataSnapshot--ContainerName`, in its own vault;
- **Storage Blob Data Reader** on the container for its managed identity (read only);
- the menu item, from `Database/LRN.ReportsApi/DynamicMenu_Setup.sql`.

## How a snapshot is taken

1. Every `ReportSnapshot:PollMinutes` it reads `LRNMaster.dbo.ReportsWorkflowTracker` for each enabled
   lab's reports that show **Success**, within `LookbackDays`. The tracker's timestamp column is looked up
   at start (first of UpdatedOn, ModifiedOn, ..., CompletedOn, CreatedOn); the log names the one used.
2. It skips a report already captured for that Success: same RunId and the same tracker timestamp as
   the capture stored. A re-run of the report writes a new timestamp and is captured again. The
   timestamp is only compared with itself, never with a clock, because writers stamp it in IST or UTC.
   A Success the service has just seen is captured once it has seen it for `SettleMinutes` (by its own
   clock), so in practice on the next poll.
3. **Stale check.** A page always reads the lab's *current* tables. So the report is captured only while
   the RunId is still the run loaded in the lab database (`dbo.ClaimLevelData.RunId`). An older run is
   logged once as superseded and skipped.
4. It loads the page's data **with no filters** through LRN.ReportWorker's own generator for that
   report. That is the same code the page and the queued Excel export run, so each lab's own stored
   procedures, variants and fallbacks apply. No stored-procedure list is kept here.
5. Each grid or tab of the page becomes one Parquet file:

   ```
   <container>/<Lab>/<RunId>_<WeekRange>_<REPORTCODE>_<Section>.parquet
   e.g. lrn-report-snapshots/TexasDiagnostic/R20261028TXD0377_10.16.2026-10.22.2026_COLLSUMMARY_Top5ReimbursementPct.parquet
   ```

   How a page becomes sections (`ViewModelSections`):
   - **`Summary`:** the page's totals and labels, in one row.
   - **A list of rows:** one table, with a month pivot kept as one column per month (`ByMonth.2026-09.ClaimCount`).
   - **Child rows:** their own table, linked back by `ParentRow`.
   - **Left out:** filter controls and dropdown lists.

   The raw claim and line extracts of the Excel exports are not repeated here. Those are the master
   data snapshots.
6. Each file is checked and recorded:
   - its row count is read back from the file's footer;
   - it is hashed (SHA-256), uploaded, and indexed in `dbo.ReportSnapshotFile`.

   The run row in `dbo.ReportSnapshotRun` is the master file processor's when it exists. Otherwise it is
   created here. The run is marked `Success`; an error the master step left on the row stays visible.
7. **Retention** is the same as the master data: `MasterDataSnapshot:KeepWeeks` / `KeepMonthEnd`, for the
   whole run. Keep both services' values equal.

A failed report is logged and retried on the next poll; it never blocks the other reports or labs.

## Weekly Revenue Analysis page

Spec: [`docs/dashboard/Revenue_Analysis_Weekly_Build_and_AI_Insights_Spec.md`](../docs/dashboard/Revenue_Analysis_Weekly_Build_and_AI_Insights_Spec.md).

A second worker (`RevenueAnalysis/`) builds each enabled lab's Revenue Analysis dashboard once per week, from that
week's master data snapshot, and stores it in the same run:

```
<container>/<Lab>/<RunId>_<WeekRange>_REVENUEANALYSIS.html.gz
dbo.ReportSnapshotFile: ReportCode REVENUEANALYSIS, ResultSetName Page, SchemaJson = the build's details
                        (claims, lines, DOS range, warnings, as-of date; RevenueAnalysisWeeklyInfo)
```

- **When:** every `RevenueAnalysisWeekly:PollMinutes`, for the latest run of each week (ended within `LookbackDays`)
  that has a CLAIMLEVEL and a LINELEVEL Data file, is not InProgress, and has no page yet.
- **What:** every claim in the week's snapshot (no date-of-service filter), as of the snapshot date, so the same week
  built again gives the same figures (`RevenueAnalysisBuilder`, with the denial category, non-collectible and
  fee-schedule masters from LRNMaster).
- **Only here:** this service is the only place a Revenue Analysis page, and its AI Key Insights, is made: when a
  week's master data is loaded. LRN Metrics only lists, opens and downloads the stored pages; nobody builds or
  rebuilds one there. To build a week again, re-run its master file load: the new run is built on the next poll.
- **Re-runs and retention:** the page sits under the run's prefix, so retention deletes it with the run. A re-run of
  the week is a new RunId and is built again.
- **Failures:** logged; retried on the next poll, up to `MaxAttempts` per run until the service restarts. A failed
  week never stops another.
- **Switches:** `RevenueAnalysisWeekly:Enabled`, and `"RevenueAnalysis": { "Enabled": true }` in the lab's file.
  Independent of the lab's `Enabled` (report snapshots). AI Key Insights also need `AiInsights` on both levels (see
  "In the weekly run" below).
- **Try one pass:** `LRN.SnapshotGenerator.exe --revenue-once` (ignores the master switch; the lab switches apply).
- **Access:** nothing new. It reads the container with the identity that already writes it, and LRNMaster with
  `DefaultConnection`.
- **PHI:** the page carries the week's claim rows, like the Parquet files beside it, in the same private container.
  Its work file (`%TEMP%\LRN-RevenueAnalysis\`, or `<WorkFolder>\RevenueAnalysis\`) is deleted when the build ends.

### Reading the page's figures (input of the AI Key Insights)

`RevenueAnalysisSnapshotExtractor` opens a built page in headless Chromium (Playwright), offline, waits for its first
render and runs `snapshot-extractor.js` (kept beside the page template in
`LabMetricsDashboard/Templates/RevenueAnalysis/`, embedded in this service, never part of the page users get). The
result is the dashboard snapshot of section 1A of the prompt (`docs/dashboard/Revenue Dashboard.md`): for each of
the nine analysis pages, its KPI tiles, notes, every displayed panel (charts' data, tables' displayed rows, other
text, each measure toggle as a variant) and the hidden sections. **Source Data (claim rows) is never read.**

- **Browser, once per server, as the service account:** `LRN.SnapshotGenerator.exe --install-browser` installs
  Chromium into `RevenueAnalysisWeekly:Playwright:BrowsersPath` (needs internet once). Or set `Playwright:Channel`
  to `"msedge"` to use the server's Edge, with no download.
- **Review a page:** `LRN.SnapshotGenerator.exe --extract <page.html.gz> [out.json]` writes the snapshot (default
  `<page>.snapshot.json` beside it) and prints each page's size. A page that already carries AI insights is refused
  (a weekly page of a lab with AI off can be used; Download from LRN Metrics). The JSON holds the page's aggregates (payer, panel, CPT, clinic and provider names with
  their figures): keep it on the server or in the team's secure share.
- **Size guard:** a page snapshot over `AiInsights:MaxSnapshotChars` keeps the first `AiInsights:MaxTableRows` rows of
  each table and says so in a page note.

### The AI model (Foundry)

The Key Insights come from the Azure OpenAI deployment in the `Foundry` section (the same resource and
deployment as LRN.AzBlobSync), through `FoundryChatClient` in `LRN.Foundry.Shared`. Each call holds the model to a
JSON schema (strict structured output) and reports the tokens it used.

- **Prompt:** `docs/dashboard/Revenue Dashboard.md`, copied at build to `Prompts\revenue-analysis-insights.md` beside
  the exe. Its version (`sha256:…`) is logged with each run. Edit the file in `docs/dashboard`, not the copy.
- **Schemas:** `RevenueAnalysis\Schemas\revenue-insights-page.schema.json` (one page) and
  `revenue-insights-summary.schema.json` (the account summary), built into the exe. They must stay within Azure's
  strict-mode rules (every property required, `additionalProperties: false`, no `minItems` / `maxLength` and the
  like). `--selftest` and the `LRN.Foundry.Shared.Tests` tests check this.
- **Key:** Key Vault secret `lrn-foundry-api-key` in the service's vault (or `FOUNDRY_API_KEY` for a test run).
- **Check the deployment:** `LRN.SnapshotGenerator.exe --ai-check` makes three small calls with no lab data (a plain
  schema, then the page and summary schemas with the real prompt) and prints the model, time and tokens. A schema
  the deployment rejects shows as `FAIL … Http: Foundry HTTP 400: …` with Azure's reason.
- Nothing the prompt or the model wrote goes into the log or an error message; only finish reasons, HTTP status,
  Azure's error code and token counts.

### Generating and checking the insights

`RevenueInsightGenerator` makes one call per page (nine, `AiInsights:MaxParallelCalls` at a time), then one account
summary call over the pages that passed (prompt Section 9). `RevenueInsightValidator` checks every answer before it
is used:

- it matches the schema, and a page answer is for the page that was asked for;
- **every dollar amount, percentage and number with a thousands separator is on the page**, as displayed or as one
  of the page's raw chart values formatted the dashboard's way. For example, `$1,234,567` or `$1.2M` from the chart
  value 1234567.4, or `55.2%` from 0.5521. A different value, or more decimals than the page has, fails. The summary's
  figures must be in the page results;
- every action names a blocker on the same page;
- no multipliers or fractions ("three times", "doubled", "half of", "3x");
- at most 3 highest / lowest items per section and 5 top blockers.

A failed answer is asked again once, with the problems listed. If it fails again, or the call itself fails, that page
shows its own rule-based insights (`fallback`). If no page passes, there is no summary.

Every call is a row in `LRNMaster.dbo.RevenueInsightRun` (script `Database/LRN.SnapshotGenerator/Create_RevenueInsightRun.sql`):
status, attempt, tokens and duration. `ErrorText` holds failure kinds and counts only, such as `figures:2, wording`,
never figures or model text.

### In the weekly run

For a lab with `"RevenueAnalysis": { "Enabled": true, "AiInsights": true }`, while
`RevenueAnalysisWeekly:AiInsights:Enabled` is true, each week's build (`RevenueInsightWeeklyStage`):

1. builds the page as above, then reads its figures in the headless browser;
2. makes the 9 page calls and the account summary call, with the checks and retry above;
3. builds the page again with the insights that passed in its `ai-insights-blob` (the same figures: the build is
   repeatable), so the page users open or download carries them;
4. stores, in the same run, before the page:

```
<RunId>_<WeekRange>_REVENUEINSIGHTS.json      REVENUEINSIGHTS / Insights   the insights + manifest (lab, run, model,
                                                                           prompt version, tokens, each call's checks)
<RunId>_<WeekRange>_REVENUESNAPSHOT.json.gz   REVENUEINSIGHTS / Snapshot   the page figures the calls were given
```

The page's index entry says how it went: `AiInsights` is `ok` (every page and the summary), `partial` (some pages;
the rest show their rule-based insights) or `none`, and `AiInsightsNote` says why, in kinds only (for example
`trends: fallback (figures)`, or `AI insights are not switched on for this lab`). LRN Metrics shows this as the
week's AI badge.

The insights never cost the week its page. If the page cannot be read in the browser (or reports script errors),
the prompt or key is missing, or the calls take longer than `AiInsights:TimeoutMinutes` (default 20, added to
`BuildTimeoutMinutes`), the page is stored with its own insights (`none`) and the reason is logged. Such a week is
not tried again on its own; to build it again with new calls, re-run the week's master file load. Only a failure to
store or index a file fails the week, which is then built again, AI calls included, on the next poll.

### Token budget and alerts

- **`AiInsights:WeeklyTokenBudget`** (0 = no limit): the tokens (prompt + completion) all labs may use from Monday 00:00
  UTC, counted in `dbo.RevenueInsightRun`. Before a week's calls the service checks it; once used up, weeks are built
  with the standard insights (`none`, "the weekly token budget is used up …") until the next Monday. A lab's run that
  already started finishes, so the budget can be passed by one lab's calls (about 10). If the budget cannot be read
  (for example the table is missing), no calls are made.
- **Teams** (`TeamsAlerts`, and `Notifications:Teams:Enabled`; the webhook is the vault secret
  `Notifications--Teams--WebhookUrl`, the master file processor's channel): a message when a lab with AI insights gets
  a week that is `partial` or `none` (the budget message once per budget week, not per lab). Messages give lab, week, run and the outcome kinds, never figures; they also go through the
  master file processor's PHI scrubber. A Teams failure is logged and never stops a build.

The two insights files are for admins and audit: lab users never see them in Report Snapshots, and the admin
snapshot viewer shows a note instead of opening them. They hold the page's aggregates (payer, clinic and provider
names with figures), no claim rows.

**Review a week:** `LRN.SnapshotGenerator.exe --generate <page.html.gz | page.snapshot.json> [out.json]`
runs the whole thing for one page (one without AI insights) or for a week's stored `REVENUESNAPSHOT.json.gz`
(unzipped), and writes the result (default `<page>.insights.json`), printing each call's
status, tokens and failed checks. It writes no database rows. It sends the page's figures (no claim rows) to the
Foundry deployment, as the weekly run will, and its output names payers, clinics and providers with their figures:
keep it on the server or in the team's secure share.

## Weekly Cash Forecast workbook

Plan: [`docs/Forecasting_Summary/Cash_Forecast_Plan.md`](../docs/Forecasting_Summary/Cash_Forecast_Plan.md), Part 13.

A third worker (`CashForecast/`) stores each enabled lab's Cash Forecast workbook once per weekly load, in that
week's run:

```
<container>/<Lab>/<RunId>_<WeekRange>_CASHFORECAST.xlsx
dbo.ReportSnapshotFile: ReportCode CASHFORECAST, ResultSetName Workbook, RowCount = claims in the forecast,
                        SchemaJson = as-of, expected total, back-test, mapping version (CashForecastWeeklyInfo)
dbo.ReportsWorkflowTracker: ReportName "Cash Forecast", Success / Failed, Remarks = the week's figures
```

- **What:** the workbook of LRN Metrics' Cash Forecast page (**Download > Excel workbook**). It is built by the same
  code (`CashForecastWorkbookBuilder`) at the lab's default as-of with no what-ifs, the default back-test and
  Performance view, and **never the Claim detail sheet**.
- **When:** every `CashForecastWeekly:PollMinutes`. The forecast reads the lab's live database, not a Parquet
  snapshot, so only the week the lab holds now can be built. Each poll reads the newest RunId in the lab's
  `ClaimLevelData` (as the Production Report does). It builds that run once the master file processor has indexed it
  in `dbo.ReportSnapshotRun` and it is no longer InProgress, if the run has no workbook yet. A week whose load was
  replaced before a poll saw it is not built later.
- **New load during a build:** if the lab's RunId changes while the workbook is built, nothing is stored; the next
  poll builds the new week.
- **Which labs:** a file in `Labs\` (for the LabId), `"EnableCashForecast": true` in the lab's LRN Metrics config
  (`ReportWorker:LabConfigFolder`, read at service start), and the Cash Forecast mapping marked ready
  (`LRNMaster.dbo.CashForecastLabConfig.IsEnabled`, read on every poll).
- **Failures:** logged and written to the tracker as Failed; retried on the next poll, up to `MaxAttempts` per run
  until the service restarts.
- **Memory:** each build reads the lab once into its own cache, which is dropped when the build ends.
- **Try one pass:** `LRN.SnapshotGenerator.exe --cashforecast-once | Out-String` prints one line per lab (ignores the
  master switch; the lab switches apply). `--once` also runs it when `CashForecastWeekly:Enabled` is true.
- **Access:** read-only SELECTs on the lab database (`ClaimLevelData`, `LineLevelData`, `ARWB_Claim`) with its
  connection string, and SELECT on `dbo.CashForecastLabConfig` and `dbo.FeeSchedule` with `DefaultConnection`.
- **Tracker name:** `Database/CashForecast/LRNMaster/04_CashForecast_ReportType.sql` adds "Cash Forecast" to
  `dbo.ReportTypeMaster`; until then the tracker write is only logged as a warning.
- **In LRN Metrics:** the Cash Forecast page's **Download** menu lists the lab's last 8 stored workbooks.

## Per-lab configuration: `Labs\<LabKey>.json`

```json
{
  "LabId": 29,                    // LRNMaster LabId (tracker / LRN_Run_Log)
  "LabKey": "TexasDiagnostic",    // the lab's LRN Metrics key (ReportWorker:Labs, its per-lab config JSON)
  "Enabled": false,
  "Reports": {
    "ExecutiveSummary":  { "Enabled": true, "TrackerReportName": "Executive Summary" },
    "LisSummary":        { "Enabled": true, "TrackerReportName": "LIS Summary" },
    "ProductionSummary": { "Enabled": true, "TrackerReportName": "Production Summary" },
    "CollectionSummary": { "Enabled": true, "TrackerReportName": "Collection Summary" },
    "DenialSummary":     { "Enabled": true, "TrackerReportName": "Denial Report" },
    "DenialInsight":     { "Enabled": true },  // no tracker name: captured on upload
    "LisInsight":        { "Enabled": true },  // Key Insights: captured on each save or delete
    "ProductionInsight": { "Enabled": true },
    "CollectionInsight": { "Enabled": true }
  }
}
```

**A new lab** needs only:
- its LRN Metrics pages working (its per-lab config JSON and stored procedures);
- its key in `ReportWorker:Labs`;
- one file here.

The file is re-read on every poll, so you don't need to restart the service. A report the lab doesn't
have in LRN Metrics is logged as "not available". Set that report's `Enabled` to `false`.

## Setup

1. **LRNMaster:** run `Database/LRN.MasterFileProcessorWorker/Create_ReportSnapshots.sql` (the same index,
   plus `dbo.ReportSnapshotRequest` for the Denial Insight uploads). Run it again where it was already run.
2. **Key Vault** (`kv-lrnmetrics-prod`, or `lrn-testapp-kv` with `DOTNET_ENVIRONMENT=Test` set on the
   service): `ConnectionStrings--DefaultConnection`, `MasterDataSnapshot--BlobServiceUri`,
   `MasterDataSnapshot--ContainerName`.
3. **Access for the server's managed identity:**
   - **Key Vault Secrets User** on the vault;
   - **Storage Blob Data Contributor** on the container.
4. **Settings:**
   - `ReportWorker:LabConfigFolder` and `Labs` the same as LRN.ReportWorker's;
   - `LabConfig:DenialSummaryWeekRange` / `DenialSummaryDateColumn` / `DenialSummaryBalanceColumn` the same
     as LabMetricsDashboard's appsettings.json;
   - `ReportSnapshot:Enabled` set to `true`, and `"Enabled": true` in each lab file;
   - for the Revenue Analysis AI Key Insights: `Foundry` as in LRN.AzBlobSync, the secret
     `lrn-foundry-api-key` in this service's vault, and `Database/LRN.SnapshotGenerator/Create_RevenueInsightRun.sql`
     run on LRNMaster;
   - for Teams alerts: `Notifications:Teams:Enabled` set to `true` (the webhook secret is already in the vault).
5. **Install and start the service:** `sc create "LRN - Snapshot Generator" binPath="<folder>\LRN.SnapshotGenerator.exe" start= auto`, then start it.

## Commands

- `LRN.SnapshotGenerator.exe --selftest`: converts a sample page model to Parquet and reads it back.
  No database or storage needed.
- `LRN.SnapshotGenerator.exe --once`: one tracker poll and every pending upload request, not waiting for
  requests to settle, then exits. Use it to test a lab without waiting.
- `LRN.SnapshotGenerator.exe --cashforecast-once`: one Cash Forecast pass, one line per lab (see "Weekly Cash
  Forecast workbook"). Exit code 1 when a lab's build failed.
- `LRN.SnapshotGenerator.exe --ai-check`: three small calls to the Foundry deployment with no lab data; confirms
  the key, the endpoint and both Revenue Analysis schemas. Uses a few thousand tokens.
- `LRN.SnapshotGenerator.exe --generate <page.html.gz | page.snapshot.json> [out.json]`: the AI Key Insights for one
  page, for review (see "Generating and checking the insights").
- The exe is a Windows (GUI-subsystem) program: from PowerShell, pipe a command's output
  (`.\LRN.SnapshotGenerator.exe --ai-check | Out-String`) so the console waits for it and shows what it prints.

Snapshots are listed in LRN Metrics under **Master Values > Master Data Snapshots**.
