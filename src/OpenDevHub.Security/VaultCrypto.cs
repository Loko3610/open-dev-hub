using System.Security.Cryptography;
using System.Text;

namespace OpenDevHub.Security;

/// <summary>
/// Envelope encryption helpers: PBKDF2-HMAC-SHA256 KEK + AES-256-GCM authenticated encryption.
/// </summary>
public static class VaultCrypto
{
    public const int KeyBytes = 32;
    public const int SaltBytes = 32;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int DefaultPbkdf2Iterations = 600_000;

    public static byte[] GenerateRandomBytes(int count) => RandomNumberGenerator.GetBytes(count);

    public static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt, int iterations = DefaultPbkdf2Iterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            KeyBytes);
    }

    public static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData = default)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagBytes];

        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);

        var packed = new byte[NonceBytes + TagBytes + ciphertext.Length];
        nonce.CopyTo(packed, 0);
        tag.CopyTo(packed, NonceBytes);
        ciphertext.CopyTo(packed, NonceBytes + TagBytes);
        return packed;
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> packed, ReadOnlySpan<byte> associatedData = default)
    {
        if (packed.Length < NonceBytes + TagBytes)
            throw new CryptographicException("Encrypted payload is truncated.");

        var nonce = packed[..NonceBytes];
        var tag = packed[NonceBytes..(NonceBytes + TagBytes)];
        var ciphertext = packed[(NonceBytes + TagBytes)..];
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(key, TagBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        return plaintext;
    }

    public static string MaskSecret(string secret)
    {
        if (string.IsNullOrEmpty(secret))
            return "••••";

        if (secret.Length <= 8)
            return $"••••{secret[^Math.Min(2, secret.Length)..]}";

        var prefixLen = secret.StartsWith("gho_", StringComparison.Ordinal) ||
                        secret.StartsWith("ghp_", StringComparison.Ordinal) ||
                        secret.StartsWith("sk-", StringComparison.Ordinal)
            ? Math.Min(4, secret.Length - 4)
            : 2;

        return $"{secret[..prefixLen]}••••{secret[^4..]}";
    }
}
