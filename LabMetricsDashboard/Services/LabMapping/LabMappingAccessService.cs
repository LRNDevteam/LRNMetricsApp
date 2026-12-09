using System.Security.Claims;
using LabMetricsDashboard.Filters;

namespace LabMetricsDashboard.Services.LabMapping;

/// <summary>
/// Which labs' mappings a user may see or change. Full admins: all. Lab Admin: the labs assigned to them
/// in dbo.UserLabs, read on every request so a removed assignment applies at once. Everyone else: none.
/// </summary>
public sealed class LabMappingAccessService
{
    private static readonly IReadOnlySet<int> None = new HashSet<int>();
    private readonly IUserManagementRepository _users;

    public LabMappingAccessService(IUserManagementRepository users) => _users = users;

    /// <summary>Null means every lab.</summary>
    public async Task<IReadOnlySet<int>?> AllowedLabIdsAsync(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true) return None;
        if (MenuAccessFilter.IsFullAdmin(user)) return null;
        if (!MenuAccessFilter.IsLabAdmin(user)) return None;
        if (!int.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return None;

        return (await _users.GetUserLabsAsync(userId)).Select(l => l.LabId).ToHashSet();
    }

    public async Task<bool> CanAccessAsync(ClaimsPrincipal user, int labId)
        => await AllowedLabIdsAsync(user) is not { } allowed || allowed.Contains(labId);
}
