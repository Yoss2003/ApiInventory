using System.Security.Claims;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Security;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class UserManagementReadPermissionTests
{
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static ClaimsPrincipal Principal(int roleId, int companyId = 7) =>
        new(new ClaimsIdentity(
        [
            new Claim("RoleId", roleId.ToString()),
            new Claim("CompanyId", companyId.ToString())
        ], "test"));

    private static async Task SeedPermissionAsync(
        AppDbContext db, int roleId, string systemCode)
    {
        db.Roles.Add(new Role
        {
            Id = roleId,
            Name = roleId == 2 ? "Administrador" : "Personal"
        });
        db.Permissions.Add(new Permission
        {
            Id = 10,
            Name = systemCode,
            SystemCode = systemCode
        });
        db.RolePermissions.Add(new RolePermission
        {
            Id = 20,
            RoleId = roleId,
            PermissionId = 10
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task AdministratorWithManageUsers_CanReadUsersAndAssignableRolesWithoutViewUsers()
    {
        await using var db = CreateContext();
        await SeedPermissionAsync(db, 2, InventoryPermissionCodes.ManageUsers);
        var policy = new InventoryAccessPolicy(db);
        var principal = Principal(roleId: 2);

        Assert.False(await policy.HasAsync(principal, InventoryPermissionCodes.ViewUsers));
        Assert.True(await policy.HasAsync(principal, InventoryPermissionCodes.ManageUsers));
        Assert.True(await policy.CanViewUserManagementAsync(principal));
    }

    [Fact]
    public async Task AdministratorWithViewUsersOnly_CanReadButDoesNotGainManagePermission()
    {
        await using var db = CreateContext();
        await SeedPermissionAsync(db, 2, InventoryPermissionCodes.ViewUsers);
        var policy = new InventoryAccessPolicy(db);
        var principal = Principal(roleId: 2);

        Assert.True(await policy.CanViewUserManagementAsync(principal));
        Assert.False(await policy.HasAsync(principal, InventoryPermissionCodes.ManageUsers));
    }

    [Fact]
    public async Task AdministratorWithoutEitherPermission_CannotReadUserManagement()
    {
        await using var db = CreateContext();
        var policy = new InventoryAccessPolicy(db);

        Assert.False(await policy.CanViewUserManagementAsync(Principal(roleId: 2)));
    }

    [Fact]
    public async Task NonManagerCannotUseManagerUserManagementEvenIfManageUsersIsAssigned()
    {
        await using var db = CreateContext();
        await SeedPermissionAsync(db, 3, InventoryPermissionCodes.ManageUsers);
        var policy = new InventoryAccessPolicy(db);

        Assert.False(await policy.CanViewUserManagementAsync(Principal(roleId: 3)));
    }
}
