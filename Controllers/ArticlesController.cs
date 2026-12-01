using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services;
using InventoryAPI.Services.IServices;
using InventoryAPI.Services.ImportExport;
using InventoryAPI.Security;
using Microsoft.AspNetCore.Mvc;

namespace InventoryAPI.Controllers;

public sealed class ArticlesController(
    IArticleService articleService,
    IArticleExcelService articleExcelService,
    IArticleImportBatchService articleImportBatchService,
    IArticleImportCommitService articleImportCommitService,
    InventoryAccessPolicy accessPolicy) : BaseApiController
{
    [HttpGet]
    public async Task<IActionResult> GetArticles()
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        return Ok(await articleService.GetVisibleArticlesAsync(companyId, userId, EsDesarrollador));
    }

    [HttpGet("import-template/{inventoryId:int}")]
    public async Task<IActionResult> DownloadImportTemplate(
        int inventoryId,
        CancellationToken cancellationToken)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        var file = await articleExcelService.CreateImportTemplateAsync(
            inventoryId, companyId, userId, EsDesarrollador, cancellationToken);
        return file is null
            ? Forbid()
            : File(file.Content, ArticleExcelFile.ContentType, file.FileName);
    }

    [HttpGet("export/{inventoryId:int}")]
    public async Task<IActionResult> ExportArticles(
        int inventoryId,
        CancellationToken cancellationToken)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        var file = await articleExcelService.ExportArticlesAsync(
            inventoryId, companyId, userId, EsDesarrollador, cancellationToken);
        return file is null
            ? Forbid()
            : File(file.Content, ArticleExcelFile.ContentType, file.FileName);
    }

    [HttpPost("import-batches/{inventoryId:int}")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ArticleImportBatchService.MaximumRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = ArticleImportBatchService.MaximumRequestBytes)]
    public async Task<IActionResult> UploadImportBatch(
        int inventoryId,
        [FromForm] IFormFile? file,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        if (file is null || file.Length == 0)
            return BadRequest(new { code = "file_required", error = "Selecciona un archivo Excel." });
        if (file.Length > ArticleImportBatchService.MaximumUploadBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge,
                new { code = "file_too_large", error = "El archivo supera el límite permitido de 15 MB." });

        var canManageMasterCatalog = await accessPolicy.HasAsync(
            User, InventoryPermissionCodes.ManageMaster);

        try
        {
            await using var stream = file.OpenReadStream();
            var preview = await articleImportBatchService.UploadAndAnalyzeAsync(
                stream,
                file.FileName,
                inventoryId,
                companyId,
                userId,
                EsDesarrollador,
                canManageMasterCatalog,
                page,
                pageSize,
                cancellationToken);

            return preview is null ? Forbid() : Ok(preview);
        }
        catch (ArticleImportValidationException exception)
        {
            return BadRequest(new { code = exception.Code, error = exception.Message });
        }
    }

    [HttpGet("import-batches/{batchId:guid}")]
    public async Task<IActionResult> GetImportBatchPreview(
        Guid batchId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        try
        {
            var preview = await articleImportBatchService.GetPreviewAsync(
                batchId, companyId, userId, EsDesarrollador, page, pageSize, cancellationToken);
            return preview is null ? NotFound() : Ok(preview);
        }
        catch (ArticleImportValidationException exception) when (exception.Code == "batch_expired")
        {
            return StatusCode(StatusCodes.Status410Gone,
                new { code = exception.Code, error = exception.Message });
        }
    }

    [HttpPost("import-batches/{batchId:guid}/resolutions")]
    public async Task<IActionResult> SaveImportBatchResolutions(
        Guid batchId,
        [FromBody] SaveArticleImportResolutionsRequest request,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        var canManageMasterCatalog = await accessPolicy.HasAsync(
            User, InventoryPermissionCodes.ManageMaster);

        try
        {
            var preview = await articleImportBatchService.SaveResolutionsAsync(
                batchId,
                companyId,
                userId,
                EsDesarrollador,
                canManageMasterCatalog,
                request,
                page,
                pageSize,
                cancellationToken);
            return preview is null ? NotFound() : Ok(preview);
        }
        catch (ArticleImportValidationException exception) when (exception.Code == "batch_expired")
        {
            return StatusCode(StatusCodes.Status410Gone,
                new { code = exception.Code, error = exception.Message });
        }
        catch (ArticleImportValidationException exception)
        {
            return BadRequest(new { code = exception.Code, error = exception.Message });
        }
    }

    [HttpPost("import-batches/{batchId:guid}/commit")]
    public async Task<IActionResult> CommitImportBatch(
        Guid batchId,
        CancellationToken cancellationToken)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        var canManageMasterCatalog = await accessPolicy.HasAsync(
            User, InventoryPermissionCodes.ManageMaster);

        try
        {
            var result = await articleImportCommitService.CommitAsync(
                batchId,
                companyId,
                userId,
                EsDesarrollador,
                canManageMasterCatalog,
                cancellationToken);

            return result is null ? NotFound() : Ok(result);
        }
        catch (ArticleImportValidationException exception) when (exception.Code == "batch_expired")
        {
            return StatusCode(StatusCodes.Status410Gone,
                new { code = exception.Code, error = exception.Message });
        }
        catch (ArticleImportValidationException exception) when (
            exception.Code is "batch_not_pending" or "commit_conflict")
        {
            return Conflict(new { code = exception.Code, error = exception.Message });
        }
        catch (ArticleImportValidationException exception)
        {
            return BadRequest(new { code = exception.Code, error = exception.Message });
        }
    }

    [HttpDelete("import-batches/{batchId:guid}")]
    public async Task<IActionResult> CancelImportBatch(
        Guid batchId,
        CancellationToken cancellationToken)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();

        var cancelled = await articleImportBatchService.CancelAsync(
            batchId, companyId, userId, cancellationToken);
        return cancelled ? NoContent() : NotFound();
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetArticle(int id)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        var article = await articleService.GetVisibleArticleByIdAsync(id, companyId, userId, EsDesarrollador);
        return article is null ? NotFound() : Ok(article);
    }

    [HttpPost]
    public async Task<IActionResult> PostArticle([FromBody] ArticleWriteDto dto)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var article = ArticleWriteMapper.ToEntity(dto);
        var result = await articleService.CreateArticleAsync(article, companyId, userId, EsDesarrollador);
        if (result.Status == ServiceStatus.Created && result.Payload is Article created)
            return CreatedAtAction(nameof(GetArticle), new { id = created.Id }, created);

        return FromServiceResult(result);
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> PutArticle(int id, [FromBody] ArticleWriteDto dto)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var update = ArticleWriteMapper.ToEntity(dto, id);
        return FromServiceResult(await articleService.UpdateArticleAsync(id, update, companyId, userId, EsDesarrollador));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> DeleteArticle(int id)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        return FromServiceResult(await articleService.DeactivateArticleAsync(id, companyId, userId, EsDesarrollador));
    }

    [HttpGet("count/inventory/{inventoryId:int}")]
    public async Task<IActionResult> GetArticleCount(int inventoryId)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        return FromServiceResult(await articleService.GetInventoryStockCountAsync(inventoryId, companyId, userId, EsDesarrollador));
    }

    [HttpGet("barcode/{barcode}")]
    public async Task<IActionResult> GetArticleByBarcode(string barcode)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        var article = await articleService.GetVisibleArticleByBarcodeAsync(barcode, companyId, userId, EsDesarrollador);
        return article is null ? NotFound() : Ok(article);
    }

    [HttpPost("AddDetail")]
    public async Task<IActionResult> PostArticleDetail([FromBody] ArticleDetailWriteDto dto)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var detail = ArticleWriteMapper.ToDetailEntity(dto);
        return FromServiceResult(await articleService.AddDetailAuthorizedAsync(detail, companyId, userId, EsDesarrollador));
    }

    [HttpPut("UpdateDetail/{id:int}")]
    public async Task<IActionResult> UpdateDetail(int id, [FromBody] ArticleDetailWriteDto dto)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var detail = ArticleWriteMapper.ToDetailEntity(dto, id);
        return FromServiceResult(await articleService.UpdateDetailAuthorizedAsync(id, detail, companyId, userId, EsDesarrollador));
    }

    [HttpDelete("DeleteDetail/{id:int}")]
    public async Task<IActionResult> DeleteDetail(int id)
    {
        if (!TryObtenerAmbito(out var companyId, out var userId)) return Unauthorized();
        return FromServiceResult(await articleService.DeleteDetailAuthorizedAsync(id, companyId, userId, EsDesarrollador));
    }
}