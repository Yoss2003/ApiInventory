using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class CompanySettingsServiceTests
{
    private static readonly AesGcmSecretProtector Protector =
        new("CompanySettingsServiceTestEncryptionKey_32Chars!");

    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static CompanySettingsService CreateService(AppDbContext db) =>
        new(db, Protector);

    [Fact]
    public async Task GetRegionalAsync_ReturnsOnlyCompanyRegionalFields()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.CompanySettings.Add(new CompanySettings
        {
            CompanyId = 7,
            DateFormatId = 4,
            TimeZoneId = 5,
            SmtpEmail = "private@empresa.test",
            SmtpPassword = Protector.Protect("secret"),
            SmtpApproverEmail = "approver@empresa.test",
            QrBilletera = "private-qr"
        });
        await db.SaveChangesAsync();

        var result = await CreateService(db).GetRegionalAsync(7);

        Assert.NotNull(result);
        Assert.Equal(7, result.CompanyId);
        Assert.Equal(4, result.DateFormatId);
        Assert.Equal(5, result.TimeZoneId);
        Assert.Equal(
            new[] { "CompanyId", "DateFormatId", "TimeZoneId" },
            typeof(CompanyRegionalSettingsDto).GetProperties().Select(property => property.Name).ToArray());
    }

    [Fact]
    public async Task GetRegionalAsync_UsesSingleLegacyProfileOnlyAsTransitionFallback()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Profiles.Add(new Profile
        {
            Id = 30,
            CompanyId = 7,
            Username = "admin",
            DateFormatId = 4,
            TimeZoneId = 5
        });
        await db.SaveChangesAsync();

        var result = await CreateService(db).GetRegionalAsync(7);

        Assert.NotNull(result);
        Assert.Equal(4, result.DateFormatId);
        Assert.Equal(5, result.TimeZoneId);
    }

    [Fact]
    public async Task GetRegionalAsync_DoesNotChooseBetweenMultipleLegacyProfiles()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Profiles.AddRange(
            new Profile { Id = 30, CompanyId = 7, Username = "admin", DateFormatId = 4, TimeZoneId = 5 },
            new Profile { Id = 31, CompanyId = 7, Username = "manager", DateFormatId = 2, TimeZoneId = 3 });
        await db.SaveChangesAsync();

        var result = await CreateService(db).GetRegionalAsync(7);

        Assert.NotNull(result);
        Assert.Null(result.DateFormatId);
        Assert.Null(result.TimeZoneId);
    }

    [Fact]
    public async Task GetRegionalAsync_DoesNotReturnAnotherCompaniesSettings()
    {
        await using var db = CreateContext();
        db.Companies.AddRange(
            new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" },
            new Company { Id = 8, BusinessName = "Empresa 8", Ruc = "20222222222" });
        db.CompanySettings.Add(new CompanySettings { CompanyId = 7, DateFormatId = 4, TimeZoneId = 5 });
        await db.SaveChangesAsync();

        var result = await CreateService(db).GetRegionalAsync(8);

        Assert.NotNull(result);
        Assert.Equal(8, result.CompanyId);
        Assert.Null(result.DateFormatId);
        Assert.Null(result.TimeZoneId);
    }

    [Fact]
    public async Task GetAsync_ReturnsSingleLegacyProfileWithoutCreatingCompanySettings()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Profiles.Add(new Profile
        {
            Id = 30,
            CompanyId = 7,
            Username = "admin",
            ApplyLateFee = true,
            LateFeePercentage = 1.5f,
            GraceDays = 5,
            DateFormatId = 1,
            TimeZoneId = 1,
            SmtpEmail = "smtp@empresa.test",
            SmtpPassword = Protector.Protect("legacy-secret"),
            SmtpApproverEmail = "approver@empresa.test",
            QrBilletera = "private-qr-path"
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.GetAsync(7);

        Assert.NotNull(result);
        Assert.Equal("legacy-single-profile", result.ConfigurationSource);
        Assert.False(result.RequiresLegacyReview);
        Assert.Equal("smtp@empresa.test", result.SmtpEmail);
        Assert.True(result.HasSmtpPassword);
        Assert.Equal("private-qr-path", result.QrBilletera);
        Assert.Equal(1, result.DateFormatId);
        Assert.Equal(1, result.TimeZoneId);
        Assert.Empty(await db.CompanySettings.ToListAsync());
        Assert.Null(typeof(CompanySettingsReadDto).GetProperty("SmtpPassword"));

        var smtp = await service.GetSmtpCredentialsAsync(7);
        Assert.NotNull(smtp);
        Assert.Equal("legacy-secret", smtp.Password);

        var lateFee = await service.GetLateFeeSettingsAsync(7);
        Assert.True(lateFee.ApplyLateFee);
        Assert.Equal(5, lateFee.GraceDays);
        Assert.Equal(1.5f, lateFee.LateFeePercentage);
    }

    [Fact]
    public async Task GetAsync_DoesNotChooseAmongMultipleLegacyProfiles()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Profiles.AddRange(
            new Profile { Id = 30, CompanyId = 7, Username = "admin", SmtpEmail = "one@empresa.test", SmtpPassword = Protector.Protect("one") },
            new Profile { Id = 31, CompanyId = 7, Username = "manager", SmtpEmail = "two@empresa.test", SmtpPassword = Protector.Protect("two"), ApplyLateFee = true });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.GetAsync(7);

        Assert.NotNull(result);
        Assert.Equal("legacy-review", result.ConfigurationSource);
        Assert.Equal(2, result.LegacyProfileCount);
        Assert.True(result.RequiresLegacyReview);
        Assert.Null(result.SmtpEmail);
        Assert.False(result.HasSmtpPassword);
        Assert.Null(await service.GetSmtpCredentialsAsync(7));
        Assert.False((await service.GetLateFeeSettingsAsync(7)).ApplyLateFee);
    }

    [Fact]
    public async Task SaveAsync_CreatesCompanySettingsAndPreservesOnlyUnambiguousLegacySecret()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.DateFormats.Add(new DateFormat { Id = 4, FormatName = "dd/MM/yyyy" });
        db.TimeZones.Add(new TimeZoneItem { Id = 5, TimeZoneName = "America/Lima" });
        db.Profiles.Add(new Profile
        {
            Id = 30,
            CompanyId = 7,
            Username = "admin",
            DateFormatId = 4,
            TimeZoneId = 5,
            SmtpEmail = "smtp@empresa.test",
            SmtpPassword = Protector.Protect("legacy-secret")
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var save = await service.SaveAsync(7, new CompanySettingsWriteDto
        {
            SmtpEmail = "smtp@empresa.test",
            ApplyLateFee = true,
            LateFeePercentage = 2.0f,
            GraceDays = 3,
            DateFormatId = 4,
            TimeZoneId = 5
        });

        Assert.Equal(ServiceStatus.NoContent, save.Status);
        var saved = await db.CompanySettings.SingleAsync(item => item.CompanyId == 7);
        Assert.True(Protector.TryUnprotect(saved.SmtpPassword, out var password));
        Assert.Equal("legacy-secret", password);
        Assert.True(saved.ApplyLateFee);
        Assert.Equal("smtp@empresa.test", saved.SmtpEmail);
        Assert.Equal(4, saved.DateFormatId);
        Assert.Equal(5, saved.TimeZoneId);

        var effective = await service.GetSmtpCredentialsAsync(7);
        Assert.NotNull(effective);
        Assert.Equal("legacy-secret", effective.Password);
    }

    [Fact]
    public async Task SaveAsync_RejectsUnknownRegionalCatalogValues()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.SaveAsync(7, new CompanySettingsWriteDto
        {
            DateFormatId = 999,
            TimeZoneId = 999
        });

        Assert.Equal(ServiceStatus.BadRequest, result.Status);
        Assert.Empty(await db.CompanySettings.ToListAsync());
    }

    [Fact]
    public async Task SaveAsync_EncryptsNewPasswordAndSupportsExplicitRemoval()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.SaveAsync(7, new CompanySettingsWriteDto
        {
            SmtpEmail = "smtp@empresa.test",
            SmtpPassword = "enc:v1:user-input"
        });

        var saved = await db.CompanySettings.SingleAsync(item => item.CompanyId == 7);
        Assert.NotEqual("enc:v1:user-input", saved.SmtpPassword);
        Assert.True(Protector.TryUnprotect(saved.SmtpPassword, out var password));
        Assert.Equal("enc:v1:user-input", password);

        var removal = await service.SaveAsync(7, new CompanySettingsWriteDto
        {
            SmtpEmail = "smtp@empresa.test",
            ClearSmtpPassword = true
        });
        Assert.Equal(ServiceStatus.NoContent, removal.Status);
        Assert.Null((await db.CompanySettings.SingleAsync(item => item.CompanyId == 7)).SmtpPassword);
    }

    [Fact]
    public async Task SaveAsync_DoesNotCopySecretWhenLegacyProfilesAreAmbiguous()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Profiles.AddRange(
            new Profile { Id = 30, CompanyId = 7, Username = "admin", SmtpEmail = "one@empresa.test", SmtpPassword = Protector.Protect("one") },
            new Profile { Id = 31, CompanyId = 7, Username = "manager", SmtpEmail = "two@empresa.test", SmtpPassword = Protector.Protect("two") });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.SaveAsync(7, new CompanySettingsWriteDto { SmtpEmail = "new@empresa.test" });

        var saved = await db.CompanySettings.SingleAsync(item => item.CompanyId == 7);
        Assert.Null(saved.SmtpPassword);
        Assert.Null(await service.GetSmtpCredentialsAsync(7));
    }
    [Fact]
    public async Task GetAsync_PersistedCompanySettingsOverrideAmbiguousLegacyProfiles()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Profiles.AddRange(
            new Profile { Id = 30, CompanyId = 7, Username = "admin", SmtpEmail = "old-one@empresa.test", SmtpPassword = Protector.Protect("old-one") },
            new Profile { Id = 31, CompanyId = 7, Username = "manager", SmtpEmail = "old-two@empresa.test", SmtpPassword = Protector.Protect("old-two") });
        db.CompanySettings.Add(new CompanySettings
        {
            CompanyId = 7,
            ApplyLateFee = true,
            LateFeePercentage = 2.5f,
            GraceDays = 4,
            SmtpEmail = "current@empresa.test",
            SmtpPassword = Protector.Protect("current-secret"),
            SmtpApproverEmail = "approver@empresa.test",
            DateFormatId = 2,
            TimeZoneId = 3
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.GetAsync(7);

        Assert.NotNull(result);
        Assert.Equal("company", result.ConfigurationSource);
        Assert.False(result.RequiresLegacyReview);
        Assert.Equal("current@empresa.test", result.SmtpEmail);
        Assert.Equal(2, result.DateFormatId);
        Assert.Equal(3, result.TimeZoneId);
        Assert.True(result.HasSmtpPassword);

        var credentials = await service.GetSmtpCredentialsAsync(7);
        Assert.NotNull(credentials);
        Assert.Equal("current-secret", credentials.Password);

        var lateFee = await service.GetLateFeeSettingsAsync(7);
        Assert.True(lateFee.ApplyLateFee);
        Assert.Equal(4, lateFee.GraceDays);
        Assert.Equal(2.5f, lateFee.LateFeePercentage);
    }

    [Fact]
    public async Task SaveAsync_ReturnsConflictWhenLegacySmtpSecretCannotBeValidated()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Profiles.Add(new Profile
        {
            Id = 30,
            CompanyId = 7,
            Username = "admin",
            SmtpEmail = "smtp@empresa.test",
            SmtpPassword = Protector.Protect("legacy-secret") + "tampered"
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.SaveAsync(7, new CompanySettingsWriteDto
        {
            SmtpEmail = "smtp@empresa.test",
            ApplyLateFee = true
        });

        Assert.Equal(ServiceStatus.Conflict, result.Status);
        Assert.Empty(await db.CompanySettings.ToListAsync());
    }


}
