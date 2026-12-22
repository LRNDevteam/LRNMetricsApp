using System.Text.Json;
using LRN.MasterFileProcessorWorker.Snapshots;
using LRN.ProductionReports.Models;

namespace LRN.SnapshotGenerator;

/// <summary>
/// <c>--selftest</c>: a Production Summary view model with a month pivot, year totals and child rows,
/// through <see cref="ViewModelSections"/> and the Parquet writer, read back. No database, vault or storage.
/// </summary>
public static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        int failed = 0;
        void Check(bool ok, string what)
        {
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}");
            if (!ok) failed++;
        }

        var vm = new ProductionReportViewModel
        {
            AvailableLabs = ["A", "B"],
            SelectedLab = "TexasDiagnostic",
            Months = ["2026-08", "2026-09"],
            Years = [2026],
            GrandTotalClaims = 30,
            GrandTotalCharges = 1234.5678m,
            GrandTotalByMonth = new() { ["2026-08"] = new ProductionMonthCell(10, 100m), ["2026-09"] = new ProductionMonthCell(20, 1134.5678m) },
            PanelRows =
            [
                new ProductionPanelRow
                {
                    PanelName = "Tox",
                    ByMonth = new() { ["2026-08"] = new ProductionMonthCell(4, 40m), ["2026-09"] = new ProductionMonthCell(6, 60.123456m) },
                    ByYear = new() { [2026] = new ProductionYearTotal(10, 100.123456m) },
                    TotalClaims = 10,
                    TotalCharges = 100.123456m
                },
                // A month the first row lacks: the column still appears, the first row's cell is null.
                new ProductionPanelRow
                {
                    PanelName = "PGx",
                    ByMonth = new() { ["2026-10"] = new ProductionMonthCell(1, 5m) },
                    TotalClaims = 1,
                    TotalCharges = 5m
                }
            ]
        };

        var sections = ViewModelSections.Extract(vm);
        Console.WriteLine("Sections: " + string.Join(", ", sections.Select(s => $"{s.Name}[{s.Table.Rows.Count}x{s.Table.Columns.Count}]")));

        var summary = sections.FirstOrDefault(s => s.Name == "Summary");
        Check(summary is not null && summary.Table.Rows.Count == 1 && summary.Table.Columns.Contains("GrandTotalCharges"), "Summary row holds the model's scalars");
        Check(summary is not null && !summary.Table.Columns.Contains("SelectedLab"), "Selected*/Available*/Filter* left out");
        Check(sections.All(s => s.Name != "AvailableLabs"), "AvailableLabs list left out");

        var panels = sections.FirstOrDefault(s => s.Name == "PanelRows")?.Table;
        Check(panels is not null && panels.Rows.Count == 2, "PanelRows: one row per panel");
        Check(panels is not null && panels.Columns.Contains("ByMonth.2026-08.ClaimCount") && panels.Columns.Contains("ByMonth.2026-10.BilledCharges"),
            "Month pivot becomes one column per month and measure, across all rows");
        Check(panels is not null && panels.Rows[0]["ByMonth.2026-10.ClaimCount"] is DBNull, "A month a row lacks is null");
        Check(panels is not null && panels.Columns["TotalCharges"]!.DataType == typeof(decimal), "Money stays decimal");

        var months = sections.FirstOrDefault(s => s.Name == "Months")?.Table;
        Check(months is not null && months.Rows.Count == 2 && (string)months.Rows[1]["Value"] == "2026-09", "Months keep the page's order");
        Check(sections.Any(s => s.Name == "GrandTotalByMonth" && s.Table.Rows.Count == 2), "GrandTotalByMonth: one row per key");

        // Parquet round trip of every section, footer row count = table rows.
        var dir = Path.Combine(Path.GetTempPath(), "LRN-SnapshotSelfTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var s in sections)
            {
                var file = Path.Combine(dir, ReportSnapshotService.SafeName(s.Name) + ".parquet");
                using var reader = s.Table.CreateDataReader();
                var result = await ParquetSnapshotWriter.WriteAsync(reader, file, 1000, Parquet.CompressionMethod.Snappy, CancellationToken.None);
                var footer = await ParquetSnapshotWriter.ReadRowCountAsync(file, CancellationToken.None);
                Check(footer == s.Table.Rows.Count && result.ColumnCount == s.Table.Columns.Count,
                    $"Parquet {s.Name}: {footer} row(s), {result.ColumnCount} column(s)");
            }

            var panelSchema = await ParquetSnapshotWriter.WriteAsync(sections.First(s => s.Name == "PanelRows").Table.CreateDataReader(),
                Path.Combine(dir, "schema.parquet"), 1000, Parquet.CompressionMethod.Snappy, CancellationToken.None);
            Check(panelSchema.SchemaJson.Contains("\"scale\":10"), "In-memory decimals keep 10 decimal places");

            // The display copy: written, read back, and bound to the page's own view model type as a viewer would.
            var page = new ReportPageSnapshot
            {
                ReportCode = "PRODSUMMARY", LabKey = "TexasDiagnostic", RunId = "R1", WeekFolder = "10.16.2026 - 10.22.2026",
                ModelType = vm.GetType().FullName!, Model = vm,
                Logic = new ReportLogicVersion { AppVersion = "1.0", Objects = [new("dbo.usp_X", "SQL_STORED_PROCEDURE", "aa", DateTime.UtcNow)] }
            };
            var pagePath = Path.Combine(dir, "page.json.gz");
            await page.WriteAsync(pagePath, CancellationToken.None);
            var back = await ReportPageSnapshot.ReadAsync(pagePath, CancellationToken.None);
            Check(back?.Format == ReportPageSnapshot.FormatName && back.Logic.Objects.Count == 1, "Page model: envelope and logic version read back");
            var model = back?.Model is System.Text.Json.JsonElement el
                ? el.Deserialize<ProductionReportViewModel>(ReportPageSnapshot.JsonOptions)
                : null;
            Check(model is not null && model.PanelRows.Count == 2 && model.GrandTotalCharges == 1234.5678m
                  && model.PanelRows[0].ByMonth["2026-09"].BilledCharges == 60.123456m && model.PanelRows[0].ByYear[2026].ClaimCount == 10,
                "Page model binds back to ProductionReportViewModel with the same values");
            Check(PageModelIndexInfo.Parse(page.IndexJson())?.Logic.Objects.Count == 1, "Page model index entry carries the logic version");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        Check(ReportSnapshotService.SafeName("PanelRows.Payers / x") == "PanelRows.Payers_x", "Section names are safe path segments");

        // Report logic: the objects a report ran, and what changed since last week.
        var sp = ReportLogicFingerprint.ObjectNames(new RecordedSqlCommand("s", "db", System.Data.CommandType.StoredProcedure, "[dbo].[usp_GetTD_ExecutiveSummary]")).ToList();
        Check(sp.SequenceEqual(["dbo.usp_GetTD_ExecutiveSummary"]), "Logic: a stored procedure call names the procedure");
        var text = ReportLogicFingerprint.ObjectNames(new RecordedSqlCommand("s", "db", System.Data.CommandType.Text,
            "EXEC dbo.usp_X @a = 1; SELECT * FROM [dbo].[vw_Y] t JOIN OtherDb.dbo.Z z ON t.Id = z.Id; EXEC usp_Bare")).ToList();
        Check(text.Contains("dbo.usp_X") && text.Contains("dbo.vw_Y") && text.Contains("dbo.usp_Bare") && !text.Contains("dbo.Z"),
            "Logic: two-part names and one-part EXEC targets, not three-part names");
        var before = new ReportLogicVersion { AppVersion = "1", Objects = [new("dbo.A", "P", "1", DateTime.UtcNow), new("dbo.B", "P", "1", DateTime.UtcNow)] };
        var after = new ReportLogicVersion { AppVersion = "1", Objects = [new("dbo.A", "P", "2", DateTime.UtcNow), new("dbo.C", "P", "1", DateTime.UtcNow)] };
        var changes = after.ChangesSince(before);
        Check(changes.Count == 3 && changes.Any(c => c.StartsWith("Changed: dbo.A")) && changes.Contains("Added: dbo.C") && changes.Contains("No longer used: dbo.B"),
            "Logic: changed, added and dropped objects are reported");
        Check(after.ChangesSince(null).Count == 0, "Logic: the first snapshot is the baseline");

        // The Executive Summary: value tuples as columns and as JSON (System.Text.Json alone writes them as {} / refuses the keys).
        var es = new LabMetricsDashboard.Models.PhiExecutiveSummaryViewModel
        {
            YearMonthColumns = [(2026, 9), (2026, 10), (0, 0)],
            YearlyTotals = new() { [2026] = 15m },
            Rows = [new LabMetricsDashboard.Models.ExecSummaryRow { RowCode = "A", Category = "LIS", Description = "Samples",
                ValuesByYearMonth = new() { [(2026, 9)] = 5m, [(2026, 10)] = 10m, [(0, 0)] = 15m } }]
        };
        var esSections = ViewModelSections.Extract(es);
        var ymc = esSections.FirstOrDefault(s => s.Name == "YearMonthColumns")?.Table;
        Check(ymc is not null && ymc.Rows.Count == 3 && ymc.Columns.Contains("Year") && ymc.Columns.Contains("Month")
              && (int)ymc.Rows[1]["Year"] == 2026 && (int)ymc.Rows[1]["Month"] == 10,
            "Executive Summary: YearMonthColumns keeps Year and Month");
        var esJson = JsonSerializer.Serialize(es, ReportPageSnapshot.JsonOptions);
        var esBack = JsonSerializer.Deserialize<LabMetricsDashboard.Models.PhiExecutiveSummaryViewModel>(esJson, ReportPageSnapshot.JsonOptions);
        Check(esBack is not null && esBack.YearMonthColumns.SequenceEqual(es.YearMonthColumns)
              && esBack.Rows[0].ValuesByYearMonth[(2026, 10)] == 10m && esBack.Rows[0].Total == 15m,
            "Executive Summary: page model binds back with its (Year, Month) columns and cells");

        // The Denial Insight model: both weeks as sections, even when empty.
        var insight = ViewModelSections.Extract(new LabMetricsDashboard.ViewModels.DenialInsightSnapshotModel { CurrentLab = "TexasDiagnostic" });
        Check(insight.Any(s => s.Name == "CurrentWeek" && s.Table.Columns.Contains("DenialCode")) && insight.Any(s => s.Name == "PreviousWeek"),
            "Denial Insight: Current Week and Previous Week sections with their columns");

        // A report's Key Insights: the rows as a section, and the page model binds back with its templates.
        var keyInsights = new LabMetricsDashboard.ViewModels.ReportInsightsSnapshotModel
        {
            CurrentLab = "TexasDiagnostic", ReportName = "LIS Report", WeekText = "10.16.2026 - 10.22.2026",
            Templates = [new LabMetricsDashboard.Models.Notes.NotesTemplateBundle { TemplateId = 1, TemplateName = "Key Insights",
                Columns = [new LabMetricsDashboard.Models.Notes.NotesTemplateColumnDef { ColumnName = "Risk", FieldKey = "Risk", DropdownValues = ["Red"] }] }],
            Rows = [new LabMetricsDashboard.Models.Notes.NoteInsight { NoteId = 5, Insights = "<b>Denials up</b>", TotalCharge = 120.5m }]
        };
        var keySections = ViewModelSections.Extract(keyInsights);
        Check(keySections.Any(s => s.Name == "Rows" && s.Table.Rows.Count == 1 && s.Table.Columns.Contains("Insights")),
            "Key Insights: the insights as a Rows section");
        var keyBack = JsonSerializer.Deserialize<LabMetricsDashboard.ViewModels.ReportInsightsSnapshotModel>(
            JsonSerializer.Serialize(keyInsights, ReportPageSnapshot.JsonOptions), ReportPageSnapshot.JsonOptions);
        Check(keyBack is not null && keyBack.Rows[0].TotalCharge == 120.5m && keyBack.Templates[0].Columns[0].DropdownValues[0] == "Red",
            "Key Insights: page model binds back with its rows and templates");

        await RevenueAnalysisWeeklyAsync(Check);
        RevenueInsightDefinitions(Check);

        Console.WriteLine(failed == 0 ? "All self-tests passed." : $"{failed} self-test(s) FAILED.");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// The AI Key Insights inputs shipped with the service: the prompt beside the exe (with the account summary
    /// section) and the two embedded output schemas, usable in strict mode. No call is made (see --ai-check).
    /// </summary>
    private static void RevenueInsightDefinitions(Action<bool, string> check)
    {
        try
        {
            var prompt = RevenueAnalysis.RevenueInsightPrompt.Load();
            check(prompt.Version.StartsWith("sha256:", StringComparison.Ordinal) && prompt.Version.Length == 23
                  && prompt.Text.Contains("## 7. Output", StringComparison.Ordinal),
                $"Revenue insights prompt: loaded from {RevenueAnalysis.RevenueInsightPrompt.RelativePath}, version {prompt.Version}");
            check(RevenueAnalysis.RevenueInsightPrompt.VersionOf("a\r\nb\r\n") == RevenueAnalysis.RevenueInsightPrompt.VersionOf("a\nb\n")
                  && RevenueAnalysis.RevenueInsightPrompt.VersionOf("a\nb\n") != RevenueAnalysis.RevenueInsightPrompt.VersionOf("a\nc\n"),
                "Revenue insights prompt: the version ignores line endings and changes with the text");
        }
        catch (Exception ex)
        {
            check(false, "Revenue insights prompt: " + ex.Message);
        }

        try
        {
            var page = RevenueAnalysis.RevenueInsightSchemas.Page;
            var summary = RevenueAnalysis.RevenueInsightSchemas.Summary;
            var ids = page.Schema["$defs"]!["page"]!["properties"]!["page_id"]!["enum"]!.AsArray().Select(n => (string)n!);
            check(page.Strict && summary.Strict && ids.SequenceEqual(RevenueAnalysis.RevenueAnalysisSnapshotExtractor.PageIds),
                "Revenue insights schemas: page and summary load in strict mode; the page_ids are the extractor's nine");
        }
        catch (Exception ex)
        {
            check(false, "Revenue insights schemas: " + ex.Message);
        }
    }

    /// <summary>
    /// The weekly Revenue Analysis path: Claim / Line Level tables written by the master file processor's own
    /// Parquet writer, built into the page with no DOS window, and the index entry read back.
    /// </summary>
    private static async Task RevenueAnalysisWeeklyAsync(Action<bool, string> check)
    {
        static System.Data.DataTable Table(string[] columns, params object[][] rows)
        {
            var t = new System.Data.DataTable();
            foreach (var c in columns) t.Columns.Add(c, typeof(string));
            foreach (var r in rows) t.Rows.Add(r);
            return t;
        }

        var claims = Table(["ClaimID", "DateofService", "PayerName", "ClaimStatus", "DenialCode", "ChargeAmount", "InsurancePayment",
                            "TotalAdjustments", "InsuranceBalance", "PatientBalance"],
            ["C1", "2024-02-10", "Aetna", "Fully Paid", "", "300", "250", "50", "0", "0"],          // years before the week: still kept
            ["C2", "2026-11-20", "Cigna", "Fully Denied", "CO-16", "400", "0", "0", "400", "0"]);
        var lines = Table(["ClaimID", "DateofService", "CPTCode", "Units", "ChargeAmount", "InsurancePayment", "TotalAdjustments", "InsuranceBalance"],
            ["C1", "2024-02-10", "80305", "1", "300", "250", "50", "0"],
            ["C2", "2026-11-20", "87798", "1", "400", "0", "0", "400"]);

        var dir = Path.Combine(Path.GetTempPath(), "LRN-RevenueSelfTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            async Task<byte[]> ToParquet(System.Data.DataTable t, string name)
            {
                var file = Path.Combine(dir, name);
                using (var reader = t.CreateDataReader())
                    await ParquetSnapshotWriter.WriteAsync(reader, file, 1000, Parquet.CompressionMethod.Snappy, CancellationToken.None);
                return await File.ReadAllBytesAsync(file);
            }

            var input = new LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisBuildInput
            {
                LabDisplayName = "Cove",
                SourceLabel = LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisWeeklyInfo.SourceLabel("11.20.2026 - 11.26.2026", new DateOnly(2026, 11, 26)),
                SourceShort = "Snapshot 11/26/2026",
                AsOf = new DateTime(2026, 11, 26),
                Masters = new LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisMasters(),
            };
            using var gz = new MemoryStream();
            var claimBytes = await ToParquet(claims, "claims.parquet");
            var lineBytes = await ToParquet(lines, "lines.parquet");
            var built = await LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisBuilder.BuildFromParquetAsync(
                input, claimBytes, lineBytes, gz, null, CancellationToken.None);
            check(built.Claims == 2 && built.Lines == 2 && built.DataDosMin == new DateOnly(2024, 2, 10),
                "Revenue Analysis: built from Parquet with no DOS window - every claim of the week's snapshot");

            gz.Position = 0;
            using var html = new StreamReader(new System.IO.Compression.GZipStream(gz, System.IO.Compression.CompressionMode.Decompress));
            var page = await html.ReadToEndAsync();
            check(page.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) && page.Contains("11.20.2026 - 11.26.2026"),
                "Revenue Analysis: the page is gzip HTML and names its week");

            var gzPath = Path.Combine(dir, "page.html.gz");
            await File.WriteAllBytesAsync(gzPath, gz.ToArray());
            if (await ExtractAsync(gzPath, check) is { } browser)
                await AiStageAsync(browser, input, claimBytes, lineBytes, gzPath, dir, check);

            var info = new LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisWeeklyInfo
            {
                LabKey = "Cove", RunId = "R1", WeekFolder = "11.20.2026 - 11.26.2026", SnapshotDate = new DateOnly(2026, 11, 26),
                Claims = built.Claims, DataDosMin = built.DataDosMin, Warnings = ["w"],
            };
            var back = LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisWeeklyInfo.Parse(info.ToJson());
            check(back is not null && back.Claims == 2 && back.SnapshotDate == info.SnapshotDate && back.DataDosMin == built.DataDosMin
                  && back.Warnings.SequenceEqual(["w"]) && back.AiInsights == "none",
                "Revenue Analysis: index entry (SchemaJson) reads back");
            check(LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisWeeklyInfo.Parse("{not json") is null,
                "Revenue Analysis: an unreadable index entry is null, not an error");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// The headless-browser read of the built page: Playwright's Chromium, else the installed Edge. Skipped (not
    /// failed) when neither starts, so the self-test still runs on a machine without a browser. Returns the
    /// options of the browser that started, or null.
    /// </summary>
    private static async Task<RevenueAnalysis.RevenueAnalysisWeeklyOptions?> ExtractAsync(string gzPath, Action<bool, string> check)
    {
        RevenueAnalysis.RevenueAnalysisSnapshot? snapshot = null;
        RevenueAnalysis.RevenueAnalysisWeeklyOptions? started = null;
        string? lastError = null;
        foreach (var channel in new[] { "", "msedge" })
        {
            try
            {
                var options = new RevenueAnalysis.RevenueAnalysisWeeklyOptions();
                options.Playwright.Channel = channel;
                options.Playwright.BrowsersPath = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH") ?? "";
                snapshot = await new RevenueAnalysis.RevenueAnalysisSnapshotExtractor(options).ExtractAsync(gzPath, null, CancellationToken.None);
                started = options;
                break;
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("The headless browser could not be started", StringComparison.Ordinal))
            {
                lastError = ex.Message;
            }
        }
        if (snapshot is null)
        {
            Console.WriteLine("SKIP  Revenue Analysis snapshot: no headless browser (" + lastError?.Split(". ")[0] + "). Run --install-browser.");
            return null;
        }

        check(snapshot.Pages.Select(p => p.PageId).SequenceEqual(RevenueAnalysis.RevenueAnalysisSnapshotExtractor.PageIds),
            "Revenue Analysis snapshot: the nine page_ids of the prompt, in dashboard order");
        using var doc = JsonDocument.Parse(snapshot.Json);
        var overview = doc.RootElement.GetProperty("pages")[0];
        var blocks = overview.GetProperty("blocks").EnumerateArray().ToList();
        check(blocks.Any(b => b.GetProperty("kind").GetString() == "kpi_tiles")
              && blocks.Any(b => b.GetProperty("kind").GetString() == "panel" && b.GetProperty("section_label").GetString() == "The Big Picture"),
            "Revenue Analysis snapshot: Overview KPI tiles and section labels as written");
        check(snapshot.PageJson["provider_referring"].Contains("\"tab\":\"Referring Provider\"", StringComparison.Ordinal),
            "Revenue Analysis snapshot: Clinic and Referring Provider read as separate tabs");
        check(!snapshot.Json.Contains("Claim-Level Detail", StringComparison.Ordinal) && !snapshot.Json.Contains("sd-table", StringComparison.Ordinal),
            "Revenue Analysis snapshot: Source Data (claim rows) is never read");
        check(snapshot.PageErrors.Count == 0, "Revenue Analysis snapshot: the page ran without script errors");
        return started;
    }

    /// <summary>
    /// Step 8 on the real page, with a stand-in model (no network): the AI stage reads the built page, the page is
    /// built again with the insights embedded, and a page carrying insights is never read back as model input.
    /// </summary>
    private static async Task AiStageAsync(RevenueAnalysis.RevenueAnalysisWeeklyOptions options,
        LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisBuildInput input, byte[] claimBytes, byte[] lineBytes,
        string gzPath, string dir, Action<bool, string> check)
    {
        options.AiInsights.Enabled = true;
        var extractor = new RevenueAnalysis.RevenueAnalysisSnapshotExtractor(options);
        var stage = new RevenueAnalysis.RevenueInsightWeeklyStage(options,
            (page, ct) => extractor.ExtractAsync(page, null, ct),
            () => new RevenueAnalysis.RevenueInsightGenerator(new StandInModel(), RevenueAnalysis.RevenueInsightPrompt.Load(), options.AiInsights),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var ai = await stage.RunAsync(gzPath, new RevenueAnalysis.RevenueInsightRunContext(1, "Cove", "R1", "11.20.2026 - 11.26.2026"), CancellationToken.None);
        check(ai.Status == "ok" && ai.EmbedJson is not null && ai.StoreJson is not null && ai.SnapshotGzip is not null,
            $"Revenue Analysis AI stage: reads the built page; 9 pages + summary pass (stand-in model){(ai.Status == "ok" ? "" : " - " + ai.Status + ": " + ai.Note)}");
        if (ai.EmbedJson is null) return;

        using var gz = new MemoryStream();
        var rebuilt = await LabMetricsDashboard.Services.RevenueAnalysis.RevenueAnalysisBuilder.BuildFromParquetAsync(
            input with { AiInsightsJson = ai.EmbedJson }, claimBytes, lineBytes, gz, null, CancellationToken.None);
        gz.Position = 0;
        using (var html = new StreamReader(new System.IO.Compression.GZipStream(gz, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true)))
        {
            var page = await html.ReadToEndAsync();
            check(rebuilt.Claims == 2 && page.Contains("Stand-in headline for payer", StringComparison.Ordinal)
                  && page.Contains("\"prompt_version\":\"sha256:", StringComparison.Ordinal),
                "Revenue Analysis AI stage: the page built again carries the insights in ai-insights-blob");
        }

        var aiPath = Path.Combine(dir, "page.ai.html.gz");
        await File.WriteAllBytesAsync(aiPath, gz.ToArray());
        var refused = false;
        try { await extractor.ExtractAsync(aiPath, null, CancellationToken.None); }
        catch (Microsoft.Playwright.PlaywrightException ex) when (ex.Message.Contains("already carries AI insights", StringComparison.Ordinal)) { refused = true; }
        check(refused, "Revenue Analysis AI stage: a page carrying AI insights is never read back as model input");
    }

    /// <summary>Answers every call with a figure-free page (or summary) that passes the checks.</summary>
    private sealed class StandInModel : LRN.Foundry.Shared.IFoundryChatClient
    {
        public string Deployment => "self-test";

        public Task<LRN.Foundry.Shared.FoundryChatResult> CompleteAsync(LRN.Foundry.Shared.FoundryChatRequest request, CancellationToken ct)
        {
            System.Text.Json.Nodes.JsonNode answer;
            if (request.Schema?.Name == "revenue_insights_summary")
            {
                answer = new System.Text.Json.Nodes.JsonObject
                {
                    ["account_summary"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["revenue_position"] = new System.Text.Json.Nodes.JsonArray(),
                        ["top_blockers"] = new System.Text.Json.Nodes.JsonArray(),
                        ["cross_page_links"] = new System.Text.Json.Nodes.JsonArray(),
                        ["data_gaps"] = new System.Text.Json.Nodes.JsonArray(),
                    },
                };
            }
            else
            {
                var pageId = (string)System.Text.Json.Nodes.JsonNode.Parse(request.UserPrompt)!["pages"]![0]!["page_id"]!;
                answer = new System.Text.Json.Nodes.JsonObject
                {
                    ["schema_version"] = "1.0",
                    ["dashboard"] = "self-test",
                    ["filter_context"] = new System.Text.Json.Nodes.JsonObject { ["date_filter"] = "", ["dimension_filters"] = "None" },
                    ["pages"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                    {
                        ["page_id"] = pageId, ["nav_label"] = pageId, ["page_title"] = pageId, ["tab"] = null,
                        ["page_purpose"] = "Self-test.", ["headline"] = $"Stand-in headline for {pageId}.",
                        ["key_metrics"] = new System.Text.Json.Nodes.JsonArray(), ["sections"] = new System.Text.Json.Nodes.JsonArray(),
                        ["revenue_drivers"] = new System.Text.Json.Nodes.JsonArray(), ["revenue_blockers"] = new System.Text.Json.Nodes.JsonArray(),
                        ["actions"] = new System.Text.Json.Nodes.JsonArray(), ["not_assessable"] = new System.Text.Json.Nodes.JsonArray(),
                        ["data_notes"] = new System.Text.Json.Nodes.JsonArray(),
                    }),
                    ["account_summary"] = null,
                };
            }
            return Task.FromResult(new LRN.Foundry.Shared.FoundryChatResult
            {
                Content = answer.ToJsonString(), FinishReason = "stop", Model = "stand-in",
                Usage = LRN.Foundry.Shared.FoundryUsage.None, Calls = 1, Duration = TimeSpan.Zero,
            });
        }
    }
}
