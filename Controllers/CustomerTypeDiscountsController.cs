using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

public sealed class CustomerTypeDiscountsController(
    ICustomerTypeDiscountService service,
    InventoryAccessPolicy access) : BaseApiController
{
    [HttpGet]
    public async Task<IActionResult> Get()
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ViewMaster)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        return Ok(await service.GetAsync(companyId));
    }

    [HttpPut]
    public async Task<IActionResult> Save([FromBody] List<CustomerTypeDiscountWriteDto> rules)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        if (companyId <= 0) return Unauthorized();
        return FromServiceResult(await service.SaveAsync(companyId, rules));
    }
}
