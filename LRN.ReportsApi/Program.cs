using LRN.ReportsApi.Models;
using LRN.ReportsApi.Services;
using LRN.ReportsApi.Security;
using System.Security.Claims;
using System.IO.Compression;
using Azure.Identity;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Data.SqlClient;

// Utility mode: LRN.ReportsApi.exe --hash-secret <secret>
// Prints the ExternalApiClients:Clients[].SecretHash verifier for an external API client and
// exits. It runs the same ApiSecretHasher the token endpoint verifies with, so the generated
// value cannot drift from what the server accepts. See docs/external-api/ExternalApiAccess_Guide.md.
if (args.Length >= 1 && args[0].Equals("--hash-secret", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
    {
        Console.Error.WriteLine("Usage: LRN.ReportsApi --hash-secret <secret>");
        return 1;
    }
    Console.WriteLine(LRN.ReportsApi.Security.ApiSecretHasher.Hash(args[1]));
    // stderr, so scripts capturing the hash from stdout are unaffected.
    Console.Error.WriteLine(
        $"Set the client's SecretExpiresUtc to {DateTime.UtcNow.AddDays(LRN.ReportsApi.Security.ExternalApiClientSecretPolicy.RotationDays):yyyy-MM-dd}T00:00:00Z (yearly rotation, HIPAA API-02).");
    return 0;
}

var builder = WebApplication.CreateBuilder(args);

// Secrets (connection strings, JWT signing key, import API key, webhook URLs) live in
// appsettings.Local.json, which is gitignored and machine/environment specific. The tracked
// appsettings*.json files must never contain credentials. Environment variables can also be
// used (e.g. ConnectionStrings__DefaultConnection).
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

// ── Azure Key Vault ──────────────────────────────────────────────────────────────────────
// Production secrets live in kv-lrnmetrics-prod: every ConnectionStrings:* entry, the
// DenialWorkflowAuth:* block (JWT signing key, import API key, issuer/audience) and the
// ExternalApiClients client id and secret hash.
//
// Vault secret names use "--" wherever configuration uses ":" — ConnectionStrings--DefaultConnection
// binds to ConnectionStrings:DefaultConnection. That is AddAzureKeyVault's own convention, so
// nothing here needs a custom KeyVaultSecretManager. Indexed names work the same way, which is why
// ExternalApiClients--Clients--0--ClientId merges into the same Clients[0] entry that
// appsettings.json declares DisplayName and Roles on.
//
// Registered AFTER appsettings.Local.json so the vault wins wherever both define a key. A machine
// with no vault access blanks KeyVault:Uri in its appsettings.Local.json and keeps running on local
// secrets — an empty or absent URI skips this entirely.
if (ApplyKeyVault(builder.Configuration, builder.Configuration["KeyVault:Uri"]))
{
    RequireVaultSecrets(builder.Configuration,
        "ConnectionStrings:DefaultConnection",
        "DenialWorkflowAuth:JwtSigningKey");
}

// HIPAA checklist CC-08: every SQL connection encrypted, certificate validated, no sa. Runs after
// the vault is loaded and before anything reads a connection string. Encrypt is switched on in
// memory; TrustServerCertificate=True and sa are reported (Warn) or stop startup (Enforce).
var sqlConnectionFindings = SqlConnectionPolicy.Apply(builder.Configuration);
if (SqlConnectionPolicy.IsEnforced(builder.Configuration) && sqlConnectionFindings.Any(f => !f.Corrected))
{
    throw new InvalidOperationException(
        $"{SqlConnectionPolicy.ModeKey} is {SqlConnectionPolicy.Enforce} and {sqlConnectionFindings.Count(f => !f.Corrected)} connection string(s) break it: " +
        string.Join(" | ", sqlConnectionFindings.Where(f => !f.Corrected).Select(f => $"{f.Key} ({f.Target}): {f.Problem}")) +
        $" Fix the vault secrets, or set {SqlConnectionPolicy.ModeKey} to {SqlConnectionPolicy.Warn} while they are fixed.");
}

var apiFileLogSection = builder.Configuration.GetSection("Logging:File");
try
{
    builder.Logging.AddProvider(new FileLoggerProvider(new FileLoggerOptions
    {
        LogDirectory = apiFileLogSection["LogDirectory"] ?? "Logs/Api",
        MinLevel = Enum.TryParse<LogLevel>(apiFileLogSection["LogLevel"], true, out var apiLogLevel) ? apiLogLevel : LogLevel.Information,
        RetainDays = int.TryParse(apiFileLogSection["RetainDays"], out var apiRetainDays) ? apiRetainDays : 30
    }));
}
catch (Exception ex)
{
    Console.Error.WriteLine($"API file logger initialization failed: {ex}");
}

builder.Services.Configure<ExternalApiClientOptions>(
    builder.Configuration.GetSection(ExternalApiClientOptions.Section));
builder.Services.Configure<DenialWorkflowOptions>(builder.Configuration.GetSection("Workflow"));
builder.Services.Configure<DenialWorkflowSupportOptions>(builder.Configuration.GetSection("DenialWorkflowSupport"));
builder.Services.Configure<DenialCodeMasterExportOptions>(builder.Configuration.GetSection("DenialCodeMasterExport"));
builder.Services.AddScoped<IDenialWorkflowRepository, SqlDenialWorkflowRepository>();
builder.Services.AddScoped<IDenialWorkflowService, DenialWorkflowService>();

// HIPAA checklist API-04: one server-side answer to "may this caller act on this lab", applied to
// every PHI route by a global filter (see AddControllers below).
builder.Services.AddScoped<IUserLabLookup, DenialWorkflowUserLabLookup>();
builder.Services.AddScoped<ILabAccess, LabAccess>();
builder.Services.AddScoped<LRN.ReportsApi.Filters.RequireLabAccessFilter>();

// HIPAA checklist API-07 / CC-17: PHI access audit to dbo.PhiAccessAudit (LRNMaster), written in
// the background so a request never waits on it. Table: Database/LRN.ReportsApi/PhiAccessAudit_Setup.sql.
builder.Services.Configure<PhiAccessAuditOptions>(builder.Configuration.GetSection(PhiAccessAuditOptions.Section));
builder.Services.AddSingleton<SqlPhiAccessAuditWriter>();
builder.Services.AddSingleton<IPhiAccessAuditWriter>(sp => sp.GetRequiredService<SqlPhiAccessAuditWriter>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<SqlPhiAccessAuditWriter>());

// HIPAA checklist API-12: per-user and per-IP request limits; a tighter one on the token endpoint.
builder.Services.AddLrnRateLimiting(builder.Configuration);
builder.Services.AddScoped<IDenialCodeMasterRepository, SqlDenialCodeMasterRepository>();
builder.Services.AddScoped<IDenialCodeMasterExcelService, DenialCodeMasterExcelService>();
builder.Services.AddScoped<IDenialActionChangeVerificationRepository, SqlDenialActionChangeVerificationRepository>();
builder.Services.AddScoped<IDenialMapperRepository, SqlDenialMapperRepository>();
builder.Services.AddScoped<IWorkflowMasterValuesRepository, SqlWorkflowMasterValuesRepository>();
builder.Services.AddScoped<IDenialMapperExcelService, DenialMapperExcelService>();
builder.Services.AddScoped<IMasterValuesRepository, SqlMasterValuesRepository>();
builder.Services.AddScoped<IReportAuditLogService, ReportAuditLogService>();
builder.Services.AddScoped<IMenuRepository, SqlMenuRepository>();
builder.Services.AddScoped<ILabAnalyticsRepository, SqlLabAnalyticsRepository>();
builder.Services.AddScoped<ICptLookupRepository, SqlCptLookupRepository>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IDenialDashboardRepository, SqlDenialDashboardRepository>();
// Denial Dashboard snapshots (Monthly/Weekly Summary + Denial Insight workbook, archived by
// retention like the Denial Summary snapshots below, but a separate table/feature).
builder.Services.Configure<DenialDashboardSnapshotOptions>(builder.Configuration.GetSection("DenialDashboardSnapshots"));
builder.Services.AddScoped<IDenialDashboardSnapshotRepository, SqlDenialDashboardSnapshotRepository>();
builder.Services.AddScoped<IDenialDashboardSnapshotService, DenialDashboardSnapshotService>();
// AR follow-up reporting suite (RPT-01 AR Follow-up Activity Detail and the shared report catalog).
builder.Services.AddScoped<LRN.ReportsApi.Services.ArReports.IArActivityReportRepository,
                           LRN.ReportsApi.Services.ArReports.SqlArActivityReportRepository>();
// AR Workbench (new denial application; [arwb] schema per lab, React app LRN.ARWorkbench).
builder.Services.AddScoped<LRN.ReportsApi.Services.ArWorkbench.IArWorkbenchRepository,
                           LRN.ReportsApi.Services.ArWorkbench.SqlArWorkbenchRepository>();
// AR Workbench attachments (PHI): ArWorkbenchDocuments:Provider = AzureBlob sends new files to the private,
// encrypted Blob account via the managed identity; "local" rows are still read from disk until migrated.
LRN.ReportsApi.Services.ArWorkbench.ArWorkbenchDocumentStorageExtensions.AddArWorkbenchDocumentStorage(builder.Services, builder.Configuration);
// AR Workbench Export buttons run as background jobs (the Denial Workflow Overall Download pattern).
builder.Services.AddSingleton<LRN.ReportsApi.Services.ArWorkbench.IArWorkbenchExportJobService, LRN.ReportsApi.Services.ArWorkbench.ArWorkbenchExportJobService>();
// AR Workbench nightly queue snapshot (T038): recalculate + snapshot each lab once a day.
builder.Services.Configure<LRN.ReportsApi.Services.ArWorkbench.ArWorkbenchSnapshotOptions>(builder.Configuration.GetSection("ArWorkbenchSnapshots"));
builder.Services.AddHostedService<LRN.ReportsApi.Services.ArWorkbench.ArWorkbenchSnapshotScheduler>();
// User invitation email, shared by LRN Metrics Admin > Users (/api/user-mail) and AR Workbench User
// Management: Graph sendMail + dbo.UserInvitation / dbo.UserEmailLog (Database/LRN.ReportsApi/UserMail_Setup.sql).
builder.Services.Configure<LRN.ReportsApi.Services.UserMail.UserMailOptions>(builder.Configuration.GetSection("UserMail"));
builder.Services.AddSingleton<LRN.ReportsApi.Services.UserMail.IUserMailSender, LRN.ReportsApi.Services.UserMail.GraphUserMailSender>();
builder.Services.AddSingleton<LRN.ReportsApi.Services.UserMail.IUserMailRepository, LRN.ReportsApi.Services.UserMail.SqlUserMailRepository>();
builder.Services.AddScoped<LRN.ReportsApi.Services.UserMail.IUserInvitationService, LRN.ReportsApi.Services.UserMail.UserInvitationService>();
// Emailed one-time sign-in code for external users, on every sign-in (dbo.UserLoginOtp).
builder.Services.AddScoped<LRN.ReportsApi.Services.UserMail.ILoginCodeService, LRN.ReportsApi.Services.UserMail.LoginCodeService>();
builder.Services.AddScoped<IPayerMasterWorkflowService, PayerMasterWorkflowService>();
builder.Services.AddHostedService<PayerMasterSlaEscalationService>();
// Denial Summary observations and weekly/monthly Excel snapshots (Denial Workflow v1.1, 4a-4i).
builder.Services.Configure<DenialSummarySnapshotOptions>(builder.Configuration.GetSection("DenialSummarySnapshots"));
builder.Services.AddScoped<IDenialSummaryRepository, SqlDenialSummaryRepository>();
builder.Services.AddScoped<IDenialSummarySnapshotService, DenialSummarySnapshotService>();
builder.Services.AddHostedService<DenialSummarySnapshotScheduler>();

// ── Payer mapping intelligence (LRN.PayerPolicyMapper.Core) ──────────────────
// Same pipeline as the LRN.PayerPolicyMapper worker; the Step 0 index is a singleton
// snapshot that re-checks the rules version at most every 5 minutes.
builder.Services.AddSingleton(sp =>
    builder.Configuration.GetSection("PayerMatching").Get<LRN.PayerPolicyMapper.Core.MatchingOptions>()
    ?? new LRN.PayerPolicyMapper.Core.MatchingOptions());
builder.Services.AddSingleton<LRN.PayerPolicyMapper.Core.Abstractions.IReferenceDataRepository>(sp =>
    new LRN.PayerPolicyMapper.Core.Data.SqlReferenceDataRepository(
        builder.Configuration.GetConnectionString("DefaultConnection")
        ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is missing. It must point to LRNMaster.")));
builder.Services.AddSingleton<LRN.PayerPolicyMapper.Core.Abstractions.IPayerPolicyIndexProvider,
    LRN.PayerPolicyMapper.Core.CachedPayerPolicyIndexProvider>();
builder.Services.AddSingleton<LRN.PayerPolicyMapper.Core.Abstractions.ILabInsuranceRepository>(sp =>
    new LRN.PayerPolicyMapper.Core.Data.SqlLabInsuranceRepository(builder.Configuration.GetConnectionString("DefaultConnection")!));
builder.Services.AddSingleton<LRN.PayerPolicyMapper.Core.Abstractions.IAuditRepository>(sp =>
    new LRN.PayerPolicyMapper.Core.Data.SqlAuditRepository(builder.Configuration.GetConnectionString("DefaultConnection")!));
builder.Services.AddSingleton<LRN.PayerPolicyMapper.Core.Abstractions.IPayerMapperRunRepository>(sp =>
    new LRN.PayerPolicyMapper.Core.Data.SqlPayerMapperRunRepository(builder.Configuration.GetConnectionString("DefaultConnection")!));
builder.Services.AddSingleton<LRN.PayerPolicyMapper.Core.Abstractions.INotificationService>(sp =>
    new LRN.PayerPolicyMapper.Core.Data.PayerMasterNotificationService(
        builder.Configuration.GetConnectionString("DefaultConnection")!,
        sp.GetRequiredService<ILogger<LRN.PayerPolicyMapper.Core.Data.PayerMasterNotificationService>>()));
builder.Services.AddSingleton<LRN.PayerPolicyMapper.Core.MatchingPipeline>();
builder.Services.AddScoped<IPayerMappingService, PayerMappingService>();
builder.Services.AddScoped<IPayerRulesAdminService, PayerRulesAdminService>();
builder.Services.AddScoped<IDenialWorkflowIssueNotifier, DenialWorkflowIssueNotifier>();
builder.Services.AddScoped<IDenialWorkflowEmailSender, SmtpDenialWorkflowEmailSender>();
builder.Services.AddScoped<IDenialWorkflowSupportService, DenialWorkflowSupportService>();
builder.Services.AddSingleton<IDenialWorkflowJobHistoryStore, DenialWorkflowJobHistoryStore>();
builder.Services.AddSingleton<IDenialWorkflowExportJobService, DenialWorkflowExportJobService>();
builder.Services.AddSingleton<IDenialMapperPushJobService, DenialMapperPushJobService>();
builder.Services.AddSingleton<IDenialWorkflowUploadJobService, DenialWorkflowUploadJobService>();
builder.Services.AddHttpClient();
// HIPAA checklist API-03: the JWT gate below authenticates; this makes authorization declarative
// as well. The fallback policy closes every endpoint to anonymous callers unless it is marked
// [AllowAnonymous] - and ApiAccessPolicyTests checks those marks match the gate's allow-list.
builder.Services
    .AddAuthentication(LrnGateAuthenticationHandler.SchemeName)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, LrnGateAuthenticationHandler>(
        LrnGateAuthenticationHandler.SchemeName, null);
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});
builder.Services.AddProblemDetails();
builder.Services.AddControllers(options =>
{
    // Global, scoped by route: covers an endpoint added tomorrow, not just the ones that remembered.
    options.Filters.AddService<LRN.ReportsApi.Filters.RequireLabAccessFilter>();
});
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
{
    options.Level = CompressionLevel.Fastest;
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    // Schema ids default to the short type name, which collides when two types share a name
    // across namespaces (e.g. Models.AssignInsightRequest vs a controller-nested AssignInsightRequest),
    // making /swagger/v1/swagger.json fail with 500. Qualify ids with the namespace; keep the
    // readable "OfT" form for generics so refs stay valid.
    options.CustomSchemaIds(SwaggerSchemaId);
});

