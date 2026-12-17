using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BridgeKit.Services;

/// <summary>
/// The saved sign-in, protected by a passphrase the user chooses.
///
/// How it works: the passphrase is stretched with PBKDF2-HMAC-SHA256 (210,000 rounds) over a
/// random 16-byte salt, giving a 256-bit key. The sign-in JSON is sealed with AES-256-GCM under
/// that key with a fresh 12-byte nonce on every save. The file on disk holds only the salt, the
/// nonce, the iteration count and the ciphertext: the passphrase and the plaintext sign-in are
/// never written anywhere. A wrong passphrase fails the GCM tag check, so there is no way to
/// "half open" the file.
/// </summary>
public static class SecretVault
{
    public const int DefaultIterations = 210_000;
    private const int KeySize = 32;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private sealed class Envelope
    {
        public int v { get; set; } = 1;
        public string kdf { get; set; } = "pbkdf2-sha256";
        public int iter { get; set; } = DefaultIterations;
        public string salt { get; set; } = "";
        public string nonce { get; set; } = "";
        public string data { get; set; } = "";
    }

    public sealed record Payload(string RunKey, string UpdateToken);

    public static string FilePath => Path.Combine(SettingsStore.ConfigDir, "signin.vault.json");

    public static bool Exists => File.Exists(FilePath);

    public static (byte[] Key, byte[] Salt, int Iterations) Derive(string passphrase, byte[]? salt = null, int iterations = DefaultIterations)
    {
        var useSalt = salt ?? RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            useSalt,
            iterations,
            HashAlgorithmName.SHA256,
            KeySize);
        return (key, useSalt, iterations);
    }

    public static void Save(byte[] key, byte[] salt, int iterations, Payload payload)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag);
        }

        var combined = new byte[cipher.Length + tag.Length];
        Buffer.BlockCopy(cipher, 0, combined, 0, cipher.Length);
        Buffer.BlockCopy(tag, 0, combined, cipher.Length, tag.Length);

        var envelope = new Envelope
        {
            iter = iterations,
            salt = Convert.ToBase64String(salt),
            nonce = Convert.ToBase64String(nonce),
            data = Convert.ToBase64String(combined),
        };

        Directory.CreateDirectory(SettingsStore.ConfigDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(envelope, new JsonSerializerOptions { WriteIndented = true }));
        RestrictPermissions(FilePath);
    }

    public static (byte[] Key, byte[] Salt, int Iterations, Payload Payload)? Unlock(string passphrase)
    {
        var parts = ReadEnvelope();
        if (parts is null) return null;

        var (salt, iterations, nonce, cipher, tag) = parts.Value;
        var (key, _, _) = Derive(passphrase, salt, iterations);
        return Open(key, salt, iterations, nonce, cipher, tag);
    }

    /// <summary>Opens the vault with the key itself, for the copy the system keyring holds.</summary>
    public static (byte[] Key, byte[] Salt, int Iterations, Payload Payload)? UnlockWithKey(byte[] key)
    {
        if (key is null || key.Length != KeySize) return null;

        var parts = ReadEnvelope();
        if (parts is null) return null;

        var (salt, iterations, nonce, cipher, tag) = parts.Value;
        return Open(key, salt, iterations, nonce, cipher, tag);
    }

    private static (byte[] Salt, int Iterations, byte[] Nonce, byte[] Cipher, byte[] Tag)? ReadEnvelope()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;

            var envelope = JsonSerializer.Deserialize<Envelope>(File.ReadAllText(FilePath));
            if (envelope is null || string.IsNullOrWhiteSpace(envelope.data)) return null;

            var salt = Convert.FromBase64String(envelope.salt);
            var nonce = Convert.FromBase64String(envelope.nonce);
            var combined = Convert.FromBase64String(envelope.data);
            if (combined.Length <= TagSize) return null;

            var cipher = new byte[combined.Length - TagSize];
            var tag = new byte[TagSize];
            Buffer.BlockCopy(combined, 0, cipher, 0, cipher.Length);
            Buffer.BlockCopy(combined, cipher.Length, tag, 0, TagSize);

            var iterations = envelope.iter > 0 ? envelope.iter : DefaultIterations;
            return (salt, iterations, nonce, cipher, tag);
        }
        catch
        {
            return null;
        }
    }

    private static (byte[] Key, byte[] Salt, int Iterations, Payload Payload)? Open(
        byte[] key, byte[] salt, int iterations, byte[] nonce, byte[] cipher, byte[] tag)
    {
        try
        {
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(nonce, cipher, tag, plain);
            }

            var payload = JsonSerializer.Deserialize<Payload>(plain);
            if (payload is null) return null;

            return (key, salt, iterations, payload);
        }
        catch (CryptographicException)
        {
            // Wrong passphrase or wrong key: the authentication tag did not verify.
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static void Delete()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch
        {
            // Nothing else to do: the caller tells the user to sign in again.
        }
    }

    private static void RestrictPermissions(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch
        {
            // Best effort.
        }
    }
}
