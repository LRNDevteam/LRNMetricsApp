# Cash Forecast & Performance module — design (draft v0.1)

Source requirement: `Insurance cash forecast model — developer specification.docx` and
`Cash_Forecast_Developer_Package/` (engine v1.1.0, golden data, demo). The reference engine
`cf_engine.py` is the authority: where the spec and the code disagree, the code wins.

## 1. What we are building

Two views over one model run, per lab:

| Tab | Answers | Main content |
| --- | --- | --- |
| **Cash forecast** | How much insurance cash lands each of the next 13 weeks? | Headline cards, assumption controls (what-if), actual vs forecast chart, weekly table, by payer group, open-claim classes, non-paying payers, payment patterns, back-test |
| **Performance** | Who is paid better or worse than their payer/test mix predicts? | View by / break down by (sales rep, clinic, referring provider, payer, panel, test category, CPT), index chart, KPI scorecard, rating, share of forecast, drill-down |

Model in one line: each open claim gets a weekly payment probability from its payer group's
history at that claim age (timing) × expected_amount × payer yield (amount), plus two
run-rate streams for claims not yet billed (stream B) and future DOS (stream C).

## 2. Decisions taken (2026-12-18)

| # | Decision | Choice |
| --- | --- | --- |
| D1 | Placement | **New "Cash Forecast" page beside** the existing Prediction/ForecastingSummary (median/mode). Retire the old page only after the new one passes back-tests on live labs. |
| D2 | Engine | **C# port, server-side**, in a new dependency-free class library. Must pass the golden test to the cent. Claim rows never go to the browser. |
| D3 | expected_amount | **Fee schedule × units**: Σ over LineLevelData lines of LRNMaster `dbo.FeeSchedule.Rate` × Units. This also gives line-level expected amounts for the CPT view. |
| D4 | work_status | **AR Workbench queue mapping where the lab is on AR Workbench; denial-code rules otherwise.** Both live in the per-lab config. Still "need to be clarified" in the 2026-12-24 clarifications. |
| D3a | expected_amount (2026-12-24, replaces D3 as the default) | **Most frequent paid amount per CPT** (Forecasting Model Clarifications): per unit, from the lab's paid lines for the claim's payer + panel, then payer, then all payers, then the fee schedule; × units, summed per claim. Config `expected_amount_method` = `historical_mode` (blank) or `fee_schedule` (D3); `expected_mode_min_paid_lines` (blank = 5). See plan, "Forecasting Model Clarifications". |
| D5 | Aging basis (2026-12-24) | Parameter `aging_basis` = `dos` (default) or `billed`. With `billed`, claim age, time to payment and the paid rates count from FirstBilledDate (DOS when blank). Timely filing, the history, yield and run-rate windows stay on DOS. |

## 3. Architecture

```
LabMetricsDashboard (MVC, net9.0)
 ├─ CashForecastController ── Index (page), JSON: Run / Backtest / Performance / Drill, Exports
 ├─ CashForecastService ───── cache + orchestration
 │    ├─ ICashForecastSourceRepository (Sql…) ── lab DB: ClaimLevelData, LineLevelData, ARWB_Claim
 │    ├─ IFeeScheduleReader ──────────────────── LRNMaster.dbo.FeeSchedule
 │    └─ ICashForecastConfigRepository ───────── LRNMaster.dbo.CashForecastLabConfig
 └─ Views/CashForecast/*.cshtml + wwwroot/js/cash-forecast.js (Chart.js, already in _Layout)

LRN.CashForecast (new class library, net9.0, NO package dependencies)
 ├─ Standardiser          ← standardise / standardise_lines
 ├─ ForecastEngine        ← run / actual_weekly / backtest
 ├─ PerformanceEngine     ← _units / performance
 └─ Models (ForecastParams, StdClaim, StdLine, ForecastRun, PerformanceResult …)

tests/LRN.CashForecast.Tests (xUnit) ← golden test on the package's sample files
LRN.SnapshotGenerator (Part 13)      ← scheduled weekly run + Excel per lab, stored with the week's snapshot
                                        (first planned in LRN.ReportWorker; see §8.1)
```

Why a separate library: the dashboard, the weekly job and the tests all call the same engine, and
keeping it free of SQL or ASP.NET code is what makes the golden test meaningful.

## 4. Engine port (LRN.CashForecast)

One-to-one port of `cf_engine.py`, keeping its function boundaries and names so reviewers can
diff the logic side by side.

