using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LRN.ReportsApi.Controllers;
using LRN.ReportsApi.Filters;
using LRN.ReportsApi.Models;
using LRN.ReportsApi.Security;
using LRN.ReportsApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace LRN.ReportsApi.Tests;

// HIPAA checklist (docs/security/LRN_HIPAA_Checklist_Tracker.xlsx, sheet ReportsApi). One class per
// item; run one item with:  dotnet test --filter "HIPAA=API-04"

internal static class Hipaa
{
    public const string SigningKey = "0123456789abcdef0123456789abcdef0123456789abcdef";

    public static IConfiguration Config(params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DenialWorkflowAuth:JwtSigningKey"] = SigningKey,
            ["DenialWorkflowAuth:Issuer"] = "LRNMetrics",
            ["DenialWorkflowAuth:Audience"] = "LRNReportsApi",
        };
        foreach (var (key, value) in extra) settings[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    public static string Token(Dictionary<string, object?> payload, string key = SigningKey)
    {
        static string B64(byte[] v) => Convert.ToBase64String(v).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?> { ["alg"] = "HS256", ["typ"] = "JWT" }));
        var body = B64(JsonSerializer.SerializeToUtf8Bytes(payload));
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return $"{header}.{body}.{B64(hmac.ComputeHash(Encoding.ASCII.GetBytes($"{header}.{body}")))}";
    }

    public static Dictionary<string, object?> Payload(long iatOffsetSeconds = 0, long lifetimeSeconds = 3600, long? nbfOffsetSeconds = null, bool withIat = true)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var p = new Dictionary<string, object?>
        {
            ["iss"] = "LRNMetrics",
            ["aud"] = "LRNReportsApi",
            ["sub"] = "42",
            ["name"] = "jdoe",
            ["roles"] = new[] { "AR Analyst" },
            ["labs"] = new[] { new { labId = 4, labName = "Cove" } },
            ["exp"] = now + iatOffsetSeconds + lifetimeSeconds,
        };
        if (withIat) p["iat"] = now + iatOffsetSeconds;
        if (nbfOffsetSeconds is { } nbf) p["nbf"] = now + nbf;
        return p;
    }

    public static bool Validate(string token, IConfiguration config, out ClaimsPrincipal principal, out string reason)
    {
        var request = new DefaultHttpContext().Request;
        request.Headers.Authorization = $"Bearer {token}";
        return WorkflowJwt.TryValidate(request, config, out principal, out reason);
    }

    public static ClaimsPrincipal User(string name, IEnumerable<string>? roles = null, IEnumerable<int>? labs = null, string authType = "LRNWorkflowJwt")
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, name), new(ClaimTypes.NameIdentifier, name + "-id") };
        claims.AddRange((roles ?? Array.Empty<string>()).Select(r => new Claim(ClaimTypes.Role, r)));
        claims.AddRange((labs ?? Array.Empty<int>()).Select(l => new Claim("lab_id", l.ToString())));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authType, ClaimTypes.Name, ClaimTypes.Role));
    }

    public static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LRN.ReportsApi", "LRN.ReportsApi.csproj")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray());
    }

    public sealed class FakeUserLabs : IUserLabLookup
    {
        private readonly Dictionary<string, int[]> _labs;
        public int Calls { get; private set; }
        public FakeUserLabs(Dictionary<string, int[]>? labs = null) => _labs = labs ?? new();

        public Task<IReadOnlyList<DenialWorkflowLabOption>> GetLabsForUserAsync(string userName, CancellationToken ct)
        {
            Calls++;
            IReadOnlyList<DenialWorkflowLabOption> result = _labs.TryGetValue(userName, out var ids)
                ? ids.Select(i => new DenialWorkflowLabOption { LabId = i, LabName = $"Lab {i}" }).ToList()
                : new List<DenialWorkflowLabOption>();
            return Task.FromResult(result);
        }
    }
}

[Trait("HIPAA", "API-01")]
public class Hipaa_API01_JwtValidationTests
{
    [Fact]
    public void A_current_token_with_iat_and_a_60_minute_lifetime_is_accepted()
    {
        Assert.True(Hipaa.Validate(Hipaa.Token(Hipaa.Payload()), Hipaa.Config(), out var principal, out var reason), reason);
        Assert.Equal("jdoe", principal.Identity!.Name);
    }

    [Fact]
    public void A_token_without_iat_is_refused()
    {
        Assert.False(Hipaa.Validate(Hipaa.Token(Hipaa.Payload(withIat: false)), Hipaa.Config(), out _, out var reason));
        Assert.Contains("iat", reason);
    }

    [Fact]
    public void A_token_issued_in_the_future_is_refused()
    {
        Assert.False(Hipaa.Validate(Hipaa.Token(Hipaa.Payload(iatOffsetSeconds: 3600)), Hipaa.Config(), out _, out var reason));
        Assert.Contains("future", reason);
    }

