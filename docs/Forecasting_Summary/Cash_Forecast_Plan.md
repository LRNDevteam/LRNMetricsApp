# Cash Forecast & Performance — build plan

Design: [Cash_Forecast_Design.md](Cash_Forecast_Design.md). Deployment: [Cash_Forecast_Deployment.md](Cash_Forecast_Deployment.md). The parts are built in order. Mark each one
done as soon as it is finished, with the date and a one-line note.

Status: ☐ not started · ◐ in progress · ☑ done

## Stage 1 — Engine (LRN.CashForecast, no database, no UI)

| # | Part | Ports / builds | Done when | Status |
| --- | --- | --- | --- | --- |
| 1 | Foundations | Constants (statuses, classes, age buckets, dimensions), `ForecastParams` + overrides, `LabForecastConfig` (JSON), date / median / CSV helpers | Builds; config example loads | ☑ 2026-12-18. `LRN.CashForecast` project + 18 foundation tests pass |
| 2 | Standardiser | `standardise`, `standardise_lines` → `StdClaim`, `StdLine`, issue counts | Golden `standardise_issues` and `line_issues` match | ☑ 2026-12-18. Golden issues match (306 paid without payment_date; 0 line issues) |
| 3 | Forecast run | `run` (non-paying payers, payer groups, timing rates, yield, streams A/B/C, totals, groups, classes, detail) | Golden live totals, 13 weekly rows, classes, groups and the first 25 detail rows match | ☑ 2026-12-18. Golden live run matches ($128,201.63; 1,878 in forecast) |
| 4 | Back-test | `actual_weekly`, `backtest` | Golden back-test from 2026-08-28 matches | ☑ 2026-12-18. $110,931.08 vs $121,765.33 (−8.9%), weekly rows match |
| 5 | Performance | `_units`, `performance` (KPIs, mix benchmark, index, rating, forecast split) | All 8 golden performance views match to 1e-6 | ☑ 2026-12-18. 8 views match; rows add up to the forecast; spec's weak performers found. 43 tests pass in total |

Tests: `tests/LRN.CashForecast.Tests` (xUnit). Parts 2–5 each add their golden checks.

## Stage 2 — Lab data and configuration

Pilot lab: **PCRLabsofAmerica**.

| # | Part | Builds | Done when | Status |
| --- | --- | --- | --- | --- |
| 6 | Lab config store | `LRNMaster.dbo.CashForecastLabConfig` (+ history), repository, `test_category_map` and `denial_code_work_status` keys, `EnableCashForecast` lab flag | Config can be saved and read for a lab | ☑ 2026-12-18. `CashForecastLabConfig_Setup.sql` (seeds PCRLabsofAmerica, disabled) + `SqlCashForecastConfigRepository` (version check, history, `Validate()` before save). Script and repository verified on a scratch LocalDB; 62 engine tests pass. **Script not yet run on LRNMaster** |
| 7 | Source repository | Read ClaimLevelData + LineLevelData, price lines from `LRNMaster.dbo.FeeSchedule` × units, derive work_status (AR Workbench queue → denial codes → NONE), emit raw rows for the Standardiser | Pilot lab loads; data checks listed, including unpriced CPTs | ◐ 2026-12-18. `SourceMapper` (LRN.CashForecast/Source) + `SqlCashForecastSourceRepository`. Golden sample replayed through the mapper gives identical engine results ($128,201.63); SQL verified on scratch LocalDB with the real lab + ARWB schemas; 102 engine tests pass. **Pending: first read of PCRLabsofAmerica** |
| 8 | Config screen | Admin screen: distinct raw values per map with their mapping (unmapped highlighted), param overrides | Pilot lab reaches 0 unmapped values | ◐ 2026-12-18. Master Values > Cash Forecast Mapping (`CashForecastConfigController`, `cash-forecast-config.js`; full admins). Built on `MappingReview` + `MappingSuggestions` (LRN.CashForecast/Source) and a 30-minute lab-rows cache. It shows a test forecast on every edit, version-checked save, history with "load into editor", and the menu row in the setup script. 123 engine tests pass; page driven headless on the golden payload. **Pending: map PCRLabsofAmerica on the real data** |

## Stage 3 — Service and UI

