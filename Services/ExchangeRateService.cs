using InventoryAPI.Models;
using InventoryAPI.Repositories;
using InventoryAPI.Repositories.IRepositories;
using InventoryAPI.Services.IServices;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace InventoryAPI.Services;

public sealed class ExchangeRateService(
    IWorkFlow workFlow,
    HttpClient httpClient,
    IDecolectaTokenProvider decolectaTokens,
    ILogger<ExchangeRateService> logger)
    : WorkContainer<ExchangeRate>(workFlow), IExchangeRateService
{
    private static readonly TimeZoneInfo PeruTimeZone = ResolvePeruTimeZone();
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RequestLocks = new();
    private static readonly ConcurrentDictionary<string, DateTimeOffset> ProviderCooldowns = new();
    private static readonly ConcurrentDictionary<string, (ExchangeRate Rate, DateTimeOffset ExpiresAt)> MemoryCache = new();

    public async Task<ExchangeRate> GetTodayExchangeRateAsync(string? currency)
    {
        string code = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        if (code is not ("USD" or "EUR")) throw new ArgumentException("Solo USD o EUR.");

        var peruToday = GetPeruToday();
        var memoryKey = $"{code}:{peruToday:yyyy-MM-dd}";
        if (MemoryCache.TryGetValue(memoryKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Rate;

        var repository = _workFlow.Repository<ExchangeRate>();
        var todayRecord = (await repository.FindAsync(x => x.BaseCurrency == code && x.Date.Date == peruToday))
            .FirstOrDefault();
        if (todayRecord != null) return todayRecord;

        var requestLock = RequestLocks.GetOrAdd(memoryKey, _ => new SemaphoreSlim(1, 1));
        await requestLock.WaitAsync();
        try
        {
            if (MemoryCache.TryGetValue(memoryKey, out cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
                return cached.Rate;

            todayRecord = (await repository.FindAsync(x => x.BaseCurrency == code && x.Date.Date == peruToday))
                .FirstOrDefault();
            if (todayRecord != null) return todayRecord;

            if (ProviderCooldowns.TryGetValue(code, out var retryAt) && retryAt > DateTimeOffset.UtcNow)
                return await GetHistoricalOrThrowAsync(code);

            var token = await decolectaTokens.GetExchangeTokenAsync();
            if (string.IsNullOrWhiteSpace(token))
            {
                logger.LogWarning("No hay un token de Decolecta configurado para tipo de cambio {Currency}.", code);
                return await GetHistoricalOrThrowAsync(code);
            }

            var url = code == "USD"
                ? "https://api.decolecta.com/v1/tipo-cambio/sunat"
                : "https://api.decolecta.com/v1/tipo-cambio/sbs/accounting?currency=EUR";

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        var retry = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(2);
                        ProviderCooldowns[code] = DateTimeOffset.UtcNow.Add(retry > TimeSpan.Zero ? retry : TimeSpan.FromMinutes(2));
                    }
                    else if (response.StatusCode == HttpStatusCode.Unauthorized ||
                             response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        ProviderCooldowns[code] = DateTimeOffset.UtcNow.AddMinutes(10);
                    }

                    logger.LogWarning(
                        "Decolecta devolvió HTTP {StatusCode} al consultar el tipo de cambio {Currency}. Se evitarán reintentos repetidos durante el periodo de espera.",
                        (int)response.StatusCode, code);
                    return await GetHistoricalOrThrowAsync(code);
                }

                using var data = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
                if (!TryReadRate(data.RootElement, code, out var buy, out var sell, out var publishedDate) ||
                    buy <= 0 || sell <= 0)
                {
                    var responseFields = DescribeJsonFields(data.RootElement);
                    logger.LogWarning(
                        "Decolecta devolvió una estructura de tipo de cambio no reconocida para {Currency}. Campos recibidos: {ResponseFields}.",
                        code, responseFields);
                    return await GetHistoricalOrThrowAsync(code);
                }

                var record = new ExchangeRate
                {
                    BaseCurrency = code,
                    QuoteCurrency = "PEN",
                    BuyPrice = buy,
                    SellPrice = sell,
                    Date = DateTime.SpecifyKind(publishedDate ?? peruToday, DateTimeKind.Utc)
                };

                await repository.AddAsync(record);
                await _workFlow.CompleteAsync();

                MemoryCache[memoryKey] = (record, DateTimeOffset.UtcNow.AddMinutes(30));
                ProviderCooldowns.TryRemove(code, out _);
                return record;
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "No se pudo consultar Decolecta para el tipo de cambio {Currency}.", code);
            }
            catch (TaskCanceledException ex)
            {
                logger.LogWarning(ex, "La consulta a Decolecta agotó el tiempo de espera para {Currency}.", code);
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Decolecta devolvió JSON no válido para {Currency}.", code);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error inesperado al procesar el tipo de cambio {Currency}.", code);
            }

            return await GetHistoricalOrThrowAsync(code);
        }
        finally
        {
            requestLock.Release();
        }
    }

    private async Task<ExchangeRate> GetHistoricalOrThrowAsync(string code)
    {
        var history = await _workFlow.Repository<ExchangeRate>().FindAsync(x => x.BaseCurrency == code);
        var previous = history.OrderByDescending(x =>    private static bool TryReadRate(
        JsonElement root,
        string currency,
        out decimal buy,
        out decimal sell,
        out DateTime? date)
    {
        buy = 0;
        sell = 0;
        date = null;

        return TryReadRateRecursive(root, currency, out buy, out sell, out date, 0);
    }

    private static bool TryReadRateRecursive(
        JsonElement element,
        string currency,
        out decimal buy,
        out decimal sell,
        out DateTime? date,
        int depth)
    {
        buy = 0;
        sell = 0;
        date = null;
        if (depth > 5) return false;

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (!MatchesCurrency(item, currency)) continue;
                if (TryReadRateRecursive(item, currency, out buy, out sell, out date, depth + 1))
                    return true;
            }

            // Some provider responses wrap a single quote in an array without a currency field.
            foreach (var item in element.EnumerateArray())
            {
                if (HasCurrency(item)) continue;
                if (TryReadRateRecursive(item, currency, out buy, out sell, out date, depth + 1))
                    return true;
            }

            return false;
        }

        if (element.ValueKind != JsonValueKind.Object) return false;

        if (TryReadAnyRate(element, new[] { "buy_price", "compra", "buy", "purchase", "purchase_price", "precio_compra" }, out buy) &&
            TryReadAnyRate(element, new[] { "sell_price", "venta", "sell", "sale", "sale_price", "precio_venta" }, out sell) &&
            buy > 0 && sell > 0)
        {
            date = ReadProviderDate(element);
            return true;
        }

        foreach (var propertyName in new[] { "data", "result", "rate", "exchange_rate", "tipo_cambio", "cotizacion", "cotizaciones", "items" })
        {
            if (TryGetPropertyIgnoreCase(element, propertyName, out var nested) &&
                TryReadRateRecursive(nested, currency, out buy, out sell, out date, depth + 1))
                return true;
        }

        return false;
    }

    private static bool TryReadAnyRate(JsonElement root, IEnumerable<string> keys, out decimal value)
    {
        value = 0;
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(root, key, out var property) && TryReadDecimal(property, out value))
                return true;
        }

        return false;
    }

    private static bool TryReadDecimal(JsonElement property, out decimal value)
    {
        value = 0;
        if (property.ValueKind == JsonValueKind.Number) return property.TryGetDecimal(out value);
        if (property.ValueKind != JsonValueKind.String) return false;

        var raw = property.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw)) return false;
        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            return true;

        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.GetCultureInfo("es-PE"), out value);
    }

    private static DateTime? ReadProviderDate(JsonElement root)
    {
        foreach (var key in new[] { "date", "fecha", "published_date", "fecha_publicacion" })
        {
            if (TryGetPropertyIgnoreCase(root, key, out var property) &&
                property.ValueKind == JsonValueKind.String &&
                DateTime.TryParse(property.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsedDate))
            {
                return DateTime.SpecifyKind(parsedDate.Date, DateTimeKind.Utc);
            }
        }

        return null;
    }

    private static bool MatchesCurrency(JsonElement element, string currency)
    {
        if (!HasCurrency(element)) return true;

        foreach (var key in new[] { "base_currency", "currency", "moneda", "code", "codigo", "currency_code" })
        {
            if (!TryGetPropertyIgnoreCase(element, key, out var property) ||
                property.ValueKind != JsonValueKind.String) continue;

            var value = property.GetString()?.Trim();
            if (string.IsNullOrEmpty(value)) continue;
            if (string.Equals(value, currency, StringComparison.OrdinalIgnoreCase)) return true;
            if (currency == "EUR" && value.Contains("euro", StringComparison.OrdinalIgnoreCase)) return true;
            if (currency == "USD" && (value.Contains("dolar", StringComparison.OrdinalIgnoreCase) ||
                                      value.Contains("dólar", StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }

        return true;
    }

    private static bool HasCurrency(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object &&
        new[] { "base_currency", "currency", "moneda", "code", "codigo", "currency_code" }
            .Any(key => TryGetPropertyIgnoreCase(element, key, out _));

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string DescribeJsonFields(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
            return string.Join(", ", element.EnumerateObject().Select(property => property.Name));
        if (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() > 0 &&
            element[0].ValueKind == JsonValueKind.Object)
            return "array[" + string.Join(", ", element[0].EnumerateObject().Select(property => property.Name)) + "]";
        return element.ValueKind.ToString();
    }

    private static DateTime GetPeruToday() =>
        DateTime.SpecifyKind(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, PeruTimeZone).Date,
            DateTimeKind.Utc);

    private static TimeZoneInfo ResolvePeruTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Lima"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("SA Pacific Standard Time"); }
    }
}