    [Fact]
    public void A_token_used_before_nbf_is_refused()
    {
        Assert.False(Hipaa.Validate(Hipaa.Token(Hipaa.Payload(nbfOffsetSeconds: 1800)), Hipaa.Config(), out _, out var reason));
        Assert.Contains("nbf", reason);
    }

    [Fact]
    public void A_token_minted_for_longer_than_the_default_maximum_is_refused()
    {
        // 30 days - what a leaked signing key would be used to mint.
        var token = Hipaa.Token(Hipaa.Payload(lifetimeSeconds: 30L * 24 * 3600));
        Assert.False(Hipaa.Validate(token, Hipaa.Config(), out _, out var reason));
        Assert.Contains("lifetime", reason);
    }

    [Fact]
    public void The_maximum_lifetime_is_configurable_down_to_the_checklist_60_minutes()
    {
        var config = Hipaa.Config(("DenialWorkflowAuth:MaxTokenLifetimeMinutes", "60"));
        Assert.True(Hipaa.Validate(Hipaa.Token(Hipaa.Payload(lifetimeSeconds: 3600)), config, out _, out var ok), ok);
        Assert.False(Hipaa.Validate(Hipaa.Token(Hipaa.Payload(lifetimeSeconds: 2 * 3600)), config, out _, out _));
    }

    [Fact]
    public void Todays_8_hour_LabMetrics_tokens_still_pass_the_default()
    {
        // WorkflowJwtIssuer issues 480-minute tokens; the default must not lock every user out.
        Assert.True(Hipaa.Validate(Hipaa.Token(Hipaa.Payload(lifetimeSeconds: 480 * 60)), Hipaa.Config(), out _, out var reason), reason);
    }

    [Fact]
    public void Expired_wrong_issuer_wrong_audience_and_tampered_tokens_are_refused()
    {
        var config = Hipaa.Config();
        var expired = Hipaa.Payload(iatOffsetSeconds: -7200, lifetimeSeconds: 3600);
        Assert.False(Hipaa.Validate(Hipaa.Token(expired), config, out _, out _));

        var issuer = Hipaa.Payload(); issuer["iss"] = "someone-else";
        Assert.False(Hipaa.Validate(Hipaa.Token(issuer), config, out _, out _));

        var audience = Hipaa.Payload(); audience["aud"] = "another-api";
        Assert.False(Hipaa.Validate(Hipaa.Token(audience), config, out _, out _));

        Assert.False(Hipaa.Validate(Hipaa.Token(Hipaa.Payload(), key: "a-different-key-that-is-at-least-32-chars"), config, out _, out _));
    }

    [Theory]
    [InlineData(5, 15)]
    [InlineData(30, 30)]
    [InlineData(60, 60)]
    [InlineData(1440, 60)]
    public void External_client_tokens_live_15_to_60_minutes(int configured, int expected)
        => Assert.Equal(expected, ExternalApiClientSecretPolicy.TokenLifetimeMinutes(configured));
}

[Trait("HIPAA", "API-02")]
public class Hipaa_API02_ExternalClientSecretTests
{
    private const string Secret = "s3cret-value-for-tests";

