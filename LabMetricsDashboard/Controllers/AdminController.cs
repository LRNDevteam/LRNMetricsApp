using LabMetricsDashboard.Filters;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Models.Menu;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using System.Security.Claims;

namespace LabMetricsDashboard.Controllers;

public class AdminController : Controller
{
    private static readonly SemaphoreSlim CreateUserGate = new(1, 1);
    private readonly IUserManagementRepository _repo;
    private readonly IPasswordHasher _hasher;
    private readonly IMenuApiClient _menuApi;
    private readonly IMenuService _menuService;
    private readonly IUserMailApiClient _userMail;
    private readonly HybridAuthOptions _hybrid;
    private readonly LabActivationService? _labActivation;

    public AdminController(IUserManagementRepository repo, IPasswordHasher hasher,
        IMenuApiClient menuApi, IMenuService menuService, IUserMailApiClient userMail, IOptions<HybridAuthOptions> hybrid,
        LabActivationService? labActivation = null)
    {
        _repo = repo;
        _hasher = hasher;
        _menuApi = menuApi;
        _menuService = menuService;
        _userMail = userMail;
        _hybrid = hybrid.Value;
        _labActivation = labActivation;
    }

    /// <summary>
    /// Labs a user can be given: those active on Manage Labs. Inactive labs are left out of every
    /// user-creation and assignment picker; Manage Labs itself still lists them so they can be enabled.
    /// </summary>
    private async Task<List<Lab>> ActiveLabsAsync()
        => (await _repo.GetAllLabsAsync()).Where(lab => lab.IsActive).ToList();

    /// <summary>Null when every lab is active; otherwise why the assignment is refused.</summary>
    private async Task<string?> InactiveLabErrorAsync(IEnumerable<int> labIds)
    {
        var ids = labIds.ToList();
        if (ids.Count == 0) return null;
        var active = (await ActiveLabsAsync()).Select(l => l.LabId).ToHashSet();
        return ids.All(active.Contains)
            ? null
            : "That lab is inactive. Enable it under Admin > Manage Labs before assigning users to it.";
    }

    // Same rule as LRN.ReportsApi ArWorkbenchUserRules.ValidateEmail.
    private static string? ValidateInviteEmail(string? email)
    {
        var value = email?.Trim() ?? string.Empty;
        if (value.Length == 0) return "Email is required - the invitation with the first-login link is sent there.";
        if (value.Length > 256) return "Email is too long.";
        try
        {
            var parsed = new System.Net.Mail.MailAddress(value);
            if (!string.Equals(parsed.Address, value, StringComparison.OrdinalIgnoreCase) || !value.Contains('.')) return "Enter a valid email address.";
        }
        catch (FormatException) { return "Enter a valid email address."; }
        return null;
    }