static string SwaggerSchemaId(Type type)
{
    if (!type.IsGenericType)
        return (type.FullName ?? type.Name).Replace('+', '.');
    var name = type.Name[..type.Name.IndexOf('`')];
    var args = string.Join("And", type.GetGenericArguments().Select(SwaggerSchemaId));
    return $"{type.Namespace}.{name}Of{args}".Replace('+', '.');
}
// HIPAA checklist API-10: only the LRN Metrics / AR Workbench origin, never *. Localhost origins
// (local Vite/React debugging) are added in Development only.
builder.Services.AddCors(options =>
{
    options.AddPolicy("MetricsWeb", policy => policy
        .WithOrigins(ApiCors.Origins(builder.Environment.IsDevelopment()).ToArray())
        .AllowAnyHeader()
        .AllowAnyMethod()
        .AllowCredentials());
});

var app = builder.Build();

// Which database each lab and LRNMaster resolve to, and the setting that chose it (no credentials),
// so an environment that reaches the wrong database shows it in the log at startup.
app.Logger.LogInformation("KeyVault: {Vault}. LRNMaster: {Master}.",
    string.IsNullOrWhiteSpace(app.Configuration["KeyVault:Uri"]) ? "(none)" : app.Configuration["KeyVault:Uri"],
    LRN.ReportsApi.Services.LabConnectionResolver.Describe(app.Configuration.GetConnectionString("DefaultConnection")));