**Public surface**
```csharp
StandardiseResult  Standardiser.Standardise(IEnumerable<RawClaimRow> rows, LabForecastConfig cfg);   // claims + issues
LineStandardiseResult Standardiser.StandardiseLines(IEnumerable<RawLineRow> rows, IReadOnlyList<StdClaim> claims);
ForecastRun        ForecastEngine.Run(IReadOnlyList<StdClaim> claims, DateOnly asOf, ForecastParams p, RunMode mode = RunMode.Live);
IReadOnlyList<ActualWeek> ForecastEngine.ActualWeekly(IReadOnlyList<StdClaim> claims, DateOnly asOf, int weeks, int back);
BacktestResult     ForecastEngine.Backtest(IReadOnlyList<StdClaim> claims, DateOnly asOf, ForecastParams p);
PerformanceResult  PerformanceEngine.Performance(IReadOnlyList<StdClaim> claims, ForecastRun run, Dimension dim, Dimension? by, LineLookup? lines);
```

**Parity rules. The golden test fails without these:**
- Money and rates are `double`, not `decimal`; Python floats are IEEE doubles. Convert to `decimal` only at the UI/Excel edge.
- Dates are `DateOnly`; `add_months` clips the day to the month's last day.
- Floor division: Python `//` floors. Use a `FloorDiv` helper wherever the operand can be negative (for example `ob - 1`) or fractional (imputed lag from an even-count median).
- Medians of even counts return the mean of the two middle values, which can be fractional.
- Sum floats in input-row order (claims in file order, lines in file order) so rounding matches.
- Ordering: group list by (−claim count, name); run-rate keys by (group, test category); performance rows by (−expected, value, by_value). All string comparisons use `StringComparer.Ordinal`, to match Python.
- Payer-spelling merge: most common spelling wins; ties go to the first seen.
- Case-insensitive map lookups use `ToLowerInvariant()`.
- `yield(g, '__none__')` falls back to the group yield, then to the all-payer yield. Keep that behaviour.

**Golden test** (`tests/LRN.CashForecast.Tests`): copy `sample_claims.csv`, `sample_lines.csv`,
`client_config_example.json` and `expected_output_sample.json` in as test assets, then port
`test_golden.py` check for check: live summary ±0.006, data-quality issues exact, back-test
from 2026-08-28, line issues, and the 8 performance views to 1e-6 relative. Headline numbers:
13-week total **$128,201.63**, stream A $15,648.66, B $14,188.26, C $97,398.87, 1,878 in forecast,
non-paying = Medicaid Managed Care C, 306 paid without payment_date, back-test $110,931.08 vs $121,765.33.

## 5. Data mapping (lab DB → standard schema)

Source of truth: `dbo.ClaimLevelData` (one row per claim; the archive table holds history) and
`dbo.LineLevelData`. All columns are NVARCHAR, so parse them in C#. The Standardiser already
counts bad values instead of failing.

| Engine column | Source | Notes |
| --- | --- | --- |
| claim_id | ClaimLevelData.ClaimID | Read `ORDER BY InsertedDateTime DESC` so the engine's "first row kept" keeps the latest. |
| payer | PayerName (fallback PayerName_Raw) | |
| payer_type | PayerType (financial class) | Raw values go through `payer_type_map` (self pay / client bill). |
| dos | DateofService | |
| submitted / submitted_date | FirstBilledDate | Blank = not billed. Feeds back-test reconstruction. |
| status | ClaimStatus | Raw values ("Fully Paid", "Partially Paid", "No Response", "Fully Denied", …) go through `status_map`. Denied-but-open claims map to OPEN; work_status then decides their class. |
| expected_amount | Σ line expected (below) | D3. A claim with no priced lines gets 0, so "Excluded: no expected amount". |
| ins_paid | InsurancePayment | |
| payment_date | CheckDate | Last payment date. See open item O1. |
| test_category | PanelType, else a `test_category_map` on Panelname, else "All" | Yields are learned per payer × category. |
| work_status | §5.1 | |
| sales_rep / clinic / referring_provider / panel | SalesRepname / ClinicName / ReferringProvider / Panelname | |

