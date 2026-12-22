using System.Security.Cryptography;
using InventoryAPI.Data;
using InventoryAPI.Models;
using InventoryAPI.Models.Payments;
using InventoryAPI.Security;
using InventoryAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace InventoryAPI.Tests;

public sealed class PaymentCredentialSecurityTests
{
    private const string ValidCredentialsJson = """
        {
          "merchantSecret": "test-only-super-secret",
          "apiToken": "test-only-token"
        }
        """;

    [Fact]
    public void Protect_and_unprotect_round_trip_without_storing_plaintext()
    {
        var protector = CreateProtector();
        var context = CreateContext();

        var envelope = protector.Protect(ValidCredentialsJson, context);

        Assert.StartsWith("v1.key-2026.", envelope, StringComparison.Ordinal);
        Assert.True(protector.IsProtected(envelope));
        Assert.DoesNotContain("test-only-super-secret", envelope, StringComparison.Ordinal);
        Assert.Equal(ValidCredentialsJson, protector.Unprotect(envelope, context));
    }

    [Fact]
    public void Protected_credentials_are_bound_to_the_company_and_affiliation_metadata()
    {
        var protector = CreateProtector();
        var envelope = protector.Protect(ValidCredentialsJson, CreateContext());

        Assert.Throws<PaymentCredentialProtectionException>(() =>
            protector.Unprotect(envelope, CreateContext(companyId: 2)));
        Assert.Throws<PaymentCredentialProtectionException>(() =>
            protector.Unprotect(envelope, CreateContext(merchantCode: "OTHER-MERCHANT")));
        Assert.Throws<PaymentCredentialProtectionException>(() =>
            protector.Unprotect(envelope, CreateContext(environment: PaymentProviderEnvironment.Production)));
    }

    [Fact]
    public void Tampered_ciphertext_is_rejected()
    {
        var protector = CreateProtector();
        var envelope = protector.Protect(ValidCredentialsJson, CreateContext());
        var parts = envelope.Split('.');
        parts[3] = Convert.ToBase64String(new byte[16]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var tampered = string.Join('.', parts);

        Assert.True(protector.IsProtected(tampered));
        Assert.Throws<PaymentCredentialProtectionException>(() =>
            protector.Unprotect(tampered, CreateContext()));
    }

    [Fact]
    public void Key_rotation_keeps_old_key_readable_and_encrypts_with_the_new_key()
    {
        var oldKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var newKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var oldProtector = CreateProtector(("key-old", oldKey));
        var oldEnvelope = oldProtector.Protect(ValidCredentialsJson, CreateContext());

        var rotatedConfiguration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["PaymentCredentials:CurrentKeyId"] = "key-new",
            ["PaymentCredentials:Keys:key-old"] = oldKey,
            ["PaymentCredentials:Keys:key-new"] = newKey
        });
        var rotatedProtector = new PaymentCredentialProtector(rotatedConfiguration);

