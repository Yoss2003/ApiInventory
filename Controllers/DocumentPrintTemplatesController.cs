using InventoryAPI.Models.DTO;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.AspNetCore.Mvc;
namespace InventoryAPI.Controllers;
[Route("api/document-print-templates")]
public sealed class DocumentPrintTemplatesController(IDocumentPrintTemplateService templates, InventoryAccessPolicy access) : BaseApiController
{
    [HttpGet("{documentType}")]
    [ResponseCache(NoStore=true, Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> Get(string documentType)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId=ObtenerEmpresaSegura();
        return companyId<=0 ? Unauthorized() : FromServiceResult(await templates.GetAsync(companyId,documentType));
    }
    [HttpGet("documents/{documentId:int}")]
    [ResponseCache(NoStore=true, Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> GetDocumentData(int documentId)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        var companyId=ObtenerEmpresaSegura();
        return companyId<=0 ? Unauthorized() : FromServiceResult(await templates.GetDocumentDataAsync(companyId,documentId));
    }
    [HttpPut("{documentType}")]

    [ResponseCache(NoStore=true, Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> Save(string documentType,[FromBody] SaveDocumentPrintTemplateRequest request)
    {
        if (!await access.HasAsync(User, InventoryPermissionCodes.ManageMaster)) return Forbid();
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var companyId=ObtenerEmpresaSegura();
        return companyId<=0 ? Unauthorized() : FromServiceResult(await templates.SaveAsync(companyId,documentType,request));
    }
}