**Lines** (`LineLevelData`): claim_id = ClaimID, cpt = CPTCode, units = Units (blank = 1),
expected_amount = FeeSchedule.Rate[CPTCode] × units, paid_amount = InsurancePayment.
The fee schedule is read once from LRNMaster and priced in C#. That works for every lab,
whether or not it is on AR Workbench (only AR Workbench lab DBs hold `ARWB_CptFeeSchedule`).
Unpriced CPTs are counted as a data check ("CPT with no fee-schedule rate: n lines / $ charge").

### 5.1 work_status derivation (D4)

The first rule that matches wins:
1. **Lab is on AR Workbench** (`ARWB_Claim` exists in the lab DB): map `ArQueueId`/`ArSubQueueId`
   through `work_status_map` (e.g. hold/credentialing → ON_HOLD, appeal queues → DENIAL_WORKING,
   paid-not-posted → PAID_NOT_POSTED, patient queues → PATIENT_RESP, closed/non-collectible → HARD_DENIAL).
2. **Denial codes** on the claim (`DenialCode`): non-collectible codes → HARD_DENIAL;
   PR-1/2/3-style patient-responsibility codes → PATIENT_RESP; any other denial on an open claim → DENIAL_WORKING.
   The code lists live in the config's `denial_code_work_status` and are seeded from the denial category master.
3. Otherwise → NONE.

As built (Part 7, `LRN.CashForecast.Source.SourceMapper`):
- Rule 1 emits `ARWB:<COALESCE(ArSubQueueId, ArQueueId)>` (e.g. `ARWB:denied_noncollectible`). The
  engine's `work_status_map` translates it, so an unmapped queue shows up in the data checks and the
  engine's "unmapped work_status" count. `ARWB_Claim.ClaimID` is unique, so a claim has one queue.
- Rule 2 resolves the codes in the repository and emits the engine value directly. Codes are split and
  normalized exactly as `ARWB_tvf_SplitDenialCodes` / `ARWB_tvf_NormalizeDenialCode` do. Each code is
  looked up as group + code first (`PR-1` applies to PR only), then as the bare code (`204` applies to
  any group). The most severe mapped value wins (HARD_DENIAL > PATIENT_RESP > ON_HOLD > PAID_NOT_POSTED >
  DENIAL_WORKING). A code mapped to NONE is informational. An unmapped code counts as DENIAL_WORKING
  and is listed in the data checks.
- Lines are priced exactly as the AR Workbench prices them: exact CPT match, rate × units, with blank
  or 0 units counted as 1. Dates are converted to yyyy-MM-dd. Money text such as `$1,234.50` or
  `(12.00)` is converted to a plain number.

## 6. Per-lab configuration

New table `LRNMaster.dbo.CashForecastLabConfig` (LabName PK, ConfigJson, IsEnabled, Version, Created/UpdatedOn/By),
plus `…History` for audit (one row per saved version). Script: `Database/CashForecast/LRNMaster/01_CashForecast_LabConfig.sql`.
Saves go through `SqlCashForecastConfigRepository`: the config must pass `LabForecastConfig.Validate()`
(map values exactly in the engine's vocabulary, known params, valid as_of), and the update only applies
if `Version` is still the one that was read, so two admins cannot silently overwrite each other. ConfigJson follows the spec's schema exactly (`status_map`,
`work_status_map`, `payer_type_map`, `payer_alias`, `params`) plus our additions:
`test_category_map` and `denial_code_work_status`.

