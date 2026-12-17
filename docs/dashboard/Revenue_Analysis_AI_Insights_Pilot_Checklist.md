# Revenue Analysis AI Key Insights: Cove pilot checklist

Spec: [`Revenue_Analysis_Weekly_Build_and_AI_Insights_Spec.md`](Revenue_Analysis_Weekly_Build_and_AI_Insights_Spec.md), step 10.
Service: `LRN.SnapshotGenerator` (README: "Weekly Revenue Analysis page").

**Pilot:** Cove (LabId 4) only, for 2 weekly runs. The build with the pilot settings has:
- `RevenueAnalysisWeekly:Enabled` and `RevenueAnalysisWeekly:AiInsights:Enabled` set to `true` in `appsettings.json`;
- `"RevenueAnalysis": { "Enabled": true, "AiInsights": true }` in `Labs\Cove.json`. Every other lab file has both
  `false`, so no other lab is built.

Who does what: **Ops** = whoever deploys and runs the service on the worker server. **Reviewer** = an RCM analyst
who knows Cove's accounts. **Admin** = a full admin in LRN Metrics.

## 1. Before deploying (Ops)

- [ ] Commit `docs/dashboard/Revenue Dashboard.md` (the prompt). The worker build copies it to
      `Prompts\revenue-analysis-insights.md`; the build fails without it.
- [ ] Run on LRNMaster, in this order (both are safe to run again):
      1. `Database/LRN.SnapshotGenerator/Create_RevenueInsightRun.sql`
      2. `Database/LRN.SnapshotGenerator/Create_RevenueAnalysisRebuildRequest.sql`
- [ ] Key Vault `kv-lrnmetrics-prod` has the secret `lrn-foundry-api-key`, and the service's identity has
      **Key Vault Secrets User** on the vault.
