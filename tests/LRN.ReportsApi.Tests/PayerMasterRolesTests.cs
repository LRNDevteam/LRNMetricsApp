using System.Security.Claims;
using LRN.ReportsApi.Security;
using Xunit;

namespace LRN.ReportsApi.Tests;

public class PayerMasterRolesTests
{
    private static ClaimsPrincipal UserWith(params string[] roles)
        => new(new ClaimsIdentity(roles.Select(r => new Claim(ClaimTypes.Role, r)), "test"));

    [Theory]
    [InlineData("Admin")]
    [InlineData("Super Admin")]
    [InlineData("superadmin")]
    [InlineData("LRN Admin")]
    [InlineData("LRNAdmin")]
    public void Full_admin_roles_manage_menus(string role) => Assert.True(PayerMasterRoles.IsLrnAdmin(UserWith(role)));

    [Theory]
    [InlineData("Lab Admin")]
    [InlineData("Lab User")]
    [InlineData("AR Workbench - System Administrator")]
    public void Other_roles_do_not(string role) => Assert.False(PayerMasterRoles.IsLrnAdmin(UserWith(role)));

    [Fact]
    public void A_lab_admin_reads_only_the_labs_on_their_token()
    {
        var user = UserWith("Lab Admin");
        Assert.Empty(PayerMasterRoles.LabScope(user)!);   // no labs assigned: nothing, not everything

        ((ClaimsIdentity)user.Identity!).AddClaim(new Claim("lab_id", "4"));
        Assert.Equal([4], PayerMasterRoles.LabScope(user)!);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Reports Manager")]
    [InlineData("Payer Policy Admin")]
    [InlineData("ETL")]
    public void Master_values_roles_read_every_lab(string role) => Assert.Null(PayerMasterRoles.LabScope(UserWith(role)));
}
