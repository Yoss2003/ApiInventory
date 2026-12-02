using System.Security.Cryptography;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Security;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class ProfileSecurityTests
{
    private static readonly ISecretProtector Protector =
        new AesGcmSecretProtector("TestMasterEncryptionKeyWith32CharsMinimum!");

    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task GetProfileByIdAsync_DoesNotExposeSmtpPassword_AndIsolatesByCompany()
    {
        await using var db = CreateContext();
        db.Profiles.Add(new Profile
        {
            Id = 1,
            CompanyId = 1,
            Username = "admin",
            SmtpEmail = "soporte@empresa.com",
            SmtpPassword = Protector.Protect("SuperSecretPassword123!")
        });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db), Protector);

        var own = await service.GetProfileByIdAsync(1, companyId: 1);
        var foreign = await service.GetProfileByIdAsync(1, companyId: 2);

        Assert.NotNull(own);
        Assert.True(own.HasSmtpPassword);
        Assert.Null(typeof(ProfileReadDto).GetProperty("SmtpPassword"));
        Assert.Null(foreign);
    }

    [Fact]
    public async Task UpdateProfileAsync_EncryptsEvenWhenInputStartsWithPrefix_AndRejectsTamperedCiphertext()
    {
        await using var db = CreateContext();
        var service = new ProfileService(new WorkFlow(db), Protector);

        var prefixLikeInput = "enc:v1:userTypedPassword";
        var createResult = await service.CreateProfileAsync(new ProfileWriteDto
        {
            Username = "admin",
            SmtpEmail = "old@empresa.com",
            SmtpPassword = prefixLikeInput
        }, companyId: 1);

        Assert.Equal(ServiceStatus.Created, createResult.Status);
        var created = Assert.IsType<ProfileReadDto>(createResult.Payload);

        var storedAfterCreate = await db.Profiles.AsNoTracking().FirstAsync(p => p.Id == created.Id);
        Assert.NotEqual(prefixLikeInput, storedAfterCreate.SmtpPassword);
        Assert.True(Protector.TryUnprotect(storedAfterCreate.SmtpPassword, out var plain));
        Assert.Equal(prefixLikeInput, plain);

        var tampered = storedAfterCreate.SmtpPassword![..^2] + "AA";
        Assert.False(Protector.TryUnprotect(tampered, out _));
        Assert.Throws<CryptographicException>(() => Protector.Unprotect(tampered));

        var otherProtector = new AesGcmSecretProtector("CompletelyDifferentKeyWith32CharsMinimum!!");
        Assert.False(otherProtector.TryUnprotect(storedAfterCreate.SmtpPassword, out _));
    }

    [Fact]
    public void ProtectStoredValue_RejectsCiphertextThatCannotBeAuthenticated()
    {
        var encrypted = Protector.Protect("SMTP-secret-123!");
        var payload = Convert.FromBase64String(encrypted["enc:v1:".Length..]);

        // Alterar la etiqueta en medio del payload evita depender de bits de padding Base64.
        payload[12] ^= 0x01;
        var tampered = "enc:v1:" + Convert.ToBase64String(payload);

        Assert.False(Protector.TryUnprotect(tampered, out _));
        Assert.Throws<CryptographicException>(() => Protector.ProtectStoredValue(tampered));

        var wrongKeyProtector = new AesGcmSecretProtector("AnotherMasterEncryptionKeyWith32Chars!");
        Assert.False(wrongKeyProtector.TryUnprotect(encrypted, out _));
        Assert.Throws<CryptographicException>(() => wrongKeyProtector.ProtectStoredValue(encrypted));
    }

    [Fact]
    public async Task UpdateUserPreferencesAsync_ChangesOnlyDedicatedUserPreference()
    {
        await using var db = CreateContext();
        db.Users.Add(new User { Id = 10, Username = "ana", CompanyId = 20, IsActive = true });
        db.Languages.Add(new Language { Id = 1, LanguageName = "Español" });
        db.Themes.Add(new Theme { Id = 2, ThemeName = "Oscuro" });
        db.Notifications.Add(new Notification { Id = 3, CompanyId = 20, NotificationName = "Correo" });
        db.Profiles.Add(new Profile
        {
            Id = 5,
            Username = "Ana",
            CompanyId = 20,
            LanguageId = 2,
            ThemeId = 1,
            SmtpEmail = "smtp@empresa.test",
            SmtpPassword = Protector.Protect("SMTP-secret"),
            ApplyLateFee = true,
            GraceDays = 7,
            LateFeePercentage = 1.5f,
            QrBilletera = "private-qr"
        });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db), Protector);
        var update = await service.UpdateUserPreferencesAsync(10, 20, new UserPreferencesWriteDto
        {
            LanguageId = 1,
            ThemeId = 2,
            NotificationId = 3,
            ShowThumbnails = true,
            CompactView = false
        });

        Assert.Equal(ServiceStatus.NoContent, update.Status);
        var saved = await db.UserPreferences.AsNoTracking().SingleAsync(p => p.UserId == 10 && p.CompanyId == 20);
        Assert.Equal(1, saved.LanguageId);
        Assert.Equal(2, saved.ThemeId);
        Assert.Equal(3, saved.NotificationId);
        Assert.True(saved.ShowThumbnails);
        Assert.False(saved.CompactView);

        var legacyProfile = await db.Profiles.AsNoTracking().SingleAsync(p => p.Id == 5);
        Assert.Equal(2, legacyProfile.LanguageId);
        Assert.Equal(1, legacyProfile.ThemeId);
        Assert.Equal("smtp@empresa.test", legacyProfile.SmtpEmail);
        Assert.True(Protector.TryUnprotect(legacyProfile.SmtpPassword, out var storedSmtpPassword));
        Assert.Equal("SMTP-secret", storedSmtpPassword);
        Assert.True(legacyProfile.ApplyLateFee);
        Assert.Equal(7, legacyProfile.GraceDays);
        Assert.Equal(1.5f, legacyProfile.LateFeePercentage);
        Assert.Equal("private-qr", legacyProfile.QrBilletera);
    }

    [Fact]
    public async Task UpdateUserPreferencesAsync_RejectsAnotherCompanyAndInvalidCompanyNotification()
    {
        await using var db = CreateContext();
        db.Users.Add(new User { Id = 10, Username = "ana", CompanyId = 20, IsActive = true });
        db.Notifications.Add(new Notification { Id = 3, CompanyId = 21, NotificationName = "Correo otra empresa" });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db), Protector);
        var foreignUser = await service.UpdateUserPreferencesAsync(10, 21, new UserPreferencesWriteDto
        {
            ShowThumbnails = true,
            CompactView = false
        });
        var foreignNotification = await service.UpdateUserPreferencesAsync(10, 20, new UserPreferencesWriteDto
        {
            NotificationId = 3,
            ShowThumbnails = true,
            CompactView = false
        });

        Assert.Equal(ServiceStatus.NotFound, foreignUser.Status);
        Assert.Equal(ServiceStatus.BadRequest, foreignNotification.Status);
        Assert.Empty(await db.UserPreferences.ToListAsync());
    }

    [Fact]
    public async Task GetUserPreferencesAsync_ReturnsDefaultsWithoutCreatingAPreferenceRow()
    {
        await using var db = CreateContext();
        db.Users.Add(new User { Id = 10, Username = "ana", CompanyId = 20, IsActive = true });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db), Protector);
        var preferences = await service.GetUserPreferencesAsync(10, 20);

        Assert.NotNull(preferences);
        Assert.Null(preferences.LanguageId);
        Assert.Null(preferences.ThemeId);
        Assert.Null(typeof(UserPreferencesDto).GetProperty("DateFormatId"));
        Assert.Null(typeof(UserPreferencesDto).GetProperty("TimeZoneId"));
        Assert.Null(typeof(UserPreferencesWriteDto).GetProperty("DateFormatId"));
        Assert.Null(typeof(UserPreferencesWriteDto).GetProperty("TimeZoneId"));
        Assert.True(preferences.ShowThumbnails);
        Assert.False(preferences.CompactView);
        Assert.Empty(await db.UserPreferences.ToListAsync());
        Assert.Empty(await db.Profiles.ToListAsync());
    }

    [Fact]
    public void ProfileApiDtos_DoNotExposeRetiredLegacyFields()
    {
        var legacyFields = new[]
        {
            "CurrencyId",
            "MeasurementUnitId",
            "SalesModeId",
            "UseAuthentication",
            "SharedActivity",
            "UseBarcodes",
            "CalculateDevaluation",
            "GenerateCodes",
            "DateFormatId",
            "TimeZoneId"
        };

        foreach (var field in legacyFields)
        {
            Assert.Null(typeof(ProfileReadDto).GetProperty(field));
            Assert.Null(typeof(ProfileWriteDto).GetProperty(field));
            Assert.NotNull(typeof(Profile).GetProperty(field));
        }
    }

    [Fact]
    public async Task UpdateProfileAsync_PreservesRetiredLegacyFieldValues()
    {
        await using var db = CreateContext();
        db.Profiles.Add(new Profile
        {
            Id = 7,
            CompanyId = 20,
            Username = "legacy",
            CurrencyId = 2,
            MeasurementUnitId = 4,
            SalesModeId = 3,
            UseAuthentication = true,
            SharedActivity = true,
            UseBarcodes = true,
            CalculateDevaluation = true,
            GenerateCodes = true
        });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db), Protector);
        var result = await service.UpdateProfileAsync(7, new ProfileWriteDto
        {
            Id = 7,
            Username = "legacy",
            ApplyLateFee = true
        }, companyId: 20);

        Assert.Equal(ServiceStatus.NoContent, result.Status);
        var saved = await db.Profiles.AsNoTracking().SingleAsync(item => item.Id == 7);
        Assert.Equal(2, saved.CurrencyId);
        Assert.Equal(4, saved.MeasurementUnitId);
        Assert.Equal(3, saved.SalesModeId);
        Assert.True(saved.UseAuthentication);
        Assert.True(saved.SharedActivity);
        Assert.True(saved.UseBarcodes);
        Assert.True(saved.CalculateDevaluation);
        Assert.True(saved.GenerateCodes);
    }

}
