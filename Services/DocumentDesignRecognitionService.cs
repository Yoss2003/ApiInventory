using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InventoryAPI.Services.IServices;

namespace InventoryAPI.Services;

public sealed class DocumentDesignRecognitionService(
    IHttpClientFactory clients,
    IConfiguration configuration,
    ILogger<DocumentDesignRecognitionService> logger) : IDocumentDesignRecognitionService
{
    private const int MaxImageBytes = 10 * 1024 * 1024;
    private static readonly HashSet<string> SupportedTypes = new(StringComparer.OrdinalIgnoreCase)
        { "image/jpeg", "image/png", "image/webp" };

    public async Task<ServiceResult> AnalyzeAsync(
        int companyId, string documentType, string contentType, byte[] imageBytes, CancellationToken cancellationToken)
    {
        if (companyId <= 0) return ServiceResult.BadRequest("No se pudo determinar la empresa.");
        if (documentType is not ("01" or "03")) return ServiceResult.BadRequest("El tipo debe ser 01 (factura) o 03 (boleta).");
        if (!SupportedTypes.Contains(contentType)) return ServiceResult.BadRequest("Sube una imagen JPG, PNG o WEBP.");
        if (imageBytes.Length is 0 or > MaxImageBytes) return ServiceResult.BadRequest("La imagen debe pesar como máximo 10 MB.");

        var apiKey = configuration["Gemini:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            return ServiceResult.ServiceUnavailable("El reconocimiento visual no está configurado. Falta Gemini:ApiKey en el entorno de la API.");

        var model = configuration["Gemini:Model"];
        if (string.IsNullOrWhiteSpace(model)) model = "gemini-3.1-flash-lite";

        var prompt = """
            Eres un motor de reconstrucción de plantillas A4 para OmniStock. Analiza la imagen completa y reproduce
            su distribución visual con precisión: márgenes, bloques, alineaciones, tamaños relativos, tabla, totales y pie.
            El documento es __DOCUMENT_TYPE__.
            Devuelve exclusivamente JSON válido, sin Markdown ni explicaciones, con esta estructura:
            {"page":{"width":794,"height":1123,"unit":"px","format":"A4","margins":{"top":24,"right":24,"bottom":24,"left":24}},"elements":[
              {"id":"unique-id","type":"text|field|image|table|grid|container|line|qr","x":0,"y":0,"width":100,"height":30,
               "text":"solo texto fijo que realmente aparezca impreso","label":"etiqueta opcional","field":"issuerName|issuerRuc|issuerAddress|customerName|customerDocument|documentNumber|issueDate|currency|subtotal|tax|total|amountInWords",
               "fontSize":12,"fontFamily":"Arial, sans-serif","bold":false,"italic":false,
               "align":"left|center|right","color":"#202938","background":"transparent","cells":[["","",""]],"children":[],"borderRadius":8,"borderColor":"#cbd5e1","borderWidth":1,"confidence":"high|medium|low"}
            ]}
            REGLAS OBLIGATORIAS:
            - La página siempre mide exactamente 794x1123 px (A4).
            - Cada elemento debe tener id, type, x, y, width y height numéricos; ningún elemento puede salir de la página.
            - Usa field para TODOS los datos variables. Nunca copies nombres, RUC/NIF, direcciones, fechas, números, importes,
              monedas, datos de clientes ni productos de la fotografía como valores de ejemplo. Nunca inventes datos.
            - Para type=field, field debe ser exactamente uno de los identificadores permitidos en el esquema.
              No agrupes varios datos en un solo field. Por ejemplo, razón social, identificación y dirección son campos separados.
            - Incluye exactamente al menos estos campos dinámicos separados: issuerName, issuerRuc, documentNumber,
              issueDate y total. Añade issuerAddress, customerName, customerDocument, subtotal, tax y amountInWords
              cuando correspondan a la distribución observada.
            - Usa grid para tablas de diseño vacías que deban editarse celda por celda; incluye cells como matriz rectangular de cadenas vacías.
            - Usa container para agrupar bloques visuales relacionados; children debe contener elementos text, field, image o line con coordenadas locales dentro del contenedor.
            - Incluye al menos un elemento table y uno qr, colocados donde corresponden visualmente. Incluye image solo
              si se observa un logotipo y line solo si hay separadores.
            - Para la tabla, usa tableColumns cuando sea posible: description, code, quantity, unit, unitPrice, taxableBase, tax, total.
            - Asigna confidence por elemento: high si la geometría es clara, medium si hay ambigüedad y low si la estimación es débil. No ocultes incertidumbre.
            - No dupliques elementos ni superpongas deliberadamente bloques. Mantén espacios entre secciones.
            - Máximo 80 elementos. Si algún dato no es legible, conserva el campo dinámico correspondiente; no rechaces la imagen.
            - Si la imagen no muestra una sección, usa una composición limpia y razonable sin inventar textos.
            """;
        prompt = prompt.Replace("__DOCUMENT_TYPE__", documentType == "01" ? "FACTURA" : "BOLETA", StringComparison.Ordinal);

        var payload = new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = prompt },
                        new
                        {
                            inlineData = new
                            {
                                mimeType = contentType,
                                data = Convert.ToBase64String(imageBytes)
                            }
                        }
                    }
                }
            },
            generationConfig = new
            {
                temperature = 0.1,
                maxOutputTokens = 8000,
                responseMimeType = "application/json"
            }
        };

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent");
            request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await clients.CreateClient("DocumentDesignVision")
                .SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var providerStatus = ReadProviderStatus(responseBody);
                logger.LogWarning(
                    "Gemini document recognition failed with HTTP {StatusCode} and provider status {ProviderStatus}.",
                    (int)response.StatusCode,
                    providerStatus ?? "unspecified");

                return response.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests =>
                        ServiceResult.TooManyRequests("Se alcanzó el límite gratuito de Gemini. Inténtalo más tarde o revisa la cuota del modelo en Google AI Studio."),
                    HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized =>
                        ServiceResult.ServiceUnavailable("Gemini rechazó la autenticación o el acceso al modelo. Revisa la API Key y los permisos del proyecto en Google AI Studio."),
                    HttpStatusCode.BadRequest =>
                        ServiceResult.BadGateway("Gemini no pudo procesar la imagen o la solicitud. Verifica el formato y vuelve a intentarlo."),
                    _ when (int)response.StatusCode >= 500 =>
                        ServiceResult.BadGateway("Gemini presenta una interrupción temporal. Inténtalo nuevamente más tarde."),
                    _ => ServiceResult.BadGateway("Gemini no pudo procesar la imagen.")
                };
            }

            using var envelope = JsonDocument.Parse(responseBody);
            if (!envelope.RootElement.TryGetProperty("candidates", out var candidates) ||
                candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0)
                return ServiceResult.BadGateway("Gemini no devolvió una composición. Prueba con una imagen más nítida.");

            var parts = candidates[0].GetProperty("content").GetProperty("parts");
            var content = string.Join(
                "",
                parts.EnumerateArray()
                    .Where(part => part.TryGetProperty("text", out _))
                    .Select(part => part.GetProperty("text").GetString()));

            if (string.IsNullOrWhiteSpace(content))
                return ServiceResult.BadGateway("Gemini no devolvió una composición. Comprueba que la imagen muestre el documento completo.");

            var normalized = NormalizeTemplate(content);
            if (normalized is null || !ValidTemplate(normalized))
                return ServiceResult.BadGateway("No se pudo construir una plantilla válida a partir de la imagen. Usa una fotografía completa, enfocada, bien iluminada y tomada de frente.");

            return ServiceResult.Ok(new { templateJson = normalized });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ServiceResult.GatewayTimeout("El reconocimiento visual superó el tiempo permitido.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "No fue posible conectar con Gemini para el reconocimiento del diseño.");
            return ServiceResult.BadGateway("No fue posible conectar con Gemini. Inténtalo nuevamente.");
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Gemini devolvió una respuesta JSON que no se pudo interpretar.");
            return ServiceResult.BadGateway("La respuesta del reconocimiento visual no contiene un diseño válido.");
        }
        catch (KeyNotFoundException ex)
        {
            logger.LogWarning(ex, "La respuesta de Gemini no contiene la composición esperada.");
            return ServiceResult.BadGateway("La respuesta del reconocimiento visual no contiene la composición esperada.");
        }
    }

    private static string? ReadProviderStatus(string responseBody)
    {
        try
        {
            using var parsed = JsonDocument.Parse(responseBody);
            return parsed.RootElement.TryGetProperty("error", out var error) &&
                   error.TryGetProperty("status", out var status)
                ? status.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? NormalizeTemplate(string json)
    {
        try
        {
            if (json.Length > 100_000) return null;
            var root = JsonNode.Parse(json) as JsonObject;
            if (root is null) return null;
            var detectedMargins = root["page"]?["margins"] as JsonObject;
            var marginTop = Math.Clamp(ReadNumber(detectedMargins?["top"], 24), 0, 300);
            var marginRight = Math.Clamp(ReadNumber(detectedMargins?["right"], 24), 0, 300);
            var marginBottom = Math.Clamp(ReadNumber(detectedMargins?["bottom"], 24), 0, 300);
            var marginLeft = Math.Clamp(ReadNumber(detectedMargins?["left"], 24), 0, 300);
            if (marginLeft + marginRight >= 794 || marginTop + marginBottom >= 1123)
                marginTop = marginRight = marginBottom = marginLeft = 24;
            root["page"] = new JsonObject
            {
                ["width"] = 794, ["height"] = 1123, ["unit"] = "px", ["format"] = "A4",
                ["margins"] = new JsonObject { ["top"] = marginTop, ["right"] = marginRight, ["bottom"] = marginBottom, ["left"] = marginLeft }
            };
            var source = root["elements"] as JsonArray;
            if (source is null) return null;
            var elements = new JsonArray();
            var allowedTypes = new HashSet<string>(StringComparer.Ordinal) { "text", "field", "image", "table", "grid", "container", "line", "qr" };
            var allowedFields = new HashSet<string>(StringComparer.Ordinal)
            {
                "issuerName", "issuerRuc", "issuerAddress", "customerName", "customerDocument",
                "documentNumber", "issueDate", "currency", "subtotal", "tax", "total", "amountInWords"
            };
            foreach (var node in source)
            {
                if (node is not JsonObject item || elements.Count >= 70) continue;
                var type = item["type"]?.GetValue<string>();
                if (type is null || !allowedTypes.Contains(type)) continue;
                if (type == "grid")
                {
                    if (item["cells"] is not JsonArray cells || cells.Count == 0)
                        item["cells"] = new JsonArray(new JsonArray("", "", ""), new JsonArray("", "", ""), new JsonArray("", "", ""));
                    else
                    {
                        var safeRows = new JsonArray();
                        foreach (var rowNode in cells.Take(30))
                        {
                            if (rowNode is not JsonArray row) continue;
                            var safeRow = new JsonArray();
                            foreach (var cell in row.Take(20)) safeRow.Add((cell?.GetValue<string>() ?? string.Empty)[..Math.Min(500, (cell?.GetValue<string>() ?? string.Empty).Length)]);
                            if (safeRow.Count > 0) safeRows.Add(safeRow);
                        }
                        if (safeRows.Count == 0) safeRows.Add(new JsonArray("", "", ""));
                        item["cells"] = safeRows;
                    }
                }
                var confidence = item["confidence"]?.GetValue<string>();
                if (confidence is not ("high" or "medium" or "low")) item.Remove("confidence");
                if (type == "field")
                {
                    var field = item["field"]?.GetValue<string>();
                    if (field is null || !allowedFields.Contains(field)) continue;
                    // Dynamic fields must not retain invented/example values from the reference image.
                    item.Remove("text");
                }
                var x = ReadNumber(item["x"], 24);
                var y = ReadNumber(item["y"], 24);
                var width = ReadNumber(item["width"], type == "qr" ? 100 : 180);
                var height = ReadNumber(item["height"], type == "qr" ? 100 : type == "line" ? 2 : 28);
                width = Math.Clamp(width, 2, 794);
                height = Math.Clamp(height, 2, 1123);
                x = Math.Clamp(x, 0, 794 - width);
                y = Math.Clamp(y, 0, 1123 - height);
                item["x"] = x;
                item["y"] = y;
                item["width"] = width;
                item["height"] = height;
                if (type == "container")
                {
                    if (item["children"] is not JsonArray children) item["children"] = new JsonArray();
                    else
                    {
                        var safeChildren = new JsonArray();
                        foreach (var childNode in children.Take(50))
                        {
                            if (childNode is not JsonObject child) continue;
                            var childType = child["type"]?.GetValue<string>();
                            if (childType is not ("text" or "field" or "image" or "line")) continue;
                            if (childType == "field") { var childField=child["field"]?.GetValue<string>(); if(childField is null || !allowedFields.Contains(childField)) continue; child.Remove("text"); }
                            if (childType == "image") { var imageUrl=child["imageUrl"]?.GetValue<string>(); if(string.IsNullOrWhiteSpace(imageUrl) || imageUrl.Length>2048 || (!imageUrl.StartsWith("/",StringComparison.Ordinal) && (!Uri.TryCreate(imageUrl,UriKind.Absolute,out var imageUri) || imageUri.Scheme!=Uri.UriSchemeHttps))) continue; }
                            if (childType == "line" && child["lineStyle"] is null) child["lineStyle"]="solid";
                            var childWidth=Math.Clamp(ReadNumber(child["width"],Math.Max(40,width-24)),2,Math.Max(2,width-24));
                            var childHeight=Math.Clamp(ReadNumber(child["height"],24),2,Math.Max(2,height-24));
                            child["x"]=Math.Clamp(ReadNumber(child["x"],12),0,Math.Max(0,width-childWidth));
                            child["y"]=Math.Clamp(ReadNumber(child["y"],12),0,Math.Max(0,height-childHeight));
                            child["width"]=childWidth; child["height"]=childHeight;
                            safeChildren.Add(child.DeepClone());
                        }
                        item["children"]=safeChildren;
                    }
                    item["borderRadius"]=Math.Clamp(ReadNumber(item["borderRadius"],8),0,48);
                    item["padding"]=Math.Clamp(ReadNumber(item["padding"],12),0,40);
                }
                if (string.IsNullOrWhiteSpace(item["id"]?.GetValue<string>()))
                    item["id"] = $"ai-{elements.Count + 1}";
                elements.Add(item.DeepClone());
            }

            if (elements.Count == 0) return null;
            var presentFields = elements
                .OfType<JsonObject>()
                .Where(item => item["type"]?.GetValue<string>() == "field")
                .Select(item => item["field"]?.GetValue<string>())
                .Where(value => value is not null)
                .ToHashSet(StringComparer.Ordinal);
            var requiredFieldIndex = 0;
            foreach (var field in new[] { "issuerName", "issuerRuc", "documentNumber", "issueDate", "total" })
            {
                if (presentFields.Contains(field)) continue;
                elements.Add(new JsonObject
                {
                    ["id"] = $"required-{field}", ["type"] = "field", ["field"] = field,
                    ["x"] = 48, ["y"] = 32 + requiredFieldIndex * 28, ["width"] = 320, ["height"] = 24,
                    ["fontSize"] = 12, ["color"] = "#202938"
                });
                requiredFieldIndex++;
            }
            if (!elements.OfType<JsonObject>().Any(item => item["type"]?.GetValue<string>() == "table"))
                elements.Add(new JsonObject
                {
                    ["id"] = "required-items-table", ["type"] = "table", ["x"] = 48, ["y"] = 360,
                    ["width"] = 698, ["height"] = 220, ["tableStyle"] = "classic",
                    ["tableColumns"] = new JsonArray("description", "quantity", "unit", "unitPrice", "total")
                });
            if (!elements.OfType<JsonObject>().Any(item => item["type"]?.GetValue<string>() == "qr"))
                elements.Add(new JsonObject
                {
                    ["id"] = "required-qr", ["type"] = "qr", ["x"] = 48, ["y"] = 900,
                    ["width"] = 96, ["height"] = 96
                });
            root["elements"] = elements;
            var normalized = root.ToJsonString();
            return normalized.Length <= 100_000 ? normalized : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }

        static double ReadNumber(JsonNode? node, double fallback)
        {
            if (node is null) return fallback;
            try
            {
                using var value = JsonDocument.Parse(node.ToJsonString());
                return value.RootElement.TryGetDouble(out var number) && double.IsFinite(number) ? number : fallback;
            }
            catch (JsonException) { return fallback; }
        }
    }

    private static bool ValidTemplate(string json)
    {
        if (json.Length > 100_000) return false;
        try
        {
            using var parsed = JsonDocument.Parse(json);
            var root = parsed.RootElement;
            if (!root.TryGetProperty("page", out var page) ||
                !page.TryGetProperty("width", out var width) || width.GetInt32() != 794 ||
                !page.TryGetProperty("height", out var height) || height.GetInt32() != 1123 ||
                !root.TryGetProperty("elements", out var elements) ||
                elements.ValueKind != JsonValueKind.Array || elements.GetArrayLength() is 0 or > 100)
                return false;
            var rows = elements.EnumerateArray().ToArray();
            var allowed = new HashSet<string>(StringComparer.Ordinal) { "text", "field", "image", "table", "grid", "container", "line", "qr" };
            foreach (var item in rows)
            {
                if (!item.TryGetProperty("type", out var type) || !allowed.Contains(type.GetString() ?? string.Empty)) return false;
                if (!Number(item, "x", out var x) || !Number(item, "y", out var y) ||
                    !Number(item, "width", out var w) || !Number(item, "height", out var h) ||
                    x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > 794 || y + h > 1123) return false;
                if (type.GetString() == "grid" && (!item.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array || cells.GetArrayLength() is < 1 or > 30)) return false;
                if (type.GetString() == "container" && (!item.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array || children.GetArrayLength() > 50)) return false;
            }
            var types = rows.Select(x => x.GetProperty("type").GetString()).ToHashSet(StringComparer.Ordinal);
            var requiredFields = new HashSet<string>(StringComparer.Ordinal)
                { "issuerName", "issuerRuc", "documentNumber", "issueDate", "total" };
            var fields = rows.Where(x => x.GetProperty("type").GetString() == "field" && x.TryGetProperty("field", out var field) && field.ValueKind == JsonValueKind.String)
                .Select(x => x.GetProperty("field").GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal);
            return types.Contains("table") && types.Contains("qr") && requiredFields.IsSubsetOf(fields);

            static bool Number(JsonElement element, string name, out double value)
            {
                value = 0;
                return element.TryGetProperty(name, out var property) &&
                    property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out value) &&
                    double.IsFinite(value);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }
}