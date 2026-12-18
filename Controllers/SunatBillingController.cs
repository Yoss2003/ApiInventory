using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

[Route("api/SunatBilling")]
public sealed class SunatBillingController(
    ISunatBillingService sunatBillingService,
    SunatCpeProcessor sunatCpeProcessor,
    InventoryAccessPolicy access) : BaseApiController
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
    public async Task<IActionResult> GetDocuments(
        [FromQuery] string? documentType,
        [FromQuery] string? status,
        [FromQuery] DateTime? createdFromUtc,
        [FromQuery] DateTime? createdToUtc,
        [FromQuery] DateTime? submittedFromUtc,
        [FromQuery] DateTime? submittedToUtc)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        if (createdFromUtc > createdToUtc || submittedFromUtc > submittedToUtc)
            return BadRequest(new { error = "El rango de fechas no es válido." });
        return FromServiceResult(await sunatBillingService.GetDocumentsAsync(
            companyId, documentType, status, createdFromUtc, createdToUtc, submittedFromUtc, submittedToUtc));
    }

    [HttpPost("documents/{id:int}/recover-receipt")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> RecoverReceipt(int id, [FromBody] RecoverSunatReceiptRequest request, CancellationToken ct)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (request is null || !request.ConfirmSameDocument)
            return BadRequest(new { error = "Debes confirmar expresamente que se recuperará el mismo comprobante, sin crear uno nuevo." });

        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        var result = await sunatCpeProcessor.RecoverReceiptForResubmissionAsync(companyId, id, ct);
        if (!result.Success) return Conflict(new { error = result.Message });
        return Accepted(new { message = result.Message });
    }


    [HttpGet("documents/{id:int}/xml")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DownloadXml(int id)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        var result = await sunatBillingService.DownloadXmlAsync(companyId, id);
        if (result.Status == ServiceStatus.Ok && result.Payload is SunatXmlDownload download)
            return File(download.Content, "application/xml; charset=utf-8", download.FileName);
        return FromServiceResult(result);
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


public sealed record RecoverSunatReceiptRequest(bool ConfirmSameDocument);
