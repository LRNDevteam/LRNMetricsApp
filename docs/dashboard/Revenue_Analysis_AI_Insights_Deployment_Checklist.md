# Revenue Analysis weekly build and AI Key Insights: deployment checklist

For: whoever deploys LRN Metrics and the "LRN - Snapshot Generator" service, and whoever administers the Azure
resources. Spec: [`Revenue_Analysis_Weekly_Build_and_AI_Insights_Spec.md`](Revenue_Analysis_Weekly_Build_and_AI_Insights_Spec.md).
After deployment, the Cove pilot follows [`Revenue_Analysis_AI_Insights_Pilot_Checklist.md`](Revenue_Analysis_AI_Insights_Pilot_Checklist.md).

## 0. What runs where

```
LRN Metrics (IIS)            lists / opens / downloads the weekly dashboards; builds nothing
LRN - Snapshot Generator     when a week's master data is loaded: builds the week's page, reads it in a
  (Windows service)          headless browser, calls the AI, builds the page again with the insights,
                             stores everything. The only place pages and insights are made.
Azure OpenAI                 lrn-labmetrics-insights-resource / deployment gpt-5-mini-labmetrics
                             (the same resource and deployment LRN.AzBlobSync already uses)
Key Vault kv-lrnmetrics-prod lrn-foundry-api-key (AI key), Notifications--Teams--WebhookUrl (alerts)
LRNMaster                    dbo.RevenueInsightRun (new)
Snapshot blob container      the page, REVENUEINSIGHTS.json, REVENUESNAPSHOT.json.gz (same container as today)
```

**Nothing is deployed to Azure AI Foundry.** There is no agent, prompt flow, playground system message, index or
evaluation to create. The service calls the existing deployment's chat-completions API directly with:
- the system message = the prompt file shipped with the service (section 3);
- the user message = one page's figures (aggregates only, never claim rows);
- `max_completion_tokens` and `response_format` = a strict JSON schema built into the service.

It sends no temperature, no `reasoning_effort` and no `store`. Settings made in the Foundry playground (system
message, temperature, examples) are **not** used by these calls.

## 1. Azure checks (Azure admin), before deploying

### 1.1 Azure OpenAI deployment

In the Azure portal / Foundry portal, resource **lrn-labmetrics-insights-resource**, deployment
**gpt-5-mini-labmetrics**:

- [ ] **Deployment exists** with that exact name, model **gpt-5-mini**. (`DeploymentName` in the worker's
      `appsettings.json`; change it there if the deployment is named differently.)
- [ ] **Structured outputs**: gpt-5-mini supports `json_schema` with `strict: true`, and the service's API version
      `2024-12-01-preview` supports it. Confirmed for real by `--ai-check` (section 5).
- [ ] **Tokens-per-minute (TPM) quota** is enough. Azure counts each request's prompt plus its
      `max_completion_tokens` (16,000) against the TPM limit when it arrives. One call is about 13,000–15,000 prompt
      tokens (prompt file ~10,000 + one page ~1,500–3,500) + 16,000 reserved, so about 30,000 TPM per call in flight.
      With 3 calls at once (`MaxParallelCalls`), allow **at least 100,000 TPM** for this deployment, plus whatever
      LRN.AzBlobSync uses at the same time. With less, either raise the quota or set `MaxParallelCalls` to 1 or 2.
      (429 answers are retried with Azure's Retry-After, so a low quota slows a run down rather than failing it,
      unless it runs past `TimeoutMinutes`.)
- [ ] **Deployment type and data location**: note whether it is Global Standard, Data Zone Standard (US) or
      Standard (regional). Confirm with compliance that this type is acceptable for payer, clinic and provider
      names with revenue figures (no patient data is sent).
- [ ] **Abuse monitoring / data retention**: confirm with compliance whether the resource's default abuse monitoring
      (Microsoft may keep prompts and answers for review for a limited time) is acceptable, or whether the
      organisation has, or wants to apply for, modified abuse monitoring. The organisation's Microsoft BAA covers
      Azure OpenAI.