// Invitation / user mail (Graph): which of the three app-registration settings arrived, never the
// values. Key Vault delivers SECRETS named MasterFileProcessor--SharePoint--*; vault TAGS are not read.
{
    static string Has(IConfiguration c, string key, string fallback) =>
        !string.IsNullOrWhiteSpace(c[key]) ? "set" : !string.IsNullOrWhiteSpace(c[fallback]) ? "set (UserMail fallback)" : "MISSING";
    app.Logger.LogInformation(
        "User mail (Graph): TenantId {Tenant}, ClientId {Client}, ClientSecret {Secret}, SenderMailbox {Sender}.",
        Has(app.Configuration, "MasterFileProcessor:SharePoint:TenantId", "UserMail:TenantId"),
        Has(app.Configuration, "MasterFileProcessor:SharePoint:ClientId", "UserMail:ClientId"),
        Has(app.Configuration, "MasterFileProcessor:SharePoint:ClientSecret", "UserMail:ClientSecret"),
        string.IsNullOrWhiteSpace(app.Configuration["UserMail:SenderMailbox"]) ? "MISSING" : app.Configuration["UserMail:SenderMailbox"]);
}
foreach (var lab in app.Configuration.GetSection("LabConfig:LabsID").GetChildren())
{
    if (!int.TryParse(lab["Id"], out var labId) || labId <= 0) continue;
    var cs = LRN.ReportsApi.Services.LabConnectionResolver.Resolve(app.Configuration, labId, lab["Name"] ?? string.Empty, lab["ConnectionKey"], out var source);
    app.Logger.LogInformation("Lab {LabId} ({LabName}): {Database}, from {Source}.",
        labId, lab["Name"], LRN.ReportsApi.Services.LabConnectionResolver.Describe(cs), source);
}

