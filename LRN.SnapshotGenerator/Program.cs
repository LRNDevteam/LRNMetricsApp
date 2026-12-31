using System.Text.RegularExpressions;
using Azure.Identity;
using LRN.MasterFileProcessorWorker.Snapshots;
using LRN.ReportQueue.Shared;
using LRN.ReportWorker;
using LRN.ReportWorker.Generators;
using LRN.SnapshotGenerator;
using LRN.SnapshotGenerator.RevenueAnalysis;

// Weekly snapshots of the LRN Metrics page reports (Executive, LIS, Production, Collection and Denial
// Summary) per lab and RunId, taken once each report shows Success in ReportsWorkflowTracker; and of the
// client-uploaded Denial Insight tab when LabMetricsDashboard requests it after an upload.
//   sc create "LRN - Snapshot Generator" binPath="...\LRN.SnapshotGenerator.exe"
// Offline check of the view-model -> Parquet conversion; needs no database, vault or storage.
if (args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
    return await SelfTest.RunAsync();

// Revenue Analysis Key Insights: --ai-check sends three small requests with no lab data to the Foundry deployment
// (a plain json_schema, then the page and summary schemas with the real prompt) and prints model and tokens.
// Key: FOUNDRY_API_KEY, or Key Vault secret Foundry:ApiKeySecretName in KeyVault:VaultUri.
if (args.Contains("--ai-check", StringComparer.OrdinalIgnoreCase))
    return await RevenueInsightAiCheck.RunAsync();
// --generate <page.html[.gz] | page.snapshot.json> [out.json]: the week's AI Key Insights for one page, for review
// (9 page calls + the account summary, with the checks and retry of the weekly run; no database).
if (args.Contains("--generate", StringComparer.OrdinalIgnoreCase))
    return await RevenueInsightGenerateCommand.RunAsync(args);

// Revenue Analysis headless browser, offline commands (no vault, database or storage; appsettings.json only):
//   --install-browser                      installs Playwright's Chromium into RevenueAnalysisWeekly:Playwright:BrowsersPath
//   --extract <page.html[.gz]> [out.json]  reads a built page (without AI insights) into the AI input snapshot,
//                                          for review; default output: <page>.snapshot.json beside the page
if (args.Contains("--install-browser", StringComparer.OrdinalIgnoreCase) || args.Contains("--extract", StringComparer.OrdinalIgnoreCase))
{
    var offlineConfig = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Production"}.json", optional: true)
        .AddEnvironmentVariables()
        .Build();
    var revenueOptions = offlineConfig.GetSection(RevenueAnalysisWeeklyOptions.SectionName).Get<RevenueAnalysisWeeklyOptions>()
                         ?? new RevenueAnalysisWeeklyOptions();

    if (args.Contains("--install-browser", StringComparer.OrdinalIgnoreCase))
        return RevenueAnalysisSnapshotExtractor.InstallBrowser(revenueOptions.Playwright.BrowsersPath);

    var at = Array.FindIndex(args, a => a.Equals("--extract", StringComparison.OrdinalIgnoreCase));
    if (at + 1 >= args.Length)
    {
        Console.Error.WriteLine("Usage: LRN.SnapshotGenerator --extract <page.html|page.html.gz> [out.json]");
        return 2;
    }
    var pagePath = Path.GetFullPath(args[at + 1]);
    var outPath = at + 2 < args.Length && !args[at + 2].StartsWith("--", StringComparison.Ordinal)
        ? Path.GetFullPath(args[at + 2])
        : Regex.Replace(pagePath, @"\.html(\.gz)?$", "", RegexOptions.IgnoreCase) + ".snapshot.json";
    try
    {
        var snapshot = await new RevenueAnalysisSnapshotExtractor(revenueOptions).ExtractAsync(pagePath, null, CancellationToken.None);
        using (var doc = System.Text.Json.JsonDocument.Parse(snapshot.Json))
            await File.WriteAllTextAsync(outPath, System.Text.Json.JsonSerializer.Serialize(doc.RootElement,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        foreach (var p in snapshot.Pages)
            Console.WriteLine($"{p.PageId,-20} {p.Chars,9:N0} chars  {p.Panels,3} panels  {p.Charts,3} charts  {p.Tables,3} tables{(p.Warning is null ? "" : "  ! " + p.Warning)}");
        foreach (var e in snapshot.PageErrors)
            Console.WriteLine("Page script error: " + e);
        Console.WriteLine($"Snapshot written to {outPath}");
        return snapshot.PageErrors.Count == 0 ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("Extraction failed: " + ex.Message);
        return 1;
    }
}

var host = Host.CreateDefaultBuilder(args)
    .UseContentRoot(AppContext.BaseDirectory)
    .UseWindowsService(o => o.ServiceName = "LRN - Snapshot Generator")
    .ConfigureAppConfiguration(config =>
    {
        // Every secret from Key Vault, as in the master file processor: ConnectionStrings--DefaultConnection
        // (LRNMaster) and MasterDataSnapshot--BlobServiceUri / --ContainerName (the snapshot container).
        // KeyVault:VaultUri: kv-lrnmetrics-prod in appsettings.json, lrn-testapp-kv in appsettings.Test.json
        // (set DOTNET_ENVIRONMENT=Test on the service only). Added last, so vault values win.
        var vaultUri = config.Build()["KeyVault:VaultUri"];
        if (!string.IsNullOrWhiteSpace(vaultUri))
            config.AddAzureKeyVault(new Uri(vaultUri), new DefaultAzureCredential());
    })
    .ConfigureLogging((context, logging) =>
    {
        logging.ClearProviders();
        logging.AddConsole();
        if (OperatingSystem.IsWindows())
        {
            try { logging.AddEventLog(); } catch { /* never let Event Log block service start (Error 1053) */ }
        }

        var fileSection = context.Configuration.GetSection("Logging:File");
        logging.AddProvider(new FileLoggerProvider(new FileLoggerOptions
        {
            LogDirectory = fileSection["LogDirectory"] ?? "Logs",
            // <service folder>\Logs\snapshotgenerator-YYYY-MM-DD.log
            FilePrefix = "snapshotgenerator",
            RetainDays = fileSection.GetValue("RetainDays", 30),
            MinLevel = Enum.TryParse<LogLevel>(fileSection["LogLevel"], ignoreCase: true, out var level) ? level : LogLevel.Information
        }));
    })
    .ConfigureServices((context, services) =>
    {
        // The pages' data layer and the five report generators - the same code the LRN Metrics pages and
        // the queued Excel exports run, so each lab's own stored procedures and rules apply.
        // No ReportStorage section: that is the Excel output folder of a queued export (GenerateAsync), which a
        // snapshot never writes - it only loads the page's data (LoadUnfilteredAsync).
        services.AddReportDataServices(context.Configuration);
        services.AddReportSnapshotSources();

        // The dashboard's per-lab Denial Summary week / date / balance columns (LabConfig:DenialSummary*),
        // copied from LabMetricsDashboard's appsettings.json, so the Denial snapshots match the page.
        services.AddSingleton(context.Configuration.GetSection(LabMetricsDashboard.Models.LabConfigOptions.Section)
            .Get<LabMetricsDashboard.Models.LabConfigOptions>() ?? new LabMetricsDashboard.Models.LabConfigOptions());
        // The Denial Insight tab: client-uploaded, captured on LabMetricsDashboard's request.
        services.AddSingleton<IReportSnapshotSource, DenialInsightSnapshotSource>();
        // The LIS / Production / Collection Key Insights: users' notes, captured on LabMetricsDashboard's request.
        ReportInsightsSnapshotSource.Register(services);

        // Snapshot storage, index and retention: the master file processor's (MasterDataSnapshot section).
        services.Configure<MasterDataSnapshotOptions>(context.Configuration.GetSection(MasterDataSnapshotOptions.SectionName));
        services.AddSingleton<SnapshotStoreFactory>();
        services.AddSingleton<ReportSnapshotRepository>();

        services.Configure<ReportSnapshotOptions>(context.Configuration.GetSection(ReportSnapshotOptions.SectionName));
        services.AddSingleton<ReportSnapshotIndex>();
        services.AddSingleton<SnapshotWorkflowTracker>();
        services.AddSingleton<ReportSnapshotService>();
        services.AddHostedService<ReportSnapshotWorker>();

        // The weekly Revenue Analysis page, built from each week's CLAIMLEVEL + LINELEVEL snapshot and stored in
        // the same run (RevenueAnalysisWeekly section; each lab's "RevenueAnalysis" switch in its lab file).
        // Reads the snapshot files through LabMetricsDashboard's reader (same MasterDataSnapshot settings) and the
        // denial / fee-schedule masters from LRNMaster. This is the only place Revenue Analysis pages are built.
        services.Configure<RevenueAnalysisWeeklyOptions>(context.Configuration.GetSection(RevenueAnalysisWeeklyOptions.SectionName));
        services.AddSingleton<LabMetricsDashboard.Services.ReportSnapshots.IReportSnapshotFileStore, LabMetricsDashboard.Services.ReportSnapshots.ReportSnapshotFileStore>();
        services.AddSingleton<LabMetricsDashboard.Services.IDenialCategoryMasterRepository, LabMetricsDashboard.Services.SqlDenialCategoryMasterRepository>();
        services.AddSingleton<LabMetricsDashboard.Services.IFeeScheduleRepository, LabMetricsDashboard.Services.SqlFeeScheduleRepository>();
        services.AddSingleton<RevenueAnalysisWeeklyIndex>();
        // Its AI Key Insights (RevenueAnalysisWeekly:AiInsights:Enabled and the lab's "AiInsights"): the headless
        // browser reads the built page, the Foundry deployment (Foundry section; key lrn-foundry-api-key from the
        // vault) writes the insights, every call is logged to dbo.RevenueInsightRun. The client and the prompt are
        // only loaded the first time a week needs them.
        services.AddSingleton<IRevenueInsightRunLog, SqlRevenueInsightRunLog>();
        services.AddSingleton<RevenueInsightWeeklyStage>();
        // Teams alerts (partial / missing AI insights): the master file processor's notifier and
        // channel - Notifications:Teams:Enabled here, WebhookUrl from the vault secret Notifications--Teams--WebhookUrl.
        services.Configure<LRN.MasterFileProcessorWorker.Notifications.TeamsWebhookOptions>(context.Configuration.GetSection("Notifications:Teams"));
        services.AddHttpClient();
        services.AddSingleton<LRN.MasterFileProcessorWorker.Notifications.ITeamsNotifier, LRN.MasterFileProcessorWorker.Notifications.TeamsWebhookNotifier>();
        services.AddSingleton<RevenueAnalysisAlerts>();
        services.AddSingleton<RevenueAnalysisWeeklyService>();
        services.AddHostedService<RevenueAnalysisWeeklyWorker>();

        // The weekly Cash Forecast workbook (plan Part 13; CashForecastWeekly section): for each lab with EnableCashForecast
        // and its mapping marked ready, the page's Excel workbook (no claim detail) of the week the lab database holds,
        // stored in that week's snapshot run and reported as "Cash Forecast" on the Report Board. Same code as LRN
        // Metrics' Cash Forecast page: the mapping from LRNMaster.dbo.CashForecastLabConfig, the lab read through
        // SqlCashForecastSourceRepository (read-only) with the fee schedule registered above.
        services.Configure<LRN.SnapshotGenerator.CashForecast.CashForecastWeeklyOptions>(
            context.Configuration.GetSection(LRN.SnapshotGenerator.CashForecast.CashForecastWeeklyOptions.SectionName));
        services.AddSingleton<LabMetricsDashboard.Services.CashForecast.ICashForecastConfigRepository,
            LabMetricsDashboard.Services.CashForecast.SqlCashForecastConfigRepository>();
        services.AddScoped<LabMetricsDashboard.Services.CashForecast.ICashForecastSourceRepository,
            LabMetricsDashboard.Services.CashForecast.SqlCashForecastSourceRepository>();
        // The shared payer groups, read (never changed) for a lab whose method is payer_group_mode.
        services.AddSingleton<LabMetricsDashboard.Services.CashForecast.ICashForecastPayerGroupRepository,
            LabMetricsDashboard.Services.CashForecast.SqlCashForecastPayerGroupRepository>();
        services.AddSingleton<LRN.SnapshotGenerator.CashForecast.ICashForecastLabRunInfo, LRN.SnapshotGenerator.CashForecast.ProductionReportLabRunInfo>();
        services.AddSingleton<LRN.SnapshotGenerator.CashForecast.CashForecastWeeklyIndex>();
        services.AddSingleton<LRN.SnapshotGenerator.CashForecast.CashForecastWeeklyService>();
        services.AddHostedService<LRN.SnapshotGenerator.CashForecast.CashForecastWeeklyWorker>();
    })
    .Build();

// --cashforecast-once: one Cash Forecast pass now (even with CashForecastWeekly:Enabled off; the labs' own switches
// still apply), printing what happened per lab. Builds only weeks whose workbook is missing.
if (args.Contains("--cashforecast-once", StringComparer.OrdinalIgnoreCase))
{
    var lines = await host.Services.GetRequiredService<LRN.SnapshotGenerator.CashForecast.CashForecastWeeklyService>()
        .PollAsync(CancellationToken.None, ignoreMasterSwitch: true);
    foreach (var line in lines)
        Console.WriteLine(line);
    return lines.Any(l => l.Contains(": Failed:", StringComparison.Ordinal)) ? 1 : 0;
}

// One pass now, outside the service: --once. Captures whatever is due for the enabled labs and exits;
// then builds the Revenue Analysis weeks that are due, when RevenueAnalysisWeekly:Enabled is true, and the
// Cash Forecast workbooks, when CashForecastWeekly:Enabled is true.
// --revenue-once runs only the Revenue Analysis pass.
var revenueOnly = args.Contains("--revenue-once", StringComparer.OrdinalIgnoreCase);
if (revenueOnly || args.Contains("--once", StringComparer.OrdinalIgnoreCase))
{
    if (!revenueOnly)
        await host.Services.GetRequiredService<ReportSnapshotService>().RunOnceAsync(CancellationToken.None);

    var revenue = host.Services.GetRequiredService<RevenueAnalysisWeeklyService>();
    if (revenue.Enabled || revenueOnly)
        await revenue.PollAsync(CancellationToken.None, ignoreMasterSwitch: revenueOnly);

    var cashForecast = host.Services.GetRequiredService<LRN.SnapshotGenerator.CashForecast.CashForecastWeeklyService>();
    if (!revenueOnly && cashForecast.Enabled)
        await cashForecast.PollAsync(CancellationToken.None);
    return 0;
}

// --revenue-regenerate: the current week of every lab with AI insights on, built again with new AI calls when its
// page has no (or partial) AI insights. Operations only; nothing in LRN Metrics can start it.
if (args.Contains("--revenue-regenerate", StringComparer.OrdinalIgnoreCase))
{
    var results = await host.Services.GetRequiredService<RevenueAnalysisWeeklyService>().RegenerateCurrentWeeksAsync(CancellationToken.None);
    foreach (var line in results)
        Console.WriteLine(line);
    return 0;
}

await host.RunAsync();
return 0;
