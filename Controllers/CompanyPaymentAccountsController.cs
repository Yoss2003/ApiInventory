using InventoryAPI.Models.Payments;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

public sealed class CompanyPaymentAccountsController(
    ICompanyPaymentAccountService paymentAccounts,
    InventoryAccessPolicy access) : BaseApiController
{
    [HttpGet("izipay")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetIzipay()
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster))
            return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        return Ok(await paymentAccounts.GetIzipayAccountsAsync(companyId));
    }

    [HttpPut("izipay")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> SaveIzipay([FromBody] SaveIzipayPaymentAccountRequest request)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster))
            return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        return FromServiceResult(await paymentAccounts.SaveIzipayAccountAsync(companyId, request));
    }

    [HttpDelete("izipay/{environment}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DisconnectIzipay(string environment)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster))
            return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();

        return FromServiceResult(await paymentAccounts.DisconnectIzipayAccountAsync(companyId, environment));
    }
}
