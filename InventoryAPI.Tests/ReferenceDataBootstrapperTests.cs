using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace InventoryAPI.Tests;

public sealed class ReferenceDataBootstrapperTests
{
    [Fact]
    public async Task EnsureAsync_SeedsReferenceCatalogsAndCompanyDefaults()
    {
        await using var db = CreateContext();
        db.Companies.AddRange(
            new Company { Id = 1, BusinessName = "Administración Central", Ruc = "00000000000", IsActive = true },
            new Company { Id = 2, BusinessName = "Empresa de prueba", Ruc = "20111111111", IsActive = true });
        await db.SaveChangesAsync();

        await ReferenceDataBootstrapper.EnsureAsync(db, NullLogger.Instance);

        Assert.Equal(24, await db.MeasurementUnits.CountAsync());
        Assert.Equal("Unidad", (await db.MeasurementUnits.SingleAsync(item => item.Id == 1)).UnitName);
        Assert.Equal("Pares", (await db.MeasurementUnits.SingleAsync(item => item.Id == 29)).UnitName);

        Assert.Equal(new[] { "PEN", "USD", "EUR" },
            await db.Currencies.OrderBy(item => item.Id).Select(item => item.CurrencyCode).ToArrayAsync());
        Assert.Equal("Español", (await db.Languages.SingleAsync()).LanguageName);
        Assert.Equal(new[] { "Claro", "Oscuro" },
            await db.Themes.OrderBy(item => item.Id).Select(item => item.ThemeName).ToArrayAsync());
        Assert.Equal("dd/MM/yyyy", (await db.DateFormats.SingleAsync(item => item.Id == 1)).FormatName);
        Assert.Equal("America/Lima", (await db.TimeZones.SingleAsync(item => item.Id == 1)).TimeZoneName);

        var settings = await db.CompanySettings.OrderBy(item => item.CompanyId).ToListAsync();
        Assert.Equal(2, settings.Count);
        Assert.All(settings, item =>
        {
            Assert.Equal<int?>(1, item.DateFormatId);
            Assert.Equal<int?>(1, item.TimeZoneId);
            Assert.False(item.ApplyLateFee);
            Assert.Equal<int?>(0, item.GraceDays);
        });

        Assert.Equal(2, await db.Notifications.CountAsync());
        Assert.All(await db.Notifications.ToListAsync(),
            item => Assert.Equal("Correo", item.NotificationName));
    }

    [Fact]
    public async Task EnsureAsync_IsIdempotentAndPreservesExistingCompanySettings()
    {
        await using var db = CreateContext();
        db.Companies.Add(new Company
        {
            Id = 1,
            BusinessName = "Empresa de prueba",
            Ruc = "20111111111",
            IsActive = true
        });
        db.DateFormats.Add(new DateFormat { Id = 1, FormatName = "dd/MM/yyyy" });
        db.TimeZones.Add(new TimeZoneItem { Id = 1, TimeZoneName = "America/Lima" });
        db.CompanySettings.Add(new CompanySettings
        {
            CompanyId = 1,
            DateFormatId = 1,
            TimeZoneId = 1,
            ApplyLateFee = true,
            LateFeePercentage = 1.5f,
            GraceDays = 5
        });
        await db.SaveChangesAsync();

        await ReferenceDataBootstrapper.EnsureAsync(db, NullLogger.Instance);
        await ReferenceDataBootstrapper.EnsureAsync(db, NullLogger.Instance);

        Assert.Equal(24, await db.MeasurementUnits.CountAsync());
        Assert.Equal(3, await db.Currencies.CountAsync());
        Assert.Single(await db.CompanySettings.ToListAsync());
        Assert.Single(await db.Notifications.ToListAsync());

        var settings = await db.CompanySettings.SingleAsync();
        Assert.True(settings.ApplyLateFee);
        Assert.Equal<float?>(1.5f, settings.LateFeePercentage);
        Assert.Equal<int?>(5, settings.GraceDays);
    }

    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }
}
