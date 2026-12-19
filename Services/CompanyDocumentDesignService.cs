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
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("page", out var page) || page.ValueKind != JsonValueKind.Object ||
                !page.TryGetProperty("width", out var pageWidth) || !pageWidth.TryGetInt32(out var width) || width != 794 ||
                !page.TryGetProperty("height", out var pageHeight) || !pageHeight.TryGetInt32(out var height) || height != 1123 ||
                !root.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array ||
                elements.GetArrayLength() is < 3 or > 100) return false;
            if (page.TryGetProperty("margins", out var margins))
            {
                if (margins.ValueKind != JsonValueKind.Object) return false;
                double Margin(string key) => margins.TryGetProperty(key, out var value) && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : double.NaN;
                var top=Margin("top");var right=Margin("right");var bottom=Margin("bottom");var left=Margin("left");
                if (top<0||right<0||bottom<0||left<0||top>300||right>300||bottom>300||left>300||left+right>=794||top+bottom>=1123) return false;
            }

            var rows = elements.EnumerateArray().ToArray();
            var allowedTypes = new HashSet<string>(StringComparer.Ordinal) { "text", "field", "image", "table", "grid", "container", "line", "qr" };
            foreach (var item in rows)
            {
                if (!item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                    !allowedTypes.Contains(type.GetString() ?? string.Empty)) return false;
                if (!Number(item, "x", out var x) || !Number(item, "y", out var y) ||
                    !Number(item, "width", out var w) || !Number(item, "height", out var h) ||
                    x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > 794 || y + h > 1123) return false;
                if (type.GetString() == "grid" && !ValidGrid(item)) return false;
                if (type.GetString() == "container" && !ValidContainer(item, w, h)) return false;
            }
            var types = rows.Select(x => x.GetProperty("type").GetString()).ToHashSet(StringComparer.Ordinal);
            var requiredFields = new HashSet<string>(StringComparer.Ordinal)
                { "issuerName", "issuerRuc", "documentNumber", "issueDate", "total" };
            var fields = rows.Where(x => x.GetProperty("type").GetString() == "field" &&
                    x.TryGetProperty("field", out var field) && field.ValueKind == JsonValueKind.String)
                .Select(x => x.GetProperty("field").GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal);
            return types.Contains("table") && types.Contains("qr") && requiredFields.IsSubsetOf(fields);

            static bool ValidGrid(JsonElement element)
            {
                if (!element.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array ||
                    cells.GetArrayLength() is < 1 or > 30) return false;
                var columnCount = -1;
                foreach (var row in cells.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() is < 1 or > 20) return false;
                    if (columnCount < 0) columnCount = row.GetArrayLength();
                    if (row.GetArrayLength() != columnCount) return false;
                    foreach (var cell in row.EnumerateArray())
                        if (cell.ValueKind != JsonValueKind.String || (cell.GetString()?.Length ?? 0) > 500) return false;
                }
                return true;
            }
            static bool ValidContainer(JsonElement element, double width, double height)
            {
                if (!element.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array ||
                    children.GetArrayLength() > 50) return false;
                foreach (var child in children.EnumerateArray())
                {
                    if (child.ValueKind != JsonValueKind.Object) return false;
                    if (!child.TryGetProperty("type", out var childType) || childType.ValueKind != JsonValueKind.String ||
                        childType.GetString() is not ("text" or "field" or "image" or "line")) return false;
                    if (!Number(child, "x", out var x) || !Number(child, "y", out var y) ||
                        !Number(child, "width", out var w) || !Number(child, "height", out var h) ||
                        x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > width || y + h > height) return false;
                    if (child.TryGetProperty("text", out var text) && (text.ValueKind != JsonValueKind.String || (text.GetString()?.Length ?? 0) > 500)) return false;
                    if (child.TryGetProperty("imageUrl", out var imageUrl))
                    {
                        if (imageUrl.ValueKind != JsonValueKind.String || imageUrl.GetString()!.Length > 2048) return false;
                        var value = imageUrl.GetString()!;
                        var safeRelative = value.StartsWith("/", StringComparison.Ordinal) && !value.StartsWith("//", StringComparison.Ordinal);
                        var safeHttps = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
                        if (!safeRelative && !safeHttps) return false;
                    }
                    if (child.TryGetProperty("field", out var childField) && (childField.ValueKind != JsonValueKind.String || !new HashSet<string>(StringComparer.Ordinal) { "issuerName","issuerRuc","issuerAddress","customerName","customerDocument","documentNumber","issueDate","currency","subtotal","tax","total","amountInWords" }.Contains(childField.GetString() ?? string.Empty))) return false;
                }
                return true;
            }
            static bool Number(JsonElement element, string name, out double value)
            {
                value = 0;
                return element.TryGetProperty(name, out var property) &&
                    property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out value) &&
                    double.IsFinite(value);
            }
        }
        catch (JsonException) { return false; }
    }

    private static CompanyDocumentDesignResponse ToResponse(CompanyDocumentDesign x) =>
        new(x.Id, x.Name, x.InvoiceTemplateJson, x.ReceiptTemplateJson,
            x.IsActiveForInvoice, x.IsActiveForReceipt, x.Version, x.CreatedAtUtc, x.UpdatedAtUtc);
}