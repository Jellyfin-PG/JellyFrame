using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.JellyFrame.Services
{
    /// <summary>
    /// Post-quantum symmetric key vault for AI provider API keys.
    /// Uses a 512-bit server master secret with HKDF-SHA512 to derive a 256-bit
    /// AES-256-GCM key (128-bit post-quantum security margin under Grover's algorithm).
    /// </summary>
    public static class AiKeyVault
    {
        private const string Prefix = "pqv1:";
        private static readonly byte[] DomainInfo = Encoding.UTF8.GetBytes("JellyFrame-AiKeyVault-AES256GCM-v1");
        private static readonly object _keyLock = new();

        public static string Encrypt(string plaintext, IApplicationPaths paths)
        {
            if (string.IsNullOrEmpty(plaintext))
                return string.Empty;

            byte[] key = DeriveAes256Key(paths);
            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] cipher = new byte[plainBytes.Length];
            byte[] tag = new byte[16];

            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(nonce, plainBytes, cipher, tag);
            }

            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plainBytes);

            byte[] packed = new byte[nonce.Length + tag.Length + cipher.Length];
            Buffer.BlockCopy(nonce, 0, packed, 0, nonce.Length);
            Buffer.BlockCopy(tag, 0, packed, nonce.Length, tag.Length);
            Buffer.BlockCopy(cipher, 0, packed, nonce.Length + tag.Length, cipher.Length);

            return Prefix + Convert.ToBase64String(packed);
        }

        public static string Decrypt(string encrypted, IApplicationPaths paths)
        {
            if (string.IsNullOrWhiteSpace(encrypted))
                return string.Empty;

            if (!encrypted.StartsWith(Prefix, StringComparison.Ordinal))
                return string.Empty;

            byte[] packed;
            try
            {
                packed = Convert.FromBase64String(encrypted.Substring(Prefix.Length));
            }
            catch
            {
                return string.Empty;
            }

            if (packed.Length < 28)
                return string.Empty;

            byte[] nonce = new byte[12];
            byte[] tag = new byte[16];
            byte[] cipher = new byte[packed.Length - 28];

            Buffer.BlockCopy(packed, 0, nonce, 0, 12);
            Buffer.BlockCopy(packed, 12, tag, 0, 16);
            Buffer.BlockCopy(packed, 28, cipher, 0, cipher.Length);

            byte[] key = DeriveAes256Key(paths);
            byte[] plain = new byte[cipher.Length];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, cipher, tag, plain);
                return Encoding.UTF8.GetString(plain);
            }
            catch
            {
                return string.Empty;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        public static string MaskHint(string key)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            if (key.Length <= 6) return "******";
            return "..." + key.Substring(key.Length - 4);
        }

        private static byte[] DeriveAes256Key(IApplicationPaths paths)
        {
            byte[] master = LoadOrCreateMasterSecret(paths);
            byte[] salt = SHA512.HashData(Encoding.UTF8.GetBytes(Environment.MachineName + "|" + (paths?.DataPath ?? "")));
            try
            {
                return HKDF.DeriveKey(HashAlgorithmName.SHA512, master, 32, salt, DomainInfo);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(master);
            }
        }

        private static byte[] LoadOrCreateMasterSecret(IApplicationPaths paths)
        {
            var root = paths != null && !string.IsNullOrWhiteSpace(paths.DataPath)
                ? Path.Combine(paths.DataPath, "JellyFrame")
                : Path.Combine(Path.GetTempPath(), "JellyFrame");

            Directory.CreateDirectory(root);
            var keyPath = Path.Combine(root, ".jf_ai_vault.key");

            lock (_keyLock)
            {
                if (File.Exists(keyPath))
                {
                    var existing = File.ReadAllBytes(keyPath);
                    if (existing.Length >= 64)
                        return existing;
                }

                byte[] secret = RandomNumberGenerator.GetBytes(64); // 512-bit root secret
                File.WriteAllBytes(keyPath, secret);
                return secret;
            }
        }
    }
}
