using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Tests;

public sealed class CompanySettingsServiceTests
{
    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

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
            QrBilletera = "qr-data"
        });
        await db.SaveChangesAsync();

        var result = await new CompanySettingsService(db).GetRegionalAsync(7);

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

        var result = await new CompanySettingsService(db).GetRegionalAsync(7);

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

        var result = await new CompanySettingsService(db).GetRegionalAsync(7);

        Assert.NotNull(result);
        Assert.Null(result.DateFormatId);
        Assert.Null(result.TimeZoneId);
    }

    [Fact]
    public async Task GetAsync_ReturnsCompanySettingsWithoutAnyTenantMailConfiguration()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.CompanySettings.Add(new CompanySettings
        {
            CompanyId = 7,
            ApplyLateFee = true,
            LateFeePercentage = 2.5f,
            GraceDays = 4,
            DateFormatId = 2,
            TimeZoneId = 3,
            QrBilletera = "qr-payload"
        });
        await db.SaveChangesAsync();

        var result = await new CompanySettingsService(db).GetAsync(7);

        Assert.NotNull(result);
        Assert.Equal("company", result.ConfigurationSource);
        Assert.True(result.ApplyLateFee);
        Assert.Equal(2.5f, result.LateFeePercentage);
        Assert.Equal(4, result.GraceDays);
        Assert.Equal(2, result.DateFormatId);
        Assert.Equal(3, result.TimeZoneId);
        Assert.Equal("qr-payload", result.QrBilletera);
        Assert.DoesNotContain(typeof(CompanySettingsReadDto).GetProperties(),
            property => property.Name.Contains("Smtp", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetAsync_UsesSingleLegacyProfileForFinanceAndQrOnly()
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
            QrBilletera = "legacy-qr"
        });
        await db.SaveChangesAsync();

        var result = await new CompanySettingsService(db).GetAsync(7);

        Assert.NotNull(result);
        Assert.Equal("legacy-single-profile", result.ConfigurationSource);
        Assert.False(result.RequiresLegacyReview);
        Assert.True(result.ApplyLateFee);
        Assert.Equal(5, result.GraceDays);
        Assert.Equal("legacy-qr", result.QrBilletera);
    }

    [Fact]
    public async Task GetAsync_DoesNotChooseAmongMultipleLegacyProfiles()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.Profiles.AddRange(
            new Profile { Id = 30, CompanyId = 7, Username = "admin", ApplyLateFee = true, GraceDays = 3 },
            new Profile { Id = 31, CompanyId = 7, Username = "manager", ApplyLateFee = true, GraceDays = 8 });
        await db.SaveChangesAsync();

        var result = await new CompanySettingsService(db).GetAsync(7);

        Assert.NotNull(result);
        Assert.Equal("legacy-review", result.ConfigurationSource);
        Assert.Equal(2, result.LegacyProfileCount);
        Assert.True(result.RequiresLegacyReview);
        Assert.False(result.ApplyLateFee);
        Assert.Equal(0, result.GraceDays);
    }

    [Fact]
    public async Task SaveAsync_PersistsRegionalFinanceAndQrSettings()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        db.DateFormats.Add(new DateFormat { Id = 4, FormatName = "dd/MM/yyyy" });
        db.TimeZones.Add(new TimeZoneItem { Id = 5, TimeZoneName = "America/Lima" });
        await db.SaveChangesAsync();

        var service = new CompanySettingsService(db);
        var result = await service.SaveAsync(7, new CompanySettingsWriteDto
        {
            ApplyLateFee = true,
            LateFeePercentage = 2.0f,
            GraceDays = 3,
            DateFormatId = 4,
            TimeZoneId = 5,
            QrBilletera = "  qr-content  "
        });

        Assert.Equal(ServiceStatus.NoContent, result.Status);
        var saved = await db.CompanySettings.SingleAsync(item => item.CompanyId == 7);
        Assert.True(saved.ApplyLateFee);
        Assert.Equal(2.0f, saved.LateFeePercentage);
        Assert.Equal(3, saved.GraceDays);
        Assert.Equal(4, saved.DateFormatId);
        Assert.Equal(5, saved.TimeZoneId);
        Assert.Equal("qr-content", saved.QrBilletera);
    }

    [Fact]
    public async Task SaveAsync_RejectsUnknownRegionalCatalogValues()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company { Id = 7, BusinessName = "Empresa 7", Ruc = "20111111111" });
        await db.SaveChangesAsync();

        var result = await new CompanySettingsService(db).SaveAsync(7, new CompanySettingsWriteDto
        {
            DateFormatId = 999,
            TimeZoneId = 999
        });

        Assert.Equal(ServiceStatus.BadRequest, result.Status);
        Assert.Empty(await db.CompanySettings.ToListAsync());
    }
}
