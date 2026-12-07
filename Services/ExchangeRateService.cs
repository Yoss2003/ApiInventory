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
    private static readonly SemaphoreSlim ProviderRequestLock = new(1, 1);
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

            if (ProviderCooldowns.TryGetValue("*", out var providerRetryAt) && providerRetryAt > DateTimeOffset.UtcNow)
                return await GetHistoricalOrThrowAsync(code);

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
                HttpResponseMessage response;
                await ProviderRequestLock.WaitAsync();
                try
                {
                    // Recheck after waiting: another currency may have received HTTP 429.
                    if (ProviderCooldowns.TryGetValue("*", out providerRetryAt) && providerRetryAt > DateTimeOffset.UtcNow)
                        return await GetHistoricalOrThrowAsync(code);

                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead);

                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        var retryAfter = response.Headers.RetryAfter;
                        var retry = retryAfter?.Delta ??
                            (retryAfter?.Date is DateTimeOffset retryDate ? retryDate - DateTimeOffset.UtcNow : TimeSpan.FromMinutes(2));
                        var cooldown = retry > TimeSpan.Zero ? retry : TimeSpan.FromMinutes(2);
                        ProviderCooldowns["*"] = DateTimeOffset.UtcNow.Add(cooldown);
                        ProviderCooldowns[code] = DateTimeOffset.UtcNow.Add(cooldown);
                    }
                }
                finally
                {
                    ProviderRequestLock.Release();
                }

                using (response)
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized ||
                            response.StatusCode == HttpStatusCode.Forbidden)
                        {
                            var authCooldown = DateTimeOffset.UtcNow.AddMinutes(10);
                            ProviderCooldowns["*"] = authCooldown;
                            ProviderCooldowns[code] = authCooldown;
                        }

                        logger.LogWarning(
                            "Decolecta devolvió HTTP {StatusCode} al consultar el tipo de cambio {Currency}. Se evitarán nuevas consultas con el token durante el periodo de espera.",
                            (int)response.StatusCode, code);
                        return await GetHistoricalOrThrowAsync(code);
                    }

                var responseBody = await response.Content.ReadAsStringAsync();
                using var data = JsonDocument.Parse(responseBody);
                if (!TryReadRate(data.RootElement, code, out var buy, out var sell, out var accountingPrice, out var publishedDate))
                {
                    // Log only the provider payload, never request headers or credentials.
                    var diagnosticPayload = responseBody.Length > 1500
                        ? responseBody[..1500]
                        : responseBody;
                    logger.LogWarning(
                        "Decolecta devolvió una estructura no reconocida para {Currency}. HTTP {StatusCode}. Payload: {Payload}",
                        code, (int)response.StatusCode, diagnosticPayload);
                    return await GetHistoricalOrThrowAsync(code);
                }

                var record = new ExchangeRate
                {
                    BaseCurrency = code,
                    QuoteCurrency = "PEN",
                    BuyPrice = buy,
                    SellPrice = sell,
                    AccountingPrice = accountingPrice,
                    Date = DateTime.SpecifyKind(publishedDate ?? peruToday, DateTimeKind.Utc)
                };

                await repository.AddAsync(record);
                await _workFlow.CompleteAsync();

                MemoryCache[memoryKey] = (record, DateTimeOffset.UtcNow.AddMinutes(30));
                ProviderCooldowns.TryRemove(code, out _);
                if (ProviderCooldowns.TryGetValue("*", out var providerCooldown) && providerCooldown <= DateTimeOffset.UtcNow)
                    ProviderCooldowns.TryRemove("*", out _);
                return record;
                }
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
        var previous = history.OrderByDescending(x => x.Date).FirstOrDefault();
        if (previous != null) return previous;
        throw new InvalidOperationException("No hay una cotización verificada disponible para " + code);
    }

    private static bool TryReadRate(
        JsonElement root,
        string currency,
        out decimal? buy,
        out decimal? sell,
        out decimal? accountingPrice,
        out DateTime? date)
    {
        buy = null;
        sell = null;
        accountingPrice = null;
        date = null;

        if (root.ValueKind == JsonValueKind.Array)
        {
            if (root.GetArrayLength() == 0) return false;
            root = root[0];
        }

        if (root.ValueKind != JsonValueKind.Object) return false;

        // Decolecta SBS accounting returns one price for EUR. It is not a
        // buy/sell spread, so keep it in its own field instead of duplicating it.
        if (currency == "EUR")
        {
            if (!TryRate(root, "price", out var accounting) || accounting <= 0)
                return false;

            if (root.TryGetProperty("base_currency", out var baseCurrency) &&
                baseCurrency.ValueKind == JsonValueKind.String &&
                !string.Equals(baseCurrency.GetString(), "EUR", StringComparison.OrdinalIgnoreCase))
                return false;

            if (root.TryGetProperty("quote_currency", out var quoteCurrency) &&
                quoteCurrency.ValueKind == JsonValueKind.String &&
                !string.Equals(quoteCurrency.GetString(), "PEN", StringComparison.OrdinalIgnoreCase))
                return false;

            accountingPrice = accounting;
        }
        else
        {
            if (!TryRate(root, "buy_price", out var buyValue) || buyValue <= 0 ||
                !TryRate(root, "sell_price", out var sellValue) || sellValue <= 0)
                return false;

            buy = buyValue;
            sell = sellValue;
        }

        if (root.TryGetProperty("date", out var dateProperty) &&
            dateProperty.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(dateProperty.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsedDate))
        {
            // ExchangeRate.Date maps to PostgreSQL timestamptz; store the provider's
            // calendar date as UTC midnight to keep its date semantics and satisfy Npgsql.
            date = DateTime.SpecifyKind(parsedDate.Date, DateTimeKind.Utc);
        }

        return true;
    }

    private static bool TryRate(JsonElement root, string key, out decimal value)
    {
        value = 0;
        if (!root.TryGetProperty(key, out var prop)) return false;
        if (prop.ValueKind == JsonValueKind.Number) return prop.TryGetDecimal(out value);
        return prop.ValueKind == JsonValueKind.String &&
               decimal.TryParse(prop.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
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
