using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class CompanySettingsService(
    AppDbContext db,
    AppDbContext db) : ICompanySettingsService
{
    public async Task<CompanyRegionalSettingsDto?> GetRegionalAsync(int companyId)
    {
        if (companyId <= 0 ||
            !await db.Companies.AsNoTracking().AnyAsync(company => company.Id == companyId))
            return null;

        var companySettings = await db.CompanySettings.AsNoTracking()
            .Where(settings => settings.CompanyId == companyId)
            .Select(settings => new CompanyRegionalSettingsDto(
                settings.CompanyId,
                settings.DateFormatId,
                settings.TimeZoneId))
            .SingleOrDefaultAsync();

        if (companySettings is not null)
            return companySettings;

        // La lectura de transición solo usa el perfil legacy si es inequívoco.
        // Con más de uno no se selecciona un registro arbitrariamente.
        var legacyProfiles = await db.Profiles.AsNoTracking()
            .Where(profile => profile.CompanyId == companyId)
            .OrderBy(profile => profile.Id)
            .Select(profile => new
            {
                profile.DateFormatId,
                profile.TimeZoneId
            })
            .Take(2)
            .ToListAsync();

        if (legacyProfiles.Count != 1)
            return new CompanyRegionalSettingsDto(companyId, null, null);

        return new CompanyRegionalSettingsDto(
            companyId,
            legacyProfiles[0].DateFormatId,
            legacyProfiles[0].TimeZoneId);
    }

    public async Task<CompanySettingsReadDto?> GetAsync(int companyId)
    {
        if (companyId <= 0 || !await db.Companies.AsNoTracking().AnyAsync(c => c.Id == companyId))
            return null;

        var settings = await db.CompanySettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.CompanyId == companyId);

        var legacyCount = await db.Profiles.AsNoTracking()
            .CountAsync(profile => profile.CompanyId == companyId);

        if (settings is not null)
            return ToReadDto(settings, "company", legacyCount, requiresReview: false);

        if (legacyCount == 1)
        {
            var legacy = await db.Profiles.AsNoTracking()
                .SingleAsync(profile => profile.CompanyId == companyId);
            return ToReadDto(legacy, "legacy-single-profile", legacyCount, requiresReview: false);
        }

        return Empty(companyId, legacyCount,
            legacyCount > 1 ? "legacy-review" : "not-configured");
    }

    public async Task<ServiceResult> SaveAsync(int companyId, CompanySettingsWriteDto request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (companyId <= 0 || !await db.Companies.AnyAsync(company => company.Id == companyId))
            return ServiceResult.NotFound("La empresa no existe o no está disponible.");

        if (request.GraceDays < 0)
            return ServiceResult.BadRequest("Los días de gracia no pueden ser negativos.");

        if (request.DateFormatId.HasValue &&
            !await db.DateFormats.AsNoTracking().AnyAsync(item => item.Id == request.DateFormatId.Value))
            return ServiceResult.BadRequest("El formato de fecha seleccionado no existe.");

        if (request.TimeZoneId.HasValue &&
            !await db.TimeZones.AsNoTracking().AnyAsync(item => item.Id == request.TimeZoneId.Value))
            return ServiceResult.BadRequest("La zona horaria seleccionada no existe.");

        if (request.LateFeePercentage.HasValue &&
            (!float.IsFinite(request.LateFeePercentage.Value) || request.LateFeePercentage.Value < 0))
            return ServiceResult.BadRequest("El porcentaje de mora debe ser un número válido igual o mayor que cero.");

        var settings = await db.CompanySettings        var settings = await db.CompanySettings
            .SingleOrDefaultAsync(item => item.CompanyId == companyId);

        if (settings is null)
        {
            settings = new CompanySettings { CompanyId = companyId };

            db.CompanySettings.Add(settings);            db.CompanySettings.Add(settings);
        }

        settings.ApplyLateFee = request.ApplyLateFee;
        settings.LateFeePercentage = request.LateFeePercentage;
        settings.GraceDays = request.GraceDays;
        settings.DateFormatId = request.DateFormatId;
        settings.TimeZoneId = request.TimeZoneId;
        settings.QrBilletera = NormalizeOptional(request.QrBilletera);

        await db.SaveChangesAsync();
        return ServiceResult.NoContent();
    }

    public async Task<CompanyLateFeeSettings> GetLateFeeSettingsAsync    public async Task<CompanyLateFeeSettings> GetLateFeeSettingsAsync(int companyId)
    {
        if (companyId <= 0) return DisabledLateFee();

        var settings = await db.CompanySettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.CompanyId == companyId);

        if (settings is not null)
            return new CompanyLateFeeSettings(
                settings.ApplyLateFee, settings.LateFeePercentage, settings.GraceDays);

        var legacyCount = await db.Profiles.AsNoTracking()
            .CountAsync(profile => profile.CompanyId == companyId);
        if (legacyCount != 1) return DisabledLateFee();

        var legacy = await db.Profiles.AsNoTracking()
            .SingleAsync(profile => profile.CompanyId == companyId);
        return new CompanyLateFeeSettings(
            legacy.ApplyLateFee, legacy.LateFeePercentage, legacy.GraceDays);
    }

    private CompanySettingsReadDto ToReadDto    private CompanySettingsReadDto ToReadDto(
        CompanySettings settings,
        string source,
        int legacyCount,
        bool requiresReview) =>
        new(
            settings.CompanyId,
            settings.ApplyLateFee,
            settings.LateFeePercentage,
            settings.GraceDays,
            settings.DateFormatId,
            settings.TimeZoneId,
            settings.QrBilletera,
            source,
            legacyCount,
            requiresReview);

    private CompanySettingsReadDto ToReadDto(
        Profile legacy,
        string source,
        int legacyCount,
        bool requiresReview) =>
        new(
            legacy.CompanyId,
            legacy.ApplyLateFee,
            legacy.LateFeePercentage,
            legacy.GraceDays,
            legacy.DateFormatId,
            legacy.TimeZoneId,
            legacy.QrBilletera,
            source,
            legacyCount,
            requiresReview);

    private static CompanySettingsReadDto Empty    private static CompanySettingsReadDto Empty(
        int companyId,
        int legacyCount,
        string source) =>
        new(
            companyId,
            ApplyLateFee: false,
            LateFeePercentage: null,
            GraceDays: 0,
            DateFormatId: null,
            TimeZoneId: null,
            QrBilletera: null,
            ConfigurationSource: source,
            LegacyProfileCount: legacyCount,
            RequiresLegacyReview: legacyCount > 1);

    private static CompanyLateFeeSettings DisabledLateFee() =>
        new(false, null, 0);

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