    private static AuthController Controller(DateTime? secretExpiresUtc)
    {
        var options = new ExternalApiClientOptions
        {
            TokenMinutes = 1440,
            Clients =
            {
                new ExternalApiClient
                {
                    ClientId = "acme", DisplayName = "Acme", SecretHash = ApiSecretHasher.Hash(Secret),
                    Roles = { "ETL" }, SecretExpiresUtc = secretExpiresUtc
                }
            }
        };
        return new AuthController(Options.Create(options), Hipaa.Config(), new MemoryCache(new MemoryCacheOptions()), NullLogger<AuthController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    [Fact]
    public void Secret_hash_is_pbkdf2_sha256_with_at_least_210000_iterations()
    {
        var parts = ApiSecretHasher.Hash("x").Split('$');
        Assert.Equal("pbkdf2", parts[0]);
        Assert.True(int.Parse(parts[1]) >= 210_000);
    }

    [Fact]
    public void An_expired_secret_is_refused_like_a_wrong_one()
    {
        var result = Assert.IsType<UnauthorizedObjectResult>(
            Controller(DateTime.UtcNow.AddDays(-1)).Token(new AuthController.TokenRequest { ClientId = "acme", ClientSecret = Secret }));
        Assert.Contains("invalid_client", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public void A_secret_within_its_rotation_date_works_and_the_token_is_capped_at_60_minutes()
    {
        var result = Assert.IsType<OkObjectResult>(
            Controller(DateTime.UtcNow.AddDays(200)).Token(new AuthController.TokenRequest { ClientId = "acme", ClientSecret = Secret }));
        var expiresIn = (int)result.Value!.GetType().GetProperty("expires_in")!.GetValue(result.Value)!;
        Assert.InRange(expiresIn, 59 * 60, 60 * 60);
    }

    [Fact]
    public void Startup_warns_about_missing_expired_and_expiring_secrets()
    {
        var now = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var options = new ExternalApiClientOptions
        {
            Clients =
            {
                new ExternalApiClient { ClientId = "none" },
                new ExternalApiClient { ClientId = "expired", SecretExpiresUtc = now.AddDays(-1) },
                new ExternalApiClient { ClientId = "soon", SecretExpiresUtc = now.AddDays(10) },
                new ExternalApiClient { ClientId = "fine", SecretExpiresUtc = now.AddDays(300) },
                new ExternalApiClient { ClientId = "off", Enabled = false },
            }
        };

        var warnings = ExternalApiClientSecretPolicy.Warnings(options, now);
        Assert.Equal(3, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("'none'") && w.Contains("no SecretExpiresUtc"));
        Assert.Contains(warnings, w => w.Contains("'expired'") && w.Contains("expired"));
        Assert.Contains(warnings, w => w.Contains("'soon'"));
    }
}

[Trait("HIPAA", "API-03")]
public class Hipaa_API03_EndpointAuthorizationTests
{
    private static IEnumerable<(Type Controller, MethodInfo Action, string Path)> Routes()
    {
        var controllers = typeof(AuthController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract);

        foreach (var controller in controllers)
        {
            var prefixes = controller.GetCustomAttributes<RouteAttribute>().Select(r => r.Template).DefaultIfEmpty(string.Empty).ToList();
            foreach (var action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var templates = action.GetCustomAttributes<HttpMethodAttribute>().Select(a => a.Template ?? string.Empty).ToList();
                foreach (var prefix in prefixes)
                    foreach (var template in templates)
                    {
                        var combined = "/" + string.Join("/", new[] { prefix, template }.Where(s => !string.IsNullOrEmpty(s)));
                        yield return (controller, action, System.Text.RegularExpressions.Regex.Replace(combined, @"\{[^}]+\}", "1"));
                    }
            }
        }
    }

    private static bool AllowsAnonymous(Type controller, MethodInfo action) =>
        controller.GetCustomAttribute<AllowAnonymousAttribute>() is not null
        || action.GetCustomAttribute<AllowAnonymousAttribute>() is not null;

    [Fact]
    public void Every_api_route_requires_a_token_unless_it_is_on_the_allow_list()
    {
        var routes = Routes().ToList();
        Assert.NotEmpty(routes);

        foreach (var (controller, action, path) in routes)
        {
            Assert.True(path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase), $"{controller.Name}.{action.Name} is outside /api: {path}");
            Assert.Equal(!ApiAccessPolicy.IsAnonymous(path), ApiAccessPolicy.RequiresAuthentication(path));
        }
    }

    [Fact]
    public void AllowAnonymous_marks_and_the_gate_allow_list_agree()
    {
        // Both layers must say the same thing: the gate (path allow-list) and ASP.NET authorization
        // (fallback policy + [AllowAnonymous]). A mismatch is either an open endpoint or a broken one.
        foreach (var (controller, action, path) in Routes())
        {
            Assert.True(ApiAccessPolicy.IsAnonymous(path) == AllowsAnonymous(controller, action),
                $"{controller.Name}.{action.Name} ({path}): allow-listed={ApiAccessPolicy.IsAnonymous(path)}, [AllowAnonymous]={AllowsAnonymous(controller, action)}");
        }
    }

    [Fact]
    public void Every_allow_list_entry_matches_a_real_endpoint()
    {
        var paths = Routes().Select(r => r.Path).ToList();
        foreach (var allowed in ApiAccessPolicy.AnonymousPaths.Concat(ApiAccessPolicy.PublicResolvePaths).Concat(ApiAccessPolicy.ImportKeyPaths))
            Assert.Contains(paths, p => string.Equals(p, allowed, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("/api/some-new-controller/patients", true)]
    [InlineData("/api/master-values/insurance-payers", true)]
    [InlineData("/api/menu", true)]
    [InlineData("/api/denial-workflow/claims", true)]
    [InlineData("/api/auth/token", false)]
    [InlineData("/api/ar-workbench/health", false)]
    [InlineData("/api/denialworkflow/client-logs", false)]
    [InlineData("/health", false)]
    public void New_routes_are_closed_by_default(string path, bool requiresToken)
        => Assert.Equal(requiresToken, ApiAccessPolicy.RequiresAuthentication(path));

    [Fact]
    public void The_public_resolve_identity_cannot_open_anything_but_the_two_resolve_endpoints()
    {
        Assert.True(ApiAccessPolicy.IsPublicResolve("/api/master-values/payer-mapper/resolve-lab-payer"));
        Assert.False(ApiAccessPolicy.IsPublicResolve("/api/master-values/insurance-payers"));
        Assert.False(ApiAccessPolicy.IsPublicResolve("/api/denial-workflow/claims"));
    }
}

[Trait("HIPAA", "API-04")]
public class Hipaa_API04_LabAccessTests
{
    private static async Task<(IActionResult? Result, bool NextCalled, HttpContext Http)> RunFilter(
        string path, ClaimsPrincipal user, Dictionary<string, object?>? args = null, string? query = null, Hipaa.FakeUserLabs? lookup = null)
    {
        var http = new DefaultHttpContext { User = user };
        http.Request.Path = path;
        if (query is not null) http.Request.QueryString = new QueryString(query);

        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor { EndpointMetadata = new List<object>() });
        var context = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), args ?? new Dictionary<string, object?>(), controller: new object());
        var filter = new RequireLabAccessFilter(new LabAccess(lookup ?? new Hipaa.FakeUserLabs()), NullLogger<RequireLabAccessFilter>.Instance);

        var nextCalled = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object()));
        });
        return (context.Result, nextCalled, http);
    }

    [Fact]
    public async Task Changing_the_labId_in_the_query_string_to_another_lab_is_refused()
    {
        var (result, next, _) = await RunFilter("/api/denial-workflow/notes", Hipaa.User("jdoe", labs: new[] { 4 }), query: "?labId=7&claimId=C1");
        Assert.False(next);
        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, forbidden.StatusCode);
    }

    [Fact]
    public async Task The_callers_own_lab_is_allowed_and_recorded_for_the_audit()
    {
        var (result, next, http) = await RunFilter("/api/denial-workflow/notes", Hipaa.User("jdoe", labs: new[] { 4 }), query: "?labId=4");
        Assert.True(next);
        Assert.Null(result);
        Assert.Equal(new[] { 4 }, (IEnumerable<int>)http.Items[RequireLabAccessFilter.LabIdsItemKey]!);
    }

    [Fact]
    public async Task The_denial_dashboard_is_now_lab_checked()
    {
        // Before this fix DenialDashboardController had no lab check at all.
        var (_, next, _) = await RunFilter("/api/denial-dashboard/records", Hipaa.User("jdoe", labs: new[] { 4 }), new() { ["labId"] = 9 });
        Assert.False(next);
    }

    [Fact]
    public async Task A_lab_inside_a_json_body_is_checked()
    {
        var body = new DenialWorkflowFilter { LabId = 9 };
        var (_, next, _) = await RunFilter("/api/denial-workflow/claims/export", Hipaa.User("jdoe", labs: new[] { 4 }), new() { ["filter"] = body });
        Assert.False(next);
    }

    [Fact]
    public async Task Every_item_of_a_bulk_list_is_checked()
    {
        var items = new List<DenialWorkflowFilter> { new() { LabId = 4 }, new() { LabId = 9 } };
        var (_, next, _) = await RunFilter("/api/denial-dashboard/task-board", Hipaa.User("jdoe", labs: new[] { 4 }), new() { ["updates"] = items });
        Assert.False(next);
    }

    [Fact]
    public async Task Lab_Admin_is_not_an_every_lab_administrator()
    {
        // The old per-controller check treated any role CONTAINING "ADMIN" as site admin.
        var (_, next, _) = await RunFilter("/api/denial-workflow/notes", Hipaa.User("labadmin", roles: new[] { "Lab Admin" }, labs: new[] { 4 }), query: "?labId=9");
        Assert.False(next);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("LRN Admin")]
    [InlineData("Super Admin")]
    [InlineData("superadmin")]
    public async Task Site_admin_roles_reach_every_lab(string role)
    {
        var (_, next, _) = await RunFilter("/api/denial-workflow/notes", Hipaa.User("boss", roles: new[] { role }), query: "?labId=9");
        Assert.True(next);
    }

    [Theory]
    [InlineData("Non Admin")]
    [InlineData("Admin Assistant")]
    [InlineData("Lab Admin")]
    public void Roles_that_merely_contain_admin_are_not_admin(string role)
        => Assert.False(new LabAccess(new Hipaa.FakeUserLabs()).IsAdmin(Hipaa.User("x", roles: new[] { role })));

    [Fact]
    public async Task A_token_without_lab_claims_falls_back_to_the_users_assigned_labs()
    {
        var lookup = new Hipaa.FakeUserLabs(new() { ["legacy"] = new[] { 7 } });
        var allowed = await RunFilter("/api/denial-workflow/notes", Hipaa.User("legacy"), query: "?labId=7", lookup: lookup);
        var refused = await RunFilter("/api/denial-workflow/notes", Hipaa.User("legacy"), query: "?labId=8", lookup: lookup);
        Assert.True(allowed.NextCalled);
        Assert.False(refused.NextCalled);
    }

    [Fact]
    public async Task Reference_data_routes_are_not_lab_filtered()
    {
        var (_, next, _) = await RunFilter("/api/master-values/insurance-payers", Hipaa.User("jdoe", labs: new[] { 4 }), query: "?labId=9");
        Assert.True(next);
    }

    [Fact]
    public async Task An_unauthenticated_request_is_left_to_the_authentication_layer()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        var (result, next, _) = await RunFilter("/api/denial-workflow/notes", anonymous, query: "?labId=9");
        Assert.True(next);
        Assert.Null(result);
    }

    [Fact]
    public async Task A_lab_id_of_zero_is_never_access()
        => Assert.False(await new LabAccess(new Hipaa.FakeUserLabs()).CanAccessAsync(Hipaa.User("x", roles: new[] { "Admin" }), 0, default));
}