// CC-08 findings (keys and server/database only - never the connection string).
foreach (var finding in sqlConnectionFindings)
{
    if (finding.Corrected)
        app.Logger.LogInformation("SQL connection policy: {Key} ({Target}): {Problem}", finding.Key, finding.Target, finding.Problem);
    else
        app.Logger.LogWarning("SQL connection policy: {Key} ({Target}): {Problem}", finding.Key, finding.Target, finding.Problem);
}

// API-02: external client secrets with no rotation date, expired, or about to expire.
foreach (var warning in ExternalApiClientSecretPolicy.Warnings(
    app.Configuration.GetSection(ExternalApiClientOptions.Section).Get<ExternalApiClientOptions>() ?? new ExternalApiClientOptions(),
    DateTime.UtcNow))
{
    app.Logger.LogWarning("{Warning}", warning);
}

// HIPAA checklist API-09: outside Development, an unhandled exception becomes a ProblemDetails body
// with a correlation id - no stack trace, no SQL text. The full error is logged server-side with
// row values scrubbed. (The JWT gate below has its own handler for the routes it guards.)
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler(errorApp => errorApp.Run(context =>
        ApiErrorHandling.WriteProblemAsync(context, app.Logger)));
}

app.Use(async (context, next) =>
{
    SecurityHeaders.Apply(context, app.Environment.IsDevelopment());
    await next();
});

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseResponseCompression();
app.UseCors("MetricsWeb");
// API-11: Swagger UI and the OpenAPI document exist in Development only. Production
// (web.config sets ASPNETCORE_ENVIRONMENT=Production) has no /swagger.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// API-07: outside the gate, so refused (401/403) and failed (500) requests are audited too.
app.UseMiddleware<PhiAccessAuditMiddleware>();

