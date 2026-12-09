using System.Security.Cryptography;
using System.Text;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Repositories;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace InventoryAPI.Tests;

public sealed class UserSessionServiceLifecycleTests
{
    private const string JwtKey = "SessionLifecycleTestsSigningKeyMustBeAtLeastThirtyTwoChars!";

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static IConfiguration CreateConfiguration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = JwtKey,
                ["Jwt:Issuer"] = "OmniStock.Tests",
                ["Jwt:Audience"] = "OmniStock.Tests"
            })
            .Build();

    private static async Task<(AppDbContext Db, UserSessionService Service, string RefreshToken, Guid SessionId)>
        CreateSessionAsync(bool userIsActive = true)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new AppDbContext(options);

        var now = DateTime.UtcNow;
        const string refreshToken = "test-refresh-token-that-is-only-used-once";
        var sessionId = Guid.NewGuid();

        db.Companies.Add(new Company
        {
            Id = 7,
            BusinessName = "Empresa de prueba",
            Ruc = "20177777777",
            IsActive = true
        });
        db.Roles.Add(new Role { Id = 3, Name = "Empleado" });
        db.Users.Add(new User
        {
            Id = 10,
            Username = "session-user",
            Email = "session@example.test",
            Password = "unused-in-session-lifecycle-test",
            CompanyId = 7,
            RoleId = 3,
            IsActive = userIsActive,
            StatusId = 1
        });
        db.RefreshSessions.Add(new RefreshSession
        {
            Id = sessionId,
            UserId = 10,
            CompanyId = 7,
            TokenHash = HashToken(refreshToken),
            CreatedAt = now,
            LastUsedAt = now,
            ExpiresAt = now.AddHours(8),
            RememberMe = false
        });

        await db.SaveChangesAsync();
        var service = new UserSessionService(db, userService: null!, CreateConfiguration(), new PessimisticLockRepository(db));
        return (db, service, refreshToken, sessionId);
    }

    [Fact]
    public async Task RefreshAsync_RotatesRefreshTokenAndRejectsThePreviousToken()
    {
        var (db, service, originalToken, sessionId) = await CreateSessionAsync();
        await using (db)
        {
            var refreshed = await service.RefreshAsync(originalToken);

            Assert.Equal(UserSessionStatus.Success, refreshed.Status);
            Assert.False(string.IsNullOrWhiteSpace(refreshed.RefreshToken));
            Assert.NotEqual(originalToken, refreshed.RefreshToken);

            var session = await db.RefreshSessions.SingleAsync(x => x.Id == sessionId);
            Assert.Equal(HashToken(refreshed.RefreshToken!), session.TokenHash);

            var previousTokenResult = await service.RefreshAsync(originalToken);
            Assert.Equal(UserSessionStatus.Unauthorized, previousTokenResult.Status);
            Assert.True(previousTokenResult.ClearRefreshCookie);

            var rotatedTokenResult = await service.RefreshAsync(refreshed.RefreshToken);
            Assert.Equal(UserSessionStatus.Success, rotatedTokenResult.Status);
        }
    }

    [Fact]
    public async Task LogoutAsync_RevokesRefreshSessionAndPreventsFurtherRefresh()
    {
        var (db, service, refreshToken, sessionId) = await CreateSessionAsync();
        await using (db)
        {
            await service.LogoutAsync(refreshToken);

            var session = await db.RefreshSessions.SingleAsync(x => x.Id == sessionId);
            Assert.NotNull(session.RevokedAt);

            var refreshAfterLogout = await service.RefreshAsync(refreshToken);
            Assert.Equal(UserSessionStatus.Unauthorized, refreshAfterLogout.Status);
            Assert.True(refreshAfterLogout.ClearRefreshCookie);
        }
    }

    [Fact]
    public async Task RefreshAsync_RevokesSessionWhenUserIsInactive()
    {
        var (db, service, refreshToken, sessionId) = await CreateSessionAsync(userIsActive: false);
        await using (db)
        {
            var result = await service.RefreshAsync(refreshToken);

            Assert.Equal(UserSessionStatus.Unauthorized, result.Status);
            Assert.True(result.ClearRefreshCookie);

            var session = await db.RefreshSessions.SingleAsync(x => x.Id == sessionId);
            Assert.NotNull(session.RevokedAt);
        }
    }
}