Config screen (admin only, under Master Values):
- Lists each **distinct raw value found in the lab's data** for status, financial class, AR queue and denial category, with its current mapping. Unmapped values are highlighted, which supports the onboarding rule "bring every unmapped count to 0".
- Edits param overrides, with defaults shown.
- Default `as_of` = latest DOS or CheckDate in the data (the spec's blank-as_of rule).

Lab enablement: add `EnableCashForecast` to `LabCsvConfig`, beside the existing `EnableForcast` flag. With it on and `EnableForcast` off, Cash Forecast has replaced Forecasting Summary for that lab (Part 14).

## 7. Service, caching and performance

- **Load step** (costly): read claims + lines + fee schedule → standardise. Cache in `IMemoryCache` keyed by
  `(lab, dataVersion, configVersion)`. dataVersion = latest ClaimLevelData `RunId`/`InsertedDateTime`.
  Expire after a sliding 30 minutes.
- **Run step** (cheap, ~1 s for 14k claims in JS; C# should be faster): cache by `(load key, asOf, params hash)` so moving
  the what-if sliders replays quickly.
- Performance views and drill-downs are computed from the cached run on request.
- Measure the largest lab's claim count before go-live. If one lab is in the hundreds of thousands, load only the claims the model uses:
  DOS ≥ min(history_start, as_of − timely_filing_days − 1y) and insurance only.

## 8. UI (Views/CashForecast)

Same layout and content as the demo (`Cash_Forecast_Demo.html`), restyled with our theme and Chart.js:

**Cash forecast tab:** data-check banner → 4 cards (next 4 weeks, 13-week total vs last-13 actual
average, share from claims already billed, open claims given no value) → assumptions (as-of, denials-worked share,
volume %, include not-yet-billed, include paid-not-posted, advanced params, Apply/Reset) → stacked bar chart
of 13 actual weeks plus 13 forecast weeks → weekly table with cumulative column → by payer group → open-claim classes | non-paying
payers → payment patterns → back-test (date picker, default as_of − 91 days; forecast/actual/diff cards plus chart).

**Performance tab:** "how to read this" note → 4 cards (paid % of expected, # above, # below + $ short of mix,
13-week forecast) → View by / Break down by / Show (rating) / Sort / Min matured / search → index bar chart
(top 25, 1.0 line, capped at 2.0) → scorecard table (every KPI, rating badges) → row drill-down (monthly trend,
breakdowns by payer, panel and CPT). Views are offered only when their data exists (the CPT view needs lines).

Endpoints (all JSON, lab-scoped, authorized like other lab pages):
`GET /CashForecast?lab=` · `POST /CashForecast/Run` · `POST /CashForecast/Backtest` ·
`POST /CashForecast/Performance` (dim, by, filters) · `POST /CashForecast/Drill` ·
`GET /CashForecast/ExportExcel` · `GET /CashForecast/ClaimDetailCsv`.

As built (Part 9): every POST takes `{ lab, asOf?, params? }` (params = what-if overrides by snake_case name)
and returns `{ lab, configVersion, mappingReady, labEnabled, preview, dataReadAtUtc, result }`.
- **Run** (`refresh?`) → `ForecastView`: cards, weekly rows and totals, the last 13 weeks' actuals, the by-payer-group
  table, open-claim classes, non-paying payers, payment patterns, issue counts and the lab's dimensions. Claim detail is
  left out (export).
- **Backtest** (`backtestAsOf?`, default as-of − 91 days) → `BacktestView`: the result plus how many of its weeks
  had ended by the data date.
- **Performance** (`dim`, `by`, `show`, `minMatured`, `search`, `sort`, `limit`) → the rows after filters, and KPI
  cards computed over all rows.
- **Drill** (`dim`, `value`) → the row, its monthly trend and up to three breakdowns, following the reference rules.

The cards, tables, filters and drill rules are in `LRN.CashForecast/Views`, so the browser only renders. Errors:
400 for a bad request, 403 when the lab flag is off or the mapping is not ready (full admins get the data with
`preview: true`), 404 when the lab has no config or the drill value is not found, 502 when the lab's data
cannot be read.

Exports: an Excel workbook built with ClosedXML + `ExcelTheme` (Weekly, By payer, Open classes,
Non-paying, Patterns, Back-test, current Performance view, Claim detail). The claim-detail export
carries claim IDs, so it gets the same role gate as the other claim-level exports.

As built (Part 12):
- **Access**, for every endpoint: the lab must be one the user can see anywhere in the app (their LabName claims; full
  admins every lab except demo labs they are not assigned), with a database. An unknown or unassigned lab is a 400
  that does not say which. The four read-only POSTs are on `ViewOnlyRoleFilter`'s default allow list, so view-only
  roles (Lab User) can use the page.
- **Downloads** are GETs with the run in the query string: `lab`, `asOf`, `params` (the what-ifs as a JSON object),
  plus `backtestAsOf` for the workbook and `dim`, `by`, `show`, `minMatured`, `search`, `sort` for the Performance
  sheet and CSV. The page's **Download** menu sends what is on screen, fetches the file, and shows any error in the
  page. Responses are `Cache-Control: no-store`.
  - `ExportExcel`: Summary (run details, headline, parameters with what-ifs marked, data checks), Weekly (+ last 13
    weeks' actuals), By insurer group (reconciling rows as on the page), Open claims, Insurers that do not pay, Payment
    patterns, Back-test, Performance (up to 20,000 filtered rows), and Claim detail when allowed.
  - `WeeklyCsv`, `ClaimDetailCsv`, `PerformanceCsv`: the reference's columns and rounding. Claim detail's weekly
    amounts are the claim's own forecast before the denial and paid-not-posted shares, as in the reference. Text cells
    that a spreadsheet would run as a formula get a leading apostrophe. The files are UTF-8 with a BOM.
  - Claim-level data (the CSV and the workbook's sheet) needs a full admin or a role in `CashForecast:ClaimExportRoles`.
    Each claim-level download is logged with the user and the claim count.
- **Menu**: Analytics > Cash Forecast (`03_CashForecast_Menus.sql`). It is shown only while the active lab has
  `EnableCashForecast`: `CashForecastMenu` filters a copy of the cached role menu, and the fallback navbar checks the
  same flag. The mapping screen links to the page. The Report Board entry ("Cash Forecast") stays hidden until Part 13
  writes its tracker column.

Menu: a `MenuItems` SQL script (same pattern as FeeSchedule_Setup.sql) and a `ReportCatalog` entry.

### 8.1 Weekly workbook (as built, Part 13)

- **Where:** LRN.SnapshotGenerator (`CashForecast/`), not LRN.ReportWorker. The ReportWorker serves the on-demand user
  queue: it has no schedule, keeps its files 7 days and deliberately has no LRNMaster connection. The forecast needs
  LRNMaster for the mapping and fee schedule, and the job writes the report tracker. The SnapshotGenerator already has
  LRNMaster and the snapshot store, and runs the weekly per-lab Revenue Analysis build the same way.
- **Which week:** the forecast reads the lab's live database, so only the week the lab holds can be built. Each poll
  reads the newest RunId in `ClaimLevelData` and builds it once that run is in `dbo.ReportSnapshotRun` (not
  InProgress), if it has no workbook. If the RunId changes during the build (a new load started), nothing is stored.
- **What:** `CashForecastWorkbookBuilder`, the code behind the page's **Download > Excel workbook**. It runs at the
  lab's default as-of with no what-ifs, the default back-test (as-of − 91 days) and Performance view, and never
  includes the Claim detail sheet. Each build reads the lab fresh into its own cache, dropped afterwards.
- **Stored:** `<BlobPrefix>_CASHFORECAST.xlsx` under the week's run, so retention removes it with the run. It is
  indexed in `dbo.ReportSnapshotFile` (ReportCode CASHFORECAST, ResultSetName Workbook), with
  `CashForecastWeeklyInfo` as SchemaJson: as-of, expected total, claims, back-test, mapping version.
- **Status:** "Cash Forecast" in `dbo.ReportsWorkflowTracker` (Success with the week's figures in Remarks, or Failed
  with the reason), which fills the Report Board column. Failed tries are capped per run until the service restarts.
- **On the page:** the Download menu lists the lab's last 8 stored workbooks, with the same lab access as the page.

## 9. Delivery phases

| Phase | Scope | Done when |
| --- | --- | --- |
| P1 | `LRN.CashForecast` port + golden tests | Golden test passes, money to the cent and performance to 1e-6 |
| P2 | Source repository, fee-schedule pricing, work-status derivation, config table and screen, data-checks page | One pilot lab loads with 0 unmapped values |
| P3 | Cash forecast tab + back-test | Pilot lab back-tests within ±10% on 2 dates (spec acceptance) |
| P4 | Performance tab + drill-down | Views reconcile: rows add up to the 13-week total |
| P5 | Excel export, weekly snapshot (LRN.SnapshotGenerator, §8.1), retire old Forecasting Summary | Sign-off from billing |

## 10. Open items

- **O1 payment_date.** `CheckDate` is the *last* payment date. For multi-payment claims, timing shifts later. Option: use the earliest LineLevelData `PostingDate`/`CheckDate`. Measure on the pilot lab with the back-test.
- **O2 fee-schedule coverage.** CLFS has no rate for some lab codes (Indicator L = local, rate 0). Report unpriced lines and their share of charge. Decide whether to fall back to the lab's historical median allowed for those CPTs.
- **O3 denial-code lists.** Confirm the HARD_DENIAL and PATIENT_RESP code lists with billing; seed them from the denial category master.
- **O4 pilot lab.** Choose a lab with ≥ 15 months of DOS and payment dates, preferably one on AR Workbench.
- **O5 walkthrough video.** Not reviewed: it could not be decoded on the build server. Confirm it adds nothing beyond the spec and demo.
