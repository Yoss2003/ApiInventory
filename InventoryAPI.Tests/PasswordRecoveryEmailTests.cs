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
        var service = new PasswordRecoveryService(
            db,
            locks: null!,
            Configuration(("PasswordRecovery:DeveloperEmail", "dev@omnistock.test")),
            sender,
            NullLogger<PasswordRecoveryService>.Instance);

        await service.RequestResetAsync(new PasswordRecoveryRequestDto(7, "employee"));

        Assert.Single(await db.PasswordRecoveryRequests.ToListAsync());
        Assert.Single(sender.Messages);
        Assert.Equal("dev@omnistock.test", sender.Messages[0].Recipient);
        Assert.False(sender.Messages[0].IsHtml);
        Assert.Contains("pendiente de revisión", sender.Messages[0].Body);
    }

    [Fact]
    public async Task Approve_UsesGlobalSenderForSingleUseRecoveryLink()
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

        var sender = new FakeEmailSender();
        var service = new PasswordRecoveryService(
            db,
            locks: null!,
            Configuration(("PasswordRecovery:FrontendBaseUrl", "https://app.omnistock.test")),
            sender,
            NullLogger<PasswordRecoveryService>.Instance);

        var result = await service.ApproveAsync(21, approverUserId: 99);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        Assert.Single(sender.Messages);
        Assert.Equal("employee@example.test", sender.Messages[0].Recipient);
        Assert.False(sender.Messages[0].IsHtml);
        Assert.Contains("reset-password?token=", sender.Messages[0].Body);
        var persisted = await db.PasswordRecoveryRequests.SingleAsync(item => item.Id == 21);
        Assert.NotNull(persisted.ApprovedAt);
        Assert.NotNull(persisted.ExpiresAt);
        Assert.NotNull(persisted.TokenHash);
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
        var service = new PasswordRecoveryService(
            db,
            locks: null!,
            Configuration(("PasswordRecovery:FrontendBaseUrl", "https://app.omnistock.test")),
            sender,
            NullLogger<PasswordRecoveryService>.Instance);

        var result = await service.ApproveAsync(21, approverUserId: 99);

        Assert.Equal(ServiceStatus.ServiceUnavailable, result.Status);
        var persisted = await db.PasswordRecoveryRequests.SingleAsync(item => item.Id == 21);
        Assert.Null(persisted.ApprovedAt);
        Assert.Null(persisted.ApprovedByUserId);
        Assert.Null(persisted.ExpiresAt);
        Assert.Null(persisted.TokenHash);
    }
}
