using System.Security.Claims;

namespace LRN.ReportsApi.Security;

/// <summary>
/// Role model for the Payer Master screens (Requirements Spec §2).
/// The legacy "Admin" role is treated as LRN Admin so existing users keep full access.
/// </summary>
public static class PayerMasterRoles
{
    public static bool HasAnyRole(ClaimsPrincipal user, params string[] roles)
        => user.Claims
            .Where(c => c.Type == ClaimTypes.Role || c.Type is "role" or "roles")
            .Any(c => roles.Any(r => string.Equals(c.Value, r, StringComparison.OrdinalIgnoreCase)));

    // The same admin set LabMetricsDashboard uses (MenuAccessFilter.IsFullAdmin): Admin, Super Admin,
    // LRN Admin. "Super Admin" was missing, so a Super Admin could open Menu Master / Role Menu
    // Mapping in LRN Metrics but every api/menu call behind them came back 403.
    public static bool IsLrnAdmin(ClaimsPrincipal u) => HasAnyRole(u, "Admin", "Super Admin", "SuperAdmin", "LRN Admin", "LRNAdmin");
    public static bool IsPayerPolicyAdmin(ClaimsPrincipal u) => HasAnyRole(u, "Payer Policy Admin", "PayerPolicyAdmin");
    public static bool IsReportsAnalyst(ClaimsPrincipal u) => HasAnyRole(u, "Reports Analyst", "ReportsAnalyst");
    public static bool IsReportsManager(ClaimsPrincipal u) => HasAnyRole(u, "Reports Manager", "ReportsManager");
    public static bool IsEtl(ClaimsPrincipal u) => HasAnyRole(u, "ETL", "Etl");

    // Payer Policy Insurance Master
    public static bool CanViewPolicy(ClaimsPrincipal u) => IsLrnAdmin(u) || IsPayerPolicyAdmin(u) || IsReportsAnalyst(u) || IsEtl(u);
    public static bool CanWritePolicy(ClaimsPrincipal u) => IsLrnAdmin(u) || IsPayerPolicyAdmin(u) || IsReportsAnalyst(u);
    public static bool PolicyRequiresApproval(ClaimsPrincipal u) => IsReportsAnalyst(u) && !IsLrnAdmin(u) && !IsPayerPolicyAdmin(u);
    public static bool CanApprovePolicy(ClaimsPrincipal u) => IsLrnAdmin(u) || IsPayerPolicyAdmin(u);

    // Lab Insurance Master
    public static bool CanViewLab(ClaimsPrincipal u) => IsLrnAdmin(u) || IsReportsManager(u) || IsReportsAnalyst(u) || IsEtl(u);
    public static bool CanWriteLab(ClaimsPrincipal u) => IsLrnAdmin(u) || IsReportsManager(u) || IsReportsAnalyst(u);
    public static bool LabRequiresApproval(ClaimsPrincipal u) => IsReportsAnalyst(u) && !IsLrnAdmin(u) && !IsReportsManager(u);
    public static bool CanApproveLab(ClaimsPrincipal u) => IsLrnAdmin(u) || IsReportsManager(u);

    /// <summary>
    /// The labs whose Master Values rows the caller may read: null (every lab) for the Master Values roles,
    /// otherwise the token's lab_id claims - a role such as Lab Admin that is only mapped to a page in Role
    /// Menu Mapping sees its own labs. Never taken from the request.
    /// </summary>
    public static IReadOnlyList<int>? LabScope(ClaimsPrincipal u)
        => CanViewLab(u) || CanViewPolicy(u)
            ? null
            : u.Claims
                .Where(c => string.Equals(c.Type, "lab_id", StringComparison.OrdinalIgnoreCase))
                .Select(c => int.TryParse(c.Value, out var id) ? id : 0)
                .Where(id => id > 0)
                .Distinct()
                .ToList();

    public static IReadOnlyList<string> RoleNames(ClaimsPrincipal u)
        => u.Claims
            .Where(c => c.Type == ClaimTypes.Role || c.Type is "role" or "roles")
            .Select(c => c.Value)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string UserName(ClaimsPrincipal u)
        => u.Identity?.Name
           ?? u.Claims.FirstOrDefault(c => c.Type is "name" or "preferred_username" or "unique_name" or "upn")?.Value
           ?? "system";
}