// JWT gate. HIPAA checklist API-03: every /api path needs a valid token EXCEPT the short allow-list
// in ApiAccessPolicy (token endpoint, health checks, client-logs). It used to be the other way round -
// a list of protected prefixes - so a new route outside the list ran with no authentication at all.
//
// client-logs exists to capture client-side errors, including ones caused by auth being broken or
// expired. Requiring a valid JWT there would reject the error report exactly when a session breaks.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;

    if (!ApiAccessPolicy.RequiresAuthentication(path))
    {
        await next();
        return;
    }

    var configuration = context.RequestServices.GetRequiredService<IConfiguration>();

    if (!WorkflowJwt.TryValidate(context.Request, configuration, out var principal, out var authFailureReason))
    {
        var importKey = configuration["DenialWorkflowAuth:ImportApiKey"] ?? string.Empty;
        var suppliedImportKey = context.Request.Headers["X-LRN-Workflow-Key"].ToString();
        var isImportEndpoint = ApiAccessPolicy.IsImportKeyPath(path);
        // The two payer-mapper resolve APIs are deliberately public for external integrations
        // (no JWT). They run under a marked "public" identity with no roles - PayerMappingController
        // recognizes the LRNPublicResolve authentication type for exactly these two actions, so the
        // carve-out grants nothing else under /api/master-values.
        var isPublicResolveEndpoint = ApiAccessPolicy.IsPublicResolve(path);

        // Constant-time comparison so response timing cannot be used to guess the key.
        var importKeyMatches = !string.IsNullOrWhiteSpace(importKey)
            && !string.IsNullOrEmpty(suppliedImportKey)
            && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(importKey),
                System.Text.Encoding.UTF8.GetBytes(suppliedImportKey));

        if (isImportEndpoint && importKeyMatches)
        {
            var identity = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "DenialWorker"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "LRNWorkflowImportKey");
            principal = new ClaimsPrincipal(identity);
        }
        else if (isPublicResolveEndpoint)
        {
            var identity = new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "PublicApiClient")
            }, "LRNPublicResolve");
            principal = new ClaimsPrincipal(identity);
        }
        else
        {
            // API-01 / API-09: the precise reason (expected issuer, audience, lifetime) is for the
            // server log. Outside Development the caller only learns that the token was refused.
            app.Logger.LogInformation("JWT refused for {Method} {Path} from {Ip}: {Reason}",
                context.Request.Method, path.Value, context.Connection.RemoteIpAddress?.ToString() ?? "unknown", authFailureReason);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(app.Environment.IsDevelopment()
                ? new { message = "Unauthorized. Login through LRN Metrics and open the workflow again.", reason = authFailureReason }
                : new { message = "Unauthorized. Login through LRN Metrics and open the workflow again.", reason = "Token missing, invalid or expired." });
            return;
        }
    }

    try
    {
        context.User = principal;
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // The caller disconnected or deliberately superseded the request. This is not an
        // application incident and must not generate an error file or Teams notification.
        return;
    }
    catch (SqlException ex) when (
        context.RequestAborted.IsCancellationRequested &&
        ex.Message.Contains("Operation cancelled by user", StringComparison.OrdinalIgnoreCase))
    {
        // SqlClient can report cancellation of ExecuteReaderAsync as a SqlException instead
        // of OperationCanceledException after it has sent ATTENTION to SQL Server. React
        // intentionally aborts stale workflow loads, so this is also a normal disconnect.
        return;
    }
    catch (UnauthorizedAccessException ex)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { message = ex.Message });
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("LabId", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { message = ex.Message });
    }
    catch (Exception ex)
    {
        var notifier = context.RequestServices.GetRequiredService<IDenialWorkflowIssueNotifier>();
        var report = await notifier.ReportAsync(context, ex, $"{context.Request.Method} {context.Request.Path}", CancellationToken.None);
        var support = context.RequestServices.GetRequiredService<IConfiguration>()
            .GetSection("DenialWorkflowSupport:AdminEmails")
            .Get<string[]>() ?? Array.Empty<string>();

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.Headers["X-Correlation-ID"] = report.CorrelationId;
        await context.Response.WriteAsJsonAsync(new
        {
            message = "Issue happened. Please contact admin support.",
            correlationId = report.CorrelationId,
            supportEmails = support
        });
    }
});