- [ ] Headless browser on the worker server, either:
      - as the account the service runs as: `LRN.SnapshotGenerator.exe --install-browser` (needs internet once); or
      - `RevenueAnalysisWeekly:Playwright:Channel` set to `"msedge"` (uses the server's Edge, no download).
- [ ] Decide on Teams alerts for the pilot: set `Notifications:Teams:Enabled` to `true` in the worker's
      `appsettings.json` to receive them (the webhook is already in the vault). Recommended for the pilot.
- [ ] Publish both the worker (`LRN.SnapshotGenerator`) and the web app (`LabMetricsDashboard`). The web app has the
      Rebuild buttons and the admin snapshot viewer note.

## 2. Checks on the server, before the service runs (Ops)

Run these from the worker's folder. The worker is a Windows (GUI) program: add `| Out-String` in PowerShell to see
its output.

- [ ] `LRN.SnapshotGenerator.exe --selftest | Out-String`: ends with "All self-tests passed." The three "AI stage"
      lines must say `ok`, not `SKIP` (`SKIP` means no browser started; fix the browser step above).
- [ ] `LRN.SnapshotGenerator.exe --ai-check | Out-String`: three `ok` lines. A `FAIL … Http: Foundry HTTP 400` line
      quotes Azure's reason (usually a schema the deployment rejects); stop and send it to the developer.
      Note the `cached` tokens on the second and third calls; they show Azure's prompt caching is working.
- [ ] One real Cove page through the whole AI step, **before** switching the service on:
      1. In LRN Metrics → Revenue Analysis → Custom dashboard (admin), build Cove from its latest weekly snapshot and
         **Download** the HTML. Custom dashboards carry no AI insights, so the page can be read.
      2. `LRN.SnapshotGenerator.exe --extract <page.html> | Out-String`: nine pages listed; no
         "Page script error" lines. **A script error means every week of Cove would get no AI insights.** Send the
         lines to the developer before going on.
      3. `LRN.SnapshotGenerator.exe --generate <page.html> | Out-String`: 9 page calls and the summary call. Look at
         the `checks:` column: a page that failed only on `figures` may mean the check rejects a correct figure. Send
         the line to the developer.
      4. Give `<page>.insights.json` to the Reviewer with the HTML (section 4). **The file names payers, clinics and
         providers with their figures: keep it on the server or in the team's secure share. Do not email it.**

## 3. Switch on (Ops)

- [ ] Restart the "LRN - Snapshot Generator" service. Settings in `appsettings.json` are read at start; the lab files
      are read again on every poll.
- [ ] Within `PollMinutes` (15), Cove's weeks from the last `LookbackDays` (14) days are built: up to 2 weeks, about
      10 AI calls each. To run a pass now instead: `LRN.SnapshotGenerator.exe --revenue-once | Out-String`.
- [ ] The service log (`Logs\snapshotgenerator-<date>.log`) shows, for each week:
      `Revenue Analysis Cove <run> (<week>): built - … AI insights ok` (or `partial` / `none` with the reason).
- [ ] LRN Metrics → Revenue Analysis → Cove: the week shows an **AI** badge (or **AI (partial)**). As an admin,
      hover over the badge to see the reason when it is not `ok`.

## 4. Review each pilot week (Reviewer)

Open the week from LRN Metrics → Revenue Analysis → Cove (**Use**, then open each page). The AI Key Insights are at
the bottom of each page, with "AI-generated from this week's figures · <model> · <date>". Check every page:

| # | Check | How |
|---|---|---|
| 1 | Every figure is on the page | Each dollar amount, percentage and count in the insights can be found on that page (tile, chart, table), allowing for rounding as the page shows it ($1.2M for $1,234,567). |
| 2 | The figure means what the insight says | The right payer / panel / CPT / clinic / provider, the right measure (billed vs paid vs balance), the right period. |
| 3 | Highest / lowest are really the highest / lowest | Compare with the chart or table they cite. |
| 4 | Blockers are real and worth acting on | Each "revenue blocker" is a genuine problem for Cove, not a quirk of the data; the "concentrated in" names are right. |
| 5 | Actions are sensible | Each action fits its blocker and is something the RCM team would do. |
| 6 | Nothing is claimed that the page does not show | No causes, trends or comparisons the page has no data for. "Not assessable" lists what really can't be judged. |
| 7 | Wording | Plain, no multipliers ("doubled", "3x"), nothing that would embarrass us in front of the client. |
| 8 | Filters | Apply any payer or date filter: the panel switches to the standard insights with "AI insights describe the full week; clear filters to see them". Clear it: the AI insights come back. |
| 9 | Provider tabs | Clinic and Referring Provider each show their own insights. |
| 10 | Account summary (Overview) | The top blockers match the pages they name; no amounts added up across pages. |

Record one row per page per week (keep this table in the team's secure share, not in the repo):

| Week | Page | Verdict (Accept / Minor issue / Wrong) | Which check failed | Notes (no patient data) |
|---|---|---|---|---|
| | overview | | | |
| | trends | | | |
| | payer | | | |
| | service | | | |
| | cpt | | | |
| | provider_clinic | | | |
| | provider_referring | | | |
| | claimstatus | | | |
| | denial | | | |
| | account summary | | | |

New Patients has no AI insights by design (it keeps its standard ones).

## 5. Each pilot week, the numbers (Ops)

On LRNMaster:

```sql
-- Calls of the week: status, tries, tokens, failure kinds
SELECT WeekFolder, PageId, Attempt, Status, PromptTokens, CachedPromptTokens, CompletionTokens, ReasoningTokens,
       DurationMs, ErrorText, CreatedOn
FROM dbo.RevenueInsightRun
WHERE LabName = 'Cove'
ORDER BY Id DESC;

-- Tokens per week (for the budget and the cost estimate)
SELECT WeekFolder, COUNT(*) AS Calls,
       SUM(PromptTokens) AS PromptTokens, SUM(CachedPromptTokens) AS CachedTokens,
       SUM(CompletionTokens) AS CompletionTokens, SUM(PromptTokens + CompletionTokens) AS TotalTokens,
       SUM(CASE WHEN Status IN ('retry', 'fallback', 'error') THEN 1 ELSE 0 END) AS FailedTries
FROM dbo.RevenueInsightRun
WHERE LabName = 'Cove'
GROUP BY WeekFolder
ORDER BY MIN(CreatedOn) DESC;

-- What each stored week says about its insights
SELECT r.WeekFolder, f.ReportCode, f.ResultSetName,
       JSON_VALUE(f.SchemaJson, '$.AiInsights') AS AiInsights,
       JSON_VALUE(f.SchemaJson, '$.AiInsightsNote') AS Note, f.CreatedOn
FROM dbo.ReportSnapshotFile f
JOIN dbo.ReportSnapshotRun r ON r.SnapshotRunId = f.SnapshotRunId
WHERE r.LabId = 4 AND f.ReportCode IN ('REVENUEANALYSIS', 'REVENUEINSIGHTS')
ORDER BY f.CreatedOn DESC;
```

- [ ] Record per week: total tokens, cached tokens, pages `ok` out of 9, the failure kinds. Copy the token figures
      into the spec (section 7, "Measure … for Cove") for the cost estimate.
- [ ] If a week is `partial` or `none` for a reason that has since been fixed (for example the browser), an Admin can
      use **Rebuild + new AI** on that week in LRN Metrics. **Rebuild** alone keeps the stored insights and makes no
      calls.

## 6. During the pilot: if something is wrong

| Situation | Do |
|---|---|
| An insight is wrong on a page | Note it in the review table. Nothing else is needed for the pilot: the developer tunes the prompt or the checks. |
| The insights must come off Cove's pages now | Set `"AiInsights": false` in `Labs\Cove.json` (read on the next poll, no restart). Then an Admin uses **Rebuild** on each affected week: with AI off for the lab, the page is rebuilt with the standard insights. |
| Stop all AI calls | Set `RevenueAnalysisWeekly:AiInsights:Enabled` to `false` and restart the service. Weekly pages are still built, with standard insights. |
| Stop the weekly build altogether | Set `RevenueAnalysisWeekly:Enabled` to `false` and restart. Pages already built stay available. |
| Every week is `none` with "script error(s)" | The page shows a browser console error the reader treats as fatal. Send the service log lines to the developer. |
| Every week is `none` with "weekly token budget" | The budget was set and is used up; raise or clear `AiInsights:WeeklyTokenBudget`. |

## 7. Sign-off and rollout

- [ ] Two pilot weeks reviewed: every page **Accept**, or only **Minor issue**s that the developer has addressed.
- [ ] No week with **Wrong** figures left unexplained.
- [ ] Tokens per lab-week recorded; `AiInsights:WeeklyTokenBudget` set to about (number of labs × measured tokens per
      lab-week × 1.5), so a normal week never reaches it and a runaway week stops.
- [ ] Sign-off by: ______________________ (RCM) and ______________________ (engineering), date __________.

Then, per lab: set `"RevenueAnalysis": { "Enabled": true, "AiInsights": true }` in its lab file (read on the next poll,
no restart). Add labs a few at a time and review each new lab's first week the same way.