        Assert.Equal(ValidCredentialsJson, rotatedProtector.Unprotect(oldEnvelope, CreateContext()));
        var newEnvelope = rotatedProtector.Protect(ValidCredentialsJson, CreateContext());
        Assert.StartsWith("v1.key-new.", newEnvelope, StringComparison.Ordinal);
    }

    [Fact]
    public void Protector_reports_missing_or_invalid_configuration_without_fallback()
    {
        var missing = new PaymentCredentialProtector(CreateConfiguration(new Dictionary<string, string?>(), includeDefaultKey: false));
        Assert.False(missing.IsConfigured);
        Assert.Throws<PaymentCredentialProtectionException>(() =>
            missing.Protect(ValidCredentialsJson, CreateContext()));

        var invalid = new PaymentCredentialProtector(CreateConfiguration(new Dictionary<string, string?>
        {
            ["PaymentCredentials:CurrentKeyId"] = "key-bad",
            ["PaymentCredentials:Keys:key-bad"] = Convert.ToBase64String(new byte[16])
        }));
        Assert.False(invalid.IsConfigured);
    }

    [Fact]
    public async Task SaveIzipayAccount_encrypts_credentials_and_never_returns_the_secret()
    {
        await using var db = await CreateDatabaseAsync();
        var protector = CreateProtector();
        var service = new CompanyPaymentAccountService(db, protector);

        var result = await service.SaveIzipayAccountAsync(1, CreateRequest());

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var dto = Assert.IsType<CompanyPaymentAccountReadDto>(result.Payload);
        Assert.Equal(PaymentProviderCodes.Izipay, dto.ProviderCode);
        Assert.Equal(PaymentProviderEnvironment.Sandbox, dto.Environment);
        Assert.Equal(CompanyPaymentAccountStatus.PendingSetup, dto.Status);
        Assert.True(dto.CredentialsConfigured);
        Assert.DoesNotContain(typeof(CompanyPaymentAccountReadDto).GetProperties(),
            property => property.Name.Contains("Credential", StringComparison.OrdinalIgnoreCase) &&
                property.Name != nameof(CompanyPaymentAccountReadDto.CredentialsConfigured));

        var account = await db.CompanyPaymentAccounts.SingleAsync();
        Assert.StartsWith("v1.key-2026.", account.ProtectedCredentials, StringComparison.Ordinal);
        Assert.DoesNotContain("test-only-super-secret", account.ProtectedCredentials, StringComparison.Ordinal);
        Assert.Equal(ValidCredentialsJson,
            protector.Unprotect(account.ProtectedCredentials, new PaymentCredentialProtectionContext(
                1, PaymentProviderCodes.Izipay, PaymentProviderEnvironment.Sandbox, "MERCHANT-001")));
    }

    [Fact]
    public async Task Saving_credentials_never_activates_the_account_and_replacement_returns_it_to_pending()
    {
        await using var db = await CreateDatabaseAsync();
        db.CompanyPaymentAccounts.Add(new CompanyPaymentAccount
        {
            Id = 20,
            CompanyId = 1,
            ProviderCode = PaymentProviderCodes.Izipay,
            Environment = PaymentProviderEnvironment.Sandbox,
            MerchantCode = "MERCHANT-001",
            ProtectedCredentials = "legacy-or-invalid-value",
            Status = CompanyPaymentAccountStatus.Active
        });
        await db.SaveChangesAsync();

        var service = new CompanyPaymentAccountService(db, CreateProtector());
        var result = await service.SaveIzipayAccountAsync(1, CreateRequest());

        Assert.Equal(ServiceStatus.Ok, result.Status);
        var stored = await db.CompanyPaymentAccounts.SingleAsync();
        Assert.Equal(CompanyPaymentAccountStatus.PendingSetup, stored.Status);
        Assert.StartsWith("v1.key-2026.", stored.ProtectedCredentials, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Account_listing_is_company_scoped_and_does_not_expose_ciphertext()
    {
        await using var db = await CreateDatabaseAsync();
        var service = new CompanyPaymentAccountService(db, CreateProtector());
        await service.SaveIzipayAccountAsync(1, CreateRequest());
        await service.SaveIzipayAccountAsync(2, CreateRequest(environment: PaymentProviderEnvironment.Production, merchant: "MERCHANT-002"));

        var companyOne = await service.GetIzipayAccountsAsync(1);
        var companyTwo = await service.GetIzipayAccountsAsync(2);

        Assert.Single(companyOne);
        Assert.Single(companyTwo);
        Assert.Equal("MERCHANT-001", companyOne.Single().MerchantCode);
        Assert.Equal("MERCHANT-002", companyTwo.Single().MerchantCode);
        Assert.DoesNotContain(typeof(CompanyPaymentAccountReadDto).GetProperties(),
            property => property.Name.Contains("Protected", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Disconnect_disables_the_account_without_deleting_its_encrypted_credentials()
    {
        await using var db = await CreateDatabaseAsync();
        var service = new CompanyPaymentAccountService(db, CreateProtector());
        await service.SaveIzipayAccountAsync(1, CreateRequest());

        var account = await db.CompanyPaymentAccounts.SingleAsync();
        var originalCiphertext = account.ProtectedCredentials;
        var result = await service.DisconnectIzipayAccountAsync(1, PaymentProviderEnvironment.Sandbox);

        Assert.Equal(ServiceStatus.Ok, result.Status);
        Assert.Equal(CompanyPaymentAccountStatus.Disconnected, account.Status);
        Assert.Equal(originalCiphertext, account.ProtectedCredentials);
    }

    [Theory]
    [InlineData(PaymentAttemptStatus.Created)]
    [InlineData(PaymentAttemptStatus.Pending)]
    [InlineData(PaymentAttemptStatus.Approved)]
    [InlineData(PaymentAttemptStatus.ReviewRequired)]
    public async Task Account_credentials_cannot_be_replaced_or_disconnected_with_unresolved_attempts(string status)
    {
        await using var db = await CreateDatabaseAsync();
        var service = new CompanyPaymentAccountService(db, CreateProtector());
        await service.SaveIzipayAccountAsync(1, CreateRequest());
        var account = await db.CompanyPaymentAccounts.SingleAsync();
        var originalCiphertext = account.ProtectedCredentials;

        db.Users.Add(new User
        {
            Id = 10,
            CompanyId = 1,
            Username = "operador",
            RoleId = 2,
            IsActive = true,
            StatusId = 1
        });
        db.PaymentOrders.Add(new PaymentOrder
        {
            Id = 30,
            PublicId = Guid.NewGuid(),
            CompanyId = 1,
            CreatedByUserId = 10,
            IdempotencyKey = Guid.NewGuid(),
            Amount = 15m,
            Currency = "PEN",
            Status = PaymentOrderStatus.AwaitingPayment,
            SaleSnapshotJson = "{}",
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5)
        });
        await db.SaveChangesAsync();
        db.PaymentAttempts.Add(new PaymentAttempt
        {
            PaymentOrderId = 30,
            CompanyId = 1,
            CompanyPaymentAccountId = account.Id,
            ProviderCode = PaymentProviderCodes.Izipay,
            AttemptNumber = 1,
            IdempotencyKey = Guid.NewGuid(),
            Status = status,
            Amount = 15m,
            Currency = "PEN"
        });
        await db.SaveChangesAsync();

        var replacement = await service.SaveIzipayAccountAsync(
            1, CreateRequest(merchant: "MERCHANT-REPLACEMENT"));
        var disconnect = await service.DisconnectIzipayAccountAsync(
            1, PaymentProviderEnvironment.Sandbox);

        Assert.Equal(ServiceStatus.Conflict, replacement.Status);
        Assert.Equal(ServiceStatus.Conflict, disconnect.Status);
        Assert.Equal("MERCHANT-001", account.MerchantCode);
        Assert.Equal(originalCiphertext, account.ProtectedCredentials);
        Assert.NotEqual(CompanyPaymentAccountStatus.Disconnected, account.Status);
    }

    [Fact]
    public async Task Account_changes_are_allowed_after_approved_payment_is_fully_materialized()
    {
        await using var db = await CreateDatabaseAsync();
        var service = new CompanyPaymentAccountService(db, CreateProtector());
        await service.SaveIzipayAccountAsync(1, CreateRequest());
        var account = await db.CompanyPaymentAccounts.SingleAsync();
        var now = DateTime.UtcNow;

        db.Users.Add(new User
        {
            Id = 10,
            CompanyId = 1,
            Username = "operador",
            RoleId = 2,
            IsActive = true,
            StatusId = 1
        });
        db.SalesModes.Add(new SalesMode { Id = 1, SalesModeName = "POS" });
        db.Sales.Add(new Sale
        {
            Id = 700,
            UserId = 10,
            SaleDate = now,
            PaymentType = PaymentType.IzipayQr,
            SalesModeId = 1,
            TotalAmount = 15m,
            CompanyId = 1
        });
        db.PaymentOrders.Add(new PaymentOrder
        {
            Id = 30,
            PublicId = Guid.NewGuid(),
            CompanyId = 1,
            CreatedByUserId = 10,
            IdempotencyKey = Guid.NewGuid(),
            Amount = 15m,
            Currency = "PEN",
            Status = PaymentOrderStatus.Paid,
            SaleSnapshotJson = "{}",
            SaleId = 700,
            PaidAtUtc = now
        });
        await db.SaveChangesAsync();
        db.PaymentAttempts.Add(new PaymentAttempt
        {
            PaymentOrderId = 30,
            CompanyId = 1,
            CompanyPaymentAccountId = account.Id,
            ProviderCode = PaymentProviderCodes.Izipay,
            AttemptNumber = 1,
            IdempotencyKey = Guid.NewGuid(),
            Status = PaymentAttemptStatus.Approved,
            Amount = 15m,
            Currency = "PEN"
        });
        await db.SaveChangesAsync();

        var replacement = await service.SaveIzipayAccountAsync(
            1, CreateRequest(merchant: "MERCHANT-ROTATED"));
        var disconnect = await service.DisconnectIzipayAccountAsync(
            1, PaymentProviderEnvironment.Sandbox);

        Assert.Equal(ServiceStatus.Ok, replacement.Status);
        Assert.Equal(ServiceStatus.Ok, disconnect.Status);
        Assert.Equal(CompanyPaymentAccountStatus.Disconnected, account.Status);
    }

    [Fact]
    public async Task Save_rejects_non_object_json_and_missing_encryption_key()
    {
        await using var db = await CreateDatabaseAsync();
        var service = new CompanyPaymentAccountService(db, CreateProtector());

        var invalidRequest = CreateRequest();
        invalidRequest.CredentialsJson = "[\"not-an-object\"]";
        var invalidJson = await service.SaveIzipayAccountAsync(1, invalidRequest);
        var noKeyService = new CompanyPaymentAccountService(db,
            new PaymentCredentialProtector(CreateConfiguration(new Dictionary<string, string?>(), includeDefaultKey: false)));
        var missingKey = await noKeyService.SaveIzipayAccountAsync(1, CreateRequest());

        Assert.Equal(ServiceStatus.BadRequest, invalidJson.Status);
        Assert.Equal(ServiceStatus.ServiceUnavailable, missingKey.Status);
        Assert.Empty(await db.CompanyPaymentAccounts.ToListAsync());
    }

    [Fact]
    public async Task Listing_does_not_mark_plaintext_or_unknown_envelopes_as_configured()
    {
        await using var db = await CreateDatabaseAsync();
        db.CompanyPaymentAccounts.Add(new CompanyPaymentAccount
        {
            Id = 10,
            CompanyId = 1,
            ProviderCode = PaymentProviderCodes.Izipay,
            Environment = PaymentProviderEnvironment.Sandbox,
            MerchantCode = "MERCHANT-OLD",
            ProtectedCredentials = "plaintext-value",
            Status = CompanyPaymentAccountStatus.PendingSetup
        });
        await db.SaveChangesAsync();
        var service = new CompanyPaymentAccountService(db, CreateProtector());

        var result = await service.GetIzipayAccountsAsync(1);

        Assert.False(result.Single().CredentialsConfigured);
    }

    private static SaveIzipayPaymentAccountRequest CreateRequest(
        string environment = PaymentProviderEnvironment.Sandbox,
        string merchant = "MERCHANT-001") =>
        new()
        {
            Environment = environment,
            MerchantCode = merchant,
            CredentialsJson = ValidCredentialsJson
        };

    private static PaymentCredentialProtectionContext CreateContext(
        int companyId = 1,
        string environment = PaymentProviderEnvironment.Sandbox,
        string merchantCode = "MERCHANT-001") =>
        new(companyId, PaymentProviderCodes.Izipay, environment, merchantCode);

    private static IConfiguration CreateConfiguration(
        Dictionary<string, string?> values,
        bool includeDefaultKey = true)
    {
        if (includeDefaultKey)
        {
            if (!values.ContainsKey("PaymentCredentials:CurrentKeyId"))
                values["PaymentCredentials:CurrentKeyId"] = "key-2026";
            if (!values.ContainsKey("PaymentCredentials:Keys:key-2026"))
                values["PaymentCredentials:Keys:key-2026"] =
                    Convert.ToBase64String(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static IPaymentCredentialProtector CreateProtector(
        (string KeyId, string Key)? alternateKey = null)
    {
        var keyId = alternateKey?.KeyId ?? "key-2026";
        var key = alternateKey?.Key ?? Convert.ToBase64String(
            Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        return new PaymentCredentialProtector(CreateConfiguration(new Dictionary<string, string?>
        {
            ["PaymentCredentials:CurrentKeyId"] = keyId,
            [$"PaymentCredentials:Keys:{keyId}"] = key
        }));
    }

    private static async Task<AppDbContext> CreateDatabaseAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        var db = new AppDbContext(options);
        db.Companies.AddRange(
            new Company
            {
                Id = 1,
                BusinessName = "Empresa uno",
                Ruc = "20111111111",
                IsActive = true,
                RegistrationDate = DateTime.UtcNow
            },
            new Company
            {
                Id = 2,
                BusinessName = "Empresa dos",
                Ruc = "20222222222",
                IsActive = true,
                RegistrationDate = DateTime.UtcNow
            });
        await db.SaveChangesAsync();
        return db;
    }
}
