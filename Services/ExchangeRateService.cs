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
    private static readonly ConcurrentDictionary<string, DateTimeOffset> AccountingRetryAt = new();

    public async Task<ExchangeRate> GetTodayExchangeRateAsync(string? currency)
    {
        string code = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        if (code is not ("USD" or "EUR")) throw new ArgumentException("Solo USD o EUR.");

        var peruToday = GetPeruToday();
        var memoryKey = $"{code}:{peruToday:yyyy-MM-dd}";
        if (MemoryCache.TryGetValue(memoryKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return await EnsureAccountingPriceAsync(cached.Rate, code);

        var repository = _workFlow.Repository<ExchangeRate>();
        var todayRecord = (await repository.FindAsync(x =>
                x.BaseCurrency == code && x.Date.Date == peruToday &&
                x.BuyPrice != null && x.SellPrice != null))
            .FirstOrDefault();
        if (todayRecord != null) return await EnsureAccountingPriceAsync(todayRecord, code);

        var requestLock = RequestLocks.GetOrAdd(memoryKey, _ => new SemaphoreSlim(1, 1));
        await requestLock.WaitAsync();
        try
        {
            if (MemoryCache.TryGetValue(memoryKey, out cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
                return await EnsureAccountingPriceAsync(cached.Rate, code);

            todayRecord = (await repository.FindAsync(x =>
                x.BaseCurrency == code && x.Date.Date == peruToday &&
                x.BuyPrice != null && x.SellPrice != null))
                .FirstOrDefault();
            if (todayRecord != null) return await EnsureAccountingPriceAsync(todayRecord, code);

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
                : "https://api.decolecta.com/v1/tipo-cambio/sbs/average?currency=EUR";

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
                if (!TryReadRate(data.RootElement, out var buy, out var sell, out var publishedDate) || buy <= 0 || sell <= 0)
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

                var rateDate = DateTime.SpecifyKind(publishedDate ?? peruToday, DateTimeKind.Utc);
                var record = (await repository.FindAsync(x =>
                    x.BaseCurrency == code && x.Date.Date == rateDate.Date))
                    .FirstOrDefault();

                if (record is null)
                {
                    var accountingRate = await FetchAccountingPriceAsync(token, code, rateDate);
                    record = new ExchangeRate
                    {
                        BaseCurrency = code,
                        QuoteCurrency = "PEN",
                        BuyPrice = buy,
                        SellPrice = sell,
                        AccountingPrice = accountingRate?.Price,
                        AccountingDate = accountingRate?.Date,
                        Date = rateDate
                    };
                    if (record.AccountingPrice is null)
                        AccountingRetryAt[$"{code}:{rateDate:yyyy-MM-dd}"] = DateTimeOffset.UtcNow.AddMinutes(30);

                    await repository.AddAsync(record);
                }
                else
                {
                    // Replace an earlier partial row for the same published date without discarding its accounting value.
                    // This avoids duplicate historical rows and restores the buy/sell values in place.
                    record.QuoteCurrency = "PEN";
                    record.BuyPrice = buy;
                    record.SellPrice = sell;
                    if (record.AccountingPrice is null)
                    {
                        var accountingRate = await FetchAccountingPriceAsync(token, code, rateDate);
                        if (accountingRate is not null)
                        {
                            record.AccountingPrice = accountingRate.Price;
                            record.AccountingDate = accountingRate.Date;
                        }
                    }
                    if (record.AccountingPrice is null)
                        AccountingRetryAt[$"{code}:{rateDate:yyyy-MM-dd}"] = DateTimeOffset.UtcNow.AddMinutes(30);
                    else
                        AccountingRetryAt.TryRemove($"{code}:{rateDate:yyyy-MM-dd}", out _);
                    record.Date = rateDate;
                    repository.Update(record);
                }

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

    private async Task<ExchangeRate> EnsureAccountingPriceAsync(ExchangeRate rate, string code)
    {
        if (rate.AccountingPrice is > 0) return rate;

        var key = $"{code}:{rate.Date:yyyy-MM-dd}";
        if (AccountingRetryAt.TryGetValue(key, out var retryAt) && retryAt > DateTimeOffset.UtcNow)
            return rate;
        if (ProviderCooldowns.TryGetValue("*", out var providerRetryAt) && providerRetryAt > DateTimeOffset.UtcNow)
        {
            AccountingRetryAt[key] = providerRetryAt;
            return rate;
        }

        try
        {
            var token = await decolectaTokens.GetExchangeTokenAsync();
            if (string.IsNullOrWhiteSpace(token))
            {
                AccountingRetryAt[key] = DateTimeOffset.UtcNow.AddMinutes(30);
                return rate;
            }

            var accounting = await FetchAccountingPriceAsync(token, code, rate.Date);
            if (accounting is null)
            {
                AccountingRetryAt[key] = DateTimeOffset.UtcNow.AddMinutes(30);
                return rate;
            }

            rate.AccountingPrice = accounting.Price;
            rate.AccountingDate = accounting.Date;
            _workFlow.Repository<ExchangeRate>().Update(rate);
            await _workFlow.CompleteAsync();
            AccountingRetryAt.TryRemove(key, out _);
            MemoryCache[key] = (rate, DateTimeOffset.UtcNow.AddMinutes(30));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo consultar la cotización contable SBS para {Currency}.", code);
            AccountingRetryAt[key] = DateTimeOffset.UtcNow.AddMinutes(30);
        }

        return rate;
    }

    private async Task<AccountingRate?> FetchAccountingPriceAsync(string token, string code, DateTime rateDate)
    {
        var date = rateDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var url = $"https://api.decolecta.com/v1/tipo-cambio/sbs/accounting?currency={code}&date={date}";

        await ProviderRequestLock.WaitAsync();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Decolecta devolvió HTTP {StatusCode} al consultar cotización contable {Currency} para {Date}.",
                    (int)response.StatusCode, code, date);
                return null;
            }

            using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = data.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                if (root.GetArrayLength() == 0) return null;
                root = root[0];
            }

            if (root.ValueKind != JsonValueKind.Object ||
                !TryRate(root, "price", out var price) || price <= 0)
            {
                logger.LogWarning("Decolecta devolvió una respuesta contable sin un precio válido para {Currency} en {Date}.", code, date);
                return null;
            }

            if (root.TryGetProperty("base_currency", out var currency) &&
                currency.ValueKind == JsonValueKind.String &&
                !string.Equals(currency.GetString(), code, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Decolecta devolvió una moneda distinta al consultar cotización contable {Currency} para {Date}.", code, date);
                return null;
            }

            if (!root.TryGetProperty("date", out var returnedDate) ||
                returnedDate.ValueKind != JsonValueKind.String ||
                !DateTime.TryParse(returnedDate.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsedDate))
            {
                logger.LogWarning("Decolecta no devolvió una fecha de publicación válida para la cotización contable {Currency} solicitada para {Date}.", code, date);
                return null;
            }

            // SBS accounting publication date can differ from the SUNAT rate date.
            // Preserve both dates instead of discarding a valid accounting quote.
            return new AccountingRate(price, DateTime.SpecifyKind(parsedDate.Date, DateTimeKind.Utc));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error al procesar la cotización contable SBS de {Currency} para {Date}.", code, date);
            return null;
        }
        finally
        {
            ProviderRequestLock.Release();
        }
    }

    private sealed record AccountingRate(decimal Price, DateTime Date);

    private async Task<ExchangeRate> GetHistoricalOrThrowAsync(string code)
    {
        var history = await _workFlow.Repository<ExchangeRate>().FindAsync(x =>
            x.BaseCurrency == code && x.BuyPrice != null && x.SellPrice != null);
        var previous = history.OrderByDescending(x => x.Date).FirstOrDefault();
        if (previous != null) return previous;
        throw new InvalidOperationException("No hay una cotización verificada disponible para " + code);
    }

    private static bool TryReadRate(JsonElement root, out decimal buy, out decimal sell, out DateTime? date)
    {
        buy = 0;
        sell = 0;
        date = null;

        if (root.ValueKind == JsonValueKind.Array)
        {
            if (root.GetArrayLength() == 0) return false;
            root = root[0];
        }

        if (root.ValueKind != JsonValueKind.Object ||
            !TryRate(root, "buy_price", out buy) ||
            !TryRate(root, "sell_price", out sell))
            return false;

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
