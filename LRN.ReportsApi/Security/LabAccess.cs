using System.Security.Claims;
using LRN.ReportsApi.Models;
using LRN.ReportsApi.Services;

namespace LRN.ReportsApi.Security;

/// <summary>The one thing <see cref="LabAccess"/> needs from the workflow service: a user's assigned labs.</summary>
public interface IUserLabLookup
{
    Task<IReadOnlyList<DenialWorkflowLabOption>> GetLabsForUserAsync(string userName, CancellationToken ct);
}

/// <summary>Adapts the workflow service to the one member the access check uses.</summary>
public sealed class DenialWorkflowUserLabLookup : IUserLabLookup
{
    private readonly IDenialWorkflowService _service;

    public DenialWorkflowUserLabLookup(IDenialWorkflowService service) => _service = service;

    public Task<IReadOnlyList<DenialWorkflowLabOption>> GetLabsForUserAsync(string userName, CancellationToken ct)
        => _service.GetLabsForUserAsync(userName, ct);
}

/// <summary>Whether the caller may act on a given lab.</summary>
public interface ILabAccess
{
    Task<bool> CanAccessAsync(ClaimsPrincipal user, int labId, CancellationToken ct);

    bool IsAdmin(ClaimsPrincipal user);
}

/// <summary>
/// HIPAA checklist API-04 / CC-15: one server-side answer to "may this caller act on this lab".
///
/// <para>
/// Several controllers (notes, claim history, claim documents, escalations, the whole Denial
/// Dashboard) took a labId from the request and used it unchecked, so a token for lab 1 read lab 2
/// by changing one number. Others had their own copy of the check, and those copies treated any
/// role CONTAINING "ADMIN" - "Lab Admin" included - as an every-lab administrator.
/// </para>
/// <para>
/// Rule: an exact site-admin role reaches every lab; otherwise the signed token's lab claims are
/// authoritative; tokens with no lab claims fall back to the user's dbo.UserLabs assignment.
/// </para>
/// </summary>
public sealed class LabAccess : ILabAccess
{
    /// <summary>Identical for every refusal, so a caller cannot tell "not yours" from "no such lab".</summary>
    public const string DeniedMessage = "You do not have access to this lab.";

    /// <summary>Roles that reach every lab. Matched exactly - "Lab Admin" is NOT one of them.</summary>
    public static readonly IReadOnlyList<string> SiteAdminRoles = new[] { "Admin", "LRN Admin", "Super Admin" };

    private readonly IUserLabLookup _userLabs;

    public LabAccess(IUserLabLookup userLabs) => _userLabs = userLabs;

    public async Task<bool> CanAccessAsync(ClaimsPrincipal user, int labId, CancellationToken ct)
    {
        if (labId <= 0 || user?.Identity?.IsAuthenticated != true) return false;
        if (IsAdmin(user)) return true;

        var tokenLabIds = LabIdsFromToken(user);
        if (tokenLabIds.Count > 0) return tokenLabIds.Contains(labId);

        var name = UserName(user);
        if (string.IsNullOrWhiteSpace(name)) return false;

        var labs = await _userLabs.GetLabsForUserAsync(name, ct);
        return labs.Any(l => l.LabId == labId);
    }

    public bool IsAdmin(ClaimsPrincipal user) => HasRole(user, SiteAdminRoles.ToArray());

    /// <summary>Whether the caller holds any of these roles, compared exactly (case, spaces and punctuation ignored).</summary>
    public static bool HasRole(ClaimsPrincipal user, params string[] roles)
    {
        if (user is null) return false;

        var held = user.Claims
            .Where(c => IsRoleClaim(c.Type))
            .SelectMany(c => c.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(Normalize)
            .Where(v => v.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        return roles.Select(Normalize).Any(held.Contains);
    }

    /// <summary>The lab ids the signed token asserts.</summary>
    public static HashSet<int> LabIdsFromToken(ClaimsPrincipal user)
    {
        if (user is null) return new HashSet<int>();

        return user.Claims
            .Where(c => string.Equals(c.Type, "lab_id", StringComparison.OrdinalIgnoreCase))
            .SelectMany(c => c.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(v => int.TryParse(v, out var id) ? id : 0)
            .Where(id => id > 0)
            .ToHashSet();
    }

    public static string? UserName(ClaimsPrincipal user) =>
        FirstClaim(user, ClaimTypes.Name, "name", "preferred_username", "unique_name", "upn", ClaimTypes.Email, "email");

    public static string? FirstClaim(ClaimsPrincipal user, params string[] names)
    {
        if (user is null) return null;

        foreach (var name in names)
        {
            var value = user.Claims
                .FirstOrDefault(c => string.Equals(c.Type, name, StringComparison.OrdinalIgnoreCase))?.Value;
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }

    private static bool IsRoleClaim(string type) =>
        string.Equals(type, ClaimTypes.Role, StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "role", StringComparison.OrdinalIgnoreCase)
        || string.Equals(type, "roles", StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string? value) =>
        new((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}
