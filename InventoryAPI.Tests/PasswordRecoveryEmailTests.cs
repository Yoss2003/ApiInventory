using System.Security.Cryptography;
using System.Text;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace InventoryAPI.Tests;

public sealed class PasswordRecoveryEmailTests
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

    private static IConfiguration Configuration(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(item => item.Key, item => (string?)item.Value))
            .Build();

    private static PasswordRecoveryService CreateService(
        AppDbContext db,
        FakeEmailSender sender,
        IConfiguration? configuration = null) =>
        new(
            db,
            locks: null!,
            configuration ?? Configuration(),
            sender,
            NullLogger<PasswordRecoveryService>.Instance);

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    [Fact]
    public async Task RequestReset_UsesGlobalSenderToNotifyDeveloper()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Users.Add(new User
        {
            Id = 10, CompanyId = 7, RoleId = 3, Username = "employee",
            Email = "employee@example.test", IsActive = true, StatusId = 1
        });
        await db.SaveChangesAsync();

        var sender = new FakeEmailSender();
        var service = CreateService(db, sender,
            Configuration(("PasswordRecovery:DeveloperEmail", "dev@omnistock.test")));

        var result = await service.RequestResetAsync(new PasswordRecoveryRequestDto(7, "employee"));

        Assert.Equal(ServiceStatus.Ok, result.Status);
        Assert.Equal(
            "Si los datos corresponden a una cuenta activa con correo registrado, recibirás una notificación cuando tu solicitud pueda continuar.",
            result.Payload!.GetType().GetProperty("message")!.GetValue(result.Payload));
        Assert.Equal(2, await db.PasswordRecoveryRequests.CountAsync());
        Assert.Single(sender.Messages);
        Assert.Equal("dev@omnistock.test", sender.Messages[0].Recipient);
        Assert.False(sender.Messages[0].IsHtml);
        Assert.Contains("pendiente de revisión", sender.Messages[0].Body);
    }


    [Fact]
    public async Task RequestReset_DoesNotRevealWhetherAnAccountCanRecoverItsPassword()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Users.AddRange(
            new User
            {
                Id = 10, CompanyId = 7, RoleId = 3, Username = "inactive",
                Email = "inactive@example.test", IsActive = false, StatusId = 1
            },
            new User
            {
                Id = 11, CompanyId = 7, RoleId = 3, Username = "without-email",
                Email = null, IsActive = true, StatusId = 1
            },
            new User
            {
                Id = 12, CompanyId = 7, RoleId = 3, Username = "pending",
                Email = "pending@example.test", IsActive = true, StatusId = 1
            },
            new User
            {
                Id = 13, CompanyId = 7, RoleId = 3, Username = "approved",
                Email = "approved@example.test", IsActive = true, StatusId = 1
            });
        db.PasswordRecoveryRequests.AddRange(
            new PasswordRecoveryRequest
            {
                CompanyId = 7, UserId = 12
            },
            new PasswordRecoveryRequest
            {
                CompanyId = 7, UserId = 13,
                ApprovedAt = DateTime.UtcNow.AddMinutes(-2),
                ExpiresAt = DateTime.UtcNow.AddMinutes(20),
                TokenHash = "active-approved-token-hash"
            });
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeEmailSender());
        var responses = new[]
        {
            await service.RequestResetAsync(new PasswordRecoveryRequestDto(7, "unknown")),
            await service.RequestResetAsync(new PasswordRecoveryRequestDto(7, "inactive")),
            await service.RequestResetAsync(new PasswordRecoveryRequestDto(7, "without-email")),
            await service.RequestResetAsync(new PasswordRecoveryRequestDto(7, "pending")),
            await service.RequestResetAsync(new PasswordRecoveryRequestDto(7, "approved"))
        };

        Assert.All(responses, response => Assert.Equal(ServiceStatus.Ok, response.Status));
        var messages = responses
            .Select(response => response.Payload!.GetType().GetProperty("message")!.GetValue(response.Payload))
            .Distinct()
            .ToArray();
        Assert.Single(messages);
        Assert.Equal(
            "Si los datos corresponden a una cuenta activa con correo registrado, recibirás una notificación cuando tu solicitud pueda continuar.",
            messages[0]);
        Assert.Single(await db.PasswordRecoveryRequests.ToListAsync());
    }

    [Fact]
    public async Task RequestReset_AllowsANewRequestAfterAnApprovedLinkExpires()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Users.Add(new User
        {
            Id = 10, CompanyId = 7, RoleId = 3, Username = "employee",
            Email = "employee@example.test", IsActive = true, StatusId = 1
        });
        db.PasswordRecoveryRequests.Add(new PasswordRecoveryRequest
        {
            CompanyId = 7, UserId = 10, ApprovedAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow.AddMinutes(-1), TokenHash = "expired-hash"
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeEmailSender());
        var result = await service.RequestResetAsync(new PasswordRecoveryRequestDto(7, "employee"));

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var requests = await db.PasswordRecoveryRequests.OrderBy(item => item.Id).ToListAsync();
        Assert.Equal(2, requests.Count);
        Assert.True(requests[0].Rejected);
        Assert.Null(requests[0].TokenHash);
        Assert.False(requests[1].Rejected);
        Assert.Null(requests[1].ApprovedAt);
    }

    [Fact]
    public async Task Approve_UsesGlobalSenderForBrandedSingleUseRecoveryEmail()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company
        {
            Id = 7,
            BusinessName = "Empresa Roja",
            Ruc = "20111111111",
            PrimaryColorHex = "#C62828"
        });
        db.Users.Add(new User
        {
            Id = 10, CompanyId = 7, RoleId = 3, Username = "employee",
            Email = "employee@example.test", IsActive = true, StatusId = 1
        });
        db.PasswordRecoveryRequests.Add(new PasswordRecoveryRequest { Id = 21, CompanyId = 7, UserId = 10 });
        await db.SaveChangesAsync();

        var sender = new FakeEmailSender();
        var service = CreateService(db, sender,
            Configuration(("PasswordRecovery:FrontendBaseUrl", "https://app.omnistock.test")));

        var result = await service.ApproveAsync(21, approverUserId: 99);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var email = Assert.Single(sender.Messages);
        Assert.Equal("employee@example.test", email.Recipient);
        Assert.True(email.IsHtml);
        Assert.Contains("Empresa Roja", email.Body);
        Assert.Contains("#C62828", email.Body);
        Assert.Contains("Crear nueva contraseña", email.Body);
        Assert.Contains("Abrir enlace de recuperación", email.Body);
        Assert.Contains("<a href=\"https://app.omnistock.test/reset-password?token=", email.Body);
        Assert.Contains("reset-password?token=", email.Body);
        var persisted = await db.PasswordRecoveryRequests.SingleAsync(item => item.Id == 21);
        Assert.NotNull(persisted.ApprovedAt);
        Assert.NotNull(persisted.ExpiresAt);
        Assert.NotNull(persisted.TokenHash);
    }

    [Fact]
    public async Task GetBranding_ReturnsOnlyCompanyBrandingForValidUnexpiredToken()
    {
        await using var db = CreateContext();
        const string token = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        db.Companies.Add(new Company
        {
            Id = 7,
            BusinessName = "Empresa Roja",
            Ruc = "20111111111",
            LogoUrl = "/api/company-logos/7?v=123",
            PrimaryColorHex = "#C62828"
        });
        db.Users.Add(new User
        {
            Id = 10, CompanyId = 7, RoleId = 3, Username = "employee",
            Email = "employee@example.test", IsActive = true, StatusId = 1
        });
        db.PasswordRecoveryRequests.Add(new PasswordRecoveryRequest
        {
            Id = 21,
            CompanyId = 7,
            UserId = 10,
            ApprovedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddMinutes(20),
            TokenHash = HashToken(token)
        });
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeEmailSender());

        var branding = await service.GetBrandingAsync(token);

        Assert.NotNull(branding);
        Assert.Equal("Empresa Roja", branding.BusinessName);
        Assert.Equal("#C62828", branding.PrimaryColorHex);
        Assert.Equal("/api/company-logos/7?v=123", branding.LogoUrl);
        Assert.Null(await service.GetBrandingAsync("invalid-token"));
    }

    [Fact]
    public async Task GetBranding_DoesNotReturnBrandingForExpiredOrCompletedToken()
    {
        await using var db = CreateContext();
        const string expiredToken = "1123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        const string completedToken = "2123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Users.Add(new User
        {
            Id = 10, CompanyId = 7, RoleId = 3, Username = "employee",
            Email = "employee@example.test", IsActive = true, StatusId = 1
        });
        db.PasswordRecoveryRequests.AddRange(
            new PasswordRecoveryRequest
            {
                Id = 21, CompanyId = 7, UserId = 10, ApprovedAt = DateTime.UtcNow.AddHours(-1),
                ExpiresAt = DateTime.UtcNow.AddMinutes(-1), TokenHash = HashToken(expiredToken)
            },
            new PasswordRecoveryRequest
            {
                Id = 22, CompanyId = 7, UserId = 10, ApprovedAt = DateTime.UtcNow.AddMinutes(-1),
                ExpiresAt = DateTime.UtcNow.AddMinutes(20), CompletedAt = DateTime.UtcNow,
                TokenHash = HashToken(completedToken)
            });
        await db.SaveChangesAsync();

        var service = CreateService(db, new FakeEmailSender());

        Assert.Null(await service.GetBrandingAsync(expiredToken));
        Assert.Null(await service.GetBrandingAsync(completedToken));
    }

    [Fact]
    public async Task Approve_WhenGlobalSenderFails_RollsBackApprovalAndToken()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Users.Add(new User
        {
            Id = 10, CompanyId = 7, RoleId = 3, Username = "employee",
            Email = "employee@example.test", IsActive = true, StatusId = 1
        });
        db.PasswordRecoveryRequests.Add(new PasswordRecoveryRequest { Id = 21, CompanyId = 7, UserId = 10 });
        await db.SaveChangesAsync();

        var sender = new FakeEmailSender { Failure = new InvalidOperationException("server offline") };
        var service = CreateService(db, sender,
            Configuration(("PasswordRecovery:FrontendBaseUrl", "https://app.omnistock.test")));

        var result = await service.ApproveAsync(21, approverUserId: 99);

        Assert.Equal(ServiceStatus.ServiceUnavailable, result.Status);
        var persisted = await db.PasswordRecoveryRequests.SingleAsync(item => item.Id == 21);
        Assert.Null(persisted.ApprovedAt);
        Assert.Null(persisted.ApprovedByUserId);
        Assert.Null(persisted.ExpiresAt);
        Assert.Null(persisted.TokenHash);
    }
}