[Trait("HIPAA", "API-05")]
public class Hipaa_API05_PhiInUrlsTests
{
    [Fact]
    public void Query_values_are_redacted_and_names_kept()
    {
        Assert.Equal("/claims?labId=[REDACTED]&search=[REDACTED]",
            PhiRedactor.RedactUrl("/claims?labId=4&search=SMITH%20JOHN#row-3"));
        Assert.Equal("?claimId=[REDACTED]&flag", PhiRedactor.RedactQueryValues("?claimId=C123&flag"));
        Assert.Equal(string.Empty, PhiRedactor.RedactQueryValues(null));
    }

    [Fact]
    public void The_react_error_log_never_records_query_values()
    {
        var folder = Path.Combine(Path.GetTempPath(), "lrn-hipaa-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = Hipaa.Config(("Logging:ReactClient:LogDirectory", folder));
            var controller = new DenialWorkflowController(null!, null!, null!, null!, config, NullLogger<DenialWorkflowController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            controller.SaveReactClientLog(new ReactClientLogRequest
            {
                Message = "Conversion failed when converting the nvarchar value 'DOE, JANE' to data type int.",
                Url = "https://www.lrnanalytics.com/ARWorkbench/claims?claimId=CLM-778899&patient=DOE",
            });

            var text = File.ReadAllText(Directory.GetFiles(folder).Single());
            Assert.DoesNotContain("CLM-778899", text);
            Assert.DoesNotContain("DOE", text);
            Assert.Contains("claimId=[REDACTED]", text);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_ar_workbench_document_search_is_a_post()
    {
        var search = typeof(ArWorkbenchController).GetMethods()
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>())
            .Where(a => string.Equals(a.Template, "documents/search", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(search);
        Assert.All(search, a => Assert.Contains("POST", a.HttpMethods));
    }
}

[Trait("HIPAA", "API-07")]
public class Hipaa_API07_PhiAccessAuditTests
{
    private sealed class CaptureWriter : IPhiAccessAuditWriter
    {
        public List<PhiAccessAuditEntry> Entries { get; } = new();
        public bool TryWrite(PhiAccessAuditEntry entry) { Entries.Add(entry); return true; }
    }

    private static async Task<CaptureWriter> Run(string path, string query, ClaimsPrincipal user, RequestDelegate endpoint, bool enabled = true)
    {
        var writer = new CaptureWriter();
        var options = new OptionsMonitorStub(new PhiAccessAuditOptions { Enabled = enabled });
        var middleware = new PhiAccessAuditMiddleware(endpoint, writer, options);
        var http = new DefaultHttpContext { User = user, TraceIdentifier = "trace-1" };
        http.Request.Method = "GET";
        http.Request.Path = path;
        http.Request.QueryString = new QueryString(query);
        http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.1.2.3");
        await middleware.InvokeAsync(http);
        return writer;
    }

    private sealed class OptionsMonitorStub : IOptionsMonitor<PhiAccessAuditOptions>
    {
        public OptionsMonitorStub(PhiAccessAuditOptions value) => CurrentValue = value;
        public PhiAccessAuditOptions CurrentValue { get; }
        public PhiAccessAuditOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PhiAccessAuditOptions, string?> listener) => null;
    }

    [Fact]
    public async Task A_phi_read_records_user_lab_endpoint_record_ids_outcome_time_and_ip()
    {
        var before = DateTime.UtcNow;
        var writer = await Run("/api/denial-workflow/notes", "?labId=5&claimId=C100&search=SMITH",
            Hipaa.User("jdoe", roles: new[] { "AR Analyst" }, labs: new[] { 5 }), _ => Task.CompletedTask);

        var e = Assert.Single(writer.Entries);
        Assert.Equal("jdoe", e.UserName);
        Assert.Equal("AR Analyst", e.Roles);
        Assert.Equal("5", e.LabIds);
        Assert.Equal("GET", e.HttpMethod);
        Assert.Equal("/api/denial-workflow/notes", e.RequestPath);
        Assert.Equal("claimId=C100", e.RecordIds);
        Assert.Equal(200, e.StatusCode);
        Assert.Equal("Allowed", e.Outcome);
        Assert.Equal("10.1.2.3", e.ClientIp);
        Assert.Equal("trace-1", e.CorrelationId);
        Assert.True(e.OccurredUtc >= before.AddSeconds(-1));

        // Search text is never audited - it can be a patient name.
        Assert.DoesNotContain("SMITH", JsonSerializer.Serialize(e));
    }

    [Fact]
    public async Task A_refused_request_is_audited_as_denied()
    {
        var writer = await Run("/api/denial-dashboard/records", "?labId=9", Hipaa.User("jdoe", labs: new[] { 4 }),
            ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; });
        Assert.Equal("Denied", Assert.Single(writer.Entries).Outcome);
    }

    [Fact]
    public async Task A_failed_request_is_audited_as_an_error_and_the_exception_still_propagates()
    {
        var writer = new CaptureWriter();
        var middleware = new PhiAccessAuditMiddleware(_ => throw new InvalidOperationException("boom"), writer,
            new OptionsMonitorStub(new PhiAccessAuditOptions()));
        var http = new DefaultHttpContext { User = Hipaa.User("jdoe") };
        http.Request.Path = "/api/ar-workbench/claims";

        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(http));
        var e = Assert.Single(writer.Entries);
        Assert.Equal(500, e.StatusCode);
        Assert.Equal("Error", e.Outcome);
    }

    [Theory]
    [InlineData("/api/master-values/insurance-payers")]
    [InlineData("/api/denial-workflow/health")]
    [InlineData("/health")]
    public async Task Non_phi_routes_and_health_checks_are_not_audited(string path)
    {
        var writer = await Run(path, "", Hipaa.User("jdoe"), _ => Task.CompletedTask);
        Assert.Empty(writer.Entries);
    }

    [Fact]
    public async Task The_audit_can_be_switched_off_by_configuration()
    {
        var writer = await Run("/api/denial-workflow/notes", "?labId=5", Hipaa.User("jdoe"), _ => Task.CompletedTask, enabled: false);
        Assert.Empty(writer.Entries);
    }

    [Fact]
    public void The_setup_script_parses_and_matches_the_columns_the_writer_sends()
    {
        var sql = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sql", "PhiAccessAudit_Setup.sql"));
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using (var reader = new StringReader(sql))
        {
            parser.Parse(reader, out var errors);
            Assert.True(errors.Count == 0, string.Join(" | ", errors.Select(e => $"line {e.Line}: {e.Message}")));
        }

        var table = SqlPhiAccessAuditWriter.ToTable(Array.Empty<PhiAccessAuditEntry>());
        foreach (System.Data.DataColumn column in table.Columns)
            Assert.Contains($" {column.ColumnName} ", sql);

        Assert.Contains("INSTEAD OF UPDATE, DELETE", sql); // append-only
    }
}

[Trait("HIPAA", "API-08")]
public class Hipaa_API08_ResponseCachingTests
{
    [Theory]
    [InlineData("/api/denial-workflow/claims")]
    [InlineData("/api/ar-workbench/documents/12/download")]
    [InlineData("/api/master-values/insurance-payers")]
    public void Every_api_response_is_no_store(string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        SecurityHeaders.Apply(http, isDevelopment: false);

        Assert.Contains("no-store", http.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-cache", http.Response.Headers.Pragma.ToString());
    }

    [Fact]
    public void Non_api_paths_keep_their_own_caching()
    {
        var http = new DefaultHttpContext();
        http.Request.Path = "/health";
        SecurityHeaders.Apply(http, isDevelopment: false);
        Assert.Equal(string.Empty, http.Response.Headers.CacheControl.ToString());
    }
}

/// <summary>
/// Content-Security-Policy on the API. It serves JSON and files, never pages, so outside
/// Development the policy denies everything a browser could load or run from a response.
/// </summary>
[Trait("HIPAA", "CSP")]
public class Hipaa_CSP_ReportsApiTests
{
    private static IHeaderDictionary Headers(bool isDevelopment, string path = "/api/denial-workflow/claims")
    {
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        SecurityHeaders.Apply(http, isDevelopment);
        return http.Response.Headers;
    }

