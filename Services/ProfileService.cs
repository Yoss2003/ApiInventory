using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services
{
    public class ProfileService(IWorkFlow workFlow, ISecretProtector secretProtector) : WorkContainer<Profile>(workFlow), IProfileService
    {
        private static ProfileReadDto ToReadDto(Profile p) => new(
            p.Id,
            p.CompanyId,
            p.Username,
            p.LanguageId,
            p.ThemeId,
            p.NotificationId,
            p.DateFormatId,
            p.CurrencyId,
            p.MeasurementUnitId,
            p.TimeZoneId,
            p.SalesModeId,
            p.UseAuthentication,
            p.SharedActivity,
            p.UseBarcodes,
            p.CalculateDevaluation,
            p.GenerateCodes,
            p.ApplyLateFee,
            p.LateFeePercentage,
            p.GraceDays,
            p.SmtpEmail,
            !string.IsNullOrWhiteSpace(p.SmtpPassword),
            p.SmtpApproverEmail,
            p.QrBilletera);

        public async Task<List<ProfileReadDto>> GetProfilesByCompanyAsync(int companyId)
        {
            var profiles = await _workFlow.Repository<Profile>()
                .Query(asNoTracking: true)
                .Where(p => p.CompanyId == companyId)
                .ToListAsync();

            return [.. profiles.Select(ToReadDto)];
        }

        public async Task<ProfileReadDto?> GetProfileByIdAsync(int id, int companyId)
        {
            var profile = await _workFlow.Repository<Profile>()
                .Query(asNoTracking: true)
                .FirstOrDefaultAsync(p => p.Id == id && p.CompanyId == companyId);

            return profile is null ? null : ToReadDto(profile);
        }

        public async Task<ProfileReadDto?> GetProfileByUsernameAsync(string username, int companyId)
        {
            if (string.IsNullOrWhiteSpace(username)) return null;
            var normalized = username.Trim().ToLowerInvariant();

            var profile = await _workFlow.Repository<Profile>()
                .Query(asNoTracking: true)
                .Where(p => p.CompanyId == companyId && p.Username != null && p.Username.ToLower() == normalized)
                .OrderBy(p => p.Id)
                .FirstOrDefaultAsync();

            return profile is null ? null : ToReadDto(profile);
        }

        public async Task<UserPreferencesDto?> GetUserPreferencesAsync(int userId, int companyId)
        {
            if (userId <= 0 || companyId <= 0) return null;

            var userExists = await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .AnyAsync(user => user.Id == userId && user.CompanyId == companyId);

            if (!userExists) return null;

            var preferences = await _workFlow.Repository<UserPreference>()
                .Query(asNoTracking: true)
                .FirstOrDefaultAsync(item => item.UserId == userId && item.CompanyId == companyId);

            return preferences is null
                ? new UserPreferencesDto(null, null, null, null, null, true, false)
                : new UserPreferencesDto(
                    preferences.LanguageId,
                    preferences.ThemeId,
                    preferences.NotificationId,
                    preferences.DateFormatId,
                    preferences.TimeZoneId,
                    preferences.ShowThumbnails,
                    preferences.CompactView);
        }

        public async Task<ServiceResult> UpdateUserPreferencesAsync(
            int userId,
            int companyId,
            UserPreferencesWriteDto dto)
        {
            ArgumentNullException.ThrowIfNull(dto);

            if (userId <= 0 || companyId <= 0)
                return ServiceResult.NotFound();

            if (dto.ShowThumbnails is null || dto.CompactView is null)
                return ServiceResult.BadRequest(
                    "Debes enviar las preferencias de miniaturas y densidad de vista.");

            var userExists = await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .AnyAsync(user => user.Id == userId && user.CompanyId == companyId);

            if (!userExists) return ServiceResult.NotFound();

            if (dto.LanguageId.HasValue &&
                !await _workFlow.Repository<Language>().Query()
                    .AnyAsync(item => item.Id == dto.LanguageId.Value))
                return ServiceResult.BadRequest("El idioma seleccionado no existe.");

            if (dto.ThemeId.HasValue &&
                !await _workFlow.Repository<Theme>().Query()
                    .AnyAsync(item => item.Id == dto.ThemeId.Value))
                return ServiceResult.BadRequest("El tema seleccionado no existe.");

            if (dto.NotificationId.HasValue &&
                !await _workFlow.Repository<Notification>().Query()
                    .AnyAsync(item => item.Id == dto.NotificationId.Value && item.CompanyId == companyId))
                return ServiceResult.BadRequest("El canal de notificación no pertenece a la empresa actual.");

            if (dto.DateFormatId.HasValue &&
                !await _workFlow.Repository<DateFormat>().Query()
                    .AnyAsync(item => item.Id == dto.DateFormatId.Value))
                return ServiceResult.BadRequest("El formato de fecha seleccionado no existe.");

            if (dto.TimeZoneId.HasValue &&
                !await _workFlow.Repository<TimeZoneItem>().Query()
                    .AnyAsync(item => item.Id == dto.TimeZoneId.Value))
                return ServiceResult.BadRequest("La zona horaria seleccionada no existe.");

            var preferencesRepository = _workFlow.Repository<UserPreference>();
            var preferences = await preferencesRepository.Query(asNoTracking: false)
                .FirstOrDefaultAsync(item => item.UserId == userId && item.CompanyId == companyId);

            var isNew = preferences is null;
            if (isNew)
            {
                preferences = new UserPreference
                {
                    UserId = userId,
                    CompanyId = companyId
                };
                await preferencesRepository.AddAsync(preferences);
            }

            // Este agregado contiene exclusivamente las preferencias del usuario.
            // No lee ni modifica Profile ni configuraciones empresariales legacy.
            preferences.LanguageId = dto.LanguageId;
            preferences.ThemeId = dto.ThemeId;
            preferences.NotificationId = dto.NotificationId;
            preferences.DateFormatId = dto.DateFormatId;
            preferences.TimeZoneId = dto.TimeZoneId;
            preferences.ShowThumbnails = dto.ShowThumbnails.Value;
            preferences.CompactView = dto.CompactView.Value;

            if (!isNew)
                preferencesRepository.Update(preferences);

            await _workFlow.CompleteAsync();
            return ServiceResult.NoContent();
        }

        public async Task<ServiceResult> CreateProfileAsync(ProfileWriteDto dto, int companyId)
        {
            var profile = new Profile
            {
                CompanyId = companyId,
                Username = dto.Username?.Trim() ?? string.Empty,
                LanguageId = dto.LanguageId,
                ThemeId = dto.ThemeId,
                NotificationId = dto.NotificationId,
                DateFormatId = dto.DateFormatId,
                CurrencyId = dto.CurrencyId,
                MeasurementUnitId = dto.MeasurementUnitId,
                TimeZoneId = dto.TimeZoneId,
                SalesModeId = dto.SalesModeId,
                UseAuthentication = dto.UseAuthentication,
                SharedActivity = dto.SharedActivity,
                UseBarcodes = dto.UseBarcodes,
                CalculateDevaluation = dto.CalculateDevaluation,
                GenerateCodes = dto.GenerateCodes,
                ApplyLateFee = dto.ApplyLateFee,
                LateFeePercentage = dto.LateFeePercentage,
                GraceDays = dto.GraceDays,
                SmtpEmail = dto.SmtpEmail?.Trim(),
                SmtpPassword = string.IsNullOrWhiteSpace(dto.SmtpPassword) ? null : secretProtector.Protect(dto.SmtpPassword),
                SmtpApproverEmail = dto.SmtpApproverEmail?.Trim(),
                QrBilletera = dto.QrBilletera
            };

            if (!await CreateAsync(profile))
                return ServiceResult.BadRequest("No se pudo crear el perfil.");

            return ServiceResult.Created(ToReadDto(profile));
        }

        public async Task<ServiceResult> UpdateProfileAsync(int id, ProfileWriteDto dto, int companyId)
        {
            if (id != dto.Id)
                return ServiceResult.BadRequest("El ID no coincide.");

            var existingProfile = await _workFlow.Repository<Profile>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(p => p.Id == id && p.CompanyId == companyId);

            if (existingProfile is null)
                return ServiceResult.NotFound("Registro no encontrado o no pertenece a tu sucursal.");

            existingProfile.LanguageId = dto.LanguageId;
            existingProfile.ThemeId = dto.ThemeId;
            existingProfile.NotificationId = dto.NotificationId;
            existingProfile.DateFormatId = dto.DateFormatId;
            existingProfile.CurrencyId = dto.CurrencyId;
            existingProfile.MeasurementUnitId = dto.MeasurementUnitId;
            existingProfile.TimeZoneId = dto.TimeZoneId;
            existingProfile.SalesModeId = dto.SalesModeId;
            existingProfile.UseAuthentication = dto.UseAuthentication;
            existingProfile.SharedActivity = dto.SharedActivity;
            existingProfile.UseBarcodes = dto.UseBarcodes;
            existingProfile.CalculateDevaluation = dto.CalculateDevaluation;
            existingProfile.GenerateCodes = dto.GenerateCodes;
            existingProfile.ApplyLateFee = dto.ApplyLateFee;
            existingProfile.LateFeePercentage = dto.LateFeePercentage;
            existingProfile.GraceDays = dto.GraceDays;
            existingProfile.SmtpEmail = dto.SmtpEmail?.Trim();
            existingProfile.SmtpApproverEmail = dto.SmtpApproverEmail?.Trim();
            existingProfile.QrBilletera = dto.QrBilletera;

            if (!string.IsNullOrWhiteSpace(dto.SmtpPassword))
                existingProfile.SmtpPassword = secretProtector.Protect(dto.SmtpPassword);

            _workFlow.Repository<Profile>().Update(existingProfile);
            await _workFlow.CompleteAsync();
            return ServiceResult.NoContent();
        }
    }
}
