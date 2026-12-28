// ConfigCrypto.cs
// 与旧版 share_video.py 的 config.enc 100% 字节级兼容：
// PBKDF2-HMAC-SHA256 (600,000 次迭代) + HMAC-SHA256-CTR 流加密 + Encrypt-then-MAC
using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;

namespace ContextToolbox
{
    [DataContract]
    internal class EncryptedBlob
    {
        [DataMember(Name = "v")] public int Version { get; set; }
        [DataMember(Name = "kdf")] public string Kdf { get; set; }
        [DataMember(Name = "iterations")] public int Iterations { get; set; }
        [DataMember(Name = "salt")] public string Salt { get; set; }
        [DataMember(Name = "nonce")] public string Nonce { get; set; }
        [DataMember(Name = "ct")] public string Ciphertext { get; set; }
        [DataMember(Name = "mac")] public string Mac { get; set; }
    }

    internal static class ConfigCrypto
    {
        public const int DefaultIterations = 600000;

        /// <summary>
        /// 手动实现 RFC 2898 PBKDF2-HMAC-SHA256，确保在所有 .NET Framework 4.0+ 环境下运行且与 Python hashlib.pbkdf2_hmac 完全一致。
        /// </summary>
        static byte[] Pbkdf2Sha256(byte[] password, byte[] salt, int iterations, int dkLen)
        {
            const int hLen = 32;
            int blockCount = (dkLen + hLen - 1) / hLen;
            byte[] dk = new byte[blockCount * hLen];

            using (var hmac = new HMACSHA256(password))
            {
                byte[] saltAndIndex = new byte[salt.Length + 4];
                Buffer.BlockCopy(salt, 0, saltAndIndex, 0, salt.Length);

                for (int i = 1; i <= blockCount; i++)
                {
                    saltAndIndex[salt.Length]     = (byte)(i >> 24);
                    saltAndIndex[salt.Length + 1] = (byte)(i >> 16);
                    saltAndIndex[salt.Length + 2] = (byte)(i >> 8);
                    saltAndIndex[salt.Length + 3] = (byte)(i);

                    byte[] u = hmac.ComputeHash(saltAndIndex);
                    byte[] t = new byte[hLen];
                    Buffer.BlockCopy(u, 0, t, 0, hLen);

                    for (int iter = 1; iter < iterations; iter++)
                    {
                        u = hmac.ComputeHash(u);
                        for (int j = 0; j < hLen; j++) t[j] ^= u[j];
                    }

                    Buffer.BlockCopy(t, 0, dk, (i - 1) * hLen, hLen);
                }
            }

            byte[] result = new byte[dkLen];
            Buffer.BlockCopy(dk, 0, result, 0, dkLen);
            return result;
        }

        static void DeriveKeys(string password, byte[] salt, int iterations, out byte[] encKey, out byte[] macKey)
        {
            byte[] pwBytes = Encoding.UTF8.GetBytes(password ?? "");
            byte[] material = Pbkdf2Sha256(pwBytes, salt, iterations, 64);
            encKey = new byte[32];
            macKey = new byte[32];
            Buffer.BlockCopy(material, 0, encKey, 0, 32);
            Buffer.BlockCopy(material, 32, macKey, 0, 32);
        }

        static byte[] Keystream(byte[] encKey, byte[] nonce, int length)
        {
            byte[] outBuf = new byte[length];
            int written = 0;
            uint counter = 0;
            byte[] input = new byte[nonce.Length + 4];
            Buffer.BlockCopy(nonce, 0, input, 0, nonce.Length);

            using (var hmac = new HMACSHA256(encKey))
            {
                while (written < length)
                {
                    input[nonce.Length]     = (byte)(counter >> 24);
                    input[nonce.Length + 1] = (byte)(counter >> 16);
                    input[nonce.Length + 2] = (byte)(counter >> 8);
                    input[nonce.Length + 3] = (byte)(counter);
                    byte[] block = hmac.ComputeHash(input);
                    int take = Math.Min(block.Length, length - written);
                    Buffer.BlockCopy(block, 0, outBuf, written, take);
                    written += take;
                    counter++;
                }
            }
            return outBuf;
        }

        static byte[] ComputeMac(byte[] macKey, byte[] salt, byte[] nonce, byte[] ct)
        {
            byte[] data = new byte[salt.Length + nonce.Length + ct.Length];
            Buffer.BlockCopy(salt, 0, data, 0, salt.Length);
            Buffer.BlockCopy(nonce, 0, data, salt.Length, nonce.Length);
            Buffer.BlockCopy(ct, 0, data, salt.Length + nonce.Length, ct.Length);
            using (var hmac = new HMACSHA256(macKey))
                return hmac.ComputeHash(data);
        }

        static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static byte[] EncryptBytes(byte[] plain, string password)
        {
            byte[] salt = new byte[16];
            byte[] nonce = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(salt);
                rng.GetBytes(nonce);
            }

            byte[] encKey, macKey;
            DeriveKeys(password, salt, DefaultIterations, out encKey, out macKey);
            byte[] stream = Keystream(encKey, nonce, plain.Length);
            byte[] ct = new byte[plain.Length];
            for (int i = 0; i < plain.Length; i++) ct[i] = (byte)(plain[i] ^ stream[i]);

            byte[] mac = ComputeMac(macKey, salt, nonce, ct);
            var blob = new EncryptedBlob
            {
                Version = 1,
                Kdf = "pbkdf2-sha256",
                Iterations = DefaultIterations,
                Salt = Convert.ToBase64String(salt),
                Nonce = Convert.ToBase64String(nonce),
                Ciphertext = Convert.ToBase64String(ct),
                Mac = Convert.ToBase64String(mac)
            };

            var ser = new DataContractJsonSerializer(typeof(EncryptedBlob));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, blob);
                return ms.ToArray();
            }
        }

        public static byte[] DecryptBytes(byte[] blobBytes, string password)
        {
            if (blobBytes == null || blobBytes.Length == 0) return null;
            int offset = 0;
            if (blobBytes.Length >= 3 && blobBytes[0] == 0xEF && blobBytes[1] == 0xBB && blobBytes[2] == 0xBF)
                offset = 3;

            EncryptedBlob blob;
            var ser = new DataContractJsonSerializer(typeof(EncryptedBlob));
            using (var ms = new MemoryStream(blobBytes, offset, blobBytes.Length - offset))
                blob = (EncryptedBlob)ser.ReadObject(ms);

            if (blob == null || string.IsNullOrEmpty(blob.Salt) || string.IsNullOrEmpty(blob.Nonce)
                || string.IsNullOrEmpty(blob.Ciphertext) || string.IsNullOrEmpty(blob.Mac))
                return null;

            byte[] salt = Convert.FromBase64String(blob.Salt);
            byte[] nonce = Convert.FromBase64String(blob.Nonce);
            byte[] ct = Convert.FromBase64String(blob.Ciphertext);
            byte[] mac = Convert.FromBase64String(blob.Mac);

            byte[] encKey, macKey;
            DeriveKeys(password, salt, blob.Iterations > 0 ? blob.Iterations : DefaultIterations, out encKey, out macKey);
            byte[] expected = ComputeMac(macKey, salt, nonce, ct);
            if (!FixedTimeEquals(expected, mac))
                return null;

            byte[] stream = Keystream(encKey, nonce, ct.Length);
            byte[] plain = new byte[ct.Length];
            for (int i = 0; i < ct.Length; i++) plain[i] = (byte)(ct[i] ^ stream[i]);
            return plain;
        }
    }
}
