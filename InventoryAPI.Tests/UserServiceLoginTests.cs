using System.Security.Cryptography;
using System.Text;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Security;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace InventoryAPI.Tests;

public sealed class UserServiceLoginTests
{
    private sealed class TestEmailSender : IEmailSender
    {
        public bool IsConfigured => false;

        public Task SendAsync(OutboundEmail email, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task LoginAsync_DeveloperTwoFactorIsIndependentPerSelectedCompany()
    {
        const string password = "DeveloperPassword123!";
        const string jwtKey = "TestJwtSigningKeyThatIsAtLeastThirtyTwoCharsLong!";
        const string secret = "JBSWY3DPEHPK3PXP";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new AppDbContext(options);
        db.Companies.AddRange(
            new Company { Id = 11, BusinessName = "Empresa A", Ruc = "20111111111", IsActive = true },
            new Company { Id = 12, BusinessName = "Empresa B", Ruc = "20222222222", IsActive = true });
        db.Roles.Add(new Role { Id = 1, Name = "Desarrollador" });
        db.Users.Add(new User
        {
            Id = 90,
            Username = "master",
            Password = PasswordHashService.HashPassword(password),
            CompanyId = null,
            RoleId = 1,
            IsActive = true,
            StatusId = 1,
            MustChangePassword = false
        });
        db.UserTwoFactorSettings.Add(new UserTwoFactorSetting
        {
            UserId = 90,
            CompanyId = 11,
            Secret = secret,
            IsEnabled = true,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = jwtKey,
                ["Jwt:Issuer"] = "OmniStock.Tests",
                ["Jwt:Audience"] = "OmniStock.Tests"
            })
            .Build();
        var service = new UserService(
            new WorkFlow(db),
            configuration,
            new TestEmailSender(),
            NullLogger<UserService>.Instance);

        var companyAWithoutCode = await service.LoginAsync(new LoginRequestDTO
        {
            Username = "master", Password = password, CompanyId = 11
        });
        Assert.False(companyAWithoutCode.Success);
        Assert.True(companyAWithoutCode.Requires2FA);

        var companyB = await service.LoginAsync(new LoginRequestDTO
        {
            Username = "master", Password = password, CompanyId = 12
        });
        Assert.True(companyB.Success);
        Assert.False(companyB.Requires2FA);

        Assert.True(await service.GetTwoFactorStatusAsync(90, 11));
        Assert.False(await service.GetTwoFactorStatusAsync(90, 12));

        var companyBSetup = await service.Generate2FAAsync(90, 12, password);
        Assert.True(companyBSetup.Success);
        var companyBCode = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(companyBSetup.Secret)).ComputeTotp();
        Assert.True(await service.Enable2FAAsync(90, 12, companyBCode));
        Assert.True(await service.GetTwoFactorStatusAsync(90, 12));
        Assert.True(await service.GetTwoFactorStatusAsync(90, 11));

        var companyACode = new OtpNet.Totp(OtpNet.Base32Encoding.ToBytes(secret)).ComputeTotp();
        var companyA = await service.LoginAsync(new LoginRequestDTO
        {
            Username = "master", Password = password, CompanyId = 11, TwoFactorCode = companyACode
        });
        Assert.True(companyA.Success);
    }

    [Fact]
    public async Task LoginAsync_UpgradesLegacySha256HashAfterSuccessfulAuthentication()
    {
        const string password = "LegacyPassword123!";
        const string jwtKey = "TestJwtSigningKeyThatIsAtLeastThirtyTwoCharsLong!";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new AppDbContext(options);
        db.Companies.Add(new Company
        {
            Id = 7,
            BusinessName = "Empresa de prueba",
            Ruc = "20111111111",
            IsActive = true
        });
        db.Roles.Add(new Role { Id = 3, Name = "Empleado" });
        db.Users.Add(new User
        {
            Id = 10,
            Username = "legacy-user",
            Password = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password))),
            Email = "legacy@example.test",
            CompanyId = 7,
            RoleId = 3,
            IsActive = true,
            StatusId = 1,
            MustChangePassword = false
        });
        await db.SaveChangesAsync();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = jwtKey,
                ["Jwt:Issuer"] = "OmniStock.Tests",
                ["Jwt:Audience"] = "OmniStock.Tests"
            })
            .Build();
        var service = new UserService(
            new WorkFlow(db),
            configuration,
            new TestEmailSender(),
            NullLogger<UserService>.Instance);

        var result = await service.LoginAsync(new LoginRequestDTO
        {
            Username = "legacy-user",
            Password = password,
            CompanyId = 7
        });

        Assert.True(result.Success);
        var persistedHash = await db.Users.AsNoTracking()
            .Where(user => user.Id == 10)
            .Select(user => user.Password)
            .SingleAsync();

        Assert.NotNull(persistedHash);
        Assert.StartsWith("PBKDF2$", persistedHash);
        Assert.True(PasswordHashService.Verify(password, persistedHash));
        Assert.False(PasswordHashService.NeedsRehash(persistedHash));
    }
}
