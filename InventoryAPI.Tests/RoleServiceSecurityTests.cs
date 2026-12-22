using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class RoleServiceSecurityTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UpdateRolePermissionsAsync_RejectsSystemRolesWithoutChangingTheirPermissions(int roleId)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new AppDbContext(options);
        db.Roles.Add(new Role { Id = roleId, Name = roleId == 1 ? "Desarrollador" : "Administrador" });
        db.Permissions.Add(new Permission { Id = 10, SystemCode = "TEST_PERMISSION", Name = "Permiso de prueba" });
        db.RolePermissions.Add(new RolePermission { RoleId = roleId, PermissionId = 10 });
        await db.SaveChangesAsync();

        var service = new RoleService(new WorkFlow(db));
        var result = await service.UpdateRolePermissionsAsync(roleId, []);

        Assert.False(result.Success);
        Assert.Contains("protegidos", result.Message, StringComparison.OrdinalIgnoreCase);
        var persisted = await db.RolePermissions.AsNoTracking().ToListAsync();
        Assert.Single(persisted);
        Assert.Equal(10, persisted[0].PermissionId);
    }
}
