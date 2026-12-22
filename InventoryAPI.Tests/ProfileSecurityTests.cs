using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class ProfileSecurityTests
{
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public async Task ProfileReadDto_DoesNotExposeTenantSmtpSettings()
    {
        await using var db = CreateContext();
        db.Profiles.Add(new Profile
        {
            Id = 1,
            CompanyId = 1,
            Username = "admin",
            QrBilletera = "qr-content"
        });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db));
        var result = await service.GetProfileByIdAsync(1, companyId: 1);

        Assert.NotNull(result);
        Assert.Equal("qr-content", result.QrBilletera);
        Assert.Null(await service.GetProfileByIdAsync(1, companyId: 2));
        Assert.DoesNotContain(typeof(ProfileReadDto).GetProperties(),
            property => property.Name.Contains("Smtp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(ProfileWriteDto).GetProperties(),
            property => property.Name.Contains("Smtp", StringComparison.OrdinalIgnoreCase));
        Assert.Null(typeof(Profile).GetProperty("SmtpEmail"));
        Assert.Null(typeof(Profile).GetProperty("SmtpPassword"));
        Assert.Null(typeof(Profile).GetProperty("SmtpApproverEmail"));
    }

    [Fact]
    public async Task ProfileCreateAndUpdate_PersistNonEmailSettings()
    {
        await using var db = CreateContext();
        var service = new ProfileService(new WorkFlow(db));

        var createdResult = await service.CreateProfileAsync(new ProfileWriteDto
        {
            Username = "admin",
            QrBilletera = "qr-one"
        }, companyId: 1);

        Assert.Equal(ServiceStatus.Created, createdResult.Status);
        var created = Assert.IsType<ProfileReadDto>(createdResult.Payload);
        Assert.Equal("qr-one", created.QrBilletera);

        var update = await service.UpdateProfileAsync(created.Id, new ProfileWriteDto
        {
            Id = created.Id,
            Username = "admin",
            ApplyLateFee = true,
            LateFeePercentage = 1.5f,
            GraceDays = 4,
            QrBilletera = "qr-two"
        }, companyId: 1);

        Assert.Equal(ServiceStatus.NoContent, update.Status);
        var saved = await db.Profiles.AsNoTracking().SingleAsync();
        Assert.True(saved.ApplyLateFee);
        Assert.Equal(1.5f, saved.LateFeePercentage);
        Assert.Equal(4, saved.GraceDays);
        Assert.Equal("qr-two", saved.QrBilletera);
    }

    [Fact]
    public async Task GetUserPreferencesAsync_AllowsDeveloperAcrossCompanyScopes()
    {
        await using var db = CreateContext();
        db.Users.Add(new User
        {
            Id = 1,
            Username = "developer",
            RoleId = 1,
            CompanyId = 10,
            IsActive = true
        });
        await db.SaveChangesAsync();

        var preferences = await new ProfileService(new WorkFlow(db))
            .GetUserPreferencesAsync(userId: 1, companyId: 20);

        Assert.NotNull(preferences);
        Assert.Null(preferences.ThemeId);
        Assert.True(preferences.ShowThumbnails);
        Assert.False(preferences.CompactView);
        Assert.False(preferences.ReduceMotion);
        Assert.Empty(await db.UserPreferences.ToListAsync());
    }

    [Fact]
    public async Task UpdateUserPreferencesAsync_AllowsDeveloperAcrossCompanyScopesAndKeepsTenantIsolation()
    {
        await using var db = CreateContext();
        db.Users.Add(new User
        {
            Id = 1,
            Username = "developer",
            RoleId = 1,
            CompanyId = 10,
            IsActive = true
        });
        db.Themes.Add(new Theme { Id = 2, ThemeName = "Claro" });
        db.Notifications.Add(new Notification
        {
            Id = 3,
            CompanyId = 20,
            NotificationName = "Correo"
        });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db));
        var update = await service.UpdateUserPreferencesAsync(1, 20, new UserPreferencesWriteDto
        {
            ThemeId = 2,
            NotificationId = 3,
            ShowThumbnails = false,
            CompactView = true,
            ReduceMotion = true
        });

        Assert.Equal(ServiceStatus.NoContent, update.Status);
        var saved = await db.UserPreferences.AsNoTracking().SingleAsync();
        Assert.Equal(1, saved.UserId);
        Assert.Equal(20, saved.CompanyId);
        Assert.Equal(2, saved.ThemeId);
        Assert.Equal(3, saved.NotificationId);
        Assert.False(saved.ShowThumbnails);
        Assert.True(saved.CompactView);
        Assert.True(saved.ReduceMotion);

        var loaded = await service.GetUserPreferencesAsync(1, 20);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded.ThemeId);
        Assert.Equal(3, loaded.NotificationId);
        Assert.True(loaded.CompactView);
        Assert.Empty(await db.UserPreferences.AsNoTracking()
            .Where(item => item.CompanyId == 10).ToListAsync());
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
            ApplyLateFee = true,
            GraceDays = 7,
            LateFeePercentage = 1.5f,
            QrBilletera = "private-qr"
        });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db));
        var update = await service.UpdateUserPreferencesAsync(10, 20, new UserPreferencesWriteDto
        {
            LanguageId = 1,
            ThemeId = 2,
            NotificationId = 3,
            ShowThumbnails = true,
            CompactView = false,
            ReduceMotion = true
        });

        Assert.Equal(ServiceStatus.NoContent, update.Status);
        var saved = await db.UserPreferences.AsNoTracking().SingleAsync(p => p.UserId == 10 && p.CompanyId == 20);
        Assert.Equal(1, saved.LanguageId);
        Assert.Equal(2, saved.ThemeId);
        Assert.Equal(3, saved.NotificationId);
        Assert.True(saved.ShowThumbnails);
        Assert.False(saved.CompactView);
        Assert.True(saved.ReduceMotion);

        var legacyProfile = await db.Profiles.AsNoTracking().SingleAsync(p => p.Id == 5);
        Assert.Equal(2, legacyProfile.LanguageId);
        Assert.Equal(1, legacyProfile.ThemeId);
        Assert.True(legacyProfile.ApplyLateFee);
        Assert.Equal(7, legacyProfile.GraceDays);
        Assert.Equal(1.5f, legacyProfile.LateFeePercentage);
        Assert.Equal("private-qr", legacyProfile.QrBilletera);
    }

    [Fact]
    public async Task UpdateUserPreferencesAsync_KeepsMotionDefaultForOlderClients()
    {
        await using var db = CreateContext();
        db.Users.Add(new User { Id = 10, Username = "ana", CompanyId = 20, IsActive = true });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db));
        var update = await service.UpdateUserPreferencesAsync(10, 20, new UserPreferencesWriteDto
        {
            ShowThumbnails = true,
            CompactView = false
        });

        Assert.Equal(ServiceStatus.NoContent, update.Status);
        var saved = await db.UserPreferences.AsNoTracking().SingleAsync();
        Assert.False(saved.ReduceMotion);
    }

    [Fact]
    public async Task UpdateUserPreferencesAsync_RejectsAnotherCompanyAndInvalidCompanyNotification()
    {
        await using var db = CreateContext();
        db.Users.Add(new User { Id = 10, Username = "ana", CompanyId = 20, IsActive = true });
        db.Notifications.Add(new Notification { Id = 3, CompanyId = 21, NotificationName = "Correo otra empresa" });
        await db.SaveChangesAsync();

        var service = new ProfileService(new WorkFlow(db));
        var foreignRead = await service.GetUserPreferencesAsync(10, 21);
        Assert.Null(foreignRead);

        var foreignUser = await service.UpdateUserPreferencesAsync(10, 21, new UserPreferencesWriteDto
        {
            ShowThumbnails = true,
            CompactView = false,
            ReduceMotion = false
        });
        var foreignNotification = await service.UpdateUserPreferencesAsync(10, 20, new UserPreferencesWriteDto
        {
            NotificationId = 3,
            ShowThumbnails = true,
            CompactView = false,
            ReduceMotion = false
        });

        Assert.Equal(ServiceStatus.NotFound, foreignUser.Status);
        Assert.Equal(ServiceStatus.BadRequest, foreignNotification.Status);
        Assert.Empty(await db.UserPreferences.ToListAsync());
    }

    [Fact]
    public async Task GetUserPreferencesAsync_ReturnsDefaultsWithoutCreatingPreferenceOrProfileRows()
    {
        await using var db = CreateContext();
        db.Users.Add(new User { Id = 10, Username = "ana", CompanyId = 20, IsActive = true });
        await db.SaveChangesAsync();

        var preferences = await new ProfileService(new WorkFlow(db)).GetUserPreferencesAsync(10, 20);

        Assert.NotNull(preferences);
        Assert.Null(preferences.LanguageId);
        Assert.Null(preferences.ThemeId);
        Assert.Null(typeof(UserPreferencesDto).GetProperty("DateFormatId"));
        Assert.Null(typeof(UserPreferencesDto).GetProperty("TimeZoneId"));
        Assert.Null(typeof(UserPreferencesWriteDto).GetProperty("DateFormatId"));
        Assert.Null(typeof(UserPreferencesWriteDto).GetProperty("TimeZoneId"));
        Assert.True(preferences.ShowThumbnails);
        Assert.False(preferences.CompactView);
        Assert.False(preferences.ReduceMotion);
        Assert.Empty(await db.UserPreferences.ToListAsync());
        Assert.Empty(await db.Profiles.ToListAsync());
    }

    [Fact]
    public async Task ProfileApiDtos_DoNotExposeRetiredLegacyFields()
    {
        var legacyFields = new[]
        {
            "CurrencyId", "MeasurementUnitId", "SalesModeId", "UseAuthentication",
            "SharedActivity", "UseBarcodes", "CalculateDevaluation", "GenerateCodes",
            "DateFormatId", "TimeZoneId"
        };

        foreach (var field in legacyFields)
        {
            Assert.Null(typeof(ProfileReadDto).GetProperty(field));
            Assert.Null(typeof(ProfileWriteDto).GetProperty(field));
            Assert.NotNull(typeof(Profile).GetProperty(field));
        }
    }
}
