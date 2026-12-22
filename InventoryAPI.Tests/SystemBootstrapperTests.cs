using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Security;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace InventoryAPI.Tests;

public sealed class SystemBootstrapperTests
{
    [Fact]
    public async Task EnsureAsync_CreatesSystemAndPersonnelRolesAndDeveloperOnlyWhenExplicitlyEnabled()
    {
        await using var db = CreateDb();
        db.Companies.Add(new Company
        {
            Id = 1,
            BusinessName = "Administración Central",
            Ruc = "00000000000",
            IsActive = true
        });
        await db.SaveChangesAsync();

        var configuration = CreateConfiguration(
            ("Bootstrap:Developer:Enabled", "true"),
            ("Bootstrap:Developer:Username", "omnistock.dev"),
            ("Bootstrap:Developer:Email", "developer@example.test"),
            ("Bootstrap:Developer:FirstName", "Yossimar"),
            ("Bootstrap:Developer:LastName", "Mercado Garcia"),
            ("Bootstrap:Developer:Password", "Initial-Developer-Password-2026!"));

        await SystemBootstrapper.EnsureAsync(
            db, configuration, NullLogger.Instance);

        var roles = await db.Roles.AsNoTracking().OrderBy(role => role.Id).ToListAsync();
        Assert.Collection(
            roles,
            role =>
            {
                Assert.Equal(1, role.Id);
                Assert.Equal("Desarrollador", role.Name);
            },
            role =>
            {
                Assert.Equal(2, role.Id);
                Assert.Equal("Administrador", role.Name);
            },
            role =>
            {
                Assert.Equal(3, role.Id);
                Assert.Equal("Trabajador", role.Name);
            },
            role =>
            {
                Assert.Equal(4, role.Id);
                Assert.Equal("Invitado", role.Name);
            });

        var developer = await db.Users.SingleAsync();
        Assert.Equal(1, developer.RoleId);
        Assert.Equal(1, developer.CompanyId);
        Assert.Equal("omnistock.dev", developer.Username);
        Assert.True(PasswordHashService.Verify(
            "Initial-Developer-Password-2026!", developer.Password!));
        Assert.False(developer.MustChangePassword);

        var employee = await db.Employees.SingleAsync();
        Assert.Equal(developer.Id, employee.UserId);
        Assert.Equal("Yossimar", employee.FirstName);
        Assert.Equal("Mercado Garcia", employee.LastName);
        Assert.Equal(1, employee.CompanyId);
    }

    [Fact]
    public async Task EnsureAsync_IsIdempotentAndDoesNotRotateAnExistingDeveloperPassword()
    {
        await using var db = CreateDb();
        db.Companies.Add(new Company
        {
            Id = 1,
            BusinessName = "Administración Central",
            Ruc = "00000000000",
            IsActive = true
        });
        await db.SaveChangesAsync();

        var firstConfiguration = CreateConfiguration(
            ("Bootstrap:Developer:Enabled", "true"),
            ("Bootstrap:Developer:Username", "omnistock.dev"),
            ("Bootstrap:Developer:Email", "developer@example.test"),
            ("Bootstrap:Developer:FirstName", "Yossimar"),
            ("Bootstrap:Developer:LastName", "Mercado Garcia"),
            ("Bootstrap:Developer:Password", "Initial-Developer-Password-2026!"));
        await SystemBootstrapper.EnsureAsync(db, firstConfiguration, NullLogger.Instance);

        var storedHash = (await db.Users.SingleAsync()).Password;

        var laterConfiguration = CreateConfiguration(
            ("Bootstrap:Developer:Enabled", "true"),
            ("Bootstrap:Developer:Username", "another.dev"),
            ("Bootstrap:Developer:Email", "another@example.test"),
            ("Bootstrap:Developer:FirstName", "Another"),
            ("Bootstrap:Developer:LastName", "Developer"),
            ("Bootstrap:Developer:Password", "Different-Password-For-Later-2026!"));
        await SystemBootstrapper.EnsureAsync(db, laterConfiguration, NullLogger.Instance);

        Assert.Equal(1, await db.Users.CountAsync());
        Assert.Equal(storedHash, (await db.Users.SingleAsync()).Password);
        Assert.Equal(4, await db.Roles.CountAsync());
    }

    [Fact]
    public async Task EnsureAsync_RefusesToStartWithoutDeveloperOrExplicitBootstrapConfiguration()
    {
        await using var db = CreateDb();
        db.Companies.Add(new Company
        {
            Id = 1,
            BusinessName = "Administración Central",
            Ruc = "00000000000",
            IsActive = true
        });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SystemBootstrapper.EnsureAsync(
                db,
                CreateConfiguration(),
                NullLogger.Instance));
    }

    [Fact]
    public async Task EnsureAsync_RejectsWeakBootstrapPassword()
    {
        await using var db = CreateDb();
        db.Companies.Add(new Company
        {
            Id = 1,
            BusinessName = "Administración Central",
            Ruc = "00000000000",
            IsActive = true
        });
        await db.SaveChangesAsync();

        var configuration = CreateConfiguration(
            ("Bootstrap:Developer:Enabled", "true"),
            ("Bootstrap:Developer:Username", "omnistock.dev"),
            ("Bootstrap:Developer:Email", "developer@example.test"),
            ("Bootstrap:Developer:FirstName", "Yossimar"),
            ("Bootstrap:Developer:LastName", "Mercado Garcia"),
            ("Bootstrap:Developer:Password", "short"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SystemBootstrapper.EnsureAsync(db, configuration, NullLogger.Instance));

        Assert.Empty(await db.Users.ToListAsync());
    }

    private static AppDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static IConfiguration CreateConfiguration(
        params (string Key, string Value)[] values)
    {
        var settings = values.ToDictionary(value => value.Key, value => (string?)value.Value);
        return new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
    }
}
