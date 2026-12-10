namespace LRN.ReportsApi.Security;

/// <summary>
/// Which API paths need a caller, which are deliberately open, and which carry PHI.
///
/// <para>
/// HIPAA checklist API-03. The JWT gate in Program.cs used to list the paths it protected, so any
/// route outside that list - including one added tomorrow - ran with no authentication at all. It
/// now protects every <c>/api</c> path and lists only the exceptions, so a new endpoint is closed
/// until someone decides otherwise.
/// </para>
/// <para>
/// The same list is enforced a second time by ASP.NET Core authorization: a fallback policy
/// requires an authenticated caller on every endpoint, and only actions marked
/// <c>[AllowAnonymous]</c> are exempt. <c>ApiAccessPolicyTests</c> checks that the two lists agree.
/// </para>
/// </summary>
public static class ApiAccessPolicy
{
    /// <summary>
    /// The only API paths a caller may use without a token: the token endpoint itself, health
    /// checks, and the React error reporter (which must work exactly when the session has broken).
    /// </summary>
    public static readonly IReadOnlyList<string> AnonymousPaths = new[]
    {
        "/api/auth/token",
        "/api/denialworkflow/health",
        "/api/denial-workflow/health",
        "/api/denial-dashboard/health",
        "/api/ar-workbench/health",
        "/api/denialworkflow/client-logs",
        "/api/denial-workflow/client-logs",
    };

    /// <summary>
    /// Payer-mapper resolve APIs open to external integrations. They carry no PHI (a payer name and
    /// a state) and run under the marked LRNPublicResolve identity, which grants nothing else.
    /// </summary>
    public static readonly IReadOnlyList<string> PublicResolvePaths = new[]
    {
        "/api/master-values/payer-mapper/resolve-lab-payer",
        "/api/master-values/payer-mapper/resolve-payer-policy",
    };

    /// <summary>Paths the Denial worker may call with the import key instead of a JWT.</summary>
    public static readonly IReadOnlyList<string> ImportKeyPaths = new[]
    {
        "/api/denialworkflow/import",
        "/api/denial-workflow/import",
    };

    /// <summary>
    /// Route prefixes that read or write patient and claim data. Every request here is lab-checked
    /// (<see cref="Filters.RequireLabAccessFilter"/>) and written to the PHI access audit.
    /// Reference data (payer master, menus, user mail) is deliberately not listed.
    /// </summary>
    public static readonly IReadOnlyList<string> PhiPathPrefixes = new[]
    {
        "/api/denialworkflow",
        "/api/denial-workflow",
        "/api/denial-dashboard",
        "/api/ar-workbench",
        "/api/analytics",
        "/api/report-board",
    };

    /// <summary>True for every /api path that is not on the anonymous allow-list.</summary>
    public static bool RequiresAuthentication(PathString path) =>
        path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) && !IsAnonymous(path);

    public static bool IsAnonymous(PathString path) => MatchesAny(path, AnonymousPaths);

    public static bool IsPublicResolve(PathString path) => MatchesAny(path, PublicResolvePaths);

    public static bool IsImportKeyPath(PathString path) => MatchesAny(path, ImportKeyPaths);

    /// <summary>A PHI route, excluding its health check and the client error reporter.</summary>
    public static bool IsPhiPath(PathString path) => MatchesAny(path, PhiPathPrefixes) && !IsAnonymous(path);

    private static bool MatchesAny(PathString path, IReadOnlyList<string> prefixes)
    {
        foreach (var prefix in prefixes)
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
