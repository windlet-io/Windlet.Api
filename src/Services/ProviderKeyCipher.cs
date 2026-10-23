using System.Security.Cryptography;
using System.Text;

namespace Services;

/// <summary>
/// DECRYPT-ONLY: an account's own model provider key, as Synion.Accounting encrypted it (AES-256-GCM, base64 of nonce|tag|ciphertext,
/// the components' Cipher.cs byte for byte), with the same ENCRYPTION_KEY the components hold (2026-10-06, Synion.Docs#1). Used by
/// the director on the page, which runs on the account's own key when it has one; this host never encrypts, never stores and
/// never logs a key, and a key that cannot be read is null, never an exception that could carry it.
/// </summary>
public static class ProviderKeyCipher
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static string? TryDecrypt(string? base64Key, string? ciphertext)
    {
        if (string.IsNullOrWhiteSpace(base64Key) || string.IsNullOrWhiteSpace(ciphertext)) return null;
        try
        {
            var key = Convert.FromBase64String(base64Key);
            if (key.Length != 32) return null;
            var payload = Convert.FromBase64String(ciphertext);
            if (payload.Length <= NonceSize + TagSize) return null;
            var plaintext = new byte[payload.Length - NonceSize - TagSize];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(payload.AsSpan(0, NonceSize), payload.AsSpan(NonceSize + TagSize), payload.AsSpan(NonceSize, TagSize), plaintext);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }
}
