using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InventoryAPI.Data;
using InventoryAPI.Models.Payments;
using InventoryAPI.Security;
using InventoryAPI.Services.IServices;
using Microsoft.EntityFrameworkCore;

namespace InventoryAPI.Services;

public sealed class CompanyPaymentAccountService(
    AppDbContext db,
    IPaymentCredentialProtector credentialProtector) : ICompanyPaymentAccountService
{
    private const int MaximumCredentialsBytes = 16 * 1024;

    public async Task<IReadOnlyCollection<CompanyPaymentAccountReadDto>> GetIzipayAccountsAsync(int companyId)
    {
        if (companyId <= 0 || !await db.Companies.AsNoTracking().AnyAsync(x => x.Id == companyId))
            return [];

        var accounts = await db.CompanyPaymentAccounts.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.ProviderCode == PaymentProviderCodes.Izipay)
            .OrderBy(x => x.Environment)
            .ToListAsync();

        return accounts.Select(x => new CompanyPaymentAccountReadDto(
            x.Id,
            x.ProviderCode,
            x.Environment,
            x.MerchantCode,
            x.Status,
            credentialProtector.IsProtected(x.ProtectedCredentials),
            x.CreatedAtUtc,
            x.UpdatedAtUtc)).ToArray();
    }

    public async Task<ServiceResult> SaveIzipayAccountAsync(
        int companyId,
        SaveIzipayPaymentAccountRequest request)
    {
        if (companyId <= 0 || request is null)
            return ServiceResult.BadRequest("La empresa y la configuración de afiliación son obligatorias.");
        if (!await db.Companies.AsNoTracking().AnyAsync(x => x.Id == companyId))
            return ServiceResult.NotFound("La empresa no existe.");
        if (request.Environment is not (PaymentProviderEnvironment.Sandbox or PaymentProviderEnvironment.Production))
            return ServiceResult.BadRequest("El ambiente debe ser Sandbox o Production.");

        var merchantCode = request.MerchantCode?.Trim();
        if (string.IsNullOrWhiteSpace(merchantCode) || merchantCode.Length > 100)
            return ServiceResult.BadRequest("El código de comercio no es válido.");

        if (!TryValidateCredentialsJson(request.CredentialsJson, out var credentialsJson))
            return ServiceResult.BadRequest("Las credenciales deben ser un objeto JSON válido de hasta 16 KB.");

        if (!credentialProtector.IsConfigured)
            return ServiceResult.ServiceUnavailable(
                "El cifrado de credenciales de pago no está configurado en el backend.");

        var context = new PaymentCredentialProtectionContext(
            companyId, PaymentProviderCodes.Izipay, request.Environment, merchantCode);

        string protectedCredentials;
        try
        {
            protectedCredentials = credentialProtector.Protect(credentialsJson, context);
        }
        catch (PaymentCredentialProtectionException)
        {
            return ServiceResult.ServiceUnavailable(
                "No se pudieron proteger las credenciales. Verifica la configuración de cifrado del backend.");
        }

        var account = await db.CompanyPaymentAccounts
            .SingleOrDefaultAsync(x =>
                x.CompanyId == companyId &&
                x.ProviderCode == PaymentProviderCodes.Izipay &&
                x.Environment == request.Environment);

        if (account is not null && await HasUnresolvedAttemptsAsync(account.Id))
        {
            return ServiceResult.Conflict(
                "No se pueden reemplazar las credenciales mientras la afiliación tenga intentos de pago sin reconciliar. Cancela las órdenes que aún no se hayan enviado o completa su conciliación.");
        }

        var now = DateTime.UtcNow;
        if (account is null)
        {
            account = new CompanyPaymentAccount
            {
                CompanyId = companyId,
                ProviderCode = PaymentProviderCodes.Izipay,
                Environment = request.Environment,
                CreatedAtUtc = now
            };
            db.CompanyPaymentAccounts.Add(account);
        }

        account.MerchantCode = merchantCode;
        account.ProtectedCredentials = protectedCredentials;
        // Guardar credenciales nunca equivale a probar la conectividad del proveedor.
        // Una afiliación debe ser activada por el futuro flujo de verificación del adaptador.
        account.Status = CompanyPaymentAccountStatus.PendingSetup;
        account.UpdatedAtUtc = now;

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return ServiceResult.Conflict(
                "La afiliación cambió simultáneamente. Vuelve a consultar la configuración antes de reintentar.");
        }

        return ServiceResult.Ok(new CompanyPaymentAccountReadDto(
            account.Id,
            account.ProviderCode,
            account.Environment,
            account.MerchantCode,
            account.Status,
            credentialProtector.IsProtected(account.ProtectedCredentials),
            account.CreatedAtUtc,
            account.UpdatedAtUtc));
    }

    public async Task<ServiceResult> DisconnectIzipayAccountAsync(int companyId, string environment)
    {
        if (companyId <= 0)
            return ServiceResult.BadRequest("La empresa no es válida.");
        if (environment is not (PaymentProviderEnvironment.Sandbox or PaymentProviderEnvironment.Production))
            return ServiceResult.BadRequest("El ambiente debe ser Sandbox o Production.");

        var account = await db.CompanyPaymentAccounts.SingleOrDefaultAsync(x =>
            x.CompanyId == companyId &&
            x.ProviderCode == PaymentProviderCodes.Izipay &&
            x.Environment == environment);
        if (account is null) return ServiceResult.NotFound("No existe una afiliación Izipay para ese ambiente.");
        if (await HasUnresolvedAttemptsAsync(account.Id))
        {
            return ServiceResult.Conflict(
                "No se puede desconectar la afiliación mientras tenga intentos de pago sin reconciliar.");
        }

        account.Status = CompanyPaymentAccountStatus.Disconnected;
        account.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        return ServiceResult.Ok(new CompanyPaymentAccountReadDto(
            account.Id,
            account.ProviderCode,
            account.Environment,
            account.MerchantCode,
            account.Status,
            credentialProtector.IsProtected(account.ProtectedCredentials),
            account.CreatedAtUtc,
            account.UpdatedAtUtc));
    }

    private Task<bool> HasUnresolvedAttemptsAsync(int companyPaymentAccountId) =>
        db.PaymentAttempts.AsNoTracking().AnyAsync(attempt =>
            attempt.CompanyPaymentAccountId == companyPaymentAccountId &&
            attempt.Status != PaymentAttemptStatus.Rejected &&
            attempt.Status != PaymentAttemptStatus.Expired &&
            attempt.Status != PaymentAttemptStatus.Cancelled &&
            (attempt.Status != PaymentAttemptStatus.Approved ||
             !db.PaymentOrders.AsNoTracking().Any(order =>
                 order.Id == attempt.PaymentOrderId &&
                 order.CompanyId == attempt.CompanyId &&
                 order.SaleId.HasValue &&
                 order.PaidAtUtc.HasValue)));

    private static bool TryValidateCredentialsJson(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var bytes = Encoding.UTF8.GetByteCount(value);
        if (bytes is < 2 or > MaximumCredentialsBytes) return false;

        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            normalized = value.Trim();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