app.UseRateLimiter();
app.UseAuthorization();
app.MapGet("/", () => Results.Ok("LRN.ReportsApi running")).AllowAnonymous();
app.MapGet("/health", () => Results.Ok("LRN.ReportsApi running")).AllowAnonymous();
app.MapControllers();
app.Run();
return 0;

/// <summary>
/// Layers Azure Key Vault over the configuration already loaded, when KeyVault:Uri names one.
/// Returns true when a vault was actually added, so the caller can then check what it delivered.
/// </summary>
static bool ApplyKeyVault(IConfigurationBuilder configuration, string? uri)
{
    var trimmed = uri?.Trim();
    if (string.IsNullOrEmpty(trimmed)) return false;

    // Validated rather than handed straight to the SDK: the URI is hand-maintained in
    // appsettings.json and a typo there ("https: //…") otherwise surfaces much later as a
    // connection string that is simply missing.
    if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var vaultUri) || vaultUri.Scheme != Uri.UriSchemeHttps)
        throw new InvalidOperationException(
            $"KeyVault:Uri must be an absolute https URI, e.g. https://kv-lrnmetrics-prod.vault.azure.net/ — got '{trimmed}'.");

    try
    {
        // DefaultAzureCredential so one build authenticates everywhere it is deployed: the app
        // pool's managed identity in Azure, AZURE_CLIENT_ID / AZURE_TENANT_ID / AZURE_CLIENT_SECRET
        // where a service principal is used instead, and the developer's `az login` or Visual
        // Studio account locally.
        configuration.AddAzureKeyVault(vaultUri, new DefaultAzureCredential());
    }
    catch (Exception ex)
    {
        // Continuing would boot the app with no connection strings and no JWT signing key. It
        // would then answer every request with a failure raised deep inside a repository, naming
        // a missing connection string rather than the vault that never loaded. Stop here, where
        // the message can name the real cause.
        throw new InvalidOperationException(
            $"Could not load secrets from Azure Key Vault '{vaultUri}'. The vault uses RBAC (not access " +
            $"policies), so the identity running this process needs the 'Key Vault Secrets User' role on it, " +
            $"and this host must be able to reach the vault.", ex);
    }

    return true;
}

/// <summary>
/// Confirms the vault actually delivered the settings the app cannot run without.
///
/// A vault that authenticates but holds none of these is not a hypothetical: it is what a
/// deployment looks like when the identity and RBAC are in place but the secrets were never
/// created. Nothing fails at startup, so the app comes up clean and then throws
/// "DefaultConnection not configured" on the first request that touches a database - an error
/// that names the symptom and hides the cause. Checking here lets the message name the secret
/// that is missing, at the moment the app would otherwise have carried on.
/// </summary>
static void RequireVaultSecrets(IConfiguration configuration, params string[] requiredKeys)
{
    var missing = requiredKeys.Where(k => string.IsNullOrWhiteSpace(configuration[k])).ToArray();
    if (missing.Length == 0) return;

    // Config key -> the secret name to create, which is the only form that helps at 2am.
    var secretNames = string.Join(", ", missing.Select(k => k.Replace(":", "--")));
    throw new InvalidOperationException(
        $"Azure Key Vault was read successfully but is missing {missing.Length} required secret(s): {secretNames}. " +
        $"Create them in the vault (secret names use '--' where configuration uses ':'), or clear KeyVault:Uri to " +
        $"run from local settings instead. Values stored as vault TAGS are not secrets and are never loaded.");
}

