using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

[Route("api/company-document-designs")]
public sealed class CompanyDocumentDesignsController(
    ICompanyDocumentDesignService designs,
    InventoryAccessPolicy access) : BaseApiController
{
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetAll()
    {
        var companyId = ObtenerEmpresaSegura();
        return companyId <= 0 ? Unauthorized() : FromServiceResult(await designs.GetAllAsync(companyId));
    }

    [HttpPut("{designId:int}")]
    public async Task<IActionResult> Save(int designId, [FromBody] SaveCompanyDocumentDesignRequest request)
    {
        if (!InventoryAccessPolicy.IsManager(User)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        return companyId <= 0 ? Unauthorized() : FromServiceResult(await designs.SaveAsync(companyId, designId, request));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SaveCompanyDocumentDesignRequest request)
    {
        if (!InventoryAccessPolicy.IsManager(User)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId = ObtenerEmpresaSegura();
        return companyId <= 0 ? Unauthorized() : FromServiceResult(await designs.SaveAsync(companyId, 0, request));
    }

    [HttpDelete("{designId:int}")]
    public async Task<IActionResult> Delete(int designId)
    {
        if (!InventoryAccessPolicy.IsManager(User)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        return companyId <= 0 ? Unauthorized() : FromServiceResult(await designs.DeleteAsync(companyId, designId));
    }

    [HttpPut("{designId:int}/active/{documentType}")]
    public async Task<IActionResult> SetActive(int designId, string documentType)
    {
        if (!InventoryAccessPolicy.IsManager(User)) return Forbid();
        var companyId = ObtenerEmpresaSegura();
        return companyId <= 0 ? Unauthorized() : FromServiceResult(await designs.SetActiveAsync(companyId, designId, documentType));
    }
}