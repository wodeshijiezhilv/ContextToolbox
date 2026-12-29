// SelfTestRunner.cs
// 轻量级 csc.exe 零第三方依赖自测套件：
// 覆盖 ConfigCrypto、AtomicFileStore(.bak 回退)、S3Client SigV4 预签名、
// ChunkStreamEngine 切片/中文文件名/同名防覆盖/SHA-256 篡改拦截/小文件单卷直传、DPAPI 往返校验
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;

namespace ContextToolbox.SelfTests
{
    [DataContract]
    internal class SampleStoreDto
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "count")] public int Count { get; set; }
    }

    internal static class SelfTestRunner
    {
        static int _passed;
        static int _failed;

        static void RunTest(string name, Action body)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                body();
                sw.Stop();
                _passed++;
                Console.WriteLine("  [PASS] {0} ({1} ms)", name, sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sw.Stop();
                _failed++;
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("  [FAIL] {0}: {1}", name, ex.Message);
                Console.ResetColor();
            }
        }

        static void AssertTrue(bool cond, string msg)
        {
            if (!cond) throw new Exception("Assertion failed: " + msg);
        }

        static void AssertEqual(string expected, string actual, string msg)
        {
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
                throw new Exception(string.Format("{0} (expected='{1}', actual='{2}')", msg, expected, actual));
        }

        static void TestConfigCryptoRoundtripAndTamper()
        {
            byte[] plain = Encoding.UTF8.GetBytes("{\"bucket\":\"test-桶\",\"secret\":\"s3cr3t-密钥-123\"}");
            byte[] enc = ConfigCrypto.EncryptBytes(plain, "MyStrongPass!2026");
            byte[] dec = ConfigCrypto.DecryptBytes(enc, "MyStrongPass!2026");
            AssertEqual(Encoding.UTF8.GetString(plain), Encoding.UTF8.GetString(dec), "ConfigCrypto roundtrip mismatch");

            byte[] wrongDec = ConfigCrypto.DecryptBytes(enc, "WrongPass");
            AssertTrue(wrongDec == null, "Wrong password must fail MAC verification (return null)");

            // 篡改密文 JSON 中的密文字节
            string json = Encoding.UTF8.GetString(enc);
            int idx = json.IndexOf("\"ct\":\"", StringComparison.Ordinal);
            AssertTrue(idx > 0, "Encrypted blob should contain ct field");
            char origChar = json[idx + 6];
            char flipped = origChar == 'A' ? 'B' : 'A';
            string tampered = json.Substring(0, idx + 6) + flipped + json.Substring(idx + 7);
            byte[] tamperDec = null;
            bool tamperRejected = false;
            try
            {
                tamperDec = ConfigCrypto.DecryptBytes(Encoding.UTF8.GetBytes(tampered), "MyStrongPass!2026");
                tamperRejected = (tamperDec == null);
            }
            catch { tamperRejected = true; }
            AssertTrue(tamperRejected, "Tampered ciphertext must fail MAC verification");
        }

        static void TestAtomicFileStoreAndBakFallback()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "ctb_selftest_atomic_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string path = Path.Combine(tmpDir, "state.json");
                AtomicFileStore.WriteJson(path, new SampleStoreDto { Name = "v1-初版", Count = 1 });
                AtomicFileStore.WriteJson(path, new SampleStoreDto { Name = "v2-新版", Count = 2 });

                var ok = AtomicFileStore.ReadJsonWithBak<SampleStoreDto>(path);
                AssertTrue(ok != null && ok.Name == "v2-新版" && ok.Count == 2, "ReadJsonWithBak should read latest v2");

                // 破坏主文件，验证自动回退 .bak
                File.WriteAllText(path, "{corrupted-json", Encoding.UTF8);
                var recovered = AtomicFileStore.ReadJsonWithBak<SampleStoreDto>(path);
                AssertTrue(recovered != null && recovered.Name == "v1-初版" && recovered.Count == 1, "ReadJsonWithBak should recover from .bak when primary is corrupted");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        static void TestS3ClientSigV4AndAddressing()
        {
            var cfgPath = new AppConfig
            {
                CloudProvider = "altare",
                CloudPathStyle = true,
                Endpoint = "https://u3.altare.global",
                Bucket = "demo-bucket",
                Region = "auto",
                AccessKey = "AKIA_TEST_KEY",
                SecretKey = "SECRET_TEST_VALUE"
            };
            var s3Path = new S3Client(cfgPath);
            string urlPath = s3Path.GeneratePresignedUrl("d7/测试目录/滑雪.mp4", 7);
            AssertTrue(urlPath.StartsWith("https://u3.altare.global/demo-bucket/d7/", StringComparison.Ordinal), "Path-Style URL prefix invalid: " + urlPath);
            AssertTrue(urlPath.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256"), "Missing AWS4-HMAC-SHA256 algorithm");
            AssertTrue(urlPath.Contains("X-Amz-Signature="), "Missing X-Amz-Signature");
            AssertTrue(urlPath.Contains("%E6%BB%91%E9%9B%AA.mp4"), "Chinese filename must be UTF-8 percent-encoded");

            var cfgVhost = cfgPath.Clone();
            cfgVhost.CloudPathStyle = false;
            cfgVhost.Endpoint = "https://s3.us-east-1.amazonaws.com";
            cfgVhost.Region = "us-east-1";
            var s3Vhost = new S3Client(cfgVhost);
            string urlVhost = s3Vhost.GeneratePresignedUrl("keep/video.mp4", 3);
            AssertTrue(urlVhost.StartsWith("https://demo-bucket.s3.us-east-1.amazonaws.com/keep/video.mp4?", StringComparison.Ordinal),
                "Virtual-Hosted URL prefix invalid: " + urlVhost);
        }

        static void TestChunkSplitMergeChineseCollisionAndTamper()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "ctb_selftest_chunk_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string partsDir = Path.Combine(tmpDir, "parts");
            string inboxDir = Path.Combine(tmpDir, "inbox");
            Directory.CreateDirectory(partsDir);
            Directory.CreateDirectory(inboxDir);
            try
            {
                // 生成 2.3 MB 伪随机数据并带中文文件名
                string srcPath = Path.Combine(tmpDir, "滑雪录像_测试文件.bin");
                byte[] srcBytes = new byte[2300 * 1024 + 137];
                new Random(20261229).NextBytes(srcBytes);
                File.WriteAllBytes(srcPath, srcBytes);

                // 1) 按固定 4 份切片 + 清单序列化/反序列化
                var mf = ChunkStreamEngine.SplitFile(srcPath, partsDir, true, 4, 0, true, CancellationToken.None, null);
                AssertTrue(mf.Chunks != null && mf.Chunks.Count == 4, "Should split into 4 chunks");
                string mfJson = ChunkStreamEngine.SerializeManifest(mf);
                var parsed = ChunkStreamEngine.ParseManifestJson(mfJson);
                AssertEqual(mf.TotalSha256, parsed.TotalSha256, "Parsed manifest SHA-256 mismatch");

                string notReady;
                AssertTrue(ChunkStreamEngine.VerifyPartsReadyToMerge(parsed, partsDir, out notReady), "Parts should be ready: " + notReady);

                // 2) 首次合并校验
                string merged1 = ChunkStreamEngine.MergeAndVerify(parsed, partsDir, inboxDir, false, CancellationToken.None, null);
                AssertTrue(File.Exists(merged1), "Merged file must exist");
                byte[] mergedBytes = File.ReadAllBytes(merged1);
                AssertTrue(mergedBytes.Length == srcBytes.Length, "Merged length mismatch");
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    string actualSha = BitConverter.ToString(sha.ComputeHash(mergedBytes)).Replace("-", "").ToLowerInvariant();
                    AssertEqual(mf.TotalSha256, actualSha, "Merged SHA-256 mismatch");
                }

                // 3) 同名防覆盖（再次合并应生成 _接收1 后缀而不覆盖原文件）
                string merged2 = ChunkStreamEngine.MergeAndVerify(parsed, partsDir, inboxDir, false, CancellationToken.None, null);
                AssertTrue(!string.Equals(merged1, merged2, StringComparison.OrdinalIgnoreCase), "Duplicate receive must not overwrite existing file");
                AssertTrue(Path.GetFileName(merged2).Contains("_接收"), "Duplicate file should contain _接收 suffix: " + merged2);

                // 4) 小文件单卷零复制清单
                var singleMf = ChunkStreamEngine.BuildSingleFileManifest(srcPath, CancellationToken.None, null);
                AssertTrue(singleMf.Chunks.Count == 1 && singleMf.ChunkMode == "single", "Single manifest should have 1 chunk");
                AssertEqual(mf.TotalSha256, singleMf.TotalSha256, "Single manifest SHA-256 should equal split SHA-256");

                // 5) 尾包并包算法（6GB 按 600MB 应并入前一包避免碎尾）
                long sixGb = 6L * 1024 * 1024 * 1024;
                long mb600 = 600L * 1024 * 1024;
                var sizesWithMerge = ChunkStreamEngine.ComputeSplitSizes(sixGb, false, 10, mb600, true);
                var sizesNoMerge = ChunkStreamEngine.ComputeSplitSizes(sixGb, false, 10, mb600, false);
                AssertTrue(sizesWithMerge.Count == 10 && sizesNoMerge.Count == 11,
                    string.Format("6GB/600MB tail merge expected 10 vs 11, got {0} vs {1}", sizesWithMerge.Count, sizesNoMerge.Count));

                // 6) 分卷损坏必须被 SHA-256 拦截
                string part1Path = Path.Combine(partsDir, parsed.Chunks[0].PartName);
                byte[] p1 = File.ReadAllBytes(part1Path);
                p1[p1.Length / 2] ^= 0xFF;
                File.WriteAllBytes(part1Path, p1);
                bool tamperCaught = false;
                try { ChunkStreamEngine.MergeAndVerify(parsed, partsDir, inboxDir, false, CancellationToken.None, null); }
                catch (Exception ex) { tamperCaught = ex.Message.Contains("SHA-256"); }
                AssertTrue(tamperCaught, "Corrupted chunk must be rejected by SHA-256 verification");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        static void TestDpapiAndWebDavPresets()
        {
            string secret = "AppPass_坚果云_!@#$%^&*()_2026";
            string enc = DpapiHelper.Protect(secret);
            AssertTrue(enc.StartsWith("dpapi:v1:", StringComparison.Ordinal), "DPAPI output must carry dpapi:v1: prefix");
            string dec = DpapiHelper.Unprotect(enc);
            AssertEqual(secret, dec, "DPAPI roundtrip mismatch");

            AssertTrue(WebDavPresets.All.Length >= 5, "WebDAV presets should include at least 5 entries");
            bool hasInfini = false, hasJianguo = false;
            foreach (var p in WebDavPresets.All)
            {
                if (string.Equals(p.Id, "infinicloud", StringComparison.OrdinalIgnoreCase)) hasInfini = true;
                if (string.Equals(p.Id, "jianguoyun", StringComparison.OrdinalIgnoreCase)) hasJianguo = true;
            }
            AssertTrue(hasInfini && hasJianguo, "WebDAV presets must include InfiniCLOUD and Jianguoyun");
        }

        public static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.WriteLine("=== ContextToolbox 核心模块自测套件 ===");
            RunTest("ConfigCrypto PBKDF2-SHA256 往返 + 错密/篡改拦截", TestConfigCryptoRoundtripAndTamper);
            RunTest("AtomicFileStore 原子写 + 主文件损坏 .bak 回退", TestAtomicFileStoreAndBakFallback);
            RunTest("S3Client SigV4 预签名 (Path-Style / Virtual-Hosted / 中文编码)", TestS3ClientSigV4AndAddressing);
            RunTest("ChunkStreamEngine 切片/中文名/同名防覆盖/小文件单卷/尾包并包/SHA-256 拦截", TestChunkSplitMergeChineseCollisionAndTamper);
            RunTest("DpapiHelper 本机加密往返 & WebDAV 预设目录", TestDpapiAndWebDavPresets);

            Console.WriteLine("");
            Console.WriteLine("自测结果：通过 {0} 项，失败 {1} 项。", _passed, _failed);
            return _failed == 0 ? 0 : 1;
        }
    }
}