    [Theory]
    [InlineData("/api/denial-workflow/claims")]
    [InlineData("/health")]
    [InlineData("/swagger/index.html")]
    public void Production_policy_denies_everything(string path)
    {
        var csp = Headers(isDevelopment: false, path)["Content-Security-Policy"].ToString();

        Assert.Equal("default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'", csp);
    }

    [Fact]
    public void Production_never_allows_inline_or_eval_script()
    {
        var csp = Headers(isDevelopment: false)["Content-Security-Policy"].ToString();

        Assert.DoesNotContain("unsafe-inline", csp);
        Assert.DoesNotContain("unsafe-eval", csp);
        Assert.DoesNotContain("localhost", csp);
    }

    [Fact]
    public void Framing_is_refused_in_every_environment()
    {
        foreach (var dev in new[] { false, true })
        {
            var h = Headers(dev);
            Assert.Contains("frame-ancestors 'none'", h["Content-Security-Policy"].ToString());
            Assert.Equal("DENY", h["X-Frame-Options"].ToString());
        }
    }

    [Fact]
    public void Companion_headers_are_sent()
    {
        var h = Headers(isDevelopment: false);

        Assert.Equal("nosniff", h["X-Content-Type-Options"].ToString());
        Assert.Equal("no-referrer", h["Referrer-Policy"].ToString());
        Assert.Contains("camera=()", h["Permissions-Policy"].ToString());
    }
}

[Trait("HIPAA", "API-09")]
public class Hipaa_API09_ErrorLeakageTests
{
    [Fact]
    public async Task An_unhandled_error_returns_problem_details_without_the_exception_text()
    {
        var http = new DefaultHttpContext { TraceIdentifier = "corr-77" };
        http.Response.Body = new MemoryStream();
        http.Features.Set<IExceptionHandlerFeature>(new ExceptionHandlerFeature
        {
            Error = new InvalidOperationException("SELECT * FROM dbo.Patients WHERE Name = 'DOE, JANE'"),
            Path = "/api/auth/token"
        });

        await ApiErrorHandling.WriteProblemAsync(http, NullLogger.Instance);

        http.Response.Body.Position = 0;
        var body = await new StreamReader(http.Response.Body).ReadToEndAsync();
        Assert.Equal(500, http.Response.StatusCode);
        Assert.Contains("corr-77", body);
        Assert.DoesNotContain("SELECT", body);
        Assert.DoesNotContain("DOE", body);
        Assert.DoesNotContain(" at ", body);
    }

