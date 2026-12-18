using System.Security.Cryptography;

namespace Companion.Api.Features.Billing;

internal static class PayfastTokenProtection
{
    public static string Protect(Guid token, Guid checkoutId, string configuredKey)
    {
        var key = Convert.FromBase64String(configuredKey);
        try
        {
            Span<byte> protectedToken = stackalloc byte[12 + 16 + 16];
            var nonce = protectedToken[..12];
            RandomNumberGenerator.Fill(nonce);
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(nonce, token.ToByteArray(), protectedToken[28..], protectedToken[12..28], checkoutId.ToByteArray());
            return Convert.ToBase64String(protectedToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
