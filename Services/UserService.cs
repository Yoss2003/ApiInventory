using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OtpNet;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace InventoryAPI.Services
{
    public class UserService(
        IWorkFlow workFlow,
        IConfiguration configuration,
        IEmailSender emailSender,
        ILogger<UserService> logger) : WorkContainer<User>(workFlow), IUserService
    {
        public async Task<IEnumerable<UserDTO>> GetUsersDtoByCompanyAsync(int companyId)
        {
            var users = await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .Include(u => u.Role)
                .Include(u => u.Employee)
                .Where(u => u.CompanyId == companyId)
                .ToListAsync();
            return [.. users.Select(user => MapToDto(user))];
        }

        public async Task<UserDTO?> GetUserDtoByIdAsync(int id, int companyId)
        {
            if (companyId <= 0) return null;

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .Include(u => u.Role)
                .Include(u => u.Employee)
                .FirstOrDefaultAsync(u => u.Id == id && u.CompanyId == companyId);

            return user is null ? null : MapToDto(user);
        }

        private static UserDTO MapToDto(User u)
        {
            return new UserDTO
            {
                Id = u.Id,
                FirstName = u.Employee?.FirstName ?? "",
                LastName = u.Employee?.LastName ?? "",
                Email = u.Email ?? "",
                Username = u.Username ?? "",
                Age = u.Employee?.Age ?? 0,
                BirthDate = u.Employee?.BirthDate ?? "",
                HireDate = u.Employee?.HireDate ?? "",
                PhoneNumber = u.PhoneNumber ?? "",
                ProfilePictureUrl = u.ProfilePictureUrl ?? "",
                IsActive = u.IsActive,
                RoleName = u.Role?.Name ?? "Usuario",
                JobPositionId = u.Employee?.JobPositionId ?? 0,
                AreaId = u.Employee?.AreaId ?? 0,
                ContractTypeId = u.Employee?.ContractTypeId ?? 0,
                RoleId = u.RoleId,
                CompanyId = u.CompanyId ?? 0
            };
        }

        public async Task<(bool Success, string Message)> UpdateUserAsync(int id, User userActualizado, int companyId)
        {
            if (companyId <= 0) return (false, "La empresa indicada no es válida.");
            if (id != userActualizado.Id) return (false, "El ID no coincide.");
            if (userActualizado.CompanyId.HasValue && userActualizado.CompanyId.Value != companyId)
                return (false, "El usuario no pertenece a la empresa indicada.");

            var userDb = await _workFlow.Repository<User>()
                .Query(asNoTracking: false)
                .Include(u => u.Role)
                .Include(u => u.Employee)
                .FirstOrDefaultAsync(u => u.Id == id && u.CompanyId == companyId);
            if (userDb == null) return (false, "El usuario no existe o no pertenece a la empresa indicada.");

            userDb.Email = userActualizado.Email;
            userDb.Username = userActualizado.Username;
            userDb.IsActive = userActualizado.IsActive;

            if (userActualizado.RoleId > 0) userDb.RoleId = userActualizado.RoleId;
            if (!string.IsNullOrWhiteSpace(userActualizado.Password))
                userDb.Password = PasswordHashService.HashPassword(userActualizado.Password);

            if (userActualizado.Employee != null)
            {
                userDb.Employee ??= new Employee();
                userDb.Employee.FirstName = userActualizado.Employee.FirstName;
                userDb.Employee.LastName = userActualizado.Employee.LastName;
                userDb.Employee.BirthDate = userActualizado.Employee.BirthDate;
                userDb.Employee.HireDate = userActualizado.Employee.HireDate;
                userDb.Employee.Age = userActualizado.Employee.Age;
                if (userActualizado.Employee.AreaId > 0) userDb.Employee.AreaId = userActualizado.Employee.AreaId;
                if (userActualizado.Employee.JobPositionId > 0) userDb.Employee.JobPositionId = userActualizado.Employee.JobPositionId;
                if (userActualizado.Employee.ContractTypeId > 0) userDb.Employee.ContractTypeId = userActualizado.Employee.ContractTypeId;

                userDb.Employee.CompanyId = companyId;
            }

            try
            {
                await _workFlow.CompleteAsync();
                return (true, "Actualizado con éxito.");
            }
            catch (Exception ex)
            {
                return (false, ex.InnerException?.Message ?? ex.Message);
            }
        }

        public async Task<(bool Success, User? User, string Message, bool Requires2FA, bool RequirePasswordChange, bool AccountPending)> LoginAsync(LoginRequestDTO request)
        {
            var candidates = await _workFlow.Repository<User>()
                .Query(asNoTracking: false)
                .Include(u => u.Role)
                .Include(u => u.Employee)
                .Include(u => u.Company)
                .Where(u => u.Username == request.Username && (u.CompanyId == request.CompanyId || u.RoleId == 1))
                .ToListAsync();

            var targetUser = candidates.FirstOrDefault(u => PasswordHashService.Verify(request.Password, u.Password ?? ""));

            if (targetUser == null) return (false, null, "Usuario o contraseña incorrectos", false, false, false);

            int DEVELOPER_ROLE_ID = 1;

            var activeCompany = await _workFlow.Repository<Company>()
                .Query(asNoTracking: true)
                .AnyAsync(c => c.Id == request.CompanyId && c.IsActive);
            if (!activeCompany)
                return (false, null, "La empresa seleccionada no está activa.", false, false, false);

            if (targetUser.RoleId != DEVELOPER_ROLE_ID)
            {
                var license = await _workFlow.Repository<CompanyLicense>()
                    .Query(asNoTracking: true)
                    .FirstOrDefaultAsync(l => l.CompanyId == request.CompanyId);
                if (license is not null && (!license.IsEnabled || license.ExpiresAt <= DateTime.UtcNow))
                    return (false, null, "La licencia de la empresa está suspendida o vencida.", false, false, true);
            }

            if (targetUser.RoleId != DEVELOPER_ROLE_ID && targetUser.CompanyId != request.CompanyId)
            {
                return (false, null, "Estas credenciales no están autorizadas para esta empresa o sucursal.", false, false, false);
            }

            if (!targetUser.IsActive || targetUser.StatusId != 1)
                return (false, null, "Tu cuenta se encuentra inactiva o pendiente de validación.", false, false, true);

            var twoFactorSetting = await _workFlow.Repository<UserTwoFactorSetting>()
                .Query(asNoTracking: true)
                .FirstOrDefaultAsync(x => x.UserId == targetUser.Id && x.CompanyId == request.CompanyId);

            if (twoFactorSetting?.IsEnabled == true)
            {
                if (string.IsNullOrWhiteSpace(request.TwoFactorCode))
                    return (false, null, "Código 2FA requerido", true, false, false);

                bool isValid;
                try
                {
                    var totp = new Totp(Base32Encoding.ToBytes(twoFactorSetting.Secret));
                    isValid = totp.VerifyTotp(request.TwoFactorCode, out _, window: new VerificationWindow(2, 2));
                }
                catch (FormatException)
                {
                    isValid = false;
                }

                if (!isValid)
                    return (false, null, "El código de seguridad es incorrecto o ha expirado.", false, false, false);
            }

            if (PasswordHashService.NeedsRehash(targetUser.Password ?? string.Empty))
            {
                targetUser.Password = PasswordHashService.HashPassword(request.Password);
                await _workFlow.CompleteAsync();
            }

            if (targetUser.MustChangePassword)
                return (true, targetUser, "Debe cambiar contraseña", false, true, false);

            if (request.CompanyId <= 0)
                return (false, null, "Selecciona una empresa válida.", false, false, false);

            targetUser.Token = GenerarTokenJWT(targetUser, request.CompanyId);
            return (true, targetUser, "Login exitoso", false, false, false);
        }

        public async Task<(bool Success, User? User, string Message)> ChangeInitialPasswordAsync(int userId, int companyId, string newPassword)
        {
            if (companyId <= 0) return (false, null, "Empresa no válida.");

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(u => u.Id == userId && u.CompanyId == companyId);
            if (user == null) return (false, null, "Usuario no encontrado en la empresa indicada.");
            user.Password = PasswordHashService.HashPassword(newPassword);
            user.MustChangePassword = false;
            await _workFlow.CompleteAsync();
            return (true, user, "Contraseña cambiada con éxito.");
        }

        public async Task<(bool Success, string Url, string Message)> UpdatePhotoAsync(int id, int companyId, string base64Image, string contentRootPath)
        {
            if (companyId <= 0) return (false, "", "Empresa no válida.");

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(u => u.Id == id && u.CompanyId == companyId);
            if (user == null) return (false, "", "Usuario no encontrado en la empresa indicada.");
            if (!string.IsNullOrEmpty(base64Image))
            {
                try
                {
                    string base64Data = base64Image;
                    if (base64Data.Contains(',', StringComparison.OrdinalIgnoreCase))
                        base64Data = base64Data[(base64Data.IndexOf(',', StringComparison.OrdinalIgnoreCase) + 1)..];
                    string uploadsFolder = Path.Combine(contentRootPath, "wwwroot", "images", "profiles");
                    if (!Directory.Exists(uploadsFolder)) Directory.CreateDirectory(uploadsFolder);
                    string uniqueFileName = Guid.NewGuid().ToString() + ".jpg";
                    string filePath = Path.Combine(uploadsFolder, uniqueFileName);
                    byte[] imageBytes = Convert.FromBase64String(base64Data);
                    await File.WriteAllBytesAsync(filePath, imageBytes);
                    user.ProfilePictureUrl = $"http://db-inventario-api.somee.com/images/profiles/{uniqueFileName}";
                    await _workFlow.CompleteAsync();
                    return (true, user.ProfilePictureUrl, "Foto actualizada correctamente.");
                }
                catch (Exception ex)
                {
                    return (false, "", ex.Message);
                }
            }
            return (false, "", "No se envió ninguna imagen.");
        }

        public async Task<(bool Success, string Secret, string QrUri)> Generate2FAAsync(int id, int companyId, string password)
        {
            if (companyId <= 0 || string.IsNullOrWhiteSpace(password)) return (false, "", "");

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .FirstOrDefaultAsync(u => u.Id == id && (u.CompanyId == companyId || u.RoleId == 1));
            if (user == null || !PasswordHashService.Verify(password, user.Password ?? string.Empty))
                return (false, "", "");

            var settings = _workFlow.Repository<UserTwoFactorSetting>();
            var setting = await settings.Query(asNoTracking: false)
                .FirstOrDefaultAsync(x => x.UserId == id && x.CompanyId == companyId);
            if (setting?.IsEnabled == true) return (false, "", "");

            var secret = Base32Encoding.ToString(KeyGeneration.GenerateRandomKey(20));
            if (setting is null)
            {
                setting = new UserTwoFactorSetting
                {
                    UserId = id,
                    CompanyId = companyId,
                    Secret = secret,
                    IsEnabled = false,
                    UpdatedAtUtc = DateTime.UtcNow
                };
                await settings.AddAsync(setting);
            }
            else
            {
                setting.Secret = secret;
                setting.UpdatedAtUtc = DateTime.UtcNow;
            }

            await _workFlow.CompleteAsync();
            var qrUri = $"otpauth://totp/OmniStock:{Uri.EscapeDataString(user.Username ?? "Usuario")}?secret={secret}&issuer=OmniStock";
            return (true, secret, qrUri);
        }

        public async Task<bool> GetTwoFactorStatusAsync(int id, int companyId)
        {
            if (companyId <= 0) return false;

            var userExists = await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .AnyAsync(u => u.Id == id && (u.CompanyId == companyId || u.RoleId == 1));
            if (!userExists) return false;

            return await _workFlow.Repository<UserTwoFactorSetting>()
                .Query(asNoTracking: true)
                .AnyAsync(x => x.UserId == id && x.CompanyId == companyId && x.IsEnabled);
        }

        public async Task<bool> Enable2FAAsync(int id, int companyId, string code)
        {
            if (companyId <= 0 || string.IsNullOrWhiteSpace(code)) return false;

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .FirstOrDefaultAsync(u => u.Id == id && (u.CompanyId == companyId || u.RoleId == 1));
            if (user is null) return false;

            var setting = await _workFlow.Repository<UserTwoFactorSetting>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(x => x.UserId == id && x.CompanyId == companyId);
            if (setting is null || setting.IsEnabled || string.IsNullOrWhiteSpace(setting.Secret)) return false;

            bool validCode;
            try
            {
                var totp = new Totp(Base32Encoding.ToBytes(setting.Secret));
                validCode = totp.VerifyTotp(code, out _, window: new VerificationWindow(2, 2));
            }
            catch (FormatException)
            {
                return false;
            }

            if (!validCode) return false;
            setting.IsEnabled = true;
            setting.UpdatedAtUtc = DateTime.UtcNow;
            await _workFlow.CompleteAsync();
            return true;
        }

        public async Task<bool> Disable2FAAsync(int id, int companyId, string password, string code)
        {
            if (companyId <= 0 || string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(code))
                return false;

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: true)
                .FirstOrDefaultAsync(u => u.Id == id && (u.CompanyId == companyId || u.RoleId == 1));
            if (user is null || !PasswordHashService.Verify(password, user.Password ?? string.Empty))
                return false;

            var setting = await _workFlow.Repository<UserTwoFactorSetting>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(x => x.UserId == id && x.CompanyId == companyId);
            if (setting is null || !setting.IsEnabled || string.IsNullOrWhiteSpace(setting.Secret))
                return false;

            bool validCode;
            try
            {
                var totp = new Totp(Base32Encoding.ToBytes(setting.Secret));
                validCode = totp.VerifyTotp(code, out _, window: new VerificationWindow(1, 1));
            }
            catch (FormatException)
            {
                return false;
            }

            if (!validCode) return false;
            setting.IsEnabled = false;
            setting.Secret = string.Empty;
            setting.UpdatedAtUtc = DateTime.UtcNow;
            await _workFlow.CompleteAsync();
            return true;
        }

        public async Task<(bool Success, string Message)> ApproveEmployeeAsync(int id, int companyId)
        {
            if (companyId <= 0) return (false, "La empresa indicada no es válida.");

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: false)
                .Include(u => u.Employee)
                .FirstOrDefaultAsync(u => u.Id == id && u.CompanyId == companyId);

            if (user == null) return (false, "Usuario no encontrado en el sistema.");
            if (user.StatusId == 1) return (false, "Este colaborador ya había sido aprobado y activado previamente.");

            user.StatusId = 1;
            if (user.Employee is not null) user.Employee.StatusId = 1;
            await _workFlow.CompleteAsync();

            var message = "El colaborador ha sido activado exitosamente y ya puede ingresar al sistema.";
            if (!string.IsNullOrWhiteSpace(user.Email) && !emailSender.IsConfigured)
            {
                message += " No se pudo enviar la notificación porque el servicio global de correo no está configurado.";
            }
            else if (!string.IsNullOrWhiteSpace(user.Email))
            {
                var safeName = WebUtility.HtmlEncode(user.Employee?.FirstName ?? user.Username ?? "Usuario");
                var html = $"""
                    <div style="font-family:Segoe UI,Arial,sans-serif;max-width:600px;margin:auto;padding:24px">
                      <h2>¡Tu cuenta de OmniStock ha sido activada!</h2>
                      <p>Hola <strong>{safeName}</strong>, la administración aprobó tu acceso.</p>
                      <p>Ya puedes iniciar sesión en OmniStock.</p>
                    </div>
                    """;
                try
                {
                    await emailSender.SendAsync(new OutboundEmail(
                        user.Email.Trim(),
                        "¡Cuenta activada! - OmniStock",
                        html,
                        IsHtml: true));
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "La cuenta {UserId} de empresa {CompanyId} fue activada, pero no se pudo enviar la notificación.",
                        id,
                        companyId);
                    message += " No se pudo enviar la notificación por correo.";
                }
            }

            return (true, message);
        }

        private string GenerarTokenJWT(User user, int selectedCompanyId)
        {
            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["Jwt:Key"]!));
            var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

            var claims = new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, user.Username ?? ""),
                new Claim("UserId", user.Id.ToString()),
                new Claim("CompanyId", selectedCompanyId.ToString()),
                new Claim("RoleId", user.RoleId.ToString()),
                new Claim(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64)
            };

            var token = new JwtSecurityToken(
                issuer: configuration["Jwt:Issuer"],
                audience: configuration["Jwt:Audience"],
                claims: claims,
                expires: DateTime.UtcNow.AddDays(7),
                signingCredentials: credentials);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        public async Task<bool> UpdateFcmTokenAsync(int userId, int companyId, string fcmToken)
        {
            if (companyId <= 0) return false;

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(u => u.Id == userId && u.CompanyId == companyId);
            if (user == null) return false;

            if (user.FcmToken != fcmToken)
            {
                user.FcmToken = fcmToken;
                _workFlow.Repository<User>().Update(user);
                await _workFlow.CompleteAsync();
            }
            return true;
        }

        public async Task<bool> DeleteUserInCompanyAsync(int id, int companyId, string deletedBy = "Sistema")
        {
            if (companyId <= 0) return false;

            var user = await _workFlow.Repository<User>()
                .Query(asNoTracking: false)
                .FirstOrDefaultAsync(u => u.Id == id && u.CompanyId == companyId);

            if (user == null) return false;

            if (user is InventoryAPI.Models.Interfaces.ISoftDelete softDeleteEntity)
            {
                softDeleteEntity.IsActive = false;
                softDeleteEntity.DeletionDate = DateTime.UtcNow;
                softDeleteEntity.DeletionUser = deletedBy;
                _workFlow.Repository<User>().Update(user);
            }
            else
            {
                _workFlow.Repository<User>().Delete(user);
            }

            var result = await _workFlow.CompleteAsync();
            return result > 0;
        }

        public Task<int> CountActiveAdminsAsync(int companyId) => _workFlow.Repository<User>().Query(asNoTracking: true)
        .CountAsync(u => u.CompanyId == companyId && u.RoleId == 2 && u.IsActive);

        public async Task<string> CreateForcedPasswordResetTokenAsync(int userId, int companyId)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

            var earlier = await _workFlow.Repository<PasswordRecoveryRequest>()
                .Query(asNoTracking: false)
                .Where(r => r.UserId == userId && r.CompanyId == companyId &&
                            r.CompletedAt == null && !r.Rejected)
                .ToListAsync();

            foreach (var item in earlier)
            {
                item.Rejected = true;
                item.TokenHash = null;
            }

            await _workFlow.Repository<PasswordRecoveryRequest>().AddAsync(new PasswordRecoveryRequest
            {
                CompanyId = companyId,
                UserId = userId,
                TokenHash = hash,
                RequestedAt = DateTime.UtcNow,
                ApprovedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddMinutes(15)
            });

            await _workFlow.CompleteAsync();
            return token;
        }

        public Task<bool> UserBelongsToCompanyAsync(int userId, int companyId) =>
            _workFlow.Repository<User>().Query(asNoTracking: true)
                .AnyAsync(u => u.Id == userId && u.CompanyId == companyId);

        public Task<int?> GetUserRoleIdInCompanyAsync(int userId, int companyId) =>
            _workFlow.Repository<User>().Query(asNoTracking: true)
                .Where(u => u.Id == userId && u.CompanyId == companyId)
                .Select(u => (int?)u.RoleId)
                .FirstOrDefaultAsync();
    }
}