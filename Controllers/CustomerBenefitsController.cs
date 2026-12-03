using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

public sealed class CustomerBenefitsController(
    ICustomerBenefitService benefitService,
    InventoryAccessPolicy access) : BaseApiController
{
    [HttpGet("customers/{customerId:int}")]
    public async Task<IActionResult> GetByCustomer(int customerId, [FromQuery] bool includeInactive = false)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ViewMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        return Ok(await benefitService.GetByCustomerAsync(customerId, companyId, includeInactive));
    }

    [HttpPost("customers/{customerId:int}")]
    public async Task<IActionResult> Create(int customerId, [FromBody] CustomerBenefitWriteDto dto)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        return FromServiceResult(await benefitService.CreateAsync(customerId, dto, companyId));
    }

    [HttpPut("customers/{customerId:int}/{benefitId:int}")]
    public async Task<IActionResult> Update(int customerId, int benefitId, [FromBody] CustomerBenefitWriteDto dto)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        return FromServiceResult(await benefitService.UpdateAsync(customerId, benefitId, dto, companyId));
    }

    [HttpDelete("customers/{customerId:int}/{benefitId:int}")]
    public async Task<IActionResult> Delete(int customerId, int benefitId)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        return FromServiceResult(await benefitService.DeleteAsync(customerId, benefitId, companyId));
    }

    [HttpGet("customers/{customerId:int}/history")]
    public async Task<IActionResult> History(int customerId)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ViewMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        return FromServiceResult(await benefitService.GetPurchaseHistoryAsync(customerId, companyId));
    }
}