- [ ] **Content filter**: the default filter is fine. A blocked answer makes that page show its own insights; it is
      logged as `error` / `Refused`.
- [ ] **Model version upgrades**: note the deployment's upgrade policy. If it auto-upgrades, a new model version can
      change the insights without a code change. The stored REVENUEINSIGHTS.json and the page footer record the
      model returned (e.g. `gpt-5-mini-2025-08-07`): review one week after any upgrade. Prefer "no auto upgrade" during
      the pilot.
- [ ] **Networking**: if the resource has a firewall or private endpoint, the worker server can reach
      `https://lrn-labmetrics-insights-resource.openai.azure.com` on 443 (allow its IP / VNet). If LRN.AzBlobSync runs
      on the same server, this already works.

### 1.2 Key Vault (kv-lrnmetrics-prod)

- [ ] Secret **`lrn-foundry-api-key`** exists and holds a current key of the resource (Keys and Endpoint → KEY 1 or
      KEY 2). LRN.AzBlobSync reads the same secret, so it should already be there.
- [ ] The worker's identity (the server's managed identity, or the account the service runs as) has **Key Vault
      Secrets User**. It already reads its connection string from this vault, so this is normally in place.
- [ ] For Teams alerts only: secret **`Notifications--Teams--WebhookUrl`** exists (the master file processor's).
- [ ] **Key rotation**: the service reads the key when it starts. After rotating the key and updating the secret,
      restart "LRN - Snapshot Generator" (and LRN.AzBlobSync). Rotate KEY 1 / KEY 2 alternately so the old key works
      until both services have restarted.

### 1.3 Storage, SQL, cost

- [ ] **Blob storage**: nothing new. The new files go in the same snapshot container, under each run's own prefix,
      with the identity that already writes it (Storage Blob Data Contributor). Retention removes them with the run.
- [ ] **LRNMaster permissions** (only if the services' SQL logins are not db_owner / db_datawriter):
      ```sql
      -- the Snapshot Generator's login
      GRANT SELECT, INSERT ON dbo.RevenueInsightRun TO [<snapshot-generator-login>];
      ```
      Run after the script in section 4.1. The web app needs no new permission.
- [ ] **Cost**: optional Azure budget alert on the resource group of the Azure OpenAI resource. Expected use: about
      10 calls per lab per week; the pilot (section 6) measures the real tokens.

## 2. AI settings in the service (`LRN.SnapshotGenerator\appsettings.json`)

| Setting | Value shipped | What it does |
|---|---|---|
| `Foundry:AzureOpenAiEndpoint` | `https://lrn-labmetrics-insights-resource.openai.azure.com` | The resource |
| `Foundry:DeploymentName` | `gpt-5-mini-labmetrics` | The deployment |
| `Foundry:ApiVersion` | `2024-12-01-preview` | Needs `json_schema` support (2024-08-01-preview or later) |
| `Foundry:ApiKeySecretName` | `lrn-foundry-api-key` | Vault secret with the key (`FOUNDRY_API_KEY` env var overrides, for tests) |
| `Foundry:MaxCompletionTokens` | 16000 | Answer budget incl. reasoning; a cut-off answer is asked again once with double |
| `Foundry:TimeoutSeconds` | 300 | One call |
| `Foundry:MaxTransientRetries` | 3 | Retries on 429 / 5xx |
| `RevenueAnalysisWeekly:Enabled` | **true** (pilot) | The weekly build |
| `RevenueAnalysisWeekly:AiInsights:Enabled` | **true** (pilot) | AI calls at all |
| `…:AiInsights:MaxParallelCalls` | 3 | Page calls at once (see TPM above) |
| `…:AiInsights:TimeoutMinutes` | 20 | One week's AI step; past it, the page keeps its own insights |
| `…:AiInsights:WeeklyTokenBudget` | 0 (no limit) | Set after the pilot (pilot checklist section 7) |
| `…:AiInsights:MaxSnapshotChars` / `MaxTableRows` | 120000 / 25 | Size guard for one page's figures |
| `…:Playwright:Channel` | `""` | `""` = Playwright's Chromium (`--install-browser`); `"msedge"` = the server's Edge |
| `…:TeamsAlerts` + `Notifications:Teams:Enabled` | true + **false** | Teams alerts (both must be true) |
| `Labs\<Lab>.json` `"RevenueAnalysis"` | Cove: `{ "Enabled": true, "AiInsights": true }`; others off | Per lab, re-read every poll |

`appsettings.json` changes need a service restart; lab files do not.

## 3. The Key Insights prompt

- **Source**: `docs/dashboard/Revenue Dashboard.md` in the repo (~40,800 characters, ~10,000 tokens). It must be
  committed: the worker build copies it to **`Prompts\revenue-analysis-insights.md`** beside the exe, and the build
  fails without it.
- **Use**: sent as the system message of every call, word for word, so Azure's prompt caching applies (the
  `CachedPromptTokens` column in `dbo.RevenueInsightRun`). Section 9 "Account summary mode" is the instruction for the
  10th (summary) call; the service checks it is present.
- **Version**: `sha256:` + 16 hex characters of the text, logged with every call (`PromptVersion`) and stored in each
  week's insights. Current: `sha256:8739db973991bae2` (shown by `--selftest`).
- **Output shape** is fixed by the two schemas built into the exe
  (`RevenueAnalysis/Schemas/revenue-insights-page.schema.json`, `…-summary.schema.json`). A prompt change that changes the
  output fields needs a code change too; wording, rules and examples do not.
- **Changing the prompt**:
  1. Edit `docs/dashboard/Revenue Dashboard.md`, commit, publish the worker and deploy as in section 4.3 (the normal
     way). Or, for an urgent fix, edit `Prompts\revenue-analysis-insights.md` in the service folder directly and copy
     the change back into the repo afterwards.
  2. Restart the service (the prompt is read once, when the first week needs it).
  3. `--selftest` (section 5). To try the new prompt on real figures first, run `--generate` on a week's stored
     `REVENUESNAPSHOT.json.gz` (unzipped; it writes nothing and changes no page).
  4. Weeks already built keep their insights; the next week loaded uses the new prompt. To apply it to a week
     already built, re-run that week's master file load (there is no rebuild in LRN Metrics).
- Nothing about the prompt is set in Azure or Foundry.

## 4. Deployment steps

### 4.1 Database (LRNMaster), first

- [ ] Run `Database\LRN.SnapshotGenerator\Create_RevenueInsightRun.sql`.
- [ ] Grant from 1.3, if needed. (The script is safe to run again. Test database first, if you have one.)

### 4.2 Web app (LRN Metrics)

- [ ] Commit the work, including `docs/dashboard/Revenue Dashboard.md`. Leave out the unrelated uncommitted files
      (`LabMetricsDashboard/web.config` removes the X-Powered-By header: harmless, deploy it only if intended).
- [ ] Publish:
      ```powershell
      dotnet publish LabMetricsDashboard\LabMetricsDashboard.csproj -c Release -o "C:\LRN-Files\Deployments\DotNet\Release Patch\<date>\ToServer\LRNMetrics"
      ```
- [ ] On the web server: `app_offline.htm` in the site folder (or stop the app pool); back up the site folder; copy
      the output over it, keeping server-only files; remove `app_offline.htm` (or start the pool).
- [ ] No new settings or secrets.
- [ ] Check: LRN Metrics → Revenue Analysis opens and lists the weekly dashboards with their Key Insights badge, and
      **Use** / **Download** only. There is no Custom dashboard card and no Rebuild button, for any role.

### 4.3 Worker (LRN - Snapshot Generator)

- [ ] Publish:
      ```powershell
      dotnet publish LRN.SnapshotGenerator\LRN.SnapshotGenerator.csproj -c Release -o "C:\LRN-Files\Deployments\DotNet\Release Patch\<date>\ToServer\LRN.SnapShot"
      ```
      The output must have `Prompts\revenue-analysis-insights.md`, `Labs\*.json` (17), `.playwright\`,
      `playwright.ps1` and `LRN.Foundry.Shared.dll`.
- [ ] **The published `appsettings.json` has the pilot on.** To deploy without starting the pilot, set
      `RevenueAnalysisWeekly:Enabled` to `false` in the published copy first.
- [ ] Optional: `Notifications:Teams:Enabled` to `true` for alerts during the pilot.
- [ ] On the worker server: `sc stop "LRN - Snapshot Generator"`; back up the service folder; **compare
      `Labs\*.json` on the server with the published ones** (they may have been edited on the server); copy the output
      over the folder, keeping `Logs\`.
- [ ] Browser, once: as the service account, `.\LRN.SnapshotGenerator.exe --install-browser` (into
      `C:\LRN-Files\Playwright`; needs internet once), or set `Playwright:Channel` to `"msedge"`.

## 5. Checks on the worker server, before starting the service

The worker is a Windows (GUI) program: add `| Out-String` in PowerShell to see its output. Run in the service folder.

- [ ] `.\LRN.SnapshotGenerator.exe --selftest | Out-String` → "All self-tests passed."; the three "AI stage" lines `ok`
      (not `SKIP`); the prompt line shows its version.
- [ ] `.\LRN.SnapshotGenerator.exe --ai-check | Out-String` → three `ok` lines with model, time and tokens (no lab
      data is sent). This proves the endpoint, key, deployment, API version and strict JSON schema.
      If it fails:

      | Output | Cause | Fix |
      |---|---|---|
      | `Configuration` / key missing | Secret not readable | 1.2: secret and Secrets User |
      | `Http 401` | Wrong or rotated key | Update `lrn-foundry-api-key`, restart |
      | `Http 404` | Deployment name or endpoint wrong | 1.1 / section 2 |
      | `Http 400 … response_format` | API version or model without json_schema | API version 2024-08-01-preview or later; gpt-5-mini |
      | `Http 429` repeatedly | TPM quota | 1.1: quota, or lower `MaxParallelCalls` |
      | could not be reached / timeout | Network | 1.1: firewall / private endpoint |

- [ ] No page check is needed before starting: pages are only built by the service when a week's master data is
      loaded, so the first Cove week built (section 6) is the real-page check. Its log line and `dbo.RevenueInsightRun`
      show each page's outcome; a page the browser could not read shows as `AI insights none (… script error …)`.
      To look closer, download the week's `REVENUESNAPSHOT.json.gz` from the snapshot container, unzip it, and run
      `.\LRN.SnapshotGenerator.exe --generate <snapshot.json> | Out-String` (each page's status, tokens and failed
      checks; writes no rows and changes no page). **It names payers, clinics and providers with their figures:
      server or secure share only.**

## 6. Start and verify

- [ ] `sc start "LRN - Snapshot Generator"`. Within 15 minutes it builds Cove's weeks from the last 14 days (up to 2
      weeks, ~10 calls each). Or run a pass now: `.\LRN.SnapshotGenerator.exe --revenue-once | Out-String`.
- [ ] `Logs\snapshotgenerator-<date>.log`: `Revenue Analysis Cove … built - … AI insights ok`.
- [ ] LRN Metrics → Revenue Analysis → Cove: **AI** badge; insights at the bottom of each page.
- [ ] `SELECT * FROM dbo.RevenueInsightRun WHERE LabName = 'Cove' ORDER BY Id DESC;` → 10 rows per week, `ok`.
- [ ] In the Azure portal (resource → Metrics): requests and tokens appear for the deployment; no throttling.
- [ ] Then the pilot: [`Revenue_Analysis_AI_Insights_Pilot_Checklist.md`](Revenue_Analysis_AI_Insights_Pilot_Checklist.md).

## 7. Rollback

| Need | Do |
|---|---|
| Insights off for Cove | `"AiInsights": false` in `Labs\Cove.json` (no restart): weeks loaded from then on get the standard insights. A week already built keeps its page; to replace it, re-run that week's master file load |
| All AI calls off | `RevenueAnalysisWeekly:AiInsights:Enabled` = `false`, restart the service |
| Weekly build off | `RevenueAnalysisWeekly:Enabled` = `false`, restart; built pages stay available |
| Full rollback | Restore the backed-up service and site folders. The table can stay (unused). Nothing to undo in Azure |
