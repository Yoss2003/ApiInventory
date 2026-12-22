using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services
{
    public class ProfileService(IWorkFlow workFlow) : WorkContainer<Profile>(workFlow), IProfileService
    {
        private const int DeveloperRoleId = 1;

        private async Task<bool> CanUsePreferencesInCompanyAsync(int userId, int companyId)
        {
            if (userId <= 0 || companyId <= 0) return false;

            return await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .AnyAsync(user => user.Id == userId &&
                    (user.RoleId == DeveloperRoleId || user.CompanyId == companyId));
        }

        private static ProfileReadDto ToReadDto(Profile p) => new(
            p.Id,
            p.CompanyId,
            p.Username,
            p.LanguageId,
            p.ThemeId,
            p.NotificationId,
            p.ApplyLateFee,
            p.LateFeePercentage,
            p.GraceDays,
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

            if (!await CanUsePreferencesInCompanyAsync(userId, companyId))
                return null;

            var preferences = await _workFlow.Repository<UserPreference>()
                .Query(asNoTracking: true)
                .FirstOrDefaultAsync(item => item.UserId == userId && item.CompanyId == companyId);

            if (preferences is not null)
            {
                return new UserPreferencesDto(
                    preferences.LanguageId,
                    preferences.ThemeId,
                    preferences.NotificationId,
                    preferences.ShowThumbnails,
                    preferences.CompactView,
                    preferences.ReduceMotion);
            }

            var defaultLanguageId = await _workFlow.Repository<Language>()
                .Query(asNoTracking: true)
                .Where(item => item.LanguageName == "Español")
                .Select(item => (int?)item.Id)
                .FirstOrDefaultAsync();

            var defaultThemeId = await _workFlow.Repository<Theme>()
                .Query(asNoTracking: true)
                .Where(item => item.ThemeName == "Oscuro")
                .Select(item => (int?)item.Id)
                .FirstOrDefaultAsync();

            return new UserPreferencesDto(
                defaultLanguageId,
                defaultThemeId,
                null,
                true,
                false,
                false);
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

            if (!await CanUsePreferencesInCompanyAsync(userId, companyId))
                return ServiceResult.NotFound();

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

            var preferencesRepository = _workFlow.Repository<UserPreference>();
            var preferences = await preferencesRepository.Query(asNoTracking: false)
                .FirstOrDefaultAsync(item => item.UserId == userId && item.CompanyId == companyId);

            var isNew = preferences is null;
            if (preferences is null)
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
            preferences.ShowThumbnails = dto.ShowThumbnails.Value;
            preferences.CompactView = dto.CompactView.Value;
            // La nueva preferencia es opcional para mantener compatibilidad con clientes anteriores.
            preferences.ReduceMotion = dto.ReduceMotion ?? preferences.ReduceMotion;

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
                ApplyLateFee = dto.ApplyLateFee,
                LateFeePercentage = dto.LateFeePercentage,
                GraceDays = dto.GraceDays,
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
            existingProfile.ApplyLateFee = dto.ApplyLateFee;
            existingProfile.LateFeePercentage = dto.LateFeePercentage;
            existingProfile.GraceDays = dto.GraceDays;
            existingProfile.QrBilletera = dto.QrBilletera;

            _workFlow.Repository<Profile>().Update(existingProfile);
            await _workFlow.CompleteAsync();
            return ServiceResult.NoContent();
        }
    }
}
