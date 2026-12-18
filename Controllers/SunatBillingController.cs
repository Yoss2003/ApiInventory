using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

[Route("api/SunatBilling")]
public sealed class SunatBillingController(ISunatBillingService sunatBillingService, InventoryAccessPolicy access) : BaseApiController
{
    [HttpGet("configuration")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetConfiguration()
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        return companyId <= 0 ? Unauthorized() : FromServiceResult(await sunatBillingService.GetConfigurationAsync(companyId));
    }

    [HttpPut("configuration")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> SaveConfiguration([FromBody] SaveSunatConfigurationRequest request)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        return companyId <= 0 ? Unauthorized() : FromServiceResult(await sunatBillingService.SaveConfigurationAsync(companyId, request));
    }

    [HttpGet("documents")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetDocuments()
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        return companyId <= 0 ? Unauthorized() : FromServiceResult(await sunatBillingService.GetDocumentsAsync(companyId));
    }

    [HttpGet("documents/{id:int}/cdr")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DownloadCdr(int id)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        var result = await sunatBillingService.DownloadCdrAsync(companyId, id);
        if (result.Status == ServiceStatus.Ok && result.Payload is SunatCdrDownload download)
            return File(download.Content, "application/zip", download.FileName);
        return FromServiceResult(result);
    }
}