    [Theory]
    [InlineData("Conversion failed when converting the nvarchar value 'SMITH, JOHN' to data type int.", "SMITH")]
    [InlineData("Violation of PRIMARY KEY constraint 'PK_X'. The duplicate key value is (A123, 01/02/1960).", "A123")]
    [InlineData("String or binary data would be truncated. Truncated value: '1234 Elm St'.", "Elm")]
    [InlineData("Member SSN 123-45-6789 rejected", "123-45-6789")]
    public void Sql_error_text_is_scrubbed_of_row_values(string message, string phi)
    {
        var scrubbed = PhiRedactor.Scrub(message)!;
        Assert.DoesNotContain(phi, scrubbed);
        Assert.Contains(PhiRedactor.Placeholder, scrubbed);
    }

    [Fact]
    public async Task The_denial_workflow_issue_file_holds_no_query_values_or_row_values()
    {
        var folder = Path.Combine(Path.GetTempPath(), "lrn-hipaa-" + Guid.NewGuid().ToString("N"));
        try
        {
            var notifier = new DenialWorkflowIssueNotifier(
                null!,
                Options.Create(new DenialWorkflowSupportOptions { IssueLogFolder = folder, TeamsWebhookUrl = string.Empty }),
                new TestEnvironment(),
                NullLogger<DenialWorkflowIssueNotifier>.Instance);

            var http = new DefaultHttpContext { TraceIdentifier = "corr-1", User = Hipaa.User("jdoe") };
            http.Request.Method = "GET";
            http.Request.Path = "/api/denial-workflow/notes";
            http.Request.QueryString = new QueryString("?labId=4&claimId=CLM-555&token=abc");

            var report = await notifier.ReportAsync(http, new InvalidOperationException(
                "Conversion failed when converting the nvarchar value 'DOE, JANE' to data type int."), "GET notes");

            var text = File.ReadAllText(report.ErrorFilePath!);
            Assert.DoesNotContain("CLM-555", text);
            Assert.DoesNotContain("DOE, JANE", text);
            Assert.DoesNotContain("abc", text);
            Assert.Contains("claimId=[REDACTED]", text);
            Assert.Contains("InvalidOperationException", text);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "LRN.ReportsApi";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Production";
    }
}

[Trait("HIPAA", "API-10")]
public class Hipaa_API10_CorsTests
{
    [Fact]
    public void Production_allows_only_the_lrn_analytics_origin()
    {
        var origins = ApiCors.Origins(isDevelopment: false);
        Assert.All(origins, o => Assert.StartsWith("https://", o));
        Assert.DoesNotContain("*", origins);
        Assert.DoesNotContain(origins, o => o.Contains("localhost"));
        Assert.Contains("https://www.lrnanalytics.com", origins);
    }

