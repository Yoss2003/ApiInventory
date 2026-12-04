using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace InventoryAPI.Security;

public sealed record PaymentCredentialProtectionContext(
    int CompanyId,
    string ProviderCode,
    string Environment,
    string MerchantCode);

public interface IPaymentCredentialProtector
{
    bool IsConfigured { get; }
    bool IsProtected(string? envelope);
    string Protect(string plaintextJson, PaymentCredentialProtectionContext context);
    string Unprotect(string protectedEnvelope, PaymentCredentialProtectionContext context);
}

public sealed class PaymentCredentialProtectionException(string message) : Exception(message);

/// <summary>
/// Cifrado autenticado AES-256-GCM para secretos de afiliaciones de pago.
/// El AAD vincula el ciphertext a empresa, proveedor, ambiente y comercio.
/// </summary>
public sealed class PaymentCredentialProtector(IConfiguration configuration) : IPaymentCredentialProtector
{
    private const string EnvelopeVersion = "v1";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const string Purpose = "OmniStock.CompanyPaymentAccount.Credentials.v1";

    public bool IsConfigured
    {
        get
        {
            try
            {
                var (_, key) = GetCurrentKey();
                CryptographicOperations.ZeroMemory(key);
                return true;
            }
            catch (PaymentCredentialProtectionException)
            {
                return false;
            }
        }
    }

    public bool IsProtected(string? envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope)) return false;
        var parts = envelope.Split('.');
        if (parts.Length != 5 ||
            parts[0] != EnvelopeVersion ||
            !IsValidKeyId(parts[1]) ||
            !TryDecode(parts[2], out var nonce) || nonce.Length != NonceLength ||
            !TryDecode(parts[3], out var tag) || tag.Length != TagLength ||
            !TryDecode(parts[4], out var ciphertext) || ciphertext.Length == 0)
            return false;

        try
        {
            var key = GetKey(parts[1]);
            CryptographicOperations.ZeroMemory(key);
            return true;
        }
        catch (PaymentCredentialProtectionException)
        {
            return false;
        }
    }

    public string Protect(string plaintextJson, PaymentCredentialProtectionContext context)
    {
        if (string.IsNullOrWhiteSpace(plaintextJson))
            throw new PaymentCredentialProtectionException("No se recibieron credenciales para proteger.");

        ValidateContext(context);
        var (keyId, key) = GetCurrentKey();
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var plaintext = Encoding.UTF8.GetBytes(plaintextJson);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagLength];
        var associatedData = BuildAssociatedData(context);

        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
            return string.Join('.',
                EnvelopeVersion,
                keyId,
                Encode(nonce),
                Encode(tag),
                Encode(ciphertext));
        }
        catch (CryptographicException)
        {
            throw new PaymentCredentialProtectionException("No se pudieron proteger las credenciales de pago.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(associatedData);
        }
    }

    public string Unprotect(string protectedEnvelope, PaymentCredentialProtectionContext context)
    {
        ValidateContext(context);
        if (string.IsNullOrWhiteSpace(protectedEnvelope))
            throw new PaymentCredentialProtectionException("No hay credenciales protegidas.");

        var parts = protectedEnvelope.Split('.');
        if (parts.Length != 5 || parts[0] != EnvelopeVersion || !IsValidKeyId(parts[1]) ||
            !TryDecode(parts[2], out var nonce) || nonce.Length != NonceLength ||
            !TryDecode(parts[3], out var tag) || tag.Length != TagLength ||
            !TryDecode(parts[4], out var ciphertext) || ciphertext.Length == 0)
            throw new PaymentCredentialProtectionException("El formato de las credenciales protegidas no es válido.");

        var key = GetKey(parts[1]);
        var plaintext = new byte[ciphertext.Length];
        var associatedData = BuildAssociatedData(context);

        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return new UTF8Encoding(false, true).GetString(plaintext);
        }
        catch (CryptographicException)
        {
            throw new PaymentCredentialProtectionException("No se pudieron autenticar las credenciales protegidas.");
        }
        catch (DecoderFallbackException)
        {
            throw new PaymentCredentialProtectionException("El contenido protegido no contiene texto UTF-8 válido.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(associatedData);
        }
    }

    private (string KeyId, byte[] Key) GetCurrentKey()
    {
        var keyId = configuration["PaymentCredentials:CurrentKeyId"]?.Trim();
        if (!IsValidKeyId(keyId))
            throw new PaymentCredentialProtectionException("No está configurada una clave activa para credenciales de pago.");

        return (keyId!, GetKey(keyId!));
    }

    private byte[] GetKey(string keyId)
    {
        var encoded = configuration[$"PaymentCredentials:Keys:{keyId}"];
        if (string.IsNullOrWhiteSpace(encoded))
            throw new PaymentCredentialProtectionException("No está disponible la clave requerida para credenciales de pago.");

        try
        {
            var key = Convert.FromBase64String(encoded);
            if (key.Length != KeyLength)
            {
                CryptographicOperations.ZeroMemory(key);
                throw new PaymentCredentialProtectionException("La clave de credenciales de pago debe contener exactamente 32 bytes.");
            }

            return key;
        }
        catch (FormatException)
        {
            throw new PaymentCredentialProtectionException("La clave de credenciales de pago no está codificada correctamente.");
        }
    }

    private static byte[] BuildAssociatedData(PaymentCredentialProtectionContext context) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            Purpose,
            context.CompanyId,
            ProviderCode = context.ProviderCode.Trim().ToUpperInvariant(),
            Environment = context.Environment.Trim(),
            MerchantCode = context.MerchantCode.Trim()
        });

    private static void ValidateContext(PaymentCredentialProtectionContext context)
    {
        if (context is null || context.CompanyId <= 0 ||
            string.IsNullOrWhiteSpace(context.ProviderCode) ||
            string.IsNullOrWhiteSpace(context.Environment) ||
            string.IsNullOrWhiteSpace(context.MerchantCode))
            throw new PaymentCredentialProtectionException("El contexto de empresa y afiliación no es válido.");
    }

    private static bool IsValidKeyId(string? keyId) =>
        !string.IsNullOrWhiteSpace(keyId) &&
        keyId.Length <= 32 &&
        keyId.All(character =>
            character is >= 'a' and <= 'z' or
            >= 'A' and <= 'Z' or
            >= '0' and <= '9' or '-' or '_');

    private static string Encode(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryDecode(string value, out byte[] decoded)
    {
        decoded = [];
        try
        {
            var base64 = value.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '=');
            decoded = Convert.FromBase64String(base64);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
