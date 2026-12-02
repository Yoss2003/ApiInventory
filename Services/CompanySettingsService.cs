using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class CompanySettingsService(
    AppDbContext db,
    ISecretProtector secretProtector) : ICompanySettingsService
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

        if (request.ClearSmtpPassword && !string.IsNullOrEmpty(request.SmtpPassword))
            return ServiceResult.BadRequest("No puedes reemplazar y eliminar la contraseña SMTP en la misma operación.");

        var smtpEmail = NormalizeOptional(request.SmtpEmail);
        var approverEmail = NormalizeOptional(request.SmtpApproverEmail);
        if (smtpEmail is not null && !new EmailAddressAttribute().IsValid(smtpEmail))
            return ServiceResult.BadRequest("El correo SMTP no tiene un formato válido.");
        if (approverEmail is not null && !new EmailAddressAttribute().IsValid(approverEmail))
            return ServiceResult.BadRequest("El correo de aprobación no tiene un formato válido.");
        if (request.SmtpPassword?.Length > 1024)
            return ServiceResult.BadRequest("La contraseña SMTP supera la longitud permitida.");

        var settings = await db.CompanySettings
            .SingleOrDefaultAsync(item => item.CompanyId == companyId);

        if (settings is null)
        {
            settings = new CompanySettings { CompanyId = companyId };

            // Solo se conserva el secreto legacy cuando hay exactamente un perfil.
            // Con perfiles múltiples no se selecciona uno de forma arbitraria.
            if (!request.ClearSmtpPassword && string.IsNullOrEmpty(request.SmtpPassword))
            {
                var legacyCount = await db.Profiles.AsNoTracking()
                    .CountAsync(profile => profile.CompanyId == companyId);
                if (legacyCount == 1)
                {
                    var legacy = await db.Profiles.AsNoTracking()
                        .SingleAsync(profile => profile.CompanyId == companyId);
                    if (!string.IsNullOrEmpty(legacy.SmtpPassword))
                    {
                        try
                        {
                            settings.SmtpPassword = secretProtector.ProtectStoredValue(legacy.SmtpPassword);
                        }
                        catch (CryptographicException)
                        {
                            return ServiceResult.Conflict(
                                "La contraseña SMTP heredada no pudo validarse. Vuelve a introducirla para guardar la configuración.");
                        }
                    }
                }
            }

            db.CompanySettings.Add(settings);
        }

        settings.ApplyLateFee = request.ApplyLateFee;
        settings.LateFeePercentage = request.LateFeePercentage;
        settings.GraceDays = request.GraceDays;
        settings.DateFormatId = request.DateFormatId;
        settings.TimeZoneId = request.TimeZoneId;
        settings.SmtpEmail = smtpEmail;
        settings.SmtpApproverEmail = approverEmail;
        settings.QrBilletera = NormalizeOptional(request.QrBilletera);

        if (request.ClearSmtpPassword)
            settings.SmtpPassword = null;
        else if (!string.IsNullOrEmpty(request.SmtpPassword))
            // Protect, y no ProtectStoredValue: el contenido enviado por el usuario
            // siempre se cifra como entrada nueva, incluso si parece tener un prefijo.
            settings.SmtpPassword = secretProtector.Protect(request.SmtpPassword);

        await db.SaveChangesAsync();
        return ServiceResult.NoContent();
    }

    public async Task<CompanySmtpCredentials?> GetSmtpCredentialsAsync(int companyId)
    {
        if (companyId <= 0) return null;

        var settings = await db.CompanySettings.AsNoTracking()
            .SingleOrDefaultAsync(item => item.CompanyId == companyId);

        if (settings is not null)
            return ToSmtpCredentials(settings.SmtpEmail, settings.SmtpPassword, settings.SmtpApproverEmail);

        var legacyCount = await db.Profiles.AsNoTracking()
            .CountAsync(profile => profile.CompanyId == companyId);
        if (legacyCount != 1) return null;

        var legacy = await db.Profiles.AsNoTracking()
            .SingleAsync(profile => profile.CompanyId == companyId);
        return ToSmtpCredentials(legacy.SmtpEmail, legacy.SmtpPassword, legacy.SmtpApproverEmail);
    }

    public async Task<CompanyLateFeeSettings> GetLateFeeSettingsAsync(int companyId)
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

    private CompanySmtpCredentials? ToSmtpCredentials(
        string? email,
        string? storedPassword,
        string? approverEmail)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(storedPassword))
            return null;

        if (!secretProtector.TryUnprotect(storedPassword, out var password) ||
            string.IsNullOrEmpty(password))
            return null;

        return new CompanySmtpCredentials(email, password, approverEmail);
    }

    private CompanySettingsReadDto ToReadDto(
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
            settings.SmtpEmail,
            HasValidSmtpPassword(settings.SmtpPassword),
            settings.SmtpApproverEmail,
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
            legacy.SmtpEmail,
            HasValidSmtpPassword(legacy.SmtpPassword),
            legacy.SmtpApproverEmail,
            legacy.QrBilletera,
            source,
            legacyCount,
            requiresReview);

    private bool HasValidSmtpPassword(string? storedPassword) =>
        !string.IsNullOrEmpty(storedPassword) &&
        secretProtector.TryUnprotect(storedPassword, out var password) &&
        !string.IsNullOrEmpty(password);

    private static CompanySettingsReadDto Empty(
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
            SmtpEmail: null,
            HasSmtpPassword: false,
            SmtpApproverEmail: null,
            QrBilletera: null,
            ConfigurationSource: source,
            LegacyProfileCount: legacyCount,
            RequiresLegacyReview: legacyCount > 1);

    private static CompanyLateFeeSettings DisabledLateFee() =>
        new(false, null, 0);

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
