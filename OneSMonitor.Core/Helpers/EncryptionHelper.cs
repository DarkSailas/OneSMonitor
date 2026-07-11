using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace OneSMonitor.Core.Helpers
{
    public static class EncryptionHelper
    {
        // 32-байтовый ключ для AES-256 (SEC-03)
        private static byte[] Key => Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable("ONESMONITOR_ENCRYPTION_KEY") ?? "OneSMonitor_SecureKey_2026_0218!"); 
        // 16-байтовый вектор IV для AES
        private static byte[] Iv => Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable("ONESMONITOR_ENCRYPTION_IV") ?? "1SMonitor_InitV1"); 

        public static string Encrypt(string plainText)
        {
            if (string.IsNullOrWhiteSpace(plainText)) return plainText;
            if (plainText.StartsWith("ENC:")) return plainText; // Уже зашифровано — пропускаем

            using (var aes = Aes.Create())
            {
                aes.Key = Key;
                aes.IV = Iv;

                var encryptor = aes.CreateEncryptor(aes.Key, aes.IV);
                using (var ms = new MemoryStream())
                {
                    using (var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write))
                    {
                        using (var sw = new StreamWriter(cs))
                        {
                            sw.Write(plainText);
                        }
                    }
                    return "ENC:" + Convert.ToBase64String(ms.ToArray());
                }
            }
        }

        public static string Decrypt(string cipherText)
        {
            if (string.IsNullOrWhiteSpace(cipherText) || !cipherText.StartsWith("ENC:")) return cipherText;

            try
            {
                var base64 = cipherText.Substring(4);
                var buffer = Convert.FromBase64String(base64);

                using (var aes = Aes.Create())
                {
                    aes.Key = Key;
                    aes.IV = Iv;

                    var decryptor = aes.CreateDecryptor(aes.Key, aes.IV);
                    using (var ms = new MemoryStream(buffer))
                    {
                        using (var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read))
                        {
                            using (var sr = new StreamReader(cs))
                            {
                                return sr.ReadToEnd();
                            }
                        }
                    }
                }
            }
            catch
            {
                return cipherText; // Возвращаем как есть, если расшифровка не удалась или строка не была зашифрована
            }
        }
    }
}
