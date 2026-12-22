using System.Security.Cryptography;
using System.Text;
using InventoryAPI.Security;

namespace InventoryAPI.Tests;

public sealed class PasswordHashServiceTests
{
    [Fact]
    public void LegacySha256Hash_IsVerifiedAndMarkedForRehash()
    {
        const string password = "LegacyPassword123!";
        var legacyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(password)));

        Assert.True(PasswordHashService.Verify(password, legacyHash));
        Assert.True(PasswordHashService.NeedsRehash(legacyHash));
    }

    [Fact]
    public void CurrentPbkdf2Hash_IsVerifiedAndDoesNotRequireRehash()
    {
        const string password = "CurrentPassword123!";
        var hash = PasswordHashService.HashPassword(password);

        Assert.True(PasswordHashService.Verify(password, hash));
        Assert.False(PasswordHashService.NeedsRehash(hash));
    }

    [Fact]
    public void Verify_RejectsIncorrectPassword()
    {
        var hash = PasswordHashService.HashPassword("CorrectPassword123!");

        Assert.False(PasswordHashService.Verify("IncorrectPassword123!", hash));
    }
}
