using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class UserManagementEmailTests
{
    private sealed class FakeCredentialMailer(bool configured, bool sent) : IUserCredentialMailer
    {
        public bool Configured { get; } = configured;
        public bool Sent { get; } = sent;
        public string? SentPassword { get; private set; }

        public Task<bool> IsConfiguredAsync(int companyId) => Task.FromResult(Configured);

        public Task<(bool Sent, string Message)> SendAsync(
            int companyId, string recipientEmail, string firstName, string username, string password)
        {
            SentPassword = password;
            return Task.FromResult((Sent, Sent ? "sent" : "provider failed"));
        }
    }

    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static User NewUser() => new()
    {
        Id = 10,
        CompanyId = 7,
        RoleId = 3,
        Username = "employee",
        Email = "old@example.test",
        Password = "previous-hash",
        IsActive = true,
        StatusId = 1,
        MustChangePassword = false
    };

    [Fact]
    public async Task ResendCredentials_WhenDeliveryFails_RestoresThePreviousCredentialsAndEmail()
    {
        await using var db = CreateContext();
        db.Users.Add(NewUser());
        db.RefreshSessions.Add(new RefreshSession
        {
            Id = Guid.NewGuid(), UserId = 10, CompanyId = 7, TokenHash = new string('A', 64),
            CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(8)
        });
        await db.SaveChangesAsync();
        var mailer = new FakeCredentialMailer(configured: true, sent: false);
        var service = new UserManagementService(db, mailer);

        var result = await service.ResendCredentialsAsync(
            10,
            new ResendCredentialsInput("corrected@example.test"),
            companyId: 7,
            actorUserId: 99,
            isDeveloper: false);

        Assert.Equal(ServiceStatus.ServiceUnavailable, result.Status);
        var persisted = await db.Users.AsNoTracking().SingleAsync(user => user.Id == 10);
        Assert.Equal("old@example.test", persisted.Email);
        Assert.Equal("previous-hash", persisted.Password);
        Assert.False(persisted.MustChangePassword);
        Assert.Null(await db.RefreshSessions.Select(session => session.RevokedAt).SingleAsync());
        Assert.NotNull(mailer.SentPassword);
    }

    [Fact]
    public async Task ResendCredentials_WhenDeliverySucceeds_CommitsNewEmailAndTemporaryPassword()
    {
        await using var db = CreateContext();
        db.Users.Add(NewUser());
        db.RefreshSessions.Add(new RefreshSession
        {
            Id = Guid.NewGuid(), UserId = 10, CompanyId = 7, TokenHash = new string('B', 64),
            CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(8)
        });
        await db.SaveChangesAsync();
        var mailer = new FakeCredentialMailer(configured: true, sent: true);
        var service = new UserManagementService(db, mailer);

        var result = await service.ResendCredentialsAsync(
            10,
            new ResendCredentialsInput(null),
            companyId: 7,
            actorUserId: 99,
            isDeveloper: false);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var persisted = await db.Users.AsNoTracking().SingleAsync(user => user.Id == 10);
        Assert.Equal("old@example.test", persisted.Email);
        Assert.NotEqual("previous-hash", persisted.Password);
        Assert.True(persisted.MustChangePassword);
        Assert.NotNull(await db.RefreshSessions.Select(session => session.RevokedAt).SingleAsync());
        Assert.NotNull(mailer.SentPassword);
    }

    [Fact]
    public async Task ResendCredentials_WhenGlobalSenderIsUnavailable_DoesNotChangeCredentials()
    {
        await using var db = CreateContext();
        db.Users.Add(NewUser());
        await db.SaveChangesAsync();
        var service = new UserManagementService(db, new FakeCredentialMailer(configured: false, sent: false));

        var result = await service.ResendCredentialsAsync(
            10, new ResendCredentialsInput(null), 7, 99, false);

        Assert.Equal(ServiceStatus.ServiceUnavailable, result.Status);
        var persisted = await db.Users.AsNoTracking().SingleAsync(user => user.Id == 10);
        Assert.Equal("previous-hash", persisted.Password);
        Assert.False(persisted.MustChangePassword);
    }
}
