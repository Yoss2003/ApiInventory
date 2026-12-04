using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

public sealed class CompanySettingsController(
    ICompanySettingsService companySettings,
    InventoryAccessPolicy access) : BaseApiController
{
    [HttpGet("regional")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetRegional()
    {
        // Esta ruta solo expone el formato de fecha y la zona horaria.
        // El ámbito procede exclusivamente del claim autenticado.
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        var settings = await companySettings.GetRegionalAsync(companyId);
        return settings is null ? NotFound() : Ok(settings);
    }

    [HttpGet("wallet-qr")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetWalletQr()
    {
        // El QR se necesita en el POS para registrar ventas, incluso para usuarios
        // que no administran el catálogo maestro. El ámbito nunca viene del cliente.
        if (!TryObtenerAmbito(out var companyId, out _)) return Unauthorized();

        var settings = await companySettings.GetAsync(companyId);
        return settings is null
            ? NotFound()
            : Ok(new CompanyWalletQrDto(settings.QrBilletera));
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


}
