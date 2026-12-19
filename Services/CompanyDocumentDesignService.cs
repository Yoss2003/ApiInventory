using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class CompanyDocumentDesignService(AppDbContext db) : ICompanyDocumentDesignService
{
    private const int MaxTemplateJsonLength = 100_000;
    private const int MaxDesignsPerCompany = 4;

    public async Task<ServiceResult> GetAllAsync(int companyId)
    {
        var rows = await db.CompanyDocumentDesigns.AsNoTracking()
            .Where(x => x.CompanyId == companyId)
             .OrderBy(x => x.CreatedAtUtc).ThenBy(x => x.Id).ToListAsync();
        return ServiceResult.Ok(rows.Select(ToResponse).ToList());
    }

    public async Task<ServiceResult> SaveAsync(int companyId, int designId, SaveCompanyDocumentDesignRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length is < 2 or > 80)
            return ServiceResult.BadRequest("El nombre debe tener entre 2 y 80 caracteres.");
        if (!ValidTemplate(request.InvoiceTemplateJson) || !ValidTemplate(request.ReceiptTemplateJson))
            return ServiceResult.BadRequest("Ambas variantes deben contener una plantilla A4 válida de hasta 100 KB.");

        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var entity = designId > 0
            ? await db.CompanyDocumentDesigns.FirstOrDefaultAsync(x => x.Id == designId && x.CompanyId == companyId)
            : null;
        if (designId > 0 && entity is null) return ServiceResult.NotFound("No se encontró el diseño de esta empresa.");
        var currentVersion = entity?.Version ?? 0;
        if (request.ExpectedVersion != currentVersion)
            return ServiceResult.Conflict("El diseño cambió en otra sesión. Recarga antes de guardar.");
        if (entity is null)
        {
            var count = await db.CompanyDocumentDesigns.CountAsync(x => x.CompanyId == companyId);
            if (count >= MaxDesignsPerCompany)
                return ServiceResult.Conflict("La empresa ya alcanzó el máximo de cuatro diseños.");
            entity = new CompanyDocumentDesign { CompanyId = companyId };
            db.CompanyDocumentDesigns.Add(entity);
        }
        entity.Name = request.Name.Trim();
        entity.InvoiceTemplateJson = request.InvoiceTemplateJson;
        entity.ReceiptTemplateJson = request.ReceiptTemplateJson;
        entity.Version = currentVersion + 1;
        entity.UpdatedAtUtc = DateTime.UtcNow;
        try
        {
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync();
            return ServiceResult.Conflict("No se pudo guardar el diseño por un cambio concurrente. Recarga e inténtalo nuevamente.");
        }
        return ServiceResult.Ok(ToResponse(entity));
    }

    public async Task<ServiceResult> DeleteAsync(int companyId, int designId)
    {
        var entity = await db.CompanyDocumentDesigns.FirstOrDefaultAsync(x => x.Id == designId && x.CompanyId == companyId);
        if (entity is null) return ServiceResult.NotFound("No se encontró el diseño de esta empresa.");
        db.CompanyDocumentDesigns.Remove(entity);
        await db.SaveChangesAsync();
        return ServiceResult.Ok();
    }

    public async Task<ServiceResult> SetActiveAsync(int companyId, int designId, string documentType)
    {
        if (documentType is not ("01" or "03"))
            return ServiceResult.BadRequest("El tipo debe ser 01 (factura) o 03 (boleta).");
        await using var transaction = await db.Database.BeginTransactionAsync();
        var rows = await db.CompanyDocumentDesigns.Where(x => x.CompanyId == companyId).ToListAsync();
        var selected = rows.FirstOrDefault(x => x.Id == designId);
        if (selected is null) return ServiceResult.NotFound("No se encontró el diseño de esta empresa.");
        foreach (var row in rows)
        {
            if (documentType == "01") row.IsActiveForInvoice = false;
            else row.IsActiveForReceipt = false;
            row.UpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync();
        if (documentType == "01") selected.IsActiveForInvoice = true;
        else selected.IsActiveForReceipt = true;
        selected.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return ServiceResult.Ok(ToResponse(selected));
    }

    private static bool ValidTemplate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxTemplateJsonLength) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("page", out var page) && page.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("elements", out var elements) && elements.ValueKind == JsonValueKind.Array &&
                elements.GetArrayLength() <= 100;
        }
        catch (JsonException) { return false; }
    }

    private static CompanyDocumentDesignResponse ToResponse(CompanyDocumentDesign x) =>
        new(x.Id, x.Name, x.InvoiceTemplateJson, x.ReceiptTemplateJson,
            x.IsActiveForInvoice, x.IsActiveForReceipt, x.Version, x.CreatedAtUtc, x.UpdatedAtUtc);
}