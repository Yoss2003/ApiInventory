using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using InventoryAPI.Security;
using OtpNet;

namespace InventoryAPI.Tests;

public sealed class UserServiceTenantIsolationTests
{
    private sealed class FakeEmailSender(bool configured = true) : IEmailSender
    {
        public bool IsConfigured { get; } = configured;
        public List<OutboundEmail> Messages { get; } = [];
        public Exception? Failure { get; set; }

        public Task SendAsync(OutboundEmail email, CancellationToken cancellationToken = default)
        {
            if (Failure is not null) throw Failure;
            Messages.Add(email);
            return Task.CompletedTask;
        }
    }

    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new AppDbContext(options);
    }

    private static UserService CreateService(AppDbContext db, FakeEmailSender? emailSender = null)
    {
        return new UserService(
            new WorkFlow(db),
            new ConfigurationBuilder().Build(),
            emailSender ?? new FakeEmailSender(),
            NullLogger<UserService>.Instance);
    }

    [Fact]
    public async Task UserOperations_DoNotReadOrModifyUsersFromAnotherCompany()
    {
        await using var db = CreateContext();
        db.Users.Add(new User
        {
            Id = 25,
            Username = "employee-company-2",
            Email = "employee@company-two.test",
            CompanyId = 2,
            RoleId = 3,
            IsActive = true,
            StatusId = 2,
            MustChangePassword = true,
            IsTwoFactorEnabled = true,
            TwoFactorSecret = "JBSWY3DPEHPK3PXP"
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        Assert.Null(await service.GetUserDtoByIdAsync(25, companyId: 1));

        var update = await service.UpdateUserAsync(25, new User
        {
            Id = 25,
            CompanyId = 1,
            Username = "attacker",
            Email = "attacker@company-one.test",
            RoleId = 3,
            IsActive = false
        }, companyId: 1);

        Assert.False(update.Success);
        Assert.False((await service.ApproveEmployeeAsync(25, companyId: 1)).Success);
        Assert.False((await service.UpdatePhotoAsync(25, companyId: 1, "not-base64", Path.GetTempPath())).Success);
        Assert.False((await service.Generate2FAAsync(25, companyId: 1, password: "wrong")).Success);
        Assert.False(await service.Enable2FAAsync(25, companyId: 1, "123456"));
        Assert.False(await service.Disable2FAAsync(25, companyId: 1, password: "wrong", code: "000000"));
        Assert.False(await service.UpdateFcmTokenAsync(25, companyId: 1, "foreign-fid"));
        Assert.False((await service.ChangeInitialPasswordAsync(25, companyId: 1, "NewPassword123!")).Success);
        Assert.False(await service.DeleteUserInCompanyAsync(25, companyId: 1, "1"));

        var unchanged = await db.Users.AsNoTracking().SingleAsync(u => u.Id == 25);
        Assert.Equal(2, unchanged.CompanyId.GetValueOrDefault());
        Assert.Equal("employee@company-two.test", unchanged.Email);
        Assert.Equal("employee-company-2", unchanged.Username);
        Assert.Equal(2, unchanged.StatusId);
        Assert.True(unchanged.IsActive);
        Assert.True(unchanged.IsTwoFactorEnabled);
        Assert.True(unchanged.MustChangePassword);
    }

    [Fact]
    public async Task UpdatingUserProfile_DoesNotClearTheForcedPasswordChangeFlag()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company
        {
            Id = 3,
            BusinessName = "Empresa de prueba",
            Ruc = "20133333333",
            IsActive = true
        });
        db.Roles.Add(new Role { Id = 4, Name = "Empleado" });
        db.Users.Add(new User
        {
            Id = 35,
            Username = "employee",
            Email = "employee@company-three.test",
            CompanyId = 3,
            RoleId = 4,
            IsActive = true,
            StatusId = 1,
            MustChangePassword = true,
            PhoneNumber = "+51999999999",
            ProfilePictureUrl = "https://cdn.example.test/profile/35.jpg"
        });
        await db.SaveChangesAsync();

        var result = await CreateService(db).UpdateUserAsync(35, new User
        {
            Id = 35,
            CompanyId = 3,
            Username = "employee.updated",
            Email = "updated@company-three.test",
            RoleId = 4,
            IsActive = true
        }, companyId: 3);

        Assert.True(result.Success, result.Message);
        var persisted = await db.Users.AsNoTracking().SingleAsync(user => user.Id == 35);
        Assert.Equal("employee.updated", persisted.Username);
        Assert.True(persisted.MustChangePassword);
        Assert.Equal("+51999999999", persisted.PhoneNumber);
        Assert.Equal("https://cdn.example.test/profile/35.jpg", persisted.ProfilePictureUrl);
    }

    [Fact]
    public async Task ApproveEmployee_UsesTheConfiguredGlobalEmailSender()
    {
        await using var db = CreateContext();
        db.Users.Add(new User
        {
            Id = 41,
            Username = "employee-company-2",
            Email = "employee@company-two.test",
            CompanyId = 2,
            RoleId = 3,
            IsActive = true,
            StatusId = 2
        });
        await db.SaveChangesAsync();

        var sender = new FakeEmailSender();
        var service = CreateService(db, sender);

        var result = await service.ApproveEmployeeAsync(41, companyId: 2);

        Assert.True(result.Success);
        Assert.Single(sender.Messages);
        Assert.Equal("employee@company-two.test", sender.Messages[0].Recipient);
        Assert.Equal("¡Cuenta activada! - OmniStock", sender.Messages[0].Subject);
        Assert.True(sender.Messages[0].IsHtml);
        Assert.Equal(1, await db.Users.Where(u => u.Id == 41 && u.StatusId == 1).CountAsync());
    }

    [Fact]
    public async Task ApproveEmployee_RemainsSuccessfulWhenGlobalEmailDeliveryFails()
    {
        await using var db = CreateContext();
        db.Users.Add(new User
        {
            Id = 42,
            Username = "employee",
            Email = "employee@example.test",
            CompanyId = 2,
            RoleId = 3,
            IsActive = true,
            StatusId = 2
        });
        await db.SaveChangesAsync();

        var sender = new FakeEmailSender { Failure = new InvalidOperationException("offline") };
        var result = await CreateService(db, sender).ApproveEmployeeAsync(42, 2);

        Assert.True(result.Success);
        Assert.Contains("no se pudo enviar", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await db.Users.Where(u => u.Id == 42 && u.StatusId == 1).CountAsync());
    }

    [Fact]
    public async Task Generate2FA_RequiresCurrentPassword_AndDoesNotReplaceEnabledSecret()
    {
        await using var db = CreateContext();
        db.Users.AddRange(
            new User
            {
                Id = 51, Username = "setup-user", CompanyId = 5, RoleId = 3,
                IsActive = true, Password = PasswordHashService.HashPassword("CorrectPassword!"),
                IsTwoFactorEnabled = false
            },
            new User
            {
                Id = 52, Username = "enabled-user", CompanyId = 5, RoleId = 3,
                IsActive = true, Password = PasswordHashService.HashPassword("CorrectPassword!")
            });
        db.UserTwoFactorSettings.Add(new UserTwoFactorSetting
        {
            UserId = 52, CompanyId = 5, Secret = "JBSWY3DPEHPK3PXP",
            IsEnabled = true, UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        Assert.False((await service.Generate2FAAsync(51, 5, "WrongPassword!")).Success);
        Assert.True((await service.Generate2FAAsync(51, 5, "CorrectPassword!")).Success);
        Assert.False((await service.Generate2FAAsync(52, 5, "CorrectPassword!")).Success);

        var enabled = await db.UserTwoFactorSettings.AsNoTracking()
            .SingleAsync(setting => setting.UserId == 52 && setting.CompanyId == 5);
        Assert.Equal("JBSWY3DPEHPK3PXP", enabled.Secret);
        Assert.True(enabled.IsEnabled);
    }

    [Fact]
    public async Task Disable2FA_RequiresPasswordAndCurrentTotpCode()
    {
        await using var db = CreateContext();
        const string secret = "JBSWY3DPEHPK3PXP";
        db.Users.Add(new User
        {
            Id = 61, Username = "protected-user", CompanyId = 6, RoleId = 3,
            IsActive = true, Password = PasswordHashService.HashPassword("CorrectPassword!")
        });
        db.UserTwoFactorSettings.Add(new UserTwoFactorSetting
        {
            UserId = 61, CompanyId = 6, Secret = secret,
            IsEnabled = true, UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var code = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp();

        Assert.False(await service.Disable2FAAsync(61, 6, "WrongPassword!", code));
        Assert.False(await service.Disable2FAAsync(61, 6, "CorrectPassword!", "000000"));
        Assert.True(await service.Disable2FAAsync(61, 6, "CorrectPassword!", code));

        var disabled = await db.UserTwoFactorSettings.AsNoTracking()
            .SingleAsync(setting => setting.UserId == 61 && setting.CompanyId == 6);
        Assert.False(disabled.IsEnabled);
        Assert.Equal(string.Empty, disabled.Secret);
    }

}