    [Fact]
    public void Localhost_is_added_only_in_development()
        => Assert.Contains(ApiCors.Origins(isDevelopment: true), o => o.Contains("localhost"));
}

[Trait("HIPAA", "API-12")]
public class Hipaa_API12_RateLimitingTests
{
    private static RateLimiterOptions Options(params (string Key, string Value)[] settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();
        var services = new ServiceCollection();
        services.AddLrnRateLimiting(config);
        return services.BuildServiceProvider().GetRequiredService<IOptions<RateLimiterOptions>>().Value;
    }

    [Fact]
    public void A_user_is_limited_by_identity_and_an_anonymous_caller_by_ip()
    {
        var user = new DefaultHttpContext { User = Hipaa.User("jdoe") };
        Assert.Equal("user:jdoe-id", ApiRateLimiting.PartitionKey(user));

        var anonymous = new DefaultHttpContext();
        anonymous.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.0.0.9");
        Assert.Equal("ip:10.0.0.9", ApiRateLimiting.PartitionKey(anonymous));

        // Every external caller shares the public resolve identity, so it must count per IP.
        var publicResolve = new DefaultHttpContext { User = Hipaa.User("PublicApiClient", authType: "LRNPublicResolve") };
        publicResolve.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("10.0.0.10");
        Assert.Equal("ip:10.0.0.10", ApiRateLimiting.PartitionKey(publicResolve));
    }

