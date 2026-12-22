using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.DTO;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;
namespace InventoryAPI.Services;
public sealed class DocumentPrintTemplateService(AppDbContext db) : IDocumentPrintTemplateService
{
    private const int MaxJsonLength = 100_000;
    public async Task<ServiceResult> GetAsync(int companyId, string documentType)
    {
        if (!Supported(documentType)) return ServiceResult.BadRequest("El tipo debe ser 01 (factura) o 03 (boleta).");
        var entity = await db.DocumentPrintTemplates.AsNoTracking().FirstOrDefaultAsync(x => x.CompanyId == companyId && x.DocumentType == documentType);
        return ServiceResult.Ok(entity is null
            ? new DocumentPrintTemplateResponse(documentType, GetDefaultTemplateJson(documentType), 0, DateTime.MinValue)
            : new DocumentPrintTemplateResponse(entity.DocumentType, entity.TemplateJson, entity.Version, entity.UpdatedAtUtc));
    }
    public async Task<ServiceResult> SaveAsync(int companyId, string documentType, SaveDocumentPrintTemplateRequest request)
    {
        if (!Supported(documentType)) return ServiceResult.BadRequest("El tipo debe ser 01 (factura) o 03 (boleta).");
        if (string.IsNullOrWhiteSpace(request.TemplateJson) || request.TemplateJson.Length > MaxJsonLength)
            return ServiceResult.BadRequest("La plantilla está vacía o supera el máximo de 100 KB.");
        if (!Validate(request.TemplateJson, out var error)) return ServiceResult.BadRequest(error);
        var entity = await db.DocumentPrintTemplates.FirstOrDefaultAsync(x => x.CompanyId == companyId && x.DocumentType == documentType);
        var version = entity?.Version ?? 0;
        if (request.ExpectedVersion != version)
            return ServiceResult.Conflict("La plantilla cambió en otra sesión. Recarga antes de guardar.");
        if (entity is null) { entity = new DocumentPrintTemplate { CompanyId = companyId, DocumentType = documentType }; db.DocumentPrintTemplates.Add(entity); }
        entity.TemplateJson = request.TemplateJson;
        entity.Version = version + 1;
        entity.UpdatedAtUtc = DateTime.UtcNow;
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { return ServiceResult.Conflict("La plantilla fue modificada en otra sesión. Recarga antes de guardar."); }
        catch (DbUpdateException) { return ServiceResult.Conflict("La plantilla fue creada o modificada simultáneamente. Recarga antes de guardar."); }
        return ServiceResult.Ok(new DocumentPrintTemplateResponse(entity.DocumentType, entity.TemplateJson, entity.Version, entity.UpdatedAtUtc));
    }