| # | Part | Builds | Done when | Status |
| --- | --- | --- | --- | --- |
| 9 | Service + API | `CashForecastService` (load cache + run cache), `CashForecastController` JSON endpoints (Run, Backtest, Performance, Drill) | Endpoints return the golden numbers on sample data | ☑ 2026-12-18. `CashForecastService` (prepared lab keyed by data read + config version; runs, back-tests and performance views cached by as-of + what-if params, 30-min sliding, one computation per key) + `CashForecastController` (POST Run / Backtest / Performance / Drill; lab flag + mapping-ready gate, full admins preview). Cards, payer-group table, filters/sort and drill rules in `LRN.CashForecast/Views` (`PreparedLab`, `ForecastQueries`). 148 engine tests pass; API harness on the golden replay: 40/40 ($128,201.63; back-test $110,931.08 vs $121,765.33; Lakeside drill 0.54) |
| 10 | Forecast tab | Page, cards, assumptions, chart, weekly table, by payer group, classes, non-paying payers, patterns, back-test | Pilot lab back-tests within ±10% on 2 dates | ◐ 2026-12-18. `CashForecast/Index` + `wwwroot/js/cash-forecast.js` (Chart.js): cards, assumptions (as-of, denial share, volume, unbilled, paid-not-posted, advanced params as page-only what-ifs; a refused value rolls back), weekly chart and table, by payer group (reconciled with a "recent DOS not yet billed" row), classes, non-paying payers, patterns, back-test with ±10% badge. Lab list = labs switched on (admins: all, with a preview badge); re-read for admins only. Driven headless on the golden API responses: all checks pass (sample back-test −8.9%). **Pending: back-test PCRLabsofAmerica on 2 dates after deploy** |
| 11 | Performance tab | View / break down by, filters, index chart, scorecard, drill-down | Rows of every view add up to the 13-week total | ☑ 2026-12-18. Performance tab (`wwwroot/js/cash-forecast-performance.js`): KPIs, view / break down by (the lab's dimensions), show / sort / min matured / search, top-25 index chart (capped 2–3, line at 1.00), scorecard (300 rows), drill-down (monthly trend + up to 3 breakdowns). Scores the forecast shown (same as-of and what-ifs), loads when the tab is opened. Table rows no longer carry the monthly trend (payer × CPT 397 KB → 163 KB). All 49 views of the sample add up to $128,201.63 (new test; 149 tests pass); tab driven headless on the golden API responses, all checks pass |
| 12 | Exports, menu, access | Excel (ClosedXML + ExcelTheme), weekly and claim-detail CSV, MenuItems script, ReportCatalog, role gate on claim-level export | Export opens with every sheet; menu shows only for enabled labs | ☑ 2026-12-18: workbook (8 sheets, plus Claim detail when allowed), weekly, performance and claim-detail CSVs with reference columns; claim-level downloads gated by `CashForecast:ClaimExportRoles` (full admins always) and logged; `CashForecast_Menu.sql` (Analytics, after Forecasting Summary); menu hidden unless the active lab has the flag; ReportCatalog entry. Also fixed: user lab scoping on the page, API and downloads, and Lab User POSTs. Checked on the golden sample: workbook opened with ClosedXML, all sheets checked against the golden numbers; API harness 95/95; page headless; menu script run twice on a LocalDB scratch database (then dropped). Production menu script still to be run by you (deployment §5) |

## Stage 4 — Rollout

| # | Part | Builds | Done when | Status |
| --- | --- | --- | --- | --- |
| 13 | Scheduled snapshot | ~~ReportWorker generator~~ LRN.SnapshotGenerator job: weekly run + Excel per enabled lab | Runs on schedule for the pilot lab | ◐ 2026-12-18: built in LRN.SnapshotGenerator, not the ReportWorker. The ReportWorker is the on-demand user queue: it has no schedule, keeps files 7 days and deliberately has no LRNMaster connection, which the mapping, fee schedule and tracker need. The SnapshotGenerator already runs the weekly per-lab Revenue Analysis build the same way. `CashForecastWeekly` worker: for each lab with `EnableCashForecast`, the mapping marked ready and a file in `Labs\`, it builds the week the lab database holds once the master file processor has indexed that run. The workbook is the page's Excel at the default as-of with no claim detail, built by the same `CashForecastWorkbookBuilder`, and stored as `<BlobPrefix>_CASHFORECAST.xlsx` (indexed CASHFORECAST, goes with the run's retention). The Report Board gets "Cash Forecast" Success/Failed. A week is skipped if a new load starts during the build; tries are capped. Commands: `--cashforecast-once` (and `--once`). The page's Download menu lists the last 8 stored workbooks. Added `CashForecast_ReportType.sql`. Checked on the golden sample: weekly job end to end on a LocalDB scratch database (dropped) with a local-folder store, 33/33 (built, $128,201.63, back-test, index row, tracker, superseded, failed/give up, web list/read, script idempotent); API harness 112/112; page headless; unit tests 83 + 58 + 149. Off by default (`CashForecastWeekly:Enabled`). Still to do: run the script, switch on, and see the pilot lab's first scheduled build (deployment §6) |
| 14 | Retire old page | Remove Prediction/ForecastingSummary once billing signs off | Sign-off recorded | ◐ 2026-12-21: retirement is ready per lab and reversible; **nothing is deleted, because billing has not signed off** and Part 10's back-test on real data is still open. A lab is retired by setting `EnableForcast` to false while `EnableCashForecast` is true (`LabCsvConfig.ForecastingSummaryRetired`): the old page and its Excel link then open Cash Forecast, both navbars drop Forecasting Summary, and the card on Prediction Analysis offers Cash Forecast. Labs without both settings are unchanged. 15 new tests (menu, redirects, rendered views) pass. Still to do: billing sign-off per lab, recorded in deployment §7, then the code removal listed there once every lab has moved |

## Step-by-step build guide (2026-12-22)

[Insurance_cash_forecast_step-by-step_build_guide.docx](Insurance_cash_forecast_step-by-step_build_guide.docx) restates the model in
seven steps. The engine already followed it; no forecast number changed. Checked and changed on 2026-12-22:

- `tests/LRN.CashForecast.Tests/BuildGuideTests.cs` (35 tests): every figure in the guide's "Check each step" section,
  its worked examples (unpaid weeks, the weeks 13–17 range, claim SL-013326, stream 2 and 3 for Blue Shield Plan A,
  include_unbilled 0 and volume 1.1, the yield cut-off dates) and rules 3 to 5 on made-up data, which the guide says need
  their own test data. All pass; 184 engine tests in total.
- Step 5.3 warning: the run reports the paid claims behind the overall yield (`YieldPaidClaims`, `YieldTooFewPaid`); the
  page shows "Do not use this forecast" and the workbook's Summary a yield warning when there are fewer than
  min_paid_for_yield.
- Wording from the guide on the page and in the workbook: the report lines of step 7.5 (Open claims, in forecast ·
  Denials being worked · Paid, not posted · Recent tests not yet billed · Future tests), insurer group, history claims,
  claims already sent, insurers that do not pay (sheets "By insurer group", "Insurers that do not pay"), and the
  parameter labels of step 1.3. CSV column names are unchanged (the script's names).

Open questions from the guide, for the model owner:
1. Blank as-of date: this module uses the latest test or payment date in the data (as the demo dashboard does).
2. Settings checks: what-ifs on the page are refused when unusable (a share outside 0–1, horizon outside 1–52, run_rate_weeks or yield_months below 1), but parameters saved on the mapping screen are only checked for being numbers. Should saving use the same limits?
3. Filing limit: one limit for every insurer (timely_filing_days). Does any client need one per insurer?

## Forecasting Model Clarifications (2026-12-24)

The folder was re-copied on 2026-12-24. The build guide (now also saved as "Insurance cash forecast - step-by-step build
guide.docx") has the same text as the one already built. The spec and the developer package are unchanged. The new file
is [Forecasting Model Clatifications.docx](Forecasting%20Model%20Clatifications.docx). Its four answers:

| Question | Answer | Done |
| --- | --- | --- |
| Aging from DOS or billed date? | A setting for both; with billed date, the paid rate % also from billed date | ☑ 2026-12-24: new parameter `aging_basis` = `dos` (default, the reference engine) or `billed`. With `billed`, a claim's age, its time to payment, the weekly paid rates learned from history, "paid by week N", median days to pay and the performance maturity all count from FirstBilledDate. Shown on the page ("Age claims from", a what-if), in the mapping screen's parameters and in the workbook's Summary |
| Where does the expected amount come from? | Historical data for the payer group and panel, per CPT, mode (the amount paid most often), summed per claim | ☑ 2026-12-24: new config key `expected_amount_method` = `historical_mode` (blank = this) or `fee_schedule`. Per CPT: the most frequent paid amount per unit in the lab's paid lines for the claim's payer + panel, × units, summed per claim (`LRN.CashForecast/Source/PaidModes.cs`). Picked on the mapping screen; the data checks count lines priced at each level |
| Client statuses: the Claim Status we have? | Use claim status in the master file | ☑ already: `ClaimLevelData.ClaimStatus` through `status_map` |
| Work status such as Denial – In Progress? | Need to be clarified | ◐ unchanged: AR Workbench queue, then denial codes, then NONE (design §5.1). Waiting for the answer |

Decisions made where the clarifications were silent (change them if the model owner disagrees):
- Billed date missing under `billed`: the claim is aged from its DOS; the page and the Summary show how many claims this affects.
- Under `billed`, these stay on DOS: timely filing (filing limits count from the DOS), the history and yield windows, the run-rate weeks, recent tests not yet billed, and the performance months. Recent and future tests (streams B and C) use the paid rates learned from billing, starting in their test week. That puts them a few days early, by the time from test to billing.
- Mode levels: payer + panel + CPT, then payer + CPT, then CPT over all payers, then the fee schedule. A level needs `expected_mode_min_paid_lines` paid lines (blank = 5). The payer stands in for the payer group, so small payers fall through to the all-payer level, as the forecast pools them. Payer alias and case merging apply first.
- Mode details: amounts are per unit, to the cent; ties go to the higher amount; a paid line is any line with an insurance payment above 0.
- The mode uses the whole extract, so a back-test also sees amounts paid after its date. That affects the amount per CPT, not the timing.
- Golden numbers are unchanged: the reference sample's expected amounts are fee-schedule prices, so the replay tests set `fee_schedule`, and `aging_basis` = `dos` reproduces $128,201.63.

Checked: `tests/LRN.CashForecast.Tests/ClarificationTests.cs` (18 tests: parameter reading, ages and fallback, paid rates and days to pay from billing, timely filing on DOS, performance maturity, golden runs under both bases, the mode with levels, ties, units, alias, fee-schedule-only). Engine 202/202, SnapshotGenerator 83/83, dashboard 368/371 (the same 3 Excel pivot failures as before, in files this work does not touch).

**Numbers will change for a lab** whose saved mapping has no `expected_amount_method`: blank now means `historical_mode`. To keep the fee-schedule price, choose "Fee schedule × units" on the mapping screen and save.

## Expected payment by payer group (brief of 2026-12-24, pilot lab PNC)

Brief: "Forecasting Summary: Update Expected Payment Calculation". Built in the Cash Forecast engine (the old Forecasting
Summary takes its expected amount from upstream). Answers given: Other Payers below the minimum too → no expected payment,
flagged; a claim with paid, written-off and open CPTs → no expected payment at all; paid CPTs of written-off claims count in
the history; groups shared, settings per lab; ties → the most recently posted amount; Medicare one group; lookback by DOS
(the LIMS received date is not used for now).

| Piece | Done |
| --- | --- |
| Engine: config keys `expected_amount_method` = `payer_group_mode`, `lookback_weeks` (15), `lookback_date` (`dos` / `ingested`; `received` refused for now), `min_payments` (20), `write_off_statuses` | ☑ 2026-12-29. `PayerGroupMap`, `PayerGroupModes`, `SourceMapper` (write-offs, notes, checks), `StdClaim` / `Standardiser` (status override, note, reason, group). `PayerGroupModeTests` (18) cover the brief's cases: $100×25 vs $150×15, 20 vs 19 payments, Other Payers below 20, ungrouped payer, tie by posted date, lookback weeks / date / minimum, written-off claim with reason, 4 paid + 6 written off → PAID, paid + written off + open → none, written-off paid lines in the history |
| SQL, split by where it runs: `Database/CashForecast/LRNMaster/01..05`, `LabDatabase/01` (read-only check), `PNC/01` (initial config). No PCR Labs of America seed | ☑ 2026-12-29. Run twice on a scratch LocalDB with the real Lab Insurance Master names (4,272 payers grouped; second run changes nothing; an admin's grouping survives auto-assign). The lab check ran read-only on PNC: READY. **Not yet run on LRNMaster** |
| Payer groups: 17 groups, 145 rules (from the Payer Matching Engine's families plus Medicare, Medicaid, Tricare / VA, Workers Comp, Self Pay); `usp_CashForecastPayerGroup_AutoAssign` is insert-only | ☑ 2026-12-29. PNC's 350 payers: Other Payers keeps 146 small payers, 3,060 of 150,142 claims |
| PNC config: every ClaimStatus, PayerType and AR Workbench queue mapped; the four "Written Off" statuses | ☑ 2026-12-29. `PncSetupConfigTests` parses and validates the script's JSON |
| Reader: optional columns read only when present (PNC has no PanelType); claim Status, WriteOffReason, InsertedDateTime, line Status, PaymentPostedDate now read | ☑ 2026-12-29. Checked read-only on PNC; `CashForecastSourceSqlTests` |
| Dashboard: load the payer groups, pass them to the engine, version in the cache key, auto-assign a lab's new payers | ☑ 2026-12-31. `CashForecastPayerGroups.cs` (repository, snapshot + version, search, 5-minute cache dropped on every change); read only for `payer_group_mode` labs (page, mapping review, weekly workbook). New payers are grouped from a lab's data with the screen's **Group new payers** button (the Master File Processor hook, below, is still to do). PNC uses `group_panel_mode` (below), so its numbers do not depend on the groups |
| Admin > Forecasting Summary (tab 1 settings, tab 2 grouping with search suggestions, multi-assign, new-payer notice) | ☑ 2026-12-31. `CashForecastAdminController` (full admins only), `Views/CashForecastAdmin`, `cash-forecast-admin.js`. Tab 1: method, lookback date / weeks / months, minimum payments, write-off statuses picked from the lab's Status / Claim status / line Status values, write-off by reason; saved as a new config version (Mapping ready kept). Tab 2: groups with payer counts, search by name and through a group's rules (BCBS → every Blue Cross / Anthem payer; Aetna → Meritain, Coventry), select many → move or confirm, add a group, group a lab's new payers; notice with a link here and on the mapping screen. `CashForecastAdminTests` (25); SQL run on a scratch LocalDB (seed, auto-assign, move, confirm, admin move kept, duplicate / unknown group refused, audit) and dropped |
| Page: the demo's Assumptions filters regenerate the report; settings in use shown; "No expected payment" section; write-off reason in the workbook | ◐ not started |
| Master File Processor: call the auto-assign procedure with each load's payer names | ◐ not started |
| Before / after for a few PNC claims | ◐ after the dashboard wiring |

Decisions to confirm: written-off claims get expected 0, so they also leave the timing and yield history (PNC: about 30,000
"Paid (Written Off)" claims); Aetna Better Health is in Aetna and Healthy Blue in Blue Cross Blue Shield, Amerigroup /
Wellpoint / Simply are their own group; a carrier's Medicare Advantage plan goes with the carrier; Self Pay / Client Bill
is its own group so it never sets the Other Payers amount.

## Match the PNC reporting team's forecast (2026-12-30)

Reference: `docs/Forecasting_Summary/PNC_Forecasting` (PNC_Cash_Forecast_12.17.2026, PNC_Forecast_Parameters_Validation_12.17.2026,
and the 12/23/2026 claim and line files it was built from). PNC now uses their method; `payer_group_mode` (above) stays
available for other labs.

| Gap found (reference vs our PNC config) | Fix | Done |
| --- | --- | --- |
| Expected amount: mode per **forecast** payer group (own group at 200+ history claims, else "All other paying payers") + **panel** + CPT, line payment (not per unit), 9 months by DOS, check date ≤ as-of, tie → higher, none → 0. We had LRNMaster groups + CPT, 15 weeks, min 20, Other Payers fallback, per unit, tie → latest | New `expected_amount_method` = `group_panel_mode` (`GroupPanelModes`), `lookback_months` | ☑ 2026-12-30 |
| Own group counted before the expected-amount test (UMR, CareFirst Community, Maryland Physicians Care stay own groups) | Engine param `group_count` = `history` (default `expected` = reference engine) | ☑ 2026-12-30 |
| Written off = any WriteOffReason (50,672 claims), not the Status list; the claim keeps its amount and stays in the payment history (we zeroed it, dropping ~30,000 paid claims from rates and yield) | `write_off_by_reason`; class "Excluded: written off" | ☑ 2026-12-30 |
| Carelon not credentialed: unpaid claims excluded, out of the history, new tests at $0 | `not_credentialed_payers`; class "Excluded: payer not credentialed" | ☑ 2026-12-30 |
| Work status from the billing Status column (Hold → on hold; Paid… → paid not posted 0%; Denied… / Rejected / ClaimStatus denied / Draft… / Missing Info → 50%; else 100%), not the AR Workbench queues (which made noncollectible queues hard denials) | `work_status_rules` | ☑ 2026-12-30 |
| Yield and run-rate by payer group + panel (PNC has no PanelType: everything was "All") | `test_category_from_panel` | ☑ 2026-12-30 |
| A claim with any insurance payment is finished, even with a check dated after as-of | `group_panel_mode` marks it PAID | ☑ 2026-12-30 |
| Not insurance by payer name (Self Pay, CLIENT BILL, Missing Info); PayerType not used | PNC `payer_type_map` | ☑ 2026-12-30 |
| Line check date | Reader reads `LineLevelData.CheckDate` when present | ☑ 2026-12-30 |

Parity (engine run on the reference's own seed files, as of 12/17/2026): 13-week total **$1,262,989.755961873** = the
workbook's to the last digit; open billed $211,109.90, denials / drafts / missing info $29,059.03, recent tests $120,091.41,
future tests $902,729.42, week 1 $67,417.58, week 13 $98,863.64; 47,278 history claims, overall yield 0.92993. Per claim: all
149,129 expected amounts and payer groups equal; all 8,108 open claims we list have the same class, expected amount, yield
and weekly cash (largest difference 7×10⁻¹²). The workbook's Claim Detail also lists 7 patient-responsibility claims that
our engine closes by status ($0 either way). Our earlier PNC config gave $1,311,156 on the same files.
`GroupPanelModeTests` (9) and `PncSetupConfigTests` cover the rules; the other labs' golden tests are unchanged.

Still different by design: the reporting team shows drafts and missing info as their own classes; we count them under
"Denial being worked" (same 50% share, same total).

**As-of fix (2026-12-31).** On the live PNC data the page showed $0 everywhere: 8 claims have a CheckDate of 12/31/2049, and the
blank as-of took the latest date in the data, so nothing was in the 9-month history. The as-of default now ignores dates after
today (the page lists the claims as "dos or payment date after today"); PNC's becomes 12/24/2026. A configured as_of is unchanged.
`ForecastQueriesTests.Dates_after_today_are_ignored_for_the_as_of`.
Second half of the fix (2026-12-31): `SourceMapper.Map` picks its own as-of for learning the expected amounts and still took
2049, so every amount was 0 (6,037 open claims "no expected amount", $0 forecast). It now ignores dates after today too
(`GroupPanelModeTests.A_blank_as_of_ignores_dates_after_today_when_learning_the_amounts`). Run on the live PNC database
(150,142 claims, read only): as of 12/24/2026, 13-week total **$1,264,207.33** (open billed $191,543, denials $53,116 before
the 50% share, recent tests $139,414, future tests $906,692; 46,611 history claims, yield 0.93066). As of 12/17/2026 on today's
data: $1,193,990.42; future tests ($902,849) and denials match the reporting team's run, open billed is $50K lower because
claims paid in the week to 12/24 (about $45K) are closed in today's data.

**Every sheet of the reporting team's workbook on the page (2026-12-31)** ☑. Amounts are shown in full (no $K/$M). New tabs:
Not yet billed (normal week, billed and missing per recent DOS week, yield, recent and future cash by week), Rates & payment
chance (weekly rates by group and age; chance per forecast week for ages 0–52), Claim detail (all open billed claims, paged,
filters; claim-export right only: POST `/CashForecast/ClaimRows`), Not credentialed (their "Carelon Impact": forecast with the
rule vs every payer credentialed, last 13 weeks' deposits split, past-date checks), Monthly trend, Assumptions & how it works
(with reconciliation checks). Forecast tab: Carelon and back-test notes, chart data table, back-test on two dates (as-of − 91
and − 182 days) side by side. Data from POST `/CashForecast/Sheets` (`ForecastSheets`, `ForecastSheetsTests`).
Calculation fix found doing it: actual deposits (card "last 13 weeks", chart, back-test actual) now leave out not-credentialed
payers, as the reporting team does ("Carelon is left out of both sides"); before, Carelon's ~$790K was in the actuals but
forecast at $0. On live PNC as of 12/17: back-test week 1 actual $89,383.40 = theirs; 06/18 back-test +60.1% (theirs +61%);
with Carelon 06/18 +28.7% (theirs +29.2%); 09/17 −5.4% (theirs −1.9%, newer data). Labs without not_credentialed_payers are unchanged.

**Page redesign, top lab filter, Excel-only download, AI summary (2026-12-31)** ☑.
- Look: `wwwroot/css/cash-forecast.css` (scoped to the page): cards, KPI tiles, underline tabs, sticky table headers, scrolling
  tables. Weekly rates and payment chance are grids with equal-width columns, the payer group column fixed on the left, a
  "Claim age (weeks since the test)" / "Forecast week ending" header band and teal shading by rate. No number changed.
- Lab: the page has no lab picker; it shows the lab chosen in the lab menu at the top (?lab=, else the shared cookie, the same list
  as that menu). A lab without Cash Forecast gets a message listing the user's labs that have it.
- Download: one **Download Excel** button for the whole page (the CSV items are gone from the page; the CSV endpoints stay). The
  workbook follows the tab order: Summary (now with the page's notes), Weekly (not-credentialed deposits shown apart), By insurer
  group, Open claims, Insurers that do not pay, Payment patterns, Back-test (both dates), Not yet billed (summary, recent and future
  by week), Weekly rates, Payment chance, Claim detail (claim-export right only), Not credentialed, Monthly trend, Assumptions,
  How it works (with the 4 checks), Performance. Stored weekly workbooks stay under the button's arrow. The weekly SnapshotGenerator
  workbook gets the same sheets (no claim detail). Live PNC (as of 12/24, nothing written): 14 sheets, 232 KB, every check Match.
- AI (optional, off by default): replaced on 2027-01-01 by the key insights below.
- Tests: `CashForecastPageWorkbookTests`.

**AI key insights on every tab, forecast loading (2027-01-01)** ☑.
- Each tab (Forecast, Not yet billed, Rates & payment chance, Claim detail, Not credentialed, Monthly trend, Assumptions & how it
  works, Performance) starts with a **Key insights (AI)** box: a headline and 3 to 5 insights, each tagged Working well, Context,
  Watch, Risk or Next step; the Forecast tab also gets a confidence (high / medium / low from the back-tests and yield warning).
- Written when a tab is opened, from that tab's numbers only, and again when the as-of, the what-ifs, the back-test dates or the
  Performance view change; cached with the run for 30 minutes. A loading state shows while the model writes; an error offers Try again.
- **Hide / Show** on any box applies to every tab and is remembered in the browser; hidden boxes make no AI calls.
- POST `/CashForecast/AiInsights` (`tab`, plus the back-test dates or the Performance view) replaces `/CashForecast/AiSummary`.
  Aggregates only, never claim IDs or rows; Claim detail insights need the claim-export right. The model never computes or
  changes the forecast. Same switch and key as before: `CashForecast:Ai:Enabled` plus `lrn-foundry-api-key` / FOUNDRY_API_KEY.
- Forecast loading: a skeleton of the cards, chart and table shows on the first load; later recalculations (what-ifs, as-of)
  show a "Recalculating the forecast…" bar over the page.
- Tests: `CashForecastPageWorkbookTests` 18 (per-tab facts have no claim IDs, the checks match, tab names, the answer parser).

Decisions to confirm: (1) PNC follows the reporting team (9 months, forecast groups + panel, no 20-payment minimum), not the
2026-12-24 brief's 15 weeks / shared groups / 20 payments; switching back is one config value. (2) Carelon stays at $0
(it paid $769,878 in the last 13 weeks; the reporting team's Carelon Impact sheet puts the total at about $2.13M with it).
(3) Duplicate accession numbers (1,373 open claims, $319,816 expected) are still counted, as in the reference.
