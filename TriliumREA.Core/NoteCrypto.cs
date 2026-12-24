using System.Security.Cryptography;
using System.Text;

namespace TriliumREA;

/// <summary>
/// Cifratura locale per note protette: AES-256-GCM con derivazione chiave PBKDF2-SHA256.
/// Nessuna password viene salvata su disco.
/// </summary>
public static class NoteCrypto
{
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 100_000;
    private const string Prefix = "TRILIUMREA-GCM1:";

    public static string Encrypt(string plaintext, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("La password non può essere vuota.", nameof(passphrase));

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] key = DeriveKey(passphrase, salt);
        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        byte[] cipherBytes = new byte[plainBytes.Length];
        byte[] tag = new byte[TagSize];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

            byte[] combined = new byte[SaltSize + NonceSize + TagSize + cipherBytes.Length];
            Buffer.BlockCopy(salt, 0, combined, 0, SaltSize);
            Buffer.BlockCopy(nonce, 0, combined, SaltSize, NonceSize);
            Buffer.BlockCopy(tag, 0, combined, SaltSize + NonceSize, TagSize);
            Buffer.BlockCopy(cipherBytes, 0, combined, SaltSize + NonceSize + TagSize, cipherBytes.Length);
            return Prefix + Convert.ToBase64String(combined);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static bool TryDecrypt(string payload, string passphrase, out string plaintext)
    {
        plaintext = "";
        if (string.IsNullOrWhiteSpace(payload) || string.IsNullOrEmpty(passphrase))
            return false;

        if (!payload.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        byte[] combined;
        try
        {
            combined = Convert.FromBase64String(payload[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return false;
        }

        int headerSize = SaltSize + NonceSize + TagSize;
        if (combined.Length < headerSize)
            return false;

        byte[] salt = combined[..SaltSize];
        byte[] nonce = combined[SaltSize..(SaltSize + NonceSize)];
        byte[] tag = combined[(SaltSize + NonceSize)..headerSize];
        byte[] cipherBytes = combined[headerSize..];
        byte[] key = DeriveKey(passphrase, salt);
        byte[] plainBytes = new byte[cipherBytes.Length];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes);
            plaintext = Encoding.UTF8.GetString(plainBytes);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
}