    public async Task<ServiceResult> GetDocumentDataAsync(int companyId, int documentId)
    {
        var document = await db.SunatElectronicDocuments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == documentId && x.CompanyId == companyId && x.Status == SunatCpeStatuses.Accepted);
        if (document is null) return ServiceResult.NotFound("No se encontró un comprobante aceptado para imprimir.");
        try
        {
            using var snapshot = JsonDocument.Parse(document.SnapshotJson);
            var root = snapshot.RootElement;
            var issuer = root.GetProperty("issuer");
            var buyer = root.GetProperty("buyer");
            string ReadString(JsonElement e, string key) => e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
            decimal ReadDecimal(JsonElement e, string key) => e.TryGetProperty(key, out var value) && value.TryGetDecimal(out var number) ? number : 0m;
            var items = new List<DocumentPrintItem>();
            if (root.TryGetProperty("items", out var rows) && rows.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rows.EnumerateArray())
                    items.Add(new DocumentPrintItem(ReadString(row,"description"),ReadString(row,"code"),ReadString(row,"unit"),
                        ReadDecimal(row,"quantity"),ReadDecimal(row,"unitPriceBeforeTax"),ReadDecimal(row,"taxableBase"),
                        ReadDecimal(row,"igvAmount"),ReadDecimal(row,"total")));
            }
            var ruc = ReadString(issuer,"ruc");
            var buyerDoc = ReadString(buyer,"documentNumber");
            var address = ReadString(issuer,"address");
            if (string.IsNullOrWhiteSpace(address)) address = string.Empty;
            var templateJson = ReadString(root, "printTemplateJson");
            var templateVersion = root.TryGetProperty("printTemplateVersion", out var savedVersion) && savedVersion.TryGetInt32(out var parsedVersion)
                ? parsedVersion : 0;
            if (string.IsNullOrWhiteSpace(templateJson))
                templateJson = GetDefaultTemplateJson(document.DocumentType);
            var data = new DocumentPrintDataResponse(document.DocumentType,
                $"{document.Series}-{document.Number:D8}", ReadString(root,"issueDate"), ReadString(root,"currency"),
                ReadString(issuer,"businessName"), ruc, address, ReadString(buyer,"name"), buyerDoc,
                ReadDecimal(root,"taxableBase"), ReadDecimal(root,"igvAmount"), ReadDecimal(root,"total"),
                AmountInWords(ReadDecimal(root,"total"), ReadString(root,"currency")), items, templateJson, templateVersion,
                string.Join("|", new[] { ruc, document.DocumentType, document.Series, document.Number.ToString("D8", System.Globalization.CultureInfo.InvariantCulture),
                    ReadDecimal(root,"igvAmount").ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                    ReadDecimal(root,"total").ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                    ReadString(root,"issueDate"), ReadString(buyer,"documentType"), buyerDoc }));
            return ServiceResult.Ok(data);
        }
        catch (JsonException) { return ServiceResult.Conflict("La instantánea del comprobante no se puede interpretar; requiere revisión técnica."); }
        catch (KeyNotFoundException) { return ServiceResult.Conflict("La instantánea no contiene los datos mínimos para representar el comprobante."); }
    }


    private static string AmountInWords(decimal amount, string currency)
    {
        var rounded = decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
        var whole = (long)decimal.Truncate(Math.Abs(rounded));
        var cents = (int)((Math.Abs(rounded) - whole) * 100m);
        var currencyName = currency switch { "PEN" => "SOLES", "USD" => "DÓLARES", "EUR" => "EUROS", _ => currency };
        var sign = rounded < 0 ? "MENOS " : string.Empty;
        var words = NumberToSpanishWords(whole);
        if (words == "UNO") words = "UN";
        else if (words.EndsWith("VEINTIUNO", StringComparison.Ordinal)) words = words[..^9] + "VEINTIÚN";
        else if (words.EndsWith(" Y UNO", StringComparison.Ordinal)) words = words[..^6] + " Y UN";
        if (whole == 1) currencyName = currency switch { "PEN" => "SOL", "USD" => "DÓLAR", "EUR" => "EURO", _ => currency };
        return $"{sign}{words} CON {cents:00}/100 {currencyName}";
    }

    private static string NumberToSpanishWords(long number)
    {
        string[] units = { "CERO","UNO","DOS","TRES","CUATRO","CINCO","SEIS","SIETE","OCHO","NUEVE","DIEZ","ONCE","DOCE","TRECE","CATORCE","QUINCE","DIECISÉIS","DIECISIETE","DIECIOCHO","DIECINUEVE","VEINTE","VEINTIUNO","VEINTIDÓS","VEINTITRÉS","VEINTICUATRO","VEINTICINCO","VEINTISÉIS","VEINTISIETE","VEINTIOCHO","VEINTINUEVE" };
        string[] tens = { "", "", "", "TREINTA","CUARENTA","CINCUENTA","SESENTA","SETENTA","OCHENTA","NOVENTA" };
        string[] hundreds = { "", "CIENTO", "DOSCIENTOS", "TRESCIENTOS", "CUATROCIENTOS", "QUINIENTOS", "SEISCIENTOS", "SETECIENTOS", "OCHOCIENTOS", "NOVECIENTOS" };
        if (number < 0) return "MENOS " + NumberToSpanishWords(Math.Abs(number));
        if (number < 30) return units[(int)number];
        if (number < 100) return tens[(int)(number / 10)] + (number % 10 == 0 ? "" : " Y " + units[(int)(number % 10)]);
        if (number == 100) return "CIEN";
        if (number < 1000) return hundreds[(int)(number / 100)] + (number % 100 == 0 ? "" : " " + NumberToSpanishWords(number % 100));
        if (number < 1_000_000)
        {
            var thousands = number / 1000;
            return (thousands == 1 ? "MIL" : NumberToSpanishWords(thousands) + " MIL") +
                (number % 1000 == 0 ? "" : " " + NumberToSpanishWords(number % 1000));
        }
        if (number < 1_000_000_000)
        {
            var millions = number / 1_000_000;
            return (millions == 1 ? "UN MILLÓN" : NumberToSpanishWords(millions) + " MILLONES") +
                (number % 1_000_000 == 0 ? "" : " " + NumberToSpanishWords(number % 1_000_000));
        }
        return NumberToSpanishWords(number / 1_000_000_000) + " MIL MILLONES" +
            (number % 1_000_000_000 == 0 ? "" : " " + NumberToSpanishWords(number % 1_000_000_000));
    }

    private static bool Supported(string type) => type is "01" or "03";
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    { "issuerName","issuerRuc","issuerAddress","customerName","customerDocument","documentNumber","issueDate","currency","subtotal","tax","total","amountInWords" };
    private static bool Validate(string json, out string error)
    {
        error = "La estructura de la plantilla no es válida.";
        try {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("page", out var page) || page.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array) return false;
            double Number(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : double.NaN;
            var pw=Number(page,"width"); var ph=Number(page,"height");
            if (pw is < 100 or > 2000 || ph is < 100 or > 3000 || elements.GetArrayLength()>100) return false;
            if (page.TryGetProperty("margins", out var margins))
            {
                double Margin(string key) => margins.TryGetProperty(key, out var value) && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : double.NaN;
                var top=Margin("top");var right=Margin("right");var bottom=Margin("bottom");var left=Margin("left");
                if (top<0||right<0||bottom<0||left<0||top>300||right>300||bottom>300||left>300||left+right>=pw||top+bottom>=ph) return false;
            }
            var types = new HashSet<string> { "text","field","image","table","grid","container","line","qr" };
            var requiredFields = new HashSet<string>(StringComparer.Ordinal) { "issuerName", "issuerRuc", "documentNumber", "issueDate", "total" };
            var foundFields = new HashSet<string>(StringComparer.Ordinal);
            var hasQr = false;
            var hasTable = false;
            foreach (var el in elements.EnumerateArray()) {
                if (!el.TryGetProperty("id",out var id) || id.ValueKind!=JsonValueKind.String ||
                    !el.TryGetProperty("type",out var type) || type.ValueKind!=JsonValueKind.String || !types.Contains(type.GetString()!)) return false;
                var x=Number(el,"x"); var y=Number(el,"y"); var w=Number(el,"width"); var h=Number(el,"height");
                if (x<0 || y<0 || w<=0 || h<=0 || x+w>pw+1 || y+h>ph+1) return false;
                if (type.GetString() == "grid" && !ValidGrid(el)) return false;
                if (type.GetString() == "container" && !ValidContainer(el, w, h)) return false;
                if (type.GetString() == "qr") { hasQr = true; if (w > 227 || h > 227) return false; }
                if (type.GetString() == "table") hasTable = true;
                if (el.TryGetProperty("field",out var field) && (field.ValueKind!=JsonValueKind.String || !Fields.Contains(field.GetString()!))) return false;
                if (type.GetString() == "field" && el.TryGetProperty("field", out var dynamicField) && dynamicField.ValueKind == JsonValueKind.String) foundFields.Add(dynamicField.GetString()!);
                if (el.TryGetProperty("text",out var text) && text.ValueKind==JsonValueKind.String && text.GetString()!.Length>500) return false;
                if (el.TryGetProperty("label", out var label) && (label.ValueKind != JsonValueKind.String || label.GetString()!.Length > 120)) return false;
                if (el.TryGetProperty("imageUrl", out var imageUrl))
                {
                    if (imageUrl.ValueKind != JsonValueKind.String || imageUrl.GetString()!.Length > 2048) return false;
                    var value = imageUrl.GetString()!;
                    var safeRelative = value.StartsWith("/", StringComparison.Ordinal) && !value.StartsWith("//", StringComparison.Ordinal);
                    var safeHttps = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
                    if (!safeRelative && !safeHttps) return false;
                }
            }
            static bool ValidGrid(JsonElement element)
            {
                if (!element.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array || cells.GetArrayLength() is < 1 or > 30) return false;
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
            bool ValidContainer(JsonElement element, double width, double height)
            {
                if (!element.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array || children.GetArrayLength() > 50) return false;
                foreach (var child in children.EnumerateArray())
                {
                    if (!child.TryGetProperty("type", out var childType) || childType.ValueKind != JsonValueKind.String || childType.GetString() is not ("text" or "field" or "image" or "line")) return false;
                    var x=Number(child,"x");var y=Number(child,"y");var w=Number(child,"width");var h=Number(child,"height");
                    if(x<0||y<0||w<=0||h<=0||x+w>width||y+h>height)return false;
                    if(child.TryGetProperty("text",out var childText)&&(childText.ValueKind!=JsonValueKind.String||(childText.GetString()?.Length??0)>500))return false;
                    if(child.TryGetProperty("field",out var childField)&&(childField.ValueKind!=JsonValueKind.String||!Fields.Contains(childField.GetString()!)))return false;
                    if(child.TryGetProperty("imageUrl",out var childImageUrl))
                    {
                        if(childImageUrl.ValueKind!=JsonValueKind.String||childImageUrl.GetString()!.Length>2048)return false;
                        var value=childImageUrl.GetString()!;
                        var safeRelative=value.StartsWith("/",StringComparison.Ordinal)&&!value.StartsWith("//",StringComparison.Ordinal);
                        var safeHttps=Uri.TryCreate(value,UriKind.Absolute,out var uri)&&uri.Scheme==Uri.UriSchemeHttps;
                        if(!safeRelative&&!safeHttps)return false;
                    }
                }
                return true;
            }
            if (!hasQr || !hasTable || !requiredFields.IsSubsetOf(foundFields))
            { error = "La plantilla debe conservar el QR, la tabla de productos y los campos tributarios obligatorios."; return false; }
            error=string.Empty; return true;
        } catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }
    public static string GetDefaultTemplateJson(string type)
    {
        var title = type=="01" ? "FACTURA ELECTRÓNICA" : "BOLETA DE VENTA ELECTRÓNICA";
        var template = new {
            page = new { width=794, height=1123, unit="px", format="A4" },
            elements = new object[] {
                new { id="issuer", type="field", x=40, y=38, width=360, height=30, field="issuerName", fontSize=18, bold=true, align="left" },
                new { id="title", type="text", x=420, y=38, width=334, height=34, text=title, fontSize=18, bold=true, align="right" },
                new { id="address", type="field", x=40, y=78, width=360, height=42, field="issuerAddress", fontSize=11, bold=false, align="left" },
                new { id="ruc", type="field", x=420, y=82, width=334, height=24, field="issuerRuc", label="RUC:", fontSize=13, bold=true, align="right" },
                new { id="number", type="field", x=420, y=116, width=334, height=28, field="documentNumber", fontSize=16, bold=true, align="right" },
                new { id="customer", type="field", x=40, y=190, width=500, height=26, field="customerName", label="Cliente:", fontSize=13, bold=true, align="left" },
                new { id="customerDoc", type="field", x=40, y=222, width=500, height=24, field="customerDocument", label="Documento:", fontSize=11, bold=false, align="left" },
                new { id="date", type="field", x=560, y=190, width=194, height=24, field="issueDate", label="Fecha:", fontSize=11, bold=false, align="right" },
                new { id="currency", type="field", x=560, y=222, width=194, height=24, field="currency", label="Moneda:", fontSize=11, bold=false, align="right" },
                new { id="table", type="table", x=40, y=285, width=714, height=470, text="Detalle de productos", fontSize=11, bold=false, align="left" },
                new { id="amountWords", type="field", x=40, y=800, width=420, height=56, field="amountInWords", fontSize=10, bold=false, align="left" },
                new { id="subtotal", type="field", x=500, y=800, width=254, height=24, field="subtotal", label="Subtotal:", fontSize=12, bold=false, align="right" },
                new { id="tax", type="field", x=500, y=830, width=254, height=24, field="tax", label="IGV:", fontSize=12, bold=false, align="right" },
                new { id="total", type="field", x=500, y=870, width=254, height=32, field="total", label="TOTAL:", fontSize=17, bold=true, align="right" },
                new { id="qr", type="qr", x=40, y=930, width=150, height=150, fontSize=10, bold=false, align="left" },
                new { id="printedLegend", type="text", x=210, y=1050, width=544, height=24, text=type=="01" ? "Representación impresa de la factura electrónica" : "Representación impresa de la boleta de venta electrónica", fontSize=10, bold=false, align="right" }
            }
        };
        return JsonSerializer.Serialize(template, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
}