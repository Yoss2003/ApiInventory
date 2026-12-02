using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace InventoryAPI.Controllers;

public sealed class CompanySettingsController(
    ICompanySettingsService companySettings,
    IUserService userService,
    InventoryAccessPolicy access) : BaseApiController
{
    [HttpGet("regional")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetRegional()
    {
        // Solo expone formato de fecha y zona horaria, nunca SMTP ni QR.
        // El ámbito procede exclusivamente del claim autenticado.
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        var settings = await companySettings.GetRegionalAsync(companyId);
        return settings is null ? NotFound() : Ok(settings);
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Get()
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        var settings = await companySettings.GetAsync(companyId);
        return settings is null ? NotFound() : Ok(settings);
    }

    [HttpPut]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Put([FromBody] CompanySettingsWriteDto request)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        return FromServiceResult(await companySettings.SaveAsync(companyId, request));
    }

    [HttpPost("test-smtp")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> TestSmtp([FromBody] CompanySmtpTestRequest request)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        if (ObtenerEmpresaSegura() <= 0) return Unauthorized();

        var (success, message) = await userService.TestEmailConnectionAsync(
            request.Email.Trim(), request.Password);

        return success
            ? Ok(new { message })
            : StatusCode(StatusCodes.Status502BadGateway,
                new { error = "No se pudo verificar la conexión SMTP. Revisa el correo, la contraseña y los registros de la API." });
    }
}