    [Fact]
    public void Requests_past_the_per_minute_limit_are_refused()
    {
        var options = Options(("Security:RateLimiting:AuthenticatedPermitsPerMinute", "3"));
        var http = new DefaultHttpContext { User = Hipaa.User("busy") };

        for (var i = 0; i < 3; i++)
            Assert.True(options.GlobalLimiter!.AttemptAcquire(http).IsAcquired);
        Assert.False(options.GlobalLimiter!.AttemptAcquire(http).IsAcquired);

        // Another user is unaffected.
        Assert.True(options.GlobalLimiter!.AttemptAcquire(new DefaultHttpContext { User = Hipaa.User("other") }).IsAcquired);
        Assert.Equal(429, options.RejectionStatusCode);
    }

    [Fact]
    public void Rate_limiting_can_be_switched_off()
        => Assert.Null(Options(("Security:RateLimiting:Enabled", "false")).GlobalLimiter);

    [Fact]
    public void The_token_endpoint_carries_the_token_policy()
    {
        var attribute = typeof(AuthController).GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.Equal(ApiRateLimiting.TokenPolicy, attribute?.PolicyName);
    }
}

[Trait("HIPAA", "CC-08")]
public class Hipaa_CC08_SqlConnectionPolicyTests
{
    [Fact]
    public void Encrypt_off_is_switched_on_in_memory()
    {
        var (hardened, findings) = SqlConnectionPolicy.Evaluate("ConnectionStrings:X",
            "Server=db;Database=Lab;User ID=app;Password=p;Encrypt=False");
        Assert.NotNull(hardened);
        Assert.Contains("Encrypt=True", hardened!, StringComparison.OrdinalIgnoreCase);
        Assert.True(Assert.Single(findings).Corrected);
    }

    [Fact]
    public void TrustServerCertificate_and_sa_are_reported_never_changed_and_never_echoed()
    {
        var (_, findings) = SqlConnectionPolicy.Evaluate("ConnectionStrings:X",
            "Server=db;Database=Lab;User ID=sa;Password=TopSecret1;Encrypt=True;TrustServerCertificate=True");
        Assert.Equal(2, findings.Count(f => !f.Corrected));
        Assert.DoesNotContain(findings, f => f.Problem.Contains("TopSecret1") || f.Target.Contains("TopSecret1"));
    }

    [Fact]
    public void Apply_writes_the_corrected_string_back_to_configuration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Server=db;Database=LRNMaster;Integrated Security=True;Encrypt=False"
        }).Build();

        SqlConnectionPolicy.Apply(config);
        Assert.Contains("Encrypt=True", config.GetConnectionString("DefaultConnection")!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Enforce", true)]
    [InlineData("Warn", false)]
    [InlineData(" warn ", false)]
    public void Enforce_is_the_default(string? mode, bool enforced)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [SqlConnectionPolicy.ModeKey] = mode }).Build();
        Assert.Equal(enforced, SqlConnectionPolicy.IsEnforced(config));
    }
}

[Trait("HIPAA", "CC-10")]
public class Hipaa_CC10_NoSecretsInTrackedConfigTests
{
    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Development.json")]
    public void Tracked_appsettings_hold_no_webhook_password_or_key(string file)
    {
        var path = Hipaa.RepoFile("LRN.ReportsApi", file);
        if (!File.Exists(path)) return;
        var text = File.ReadAllText(path);

        Assert.DoesNotContain("webhook.office.com", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?i)password\s*=\s*[^;""\s]+", text);
        Assert.DoesNotMatch(@"(?i)""(JwtSigningKey|ImportApiKey|ClientSecret|SmtpPassword)""\s*:\s*""[^""]+""", text);
    }
}

[Trait("HIPAA", "CC-18")]
public class Hipaa_CC18_UploaderIdentityTests
{
    [Fact]
    public void A_claim_document_is_always_recorded_as_uploaded_by_the_signed_in_user()
    {
        // G14: the form's uploadedBy is ignored; the token decides.
        Assert.Equal("jdoe", DenialWorkflowController.UploadedByFromToken(Hipaa.User("jdoe")));
        Assert.Equal("ReactWorkflow", DenialWorkflowController.UploadedByFromToken(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