    // A new user's email address is also their username, so it must be valid as both (same rule as
    // LRN.ReportsApi ArWorkbenchUserRules.ValidateAccountEmail).
    private static string? ValidateNewUserEmail(string? email)
    {
        if (ValidateInviteEmail(email) is { } error) return error;
        var value = email!.Trim();
        if (value.Length > 100) return "The email address is the username, so it must be 100 characters or fewer.";
        return value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '@' or '-')
            ? null
            : "The email address is the username, so it can use letters, numbers and . _ @ - only.";
    }

    /// <summary>
    /// The same two kinds of account as the AR Workbench, chosen by the email domain. Organization
    /// address: signs in with Microsoft (MFA), no password or invitation. Any other address: password
    /// set from the invitation, then a code emailed at every sign-in. While Microsoft sign-in is off,
    /// everyone is the second kind.
    /// </summary>
    private void PrepareNewUser(LabUser user)
    {
        user.Email = user.Email.Trim().ToLowerInvariant();
        user.UserName = user.Email;
        user.PasswordHash = string.Empty;   // stored as NULL; the user sets it from the invitation
        var organization = _hybrid.IsOrganizationEmail(user.Email);
        user.AuthProvider = organization && _hybrid.EnableMicrosoftLogin ? LrnAuth.EntraProvider : LrnAuth.LocalProvider;
        user.IsExternalUser = !organization;
        user.CreatedBy = User?.Identity?.Name ?? string.Empty;
    }

    /// <summary>Invites a new password user. EmailSent is null for a Microsoft account, which needs no invitation.</summary>
    private async Task<(bool? EmailSent, string Message)> InviteNewUserAsync(int id, LabUser user)
    {
        if (user.IsEntra)
            return (null, $"User '{user.UserName}' created. They use \"Sign in with Microsoft\" with that address, so no password or invitation is needed.");
        var invite = await _userMail.SendInvitationAsync(id, isResend: false, HttpContext.RequestAborted);
        return (invite.EmailSent, InviteMessage(user.UserName, user.Email, invite));
    }

    // ── Who may change whom ──────────────────────────────────────────────────────────────
    // The user-management POSTs are not menu items, so MenuAccessFilter never guarded them. They now
    // require UserAdminPolicy (full admin or Lab Admin) and, for a Lab Admin, these per-request
    // checks: only users in (or not yet in) their own labs, only their own labs, and no admin roles.

    private bool IsFullAdmin => MenuAccessFilter.IsFullAdmin(User);
    private int CurrentUserId => int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;

    private async Task<HashSet<int>> MyLabIdsAsync()
        => (await _repo.GetUserLabsAsync(CurrentUserId)).Select(l => l.LabId).ToHashSet();

    private async Task<List<string>> RoleNamesOfAsync(int labUserId)
    {
        var names = (await _repo.GetAllRolesAsync()).ToDictionary(r => r.RoleID, r => r.RoleName);
        return (await _repo.GetUserRolesAsync(labUserId))
            .Select(ur => names.TryGetValue(ur.RoleID, out var n) ? n : string.Empty)
            .Where(n => n.Length > 0)
            .ToList();
    }

    /// <summary>Null when the caller may change <paramref name="targetUserId"/>; otherwise why not.</summary>
    private async Task<string?> UserScopeErrorAsync(int targetUserId)
    {
        if (IsFullAdmin) return null;
        if ((await RoleNamesOfAsync(targetUserId)).Any(MenuAccessFilter.IsAdminRoleName))
            return "Only a Super Admin can change an administrator's account.";
        var targetLabs = (await _repo.GetUserLabsAsync(targetUserId)).Select(l => l.LabId).ToList();
        // No labs yet - typically a new "Sign in with Microsoft" user waiting for access.
        if (targetLabs.Count == 0) return null;
        var mine = await MyLabIdsAsync();
        return targetLabs.Any(mine.Contains) ? null : "That user is not in any of your labs.";
    }

    private async Task<string?> RoleGrantErrorAsync(int roleId)
    {
        if (IsFullAdmin) return null;
        var role = (await _repo.GetAllRolesAsync()).FirstOrDefault(r => r.RoleID == roleId);
        if (role is null) return "That role no longer exists.";
        return MenuAccessFilter.IsAdminRoleName(role.RoleName) ? "Only a Super Admin can grant an administrator role." : null;
    }

    private async Task<string?> LabGrantErrorAsync(IEnumerable<int> labIds)
    {
        if (IsFullAdmin) return null;
        var mine = await MyLabIdsAsync();
        return labIds.All(mine.Contains) ? null : "You can only assign your own labs.";
    }

    private IActionResult Refused(string message) => StatusCode(StatusCodes.Status403Forbidden, new { success = false, errors = new[] { message } });

    private static string InviteMessage(string userName, string email, UserInvitationResult invite) => invite.EmailSent
        ? $"User '{userName}' created. An invitation with a one-time password was emailed to {email}."
        : $"User '{userName}' created, but the invitation email could not be sent ({invite.Message}). Use Send invite on the user list once mail is working.";

    // ── Invitation email + sent-mail log (shared with the AR Workbench) ─────────────────────

    /// <summary>Resend the first-login invitation: new link and one-time password; earlier ones stop working.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> SendInvitationAjax([FromForm] int userId, CancellationToken ct)
    {
        if (userId <= 0) return BadRequest(new { success = false, errors = new[] { "Invalid user" } });
        var user = await _repo.GetUserByIdAsync(userId);
        if (user == null) return NotFound(new { success = false, errors = new[] { "That user no longer exists." } });
        if (await UserScopeErrorAsync(userId) is { } scopeError) return Refused(scopeError);
        // An invitation sets a password; a Microsoft account has none and signs in with Microsoft.
        if (user.IsEntra) return Conflict(new { success = false, errors = new[] { "This user signs in with Microsoft and needs no invitation." } });
        if (!user.IsActive) return Conflict(new { success = false, errors = new[] { "Activate the user before sending an invitation." } });
        if (ValidateInviteEmail(user.Email) is { } emailError) return BadRequest(new { success = false, errors = new[] { emailError + " Edit the user first." } });

        var invite = await _userMail.SendInvitationAsync(userId, isResend: true, ct);
        return invite.EmailSent
            ? Json(new { success = true, emailSent = true, message = $"Invitation sent to {user.Email}. Any earlier link no longer works." })
            : Conflict(new { success = false, emailSent = false, errors = new[] { $"The invitation could not be sent: {invite.Message}" } });
    }

    /// <summary>
    /// Admin > Email Log: every email the system sends (invitations, Denial Workflow support, Payer
    /// Master notifications ...), from the shared dbo.EmailLog in LRN.ReportsApi.
    /// </summary>
    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> EmailLog()
    {
        ViewData["Title"] = "Admin - Email Log";
        return View(await _repo.GetAllRolesAsync());
    }

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> GetEmailTypesJson(CancellationToken ct)
    {
        var (code, json) = await _userMail.GetEmailTypesAsync(ct);
        return new ContentResult { StatusCode = code, Content = json, ContentType = "application/json" };
    }

    /// <summary>
    /// Sent emails, newest first by default. Filters: emailType (repeatable), roleId, status, application,
    /// from / to (dates), search. Sort: sortBy = sent | type | application | to | user | subject | status | sentBy, sortDesc.
    /// </summary>
    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> GetUserEmailsJson(int? roleId, string? status, string? application, string? search, int? labUserId,
        [FromQuery] string[]? emailType, DateTime? from, DateTime? to, string? sortBy, bool? sortDesc,
        bool oldestFirst = false, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        var query = new List<KeyValuePair<string, string?>>
        {
            new("roleId", roleId?.ToString()),
            new("status", status),
            new("application", application),
            new("search", search),
            new("labUserId", labUserId?.ToString()),
            new("from", from?.ToString("yyyy-MM-dd")),
            new("to", to?.ToString("yyyy-MM-dd")),
            new("sortBy", sortBy),
            new("sortDesc", sortDesc?.ToString().ToLowerInvariant()),
            new("oldestFirst", oldestFirst ? "true" : null),
            new("page", page.ToString()),
            new("pageSize", pageSize.ToString())
        };
        query.AddRange((emailType ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => new KeyValuePair<string, string?>("emailType", t)));
        var (code, json) = await _userMail.GetEmailsAsync(query, ct);
        return new ContentResult { StatusCode = code, Content = json, ContentType = "application/json" };
    }

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> GetUserEmailJson(long id, CancellationToken ct)
    {
        var (code, json) = await _userMail.GetEmailAsync(id, ct);
        return new ContentResult { StatusCode = code, Content = json, ContentType = "application/json" };
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        var users = await _repo.GetAllUsersAsync();
        var roles = await _repo.GetAllRolesAsync();
        var vm = new AdminViewModel
        {
            Users = users,
            Roles = roles
        };
        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> Users()
    {
        var vm = new AdminViewModel
        {
            Users = await _repo.GetAllUsersAsync(),
            Roles = await _repo.GetAllRolesAsync(),
            Labs = await ActiveLabsAsync()
        };
        // keep existing Users view for backward compatibility
        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> CreateUser()
    {
        var vm = new AdminViewModel
        {
            Roles = await _repo.GetAllRolesAsync(),
            Labs = await ActiveLabsAsync()
        };
        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> ListUsers()
    {
        var vm = new AdminViewModel
        {
            Users = await _repo.GetAllUsersAsync(),
            Roles = await _repo.GetAllRolesAsync(),
            Labs = await ActiveLabsAsync()
        };
        // Populate user -> labs map for server-side rendering
        var map = new Dictionary<int, IEnumerable<UserLab>>();
        var roleMap = new Dictionary<int, IEnumerable<Role>>();
        var rolesById = vm.Roles.ToDictionary(r => r.RoleID);
        var activeLabIds = vm.Labs.Where(lab => lab.IsActive).Select(lab => lab.LabId).ToHashSet();
        foreach (var u in vm.Users)
        {
            var labs = (await _repo.GetUserLabsAsync(u.LabUserID)).Where(lab => activeLabIds.Contains(lab.LabId)).ToList();
            map[u.LabUserID] = labs;

            var userRoles = await _repo.GetUserRolesAsync(u.LabUserID);
            roleMap[u.LabUserID] = userRoles
                .Select(ur => rolesById.TryGetValue(ur.RoleID, out var role) ? role : null)
                .Where(role => role != null)
                .Cast<Role>()
                .GroupBy(role => role.RoleID)
                .Select(group => group.First())
                .ToList();
        }
        vm.UserLabsMap = map;
        vm.UserRolesMap = roleMap;

        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> Roles()
    {
        var vm = new AdminViewModel
        {
            Roles = await _repo.GetAllRolesAsync()
        };
        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> AssignUserRole()
    {
        var vm = new AdminViewModel
        {
            Users = await _repo.GetAllUsersAsync(),
            Roles = await _repo.GetAllRolesAsync(),
            Labs = await ActiveLabsAsync()
        };
        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> AssignUserLabs()
    {
        var vm = new AdminViewModel
        {
            Users = await _repo.GetAllUsersAsync(),
            Roles = await _repo.GetAllRolesAsync(),
            Labs = await ActiveLabsAsync()
        };
        return View(vm);
    }

    [HttpGet]
    public async Task<IActionResult> GetUsersJson()
    {
        var users = (await _repo.GetAllUsersAsync()).ToList();

        var result = new List<object>();
        var allRoles = (await _repo.GetAllRolesAsync()).ToDictionary(r => r.RoleID);
        var activeLabIds = (await _repo.GetAllLabsAsync()).Where(lab => lab.IsActive).Select(lab => lab.LabId).ToHashSet();
        foreach (var u in users)
        {
            var labs = (await _repo.GetUserLabsAsync(u.LabUserID))
                .Where(ul => activeLabIds.Contains(ul.LabId))
                .Select(ul => new { ul.ULID, ul.LabId, ul.LabName })
                .ToList();
            var roles = (await _repo.GetUserRolesAsync(u.LabUserID))
                .Select(ur => new
                {
                    ur.UserRoleId,
                    ur.RoleID,
                    RoleName = allRoles.TryGetValue(ur.RoleID, out var role) ? role.RoleName : string.Empty
                })
                .GroupBy(role => role.RoleID)
                .Select(group => group.First())
                .ToList();
            result.Add(new {
                labUserID = u.LabUserID,
                userName = u.UserName,
                firstName = u.FirstName,
                lastName = u.LastName,
                email = u.Email,
                mobile = u.Mobile,
                isExternalUser = u.IsExternalUser,
                isActive = u.IsActive,
                authProvider = u.AuthProvider,
                lastLoginUtc = u.LastLoginUtc,
                roles = roles,
                labs = labs
            });
        }

        return Json(result);
    }

    [HttpGet]
    public async Task<IActionResult> GetRolesJson()
    {
        var roles = await _repo.GetAllRolesAsync();
        return Json(roles);
    }

    [HttpGet]
    public async Task<IActionResult> GetLabsJson()
    {
        var labs = await ActiveLabsAsync();
        return Json(labs);
    }

    [HttpGet]
    public async Task<IActionResult> GetUserRolesJson(int userId)
    {
        if (userId <= 0) return BadRequest();
        var urs = await _repo.GetUserRolesAsync(userId);
        return Json(urs);
    }

    [HttpGet]
    public async Task<IActionResult> GetUserLabsJson(int userId)
    {
        if (userId <= 0) return BadRequest();
        var uls = await _repo.GetUserLabsAsync(userId);
        return Json(uls);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> CreateUserAjax([FromForm] AdminViewModel vm)
    {
        // Validate using ModelState and explicit checks
        var errors = new List<string>();
        if (vm == null) return BadRequest(new { success = false, errors = new[] { "Invalid request" } });
        if (vm.NewUserRoleId is > 0 && await RoleGrantErrorAsync(vm.NewUserRoleId.Value) is { } roleError) return Refused(roleError);
        if ((await LabGrantErrorAsync(GetSelectedLabIds(vm)) ?? await InactiveLabErrorAsync(GetSelectedLabIds(vm))) is { } labError) return Refused(labError);
        if (!IsFullAdmin && !GetSelectedLabIds(vm).Any()) return Refused("Assign at least one of your labs.");

        // DataAnnotation validation for password/compare will be on ModelState
        if (!ModelState.IsValid)
        {
            errors.AddRange(ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
        }

        var user = vm.NewUser;
        if (ValidateNewUserEmail(user?.Email) is { } emailError)
            errors.Add(emailError);

        if (errors.Count > 0) return BadRequest(new { success = false, errors });

        await CreateUserGate.WaitAsync();
        try
        {
            if (await _repo.IsEmailInUseAsync(user!.Email))
                return Conflict(new { success = false, errors = new[] { EmailInUseMessage(user.Email) } });

            PrepareNewUser(user);
            var id = await _repo.CreateUserAsync(user);

            if (vm.NewUserRoleId.HasValue && vm.NewUserRoleId.Value > 0)
                await _repo.AssignRoleAsync(id, vm.NewUserRoleId.Value);

            foreach (var labId in GetSelectedLabIds(vm))
                await _repo.AssignUserLabAsync(new UserLab { LabUserID = id, LabId = labId });

            // After the role and labs exist, so the email lists them.
            var (emailSent, message) = await InviteNewUserAsync(id, user);
            return Json(new { success = true, id, emailSent, message });
        }
        finally
        {
            CreateUserGate.Release();
        }
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> CreateRoleAjax([FromForm] AdminViewModel vm)
    {
        var role = vm?.NewRole;
        if (role == null || string.IsNullOrWhiteSpace(role.RoleName)) return BadRequest(new { success = false, errors = new[] { "RoleName required" } });
        var id = await _repo.CreateRoleAsync(role);
        return Json(new { success = true, id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> AssignRoleAjax([FromForm] int assignUserId, [FromForm] int assignRoleId)
    {
        if (assignUserId <= 0 || assignRoleId <= 0) return BadRequest(new { success = false, errors = new[] { "Invalid user or role" } });
        if ((await UserScopeErrorAsync(assignUserId) ?? await RoleGrantErrorAsync(assignRoleId)) is { } error) return Refused(error);
        await _repo.AssignRoleAsync(assignUserId, assignRoleId);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> AssignUserLabAjax([FromForm] int assignUserId, [FromForm] int labId)
    {
        if (assignUserId <= 0 || labId <= 0) return BadRequest(new { success = false, errors = new[] { "Invalid user or lab" } });
        if ((await UserScopeErrorAsync(assignUserId) ?? await LabGrantErrorAsync(new[] { labId }) ?? await InactiveLabErrorAsync(new[] { labId })) is { } error) return Refused(error);
        var ul = new UserLab { LabId = labId, LabUserID = assignUserId };
        await _repo.AssignUserLabAsync(ul);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> RemoveUserRole([FromForm] int userRoleId)
    {
        if (userRoleId <= 0) return BadRequest();
        var userRole = await _repo.GetUserRoleByIdAsync(userRoleId);
        if (userRole is null) return Json(new { success = true });   // already gone
        if ((await UserScopeErrorAsync(userRole.LabUserID) ?? await RoleGrantErrorAsync(userRole.RoleID)) is { } error) return Refused(error);
        await _repo.RemoveUserRoleAsync(userRoleId);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> RemoveUserLab([FromForm] int ulid)
    {
        if (ulid <= 0) return BadRequest();
        var userLab = await _repo.GetUserLabByIdAsync(ulid);
        if (userLab is null) return Json(new { success = true });   // already gone
        if ((await UserScopeErrorAsync(userLab.LabUserID) ?? await LabGrantErrorAsync(new[] { userLab.LabId })) is { } error) return Refused(error);
        await _repo.RemoveUserLabAsync(ulid);
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> RemoveUser([FromForm] int userId)
    {
        if (userId <= 0) return BadRequest(new { success = false, errors = new[] { "Invalid user" } });
        if (await UserScopeErrorAsync(userId) is { } error) return Refused(error);
        await _repo.DeactivateUserAsync(userId, User?.Identity?.Name);
        return Json(new { success = true });
    }

    /// <summary>
    /// Admin > Manage Users > Link: moves a pending "Sign in with Microsoft" row onto the person's
    /// existing account, which keeps its username, roles and labs and becomes Microsoft-only.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> LinkEntraUser([FromForm] int pendingUserId, [FromForm] string? existingUserName)
    {
        var pending = pendingUserId > 0 ? await _repo.GetUserByIdAsync(pendingUserId) : null;
        if (pending is null || !pending.IsEntra)
            return BadRequest(new { success = false, errors = new[] { "Choose a user who signed in with Microsoft." } });

        var existing = string.IsNullOrWhiteSpace(existingUserName) ? null : await _repo.GetUserByUserNameAsync(existingUserName.Trim());
        if (existing is null)
            return BadRequest(new { success = false, errors = new[] { $"No user named '{existingUserName?.Trim()}' was found." } });

        try
        {
            await _repo.LinkEntraUserAsync(existing.LabUserID, pending.LabUserID, User.Identity?.Name ?? "admin");
        }
        catch (SqlException ex) when (ex.Number is >= 50001 and <= 50004)
        {
            return BadRequest(new { success = false, errors = new[] { ex.Message } });
        }

        return Json(new { success = true, message = $"'{existing.UserName}' now signs in with Microsoft as {pending.UserName}. Its roles and labs are unchanged; its password no longer works." });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> CreateUser(AdminViewModel vm)
    {
        if (vm.NewUserRoleId is > 0 && await RoleGrantErrorAsync(vm.NewUserRoleId.Value) is { } roleError)
            ModelState.AddModelError("NewUserRoleId", roleError);
        if ((await LabGrantErrorAsync(GetSelectedLabIds(vm)) ?? await InactiveLabErrorAsync(GetSelectedLabIds(vm))) is { } labError)
            ModelState.AddModelError("NewUserLabIds", labError);
        else if (!IsFullAdmin && !GetSelectedLabIds(vm).Any())
            ModelState.AddModelError("NewUserLabIds", "Assign at least one of your labs.");

        // Server-side validation via ModelState
        if (!ModelState.IsValid)
        {
            vm.Users = await _repo.GetAllUsersAsync();
            vm.Roles = await _repo.GetAllRolesAsync();
            vm.Labs = await ActiveLabsAsync();

            // Populate labs map for the list view
            var map = new Dictionary<int, IEnumerable<UserLab>>();
            foreach (var u in vm.Users)
            {
                var labs = await _repo.GetUserLabsAsync(u.LabUserID);
                map[u.LabUserID] = labs;
            }
            vm.UserLabsMap = map;

            ViewData["OpenCreateUserModal"] = true;
            return View("ListUsers", vm);
        }

        await CreateUserGate.WaitAsync();
        try
        {
            var user = vm.NewUser;
            var emailError = ValidateNewUserEmail(user.Email);
            if (emailError != null) ModelState.AddModelError("NewUser.Email", emailError);
            if (emailError == null && await _repo.IsEmailInUseAsync(user.Email))
                ModelState.AddModelError("NewUser.Email", EmailInUseMessage(user.Email));
            if (!ModelState.IsValid)
            {
                vm.Users = await _repo.GetAllUsersAsync();
                vm.Roles = await _repo.GetAllRolesAsync();
                vm.Labs = await ActiveLabsAsync();
                ViewData["OpenCreateUserModal"] = true;
                return View("ListUsers", vm);
            }
            PrepareNewUser(user);
            var id = await _repo.CreateUserAsync(user);

            if (vm.NewUserRoleId.HasValue && vm.NewUserRoleId.Value > 0)
                await _repo.AssignRoleAsync(id, vm.NewUserRoleId.Value);

            foreach (var labId in GetSelectedLabIds(vm))
                await _repo.AssignUserLabAsync(new UserLab { LabUserID = id, LabId = labId });

            var (emailSent, message) = await InviteNewUserAsync(id, user);
            TempData["AdminNotice"] = message;
            TempData["AdminNoticeKind"] = emailSent == false ? "warning" : "success";
            return RedirectToAction("ListUsers");
        }
        finally
        {
            CreateUserGate.Release();
        }
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id)
    {
        var user = await _repo.GetUserByIdAsync(id);
        if (user == null) return NotFound();
        ViewBag.Labs = await ActiveLabsAsync();
        ViewBag.SelectedLabIds = (await _repo.GetUserLabsAsync(id)).Select(lab => lab.LabId).Distinct().ToList();
        // Roles: active ones, plus any the user already holds (so an inactive role still shows and can
        // be removed). A Lab Admin is not offered administrator roles they cannot grant.
        var selectedRoleIds = (await _repo.GetUserRolesAsync(id)).Select(ur => ur.RoleID).Distinct().ToList();
        ViewBag.SelectedRoleIds = selectedRoleIds;
        ViewBag.Roles = (await _repo.GetAllRolesAsync())
            .Where(r => r.IsActive || selectedRoleIds.Contains(r.RoleID))
            .Where(r => IsFullAdmin || selectedRoleIds.Contains(r.RoleID) || !MenuAccessFilter.IsAdminRoleName(r.RoleName))
            .OrderBy(r => r.RoleName)
            .ToList();
        // A Microsoft account has no password to set: it signs in with Microsoft.
        ViewBag.CanSetPassword = CanSetPasswords && !user.IsEntra;
        ViewBag.IsMicrosoftAccount = user.IsEntra;
        ViewBag.IsEmailAccount = IsEmailAccount(user);
        return View(user);
    }

    // Setting another user's password is for Super Admin (Admin / LRN Admin) only - same rule as the
    // AR Workbench, where an AR Workbench System Administrator may too. Others send a password link.
    private bool CanSetPasswords => MenuAccessFilter.IsFullAdmin(User);
    private const int MinPasswordLength = 8;
    private const int MaxPasswordLength = 128;

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> Edit([FromForm] LabUser user, [FromForm] string? Password, [FromForm] string? ConfirmPassword, [FromForm] int[] LabIds,
        [FromForm] int[] RoleIds, [FromForm] bool RolesSubmitted)
    {
        if (user == null || user.LabUserID <= 0) return RedirectToAction(nameof(ListUsers));

        // Preserve non-editable fields (e.g. IsExternalUser, MiddleName) by loading the existing record.
        var existing = await _repo.GetUserByIdAsync(user.LabUserID);
        if (existing == null) return NotFound();

        // A Lab Admin edits users in their labs and adds or removes only their own labs; any other
        // lab the user has is left exactly as it was.
        var submittedLabIds = LabIds.Where(id => id > 0).Distinct().ToList();
        HashSet<int>? myLabs = null;
        if (!IsFullAdmin)
        {
            myLabs = await MyLabIdsAsync();
            var currentLabIds = (await _repo.GetUserLabsAsync(existing.LabUserID)).Select(l => l.LabId).ToHashSet();
            var scopeError = await UserScopeErrorAsync(existing.LabUserID)
                ?? (submittedLabIds.Any(id => !myLabs.Contains(id) && !currentLabIds.Contains(id)) ? "You can only assign your own labs." : null);
            if (scopeError is not null)
            {
                TempData["AdminError"] = scopeError;
                return RedirectToAction("Edit", new { id = user.LabUserID });
            }
        }

        // Roles: work out the change first and refuse it as a whole if any part is not allowed, so a
        // rejected save never leaves the user half-updated.
        var currentRoles = (await _repo.GetUserRolesAsync(existing.LabUserID)).ToList();
        var submittedRoleIds = RoleIds.Where(id => id > 0).Distinct().ToHashSet();
        var rolesToAdd = RolesSubmitted
            ? submittedRoleIds.Where(id => currentRoles.All(ur => ur.RoleID != id)).ToList()
            : new List<int>();
        var rolesToRemove = RolesSubmitted
            ? currentRoles.Where(ur => !submittedRoleIds.Contains(ur.RoleID)).ToList()
            : new List<UserRole>();
        foreach (var roleId in rolesToAdd.Concat(rolesToRemove.Select(ur => ur.RoleID)).Distinct())
        {
            if (await RoleGrantErrorAsync(roleId) is { } roleError)
            {
                TempData["AdminError"] = roleError;
                return RedirectToAction("Edit", new { id = user.LabUserID });
            }
        }

        // One account per email address, for every role. A user whose username is their email
        // address (AR Workbench Microsoft / external accounts) keeps that email.
        var newEmail = (user.Email ?? string.Empty).Trim();
        if (IsEmailAccount(existing) && !string.Equals(newEmail, existing.UserName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            TempData["AdminError"] = $"{existing.UserName} signs in with their email address, so the email cannot be changed.";
            return RedirectToAction("Edit", new { id = user.LabUserID });
        }
        var emailChanged = !string.Equals(newEmail, (existing.Email ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
        if (newEmail.Length > 0 && emailChanged && await _repo.IsEmailInUseAsync(newEmail, existing.LabUserID))
        {
            TempData["AdminError"] = EmailInUseMessage(newEmail);
            return RedirectToAction("Edit", new { id = user.LabUserID });
        }
        user.Email = newEmail;

        // The username is a sign-in identity: an email-address username is fixed, and no username may
        // be another user's username or email address.
        var newUserName = (user.UserName ?? string.Empty).Trim();
        if (newUserName.Length == 0 || IsEmailAccount(existing)) newUserName = existing.UserName;
        if (!string.Equals(newUserName, existing.UserName, StringComparison.OrdinalIgnoreCase)
            && await _repo.IsEmailInUseAsync(newUserName, existing.LabUserID))
        {
            TempData["AdminError"] = $"'{newUserName}' is already used by another user.";
            return RedirectToAction("Edit", new { id = user.LabUserID });
        }

        existing.UserName = newUserName;
        existing.FirstName = user.FirstName;
        existing.LastName = user.LastName;
        existing.Email = user.Email;
        existing.Mobile = user.Mobile;
        existing.IsActive = user.IsActive;

        string? pwdHash = null;
        if (!string.IsNullOrEmpty(Password) || !string.IsNullOrEmpty(ConfirmPassword))
        {
            if (existing.IsEntra)
            {
                TempData["AdminError"] = "This user signs in with Microsoft and has no password to set.";
                return RedirectToAction("Edit", new { id = user.LabUserID });
            }
            if (!CanSetPasswords)
            {
                TempData["AdminError"] = "Only a Super Admin can set a user's password. Use Send password link on the user list instead.";
                return RedirectToAction("Edit", new { id = user.LabUserID });
            }
            if (Password is null || Password.Length < MinPasswordLength || Password.Length > MaxPasswordLength)
            {
                TempData["AdminError"] = $"The new password must be {MinPasswordLength} to {MaxPasswordLength} characters.";
                return RedirectToAction("Edit", new { id = user.LabUserID });
            }
            if (Password != ConfirmPassword)
            {
                TempData["AdminError"] = "Password and confirmation do not match.";
                return RedirectToAction("Edit", new { id = user.LabUserID });
            }
            pwdHash = _hasher.Hash(Password);
        }

        await _repo.UpdateUserAsync(existing, pwdHash);
        var existingLabs = (await _repo.GetUserLabsAsync(existing.LabUserID)).ToList();
        var activeLabIds = (await ActiveLabsAsync()).Select(l => l.LabId).ToHashSet();
        submittedLabIds = submittedLabIds.Where(activeLabIds.Contains).ToList();
        // Labs outside a Lab Admin's own set are not theirs to change: keep them as they are.
        var untouchable = myLabs is null
            ? new HashSet<int>()
            : existingLabs.Select(l => l.LabId).Where(id => !myLabs.Contains(id)).ToHashSet();
        // Inactive labs are not on the edit form, so they never come back in LabIds. Keep the
        // user's assignment: they get the lab back when it is enabled on Manage Labs.
        untouchable.UnionWith(existingLabs.Select(l => l.LabId).Where(id => !activeLabIds.Contains(id)));
        foreach (var lab in existingLabs.Where(l => !untouchable.Contains(l.LabId)))
        {
            await _repo.RemoveUserLabAsync(lab.ULID);
        }
        foreach (var labId in submittedLabIds.Where(id => !untouchable.Contains(id)))
        {
            await _repo.AssignUserLabAsync(new UserLab { LabUserID = existing.LabUserID, LabId = labId });
        }

        foreach (var userRole in rolesToRemove)
            await _repo.RemoveUserRoleAsync(userRole.UserRoleId);
        foreach (var roleId in rolesToAdd)
            await _repo.AssignRoleAsync(existing.LabUserID, roleId);

        return RedirectToAction(nameof(ListUsers));
    }

    /// <summary>The username is the user's own email address.</summary>
    private static bool IsEmailAccount(LabUser user) => user.UserName.Contains('@')
        && string.Equals((user.Email ?? string.Empty).Trim(), user.UserName.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string EmailInUseMessage(string? email) =>
        $"The email address '{email?.Trim()}' is already used by another user. Each user needs their own email address.";

    private static IEnumerable<int> GetSelectedLabIds(AdminViewModel vm)
    {
        return vm.NewUserLabIds
            .Concat(vm.NewUserLabId.HasValue ? new[] { vm.NewUserLabId.Value } : Array.Empty<int>())
            .Where(id => id > 0)
            .Distinct();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> CreateRole(Role role)
    {
        if (string.IsNullOrWhiteSpace(role.RoleName))
            return RedirectToAction("Index");

        await _repo.CreateRoleAsync(role);
        return RedirectToAction("Index");
    }

// (Hashing moved to IPasswordHasher implementation)

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> AssignRole(int assignUserId, int assignRoleId)
    {
        if (assignUserId <= 0 || assignRoleId <= 0)
            return RedirectToAction("Index");
        if ((await UserScopeErrorAsync(assignUserId) ?? await RoleGrantErrorAsync(assignRoleId)) is not null)
            return Forbid();

        await _repo.AssignRoleAsync(assignUserId, assignRoleId);
        return RedirectToAction("Index");
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
    public async Task<IActionResult> AssignUserLab(int assignUserId, int labId)
    {
        if (assignUserId <= 0 || labId <= 0)
            return RedirectToAction("Index");
        if ((await UserScopeErrorAsync(assignUserId) ?? await LabGrantErrorAsync(new[] { labId }) ?? await InactiveLabErrorAsync(new[] { labId })) is not null)
            return Forbid();

        var ul = new UserLab { LabId = labId, LabUserID = assignUserId };
        await _repo.AssignUserLabAsync(ul);
        return RedirectToAction("Index");
    }

    // ?????????????????????????????????????????????????????????????
    // Lab Master management
    // ?????????????????????????????????????????????????????????????

    [HttpGet]
    public async Task<IActionResult> ManageLabs()
    {
        var labs = await _repo.GetAllLabsAsync();
        return View(labs);
    }

    /// <summary>
    /// AJAX endpoint used by the create-lab form to check name uniqueness.
    /// Returns { available: true/false }.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> IsLabNameAvailable(string labName, int? excludeId = null)
    {
        if (string.IsNullOrWhiteSpace(labName))
            return Json(new { available = false, reason = "Lab Name is required" });

        var existing = await _repo.GetLabByNameAsync(labName.Trim());
        var available = existing == null || (excludeId.HasValue && existing.LabId == excludeId.Value);
        return Json(new { available });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> CreateLab(Lab lab)
    {
        if (lab == null || string.IsNullOrWhiteSpace(lab.LabName))
        {
            ModelState.AddModelError(nameof(Lab.LabName), "Lab Name is required");
        }
        else
        {
            var existing = await _repo.GetLabByNameAsync(lab.LabName.Trim());
            if (existing != null)
            {
                ModelState.AddModelError(nameof(Lab.LabName), $"A lab with the name '{lab.LabName}' already exists.");
            }
        }

        if (!ModelState.IsValid)
        {
            TempData["LabError"] = string.Join("; ", ModelState.Values
                .SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
            return RedirectToAction(nameof(ManageLabs));
        }

        lab!.LabName = lab.LabName.Trim();
        lab.CreatedBy = User?.Identity?.Name ?? "system";
        await _repo.CreateLabAsync(lab);
        await RefreshLabActivationAsync();
        TempData["LabSuccess"] = $"Lab '{lab.LabName}' created successfully.";
        return RedirectToAction(nameof(ManageLabs));
    }

    /// <summary>
    /// One-click Enable / Disable from the Manage Labs list. An inactive lab is hidden from the
    /// Report Control Board, the navbar lab dropdown, every user-creation lab picker and the AR
    /// Workbench, and the Master File Processor stops running it. Enabling brings all of it back:
    /// this web server at once, other web servers, the AR Workbench and the processor within a
    /// minute or by their next pass.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> SetLabActive(int id, bool isActive)
    {
        var lab = await _repo.GetLabByIdAsync(id);
        if (lab == null) return NotFound();

        if (lab.IsActive != isActive)
        {
            lab.IsActive = isActive;
            lab.ModifiedBy = User?.Identity?.Name ?? "system";
            await _repo.UpdateLabAsync(lab);
            await RefreshLabActivationAsync();
        }

        TempData["LabSuccess"] = isActive
            ? $"Lab '{lab.LabName}' enabled. It is back on the Report Board, lab dropdowns and AR Workbench, and the Master File Processor will process it on its next pass."
            : $"Lab '{lab.LabName}' disabled. It is hidden from the Report Board, lab dropdowns, user creation and AR Workbench, and the Master File Processor will skip it.";
        return RedirectToAction(nameof(ManageLabs));
    }

    private async Task RefreshLabActivationAsync()
    {
        if (_labActivation is not null)
            await _labActivation.RefreshAsync(HttpContext.RequestAborted);
    }

    [HttpGet]
    public async Task<IActionResult> EditLab(int id)
    {
        var lab = await _repo.GetLabByIdAsync(id);
        if (lab == null) return NotFound();
        return View(lab);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> EditLab(Lab lab)
    {
        if (lab == null || lab.LabId <= 0) return RedirectToAction(nameof(ManageLabs));

        if (string.IsNullOrWhiteSpace(lab.LabName))
        {
            ModelState.AddModelError(nameof(Lab.LabName), "Lab Name is required");
        }
        else
        {
            var existing = await _repo.GetLabByNameAsync(lab.LabName.Trim());
            if (existing != null && existing.LabId != lab.LabId)
            {
                ModelState.AddModelError(nameof(Lab.LabName), $"A lab with the name '{lab.LabName}' already exists.");
            }
        }

        if (!ModelState.IsValid)
        {
            return View(lab);
        }

        lab.LabName = lab.LabName.Trim();
        lab.ModifiedBy = User?.Identity?.Name ?? "system";
        await _repo.UpdateLabAsync(lab);
        await RefreshLabActivationAsync();
        TempData["LabSuccess"] = $"Lab '{lab.LabName}' updated successfully.";
        return RedirectToAction(nameof(ManageLabs));
    }

    // ─────────────────────────────────────────────────────────────────────
    // Dynamic menu management (Menu Master + Access Control).
    // Screens proxy to LRN.ReportsApi (api/menu) and invalidate the navbar
    // cache after every save.
    // ─────────────────────────────────────────────────────────────────────

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public IActionResult MenuMaster() => View();

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public IActionResult AccessControl() => View();

    // The two pages Access Control replaced: old bookmarks and menu items still open the right tab.
    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public IActionResult RoleMenuMapping() => RedirectToAction(nameof(AccessControl));

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public IActionResult ReportVisibility() => RedirectToAction(nameof(AccessControl), new { tab = "reports" });

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> MenuItems(CancellationToken ct)
    {
        try { return Json(await _menuApi.GetMenuItemsAsync(ct)); }
        catch (InvalidOperationException ex) { return MenuError(ex); }
    }

    [HttpPost]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveMenuItem(int? id, [FromBody] MenuItemSaveRequest request, CancellationToken ct)
    {
        try
        {
            if (id.HasValue && id.Value > 0)
            {
                await _menuApi.UpdateMenuItemAsync(id.Value, request, ct);
            }
            else
            {
                id = await _menuApi.CreateMenuItemAsync(request, ct);
            }
            _menuService.InvalidateCache();
            return Json(new { success = true, id });
        }
        catch (InvalidOperationException ex) { return MenuError(ex); }
    }

    [HttpPost]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetMenuDisabled([FromBody] MenuDisabledDto dto, CancellationToken ct)
    {
        try
        {
            await _menuApi.SetMenuItemDisabledAsync(dto.MenuItemId, dto.IsDisabled, ct);
            _menuService.InvalidateCache();
            return Json(new { success = true });
        }
        catch (InvalidOperationException ex) { return MenuError(ex); }
    }

    [HttpPost]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteMenuItem([FromBody] MenuDeleteDto dto, CancellationToken ct)
    {
        try
        {
            await _menuApi.DeleteMenuItemAsync(dto.MenuItemId, ct);
            _menuService.InvalidateCache();
            return Json(new { success = true });
        }
        catch (InvalidOperationException ex) { return MenuError(ex); }
    }

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> MenuRoles(CancellationToken ct)
    {
        try { return Json(await _menuApi.GetRolesAsync(ct)); }
        catch (InvalidOperationException ex) { return MenuError(ex); }
    }

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> RoleMenus(int roleId, CancellationToken ct)
    {
        try { return Json(await _menuApi.GetRoleMenuIdsAsync(roleId, ct)); }
        catch (InvalidOperationException ex) { return MenuError(ex); }
    }

    /// <summary>
    /// Saves the Access Control tabs that are in the request; a tab left out (null) is not touched, so one
    /// tab can be saved alone or all three at once. <c>saved</c> lists the tabs that went through, also when a
    /// later one fails, because each is its own Reports API call.
    /// </summary>
    [HttpPost]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveAccessControl([FromBody] RoleAccessSaveDto dto, CancellationToken ct)
    {
        if (dto is null || dto.RoleId <= 0) return BadRequest(new { message = "Select a role first." });
        var saved = new List<string>();
        try
        {
            if (dto.MenuIds is not null)
            {
                await _menuApi.SaveRoleMenusAsync(dto.RoleId, dto.MenuIds, ct);
                saved.Add("menus");
            }
            if (dto.Features is not null)
            {
                await _menuApi.SaveRoleFeaturesAsync(dto.RoleId, dto.Features, ct);
                saved.Add("features");
            }
            if (dto.Reports is not null)
            {
                await _menuApi.SaveRoleReportVisibilityAsync(dto.RoleId, dto.Reports, ct);
                saved.Add("reports");
            }
            return Json(new { saved });
        }
        catch (InvalidOperationException ex) { return BadRequest(new { message = MenuErrorMessage(ex), saved }); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "The menu service did not respond. Try again.", saved });
        }
        finally { _menuService.InvalidateCache(); }
    }

    /// <summary>The options on the Access Control page's Other Screen Access tab.</summary>
    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> MenuFeatures(CancellationToken ct)
    {
        try { return Json(await _menuApi.GetFeatureCatalogAsync(ct)); }
        catch (InvalidOperationException ex) { return MenuError(ex); }
    }

    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public async Task<IActionResult> RoleFeatures(int roleId, CancellationToken ct)
    {
        try { return Json(await _menuApi.GetRoleFeaturesAsync(roleId, ct)); }
        catch (InvalidOperationException ex) { return MenuError(ex); }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Report Visibility: per-role tab and Key Insights access on the Standard
    // Reports pages, stored as Report.* rows of dbo.RoleFeatureAccess.
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>The pages, tabs and Key Insights on the Access Control page's Report Visibility tab.</summary>
    [HttpGet]
    [Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
    public IActionResult ReportVisibilityCatalog() =>
        Json(Models.ReportVisibility.ReportVisibilityCatalog.Pages.Select(p => new
        {
            p.Key,
            p.DisplayName,
            p.KeyInsightsLabel,
            KeyInsightsViewKey = Models.ReportVisibility.ReportVisibilityCatalog.KeyInsightsViewKey(p.Key),
            KeyInsightActions = p.KeyInsightActions.Select(a => new
            {
                Action = a.Action.ToString(),
                a.DisplayName,
                a.Description,
                FeatureKey = Models.ReportVisibility.ReportVisibilityCatalog.KeyInsightsKey(p.Key, a.Action)
            }),
            Tabs = p.Tabs.Select(t => new
            {
                t.Key,
                t.DisplayName,
                t.Note,
                ViewKey = Models.ReportVisibility.ReportVisibilityCatalog.TabViewKey(p.Key, t.Key)
            })
        }));

    /// <summary>Surface the Reports API error body (JSON {message}) as a 400 the screens can toast.</summary>
    private IActionResult MenuError(InvalidOperationException ex) => BadRequest(new { message = MenuErrorMessage(ex) });

    private static string MenuErrorMessage(InvalidOperationException ex)
    {
        var message = ex.Message;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(message);
            if (doc.RootElement.TryGetProperty("message", out var m)) message = m.GetString() ?? message;
        }
        catch (System.Text.Json.JsonException) { /* not JSON - use raw text */ }
        return message;
    }
}
