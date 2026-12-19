using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using InventoryAPI.Services.IServices;

namespace InventoryAPI.Services;

public sealed class DocumentDesignRecognitionService(
    IHttpClientFactory clients,
    IConfiguration configuration) : IDocumentDesignRecognitionService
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

        var apiKey = configuration["OpenAI:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            return ServiceResult.ServiceUnavailable("El reconocimiento visual no está configurado. Falta OpenAI:ApiKey en el entorno de la API.");

        var model = configuration["OpenAI:VisionModel"] ?? "gpt-4.1-mini";
        var prompt = $$"""
            Analiza esta imagen como referencia visual para una representación imprimible A4 de OmniStock.
            Reconstruye su composición usando exclusivamente estos tipos de elementos:
            text, field, image, table, line, qr.
            El documento es {{(documentType == "01" ? "FACTURA" : "BOLETA")}}.
            Devuelve únicamente un objeto JSON con esta estructura:
            {"page":{"width":794,"height":1123,"unit":"px","format":"A4"},"elements":[
              {"id":"...","type":"text|field|image|table|line|qr","x":0,"y":0,"width":100,"height":30,
               "text":"...","label":"...","field":"issuerName|issuerRuc|issuerAddress|customerName|customerDocument|documentNumber|issueDate|currency|subtotal|tax|total|amountInWords",
               "fontSize":12,"fontFamily":"Arial, sans-serif","bold":false,"italic":false,
               "align":"left|center|right","color":"#202938","background":"transparent"}
            ]}
            Ajusta posiciones y tamaños a la hoja A4 de 794x1123 px. No inventes datos personales, RUC, importes ni productos:
            usa campos dinámicos para datos variables. Usa image para el logotipo, table para los ítems, qr para el código QR
            y line para separadores. Incluye campos tributarios obligatorios del comprobante aunque no sean claramente visibles:
            issuerName, issuerRuc, documentNumber, issueDate y total; incluye al menos una tabla y un QR.
            Máximo 100 elementos. Estima la distribución visual; no añadas textos decorativos que no estén en la referencia.
            """;

        var dataUri = $"data:{contentType};base64,{Convert.ToBase64String(imageBytes)}";
        var payload = new
        {
            model,
            temperature = 0.1,
            max_tokens = 6000,
            response_format = new { type = "json_object" },
            messages = new object[]
            {
                new { role = "system", content = "Eres un especialista en reconstrucción de layouts de documentos. Responde solo JSON válido." },
                new { role = "user", content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = dataUri, detail = "high" } }
                    }
                }
            }
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await clients.CreateClient("DocumentDesignVision").SendAsync(request, cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                return ServiceResult.BadGateway("El proveedor de reconocimiento visual no pudo procesar la imagen.");
            using var envelope = JsonDocument.Parse(responseBody);
            var content = envelope.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(content) || !ValidTemplate(content))
                return ServiceResult.BadGateway("La IA devolvió una composición incompleta. Prueba con una imagen más nítida.");
            return ServiceResult.Ok(new { templateJson = content });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ServiceResult.GatewayTimeout("El reconocimiento visual superó el tiempo permitido.");
        }
        catch (HttpRequestException)
        {
            return ServiceResult.BadGateway("No fue posible conectar con el servicio de reconocimiento visual.");
        }
        catch (JsonException)
        {
            return ServiceResult.BadGateway("La respuesta del reconocimiento visual no contiene un diseño válido.");
        }
        catch (KeyNotFoundException)
        {
            return ServiceResult.BadGateway("La respuesta del reconocimiento visual no contiene la composición esperada.");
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
            var allowed = new HashSet<string>(StringComparer.Ordinal) { "text", "field", "image", "table", "line", "qr" };
            foreach (var item in rows)
            {
                if (!item.TryGetProperty("type", out var type) || !allowed.Contains(type.GetString() ?? string.Empty)) return false;
                if (!Number(item, "x", out var x) || !Number(item, "y", out var y) ||
                    !Number(item, "width", out var w) || !Number(item, "height", out var h) ||
                    x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > 794 || y + h > 1123) return false;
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