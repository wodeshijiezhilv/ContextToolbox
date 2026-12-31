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

        static void TestHttpSend302RedirectAndAuthStrip()
        {
            // 模拟 Microsoft Graph /content 的 302 跨源重定向（127.0.0.1 -> localhost），验证不仅跟跳拿到正文，且剥离 Authorization 头
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            bool secondSawAuth = false;
            var srvThread = new Thread(() =>
            {
                try
                {
                    for (int reqNo = 0; reqNo < 2; reqNo++)
                    {
                        using (var client = listener.AcceptTcpClient())
                        using (var ns = client.GetStream())
                        {
                            client.ReceiveTimeout = 5000;
                            byte[] buf = new byte[4096];
                            int n = ns.Read(buf, 0, buf.Length);
                            string reqTxt = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                            if (reqTxt.StartsWith("GET /step1", StringComparison.Ordinal))
                            {
                                string resp = "HTTP/1.1 302 Found\r\nLocation: http://localhost:" + port + "/step2\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                byte[] rb = Encoding.ASCII.GetBytes(resp);
                                ns.Write(rb, 0, rb.Length);
                            }
                            else
                            {
                                if (reqTxt.IndexOf("Authorization:", StringComparison.OrdinalIgnoreCase) >= 0)
                                    secondSawAuth = true;
                                string body = "{\"device_id\":\"PC_TEST_01\",\"device_name\":\"测试机\"}";
                                byte[] bb = Encoding.UTF8.GetBytes(body);
                                string hdr = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + bb.Length + "\r\nConnection: close\r\n\r\n";
                                byte[] hb = Encoding.ASCII.GetBytes(hdr);
                                ns.Write(hb, 0, hb.Length);
                                ns.Write(bb, 0, bb.Length);
                            }
                        }
                    }
                }
                catch { }
            }) { IsBackground = true };
            srvThread.Start();
            try
            {
                System.Net.WebHeaderCollection rh;
                var hdrs = new Dictionary<string, string> { { "Authorization", "Bearer SECRET_TOKEN_123" } };
                byte[] res = CloudAuthClient.HttpSend("http://127.0.0.1:" + port + "/step1", "GET", null, hdrs, null, 8000, out rh);
                string txt = Encoding.UTF8.GetString(res);
                AssertTrue(txt.Contains("PC_TEST_01"), "HttpSend must follow 302 redirect and read body, got: " + txt);
                AssertTrue(!secondSawAuth, "Cross-host 302 redirect must strip Authorization header");
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        static void TestShareTextAndPauseGate()
        {
            var mf = new TransferManifestDto
            {
                Version = 1,
                TransferId = "test-share-001",
                FileName = "滑雪录像.mp4",
                TotalBytes = 12345,
                TotalSha256 = "abc123",
                ChunkMode = "count",
                Channel = "s3",
                Chunks = new List<TransferChunkDto>
                {
                    new TransferChunkDto { Index = 0, PartName = "滑雪录像.mp4.part1", Size = 12345, Sha256 = "abc123", DownloadUrl = "https://example.invalid/demo?sig=1" }
                }
            };
            string share = TransferShareText.EncodeManifest(mf);
            AssertTrue(share.StartsWith(TransferShareText.Prefix, StringComparison.Ordinal), "Share text must carry CTB-SHARE1 prefix");
            var decoded = TransferShareText.Decode("  " + share + "\r\n");
            AssertEqual(mf.FileName, decoded.FileName, "ShareText roundtrip filename mismatch");
            AssertEqual(mf.Chunks[0].DownloadUrl, decoded.Chunks[0].DownloadUrl, "ShareText roundtrip url mismatch");
            // plain JSON still decodes (compat)
            var plain = TransferShareText.Decode(ChunkStreamEngine.SerializeManifest(mf));
            AssertEqual(mf.TransferId, plain.TransferId, "Plain JSON manifest must still decode");

            // Pause gate: cancelled wait must throw promptly even while paused
            using (var gate = new ManualResetEventSlim(false))
            using (var cts = new CancellationTokenSource())
            {
                var th = new Thread(() =>
                {
                    try { TransferControls.WaitPause(gate, cts.Token); } catch (OperationCanceledException) { }
                }) { IsBackground = true };
                th.Start();
                Thread.Sleep(120);
                AssertTrue(th.IsAlive, "WaitPause must block while gate is reset");
                cts.Cancel();
                AssertTrue(th.Join(2000), "WaitPause must unblock promptly on cancellation");
            }
            // Fast-cancel registration smoke: already-cancelled token aborts tracked request immediately (Track must not throw)
            using (var cts2 = new CancellationTokenSource())
            {
                cts2.Cancel();
                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("http://127.0.0.1:1/never");
                using (TransferControls.Track(req, cts2.Token)) { }
            }
        }

        static void TestAutoUpdateRedirectAndShaParsing()
        {
            string hex = "d883cc20e96ae717a064290f0bd5d38037af10ffabbec414ac948c4d55f8852b";
            string sumsBom = "\uFEFF" + hex + "  *ContextToolbox-v1.1.2-win64-bin.zip\r\n" +
                             "984169d53c08ed3bc22d3c7ce04e459cb61b447e7602ad57f916db6a8eb4efd7  ContextToolbox_amd64-Setup.exe\r\n";
            AssertEqual(hex, AutoUpdateEngine.ParseExpectedSha256(sumsBom, "ContextToolbox-v1.1.2-win64-bin.zip"), "ParseExpectedSha256 must handle BOM and * prefix");

            // 验证资产匹配绝不会被可选侧车压缩包（如 MusicRecEngine-*-win64.zip / *-amd64-addon.zip）覆盖
            var mockRelease = new GitHubReleaseDto
            {
                TagName = "v1.3.1",
                Assets = new List<GitHubReleaseAssetDto>
                {
                    new GitHubReleaseAssetDto { Name = "ContextToolbox-v1.3.1-win64-bin.zip", BrowserDownloadUrl = "https://example.invalid/main.zip", Size = 444000 },
                    new GitHubReleaseAssetDto { Name = "ContextToolbox_amd64-Setup.exe", BrowserDownloadUrl = "https://example.invalid/setup.exe", Size = 470000 },
                    new GitHubReleaseAssetDto { Name = "MusicRecEngine-v0.1.0-amd64-addon.zip", BrowserDownloadUrl = "https://example.invalid/addon.zip", Size = 3340000 },
                    new GitHubReleaseAssetDto { Name = "MusicRecEngine-v0.1.0-win64.zip", BrowserDownloadUrl = "https://example.invalid/legacy_addon.zip", Size = 3340000 },
                    new GitHubReleaseAssetDto { Name = "SHA256SUMS.txt", BrowserDownloadUrl = "https://example.invalid/SHA256SUMS.txt", Size = 380 }
                }
            };
            var mockRes = new UpdateCheckResult();
            AutoUpdateEngine.SelectReleaseAssets(mockRelease, mockRes);
            AssertEqual("ContextToolbox-v1.3.1-win64-bin.zip", mockRes.BinZipName, "Updater must pick ContextToolbox main bin zip and ignore sidecar zips");
            AssertEqual("ContextToolbox_amd64-Setup.exe", mockRes.SetupExeName, "Updater must pick ContextToolbox setup exe");

            // 模拟 GitHub Release 资产下载返回 302 Redirect -> CDN 返回 200 正文
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            byte[] payload = Encoding.UTF8.GetBytes("FAKE_ZIP_PAYLOAD_20261230");
            var srv = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 2; i++)
                    {
                        using (var client = listener.AcceptTcpClient())
                        using (var ns = client.GetStream())
                        {
                            client.ReceiveTimeout = 5000;
                            byte[] buf = new byte[4096];
                            int n = ns.Read(buf, 0, buf.Length);
                            string req = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                            if (req.StartsWith("GET /dl-start", StringComparison.Ordinal))
                            {
                                string resp = "HTTP/1.1 302 Found\r\nLocation: http://localhost:" + port + "/dl-final\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                byte[] rb = Encoding.ASCII.GetBytes(resp);
                                ns.Write(rb, 0, rb.Length);
                            }
                            else
                            {
                                string hdr = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n";
                                byte[] hb = Encoding.ASCII.GetBytes(hdr);
                                ns.Write(hb, 0, hb.Length);
                                ns.Write(payload, 0, payload.Length);
                            }
                        }
                    }
                }
                catch { }
            }) { IsBackground = true };
            srv.Start();

            string tmpFile = Path.Combine(Path.GetTempPath(), "ctb_upd_302_test_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".bin");
            try
            {
                AutoUpdateEngine.DownloadFileWithMirrors("http://127.0.0.1:" + port + "/dl-start", tmpFile, new ProxyHubConfig { ProxyMode = "manual", ManualProxy = "" }, null);
                AssertTrue(File.Exists(tmpFile), "Downloaded file must exist after 302 redirect");
                AssertEqual(Encoding.UTF8.GetString(payload), File.ReadAllText(tmpFile, Encoding.UTF8), "Downloaded file payload mismatch after 302 redirect");
            }
            finally
            {
                try { listener.Stop(); } catch { }
                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
            }
        }

        static void TestMusicRecDefaultsParsingUrlsAndHistory()
        {
            // 1) Normalize 默认迁移校验
            var s = new ToolboxSettings();
            s.Normalize();
            AssertTrue(s.EnableMusicRec, "EnableMusicRec must default to true");
            AssertEqual("both_parallel", s.MusicRecEngines, "MusicRecEngines default mismatch");
            AssertEqual("loopback_only", s.MusicRecSourceMode, "MusicRecSourceMode default mismatch");
            AssertTrue(s.MusicRecAutoFallbackMic, "MusicRecAutoFallbackMic must default to true");
            AssertTrue(s.MusicRecShazamUseProxy && !s.MusicRecNcmUseProxy, "Default proxy routing mismatch");
            AssertTrue(s.HkMusicRec != null && s.HkMusicRec.Assigned && s.HkMusicRec.Vk == (uint)'M' && s.HkMusicRec.Mod == 1, "Default music_rec hotkey must be Alt+M");

            // 2) JSON 解析（双引擎命中 / 差异对比 / no_match）
            string dualJson = "{\"ok\":true,\"elapsed_ms\":1320,\"audio_sec\":12.0,\"engines\":{" +
                              "\"netease\":{\"status\":\"matched\",\"duration_ms\":620,\"error\":\"\",\"track\":{\"id\":\"186016\",\"title\":\"晴天\",\"artist\":\"周杰伦\",\"album\":\"叶惠美\",\"cover_url\":\"https://example.com/c.jpg\",\"duration_ms\":269000,\"offset_ms\":30120,\"score\":0.95,\"url\":\"https://music.163.com/#/song?id=186016\"}}," +
                              "\"shazam\":{\"status\":\"matched\",\"duration_ms\":1310,\"error\":\"\",\"track\":{\"id\":\"40651234\",\"title\":\"Sunny Day\",\"artist\":\"Jay Chou\",\"album\":\"Ye Hui Mei\",\"cover_url\":\"\",\"duration_ms\":0,\"offset_ms\":30100,\"score\":0,\"url\":\"https://www.shazam.com/track/40651234\"}}}}";
            var parsed = MusicRecService.ParseResponseJson(dualJson);
            AssertTrue(parsed != null && parsed.Ok && parsed.HasAnyMatch, "Parsed dual match must succeed");
            AssertEqual("晴天", parsed.GetEngine("netease").Track.Title, "NetEase track title mismatch");
            AssertEqual("Jay Chou", parsed.GetEngine("shazam").Track.Artist, "Shazam track artist mismatch");
            AssertTrue(!MusicRecService.AreTracksProbablySame(parsed.GetEngine("netease").Track, parsed.GetEngine("shazam").Track), "Different language titles should expose toggle");
            AssertEqual("周杰伦 - 晴天", MusicRecService.FormatTrackCopyText(parsed.GetEngine("netease").Track), "Copy text format mismatch");

            string missJson = "{\"ok\":true,\"elapsed_ms\":400,\"audio_sec\":6.0,\"engines\":{\"netease\":{\"status\":\"no_match\",\"duration_ms\":250,\"error\":\"\"},\"shazam\":{\"status\":\"timeout\",\"duration_ms\":400,\"error\":\"deadline exceeded\"}}}";
            var miss = MusicRecService.ParseResponseJson(missJson);
            AssertTrue(miss != null && miss.Ok && !miss.HasAnyMatch, "no_match response must report HasAnyMatch=false");

            // 3) 智能偏移与 URL 编码
            var offShort = MusicRecService.ComputeSmartOffsets(15);
            AssertTrue(offShort.Count == 1 && Math.Abs(offShort[0]) < 0.01, "Short audio offset must start at 0");
            var offLong = MusicRecService.ComputeSmartOffsets(240);
            AssertTrue(offLong.Count == 2 && Math.Abs(offLong[0] - 30.0) < 0.1 && Math.Abs(offLong[1] - 108.0) < 0.1, "Long audio smart offsets mismatch");
            AssertTrue(MusicRecService.BuildKugouSearchUrl("周杰伦", "晴天").StartsWith("https://www.kugou.com/yy/html/search.html#searchType=song&searchKeyWord=", StringComparison.Ordinal)
                && MusicRecService.BuildKugouSearchUrl("周杰伦", "晴天").Contains("%E5%91%A8%E6%9D%B0%E4%BC%A6"), "Kugou URL must use searchKeyWord and percent-encode Chinese");
            AssertTrue(MusicRecService.BuildQQMusicSearchUrl("周杰伦", "晴天").Contains("%E6%99%B4%E5%A4%A9"), "QQMusic URL must percent-encode Chinese");
            AssertTrue(MusicRecService.BuildYouTubeSearchUrl("陈洁丽", "猪猪侠").StartsWith("https://www.youtube.com/results?search_query=", StringComparison.Ordinal), "YouTube URL mismatch");
            AssertTrue(MusicRecService.BuildYouTubeMusicSearchUrl("陈洁丽", "猪猪侠").StartsWith("https://music.youtube.com/search?q=", StringComparison.Ordinal), "YouTube Music URL mismatch");
            AssertTrue(MusicRecService.BuildBilibiliSearchUrl("陈洁丽", "猪猪侠").StartsWith("https://search.bilibili.com/all?keyword=", StringComparison.Ordinal), "Bilibili URL mismatch");
            AssertTrue(MusicRecService.BuildDouyinSearchUrl("陈洁丽", "猪猪侠").StartsWith("https://www.douyin.com/search/", StringComparison.Ordinal)
                && MusicRecService.BuildDouyinSearchUrl("陈洁丽", "猪猪侠").Contains("?type=general"), "Douyin URL mismatch");
            AssertTrue(MusicRecService.BuildSpotifySearchUrl("陈洁丽", "猪猪侠").StartsWith("https://open.spotify.com/search/", StringComparison.Ordinal), "Spotify URL mismatch");
            AssertTrue(MusicRecService.BuildAppleMusicSearchUrl("陈洁丽", "猪猪侠").StartsWith("https://music.apple.com/cn/search?term=", StringComparison.Ordinal), "Apple Music URL must include /cn/ region prefix");
            AssertTrue(!MusicRecService.AreTracksProbablySame(
                new MusicRecTrackDto { Title = "猪猪侠", Artist = "陈洁丽" },
                new MusicRecTrackDto { Title = "猪猪侠", Artist = "Lily Chen" }),
                "Same title with different artist must not compare equal");
            AssertTrue(MusicRecService.AreTracksProbablySame(
                new MusicRecTrackDto { Title = "猪猪侠", Artist = "陈洁丽" },
                new MusicRecTrackDto { Title = "猪猪侠", Artist = "陈洁丽" }),
                "Same title and artist must compare equal");
            AssertTrue(MusicRecService.BuildAppliesToFilter().Contains("System.FileExtension:.mp3") && MusicRecService.BuildAppliesToFilter().Contains("System.FileExtension:.mp4"), "AppliesTo filter missing media extensions");

            // 4) SQLite 历史表独立临时库往返校验
            string tmpDb = Path.Combine(Path.GetTempPath(), "ctb_musicrec_test_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".db");
            MusicRecHistoryStore.DbPathOverrideForTest = tmpDb;
            try
            {
                MusicRecHistoryStore.Insert(new MusicRecHistoryRecord
                {
                    CreatedUtc = DateTime.UtcNow.ToString("o"),
                    SourceType = "loopback",
                    SourceLabel = "扬声器 (Realtek)",
                    ClipOffsetMs = 30120,
                    MatchedEngines = "netease,shazam",
                    Title = "晴天",
                    Artist = "周杰伦",
                    Album = "叶惠美",
                    NcmId = "186016",
                    NcmUrl = "https://music.163.com/#/song?id=186016",
                    ElapsedMs = 1320
                });
                var rows = MusicRecHistoryStore.QueryRecent("晴天", 10);
                AssertTrue(rows.Count == 1 && rows[0].Artist == "周杰伦" && rows[0].SourceType == "loopback", "History SQLite roundtrip mismatch");
                MusicRecHistoryStore.DeleteById(rows[0].Id);
                AssertTrue(MusicRecHistoryStore.QueryRecent("", 10).Count == 0, "History delete failed");
            }
            finally
            {
                MusicRecHistoryStore.DbPathOverrideForTest = null;
                foreach (string suf in new[] { "", "-wal", "-shm" })
                {
                    try { if (File.Exists(tmpDb + suf)) File.Delete(tmpDb + suf); } catch { }
                }
            }

            // 5) WASAPI 枚举在任何环境不应抛异常
            var devs = WasapiRecorder.EnumerateDevices();
            AssertTrue(devs != null, "EnumerateDevices must return non-null list");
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
            RunTest("HttpSend 302 跨源重定向跟随 + Authorization 头剥离 (OneDrive /content)", TestHttpSend302RedirectAndAuthStrip);
            RunTest("TransferShareText CTB-SHARE1 往返 + PauseGate 阻塞/快速取消", TestShareTextAndPauseGate);
            RunTest("AutoUpdateEngine 302 下载跟随 + SHA256SUMS BOM/星号解析", TestAutoUpdateRedirectAndShaParsing);
            RunTest("MusicRec 默认配置 / JSON解析 / 智能偏移 / URL编码 / SQLite历史 / WASAPI枚举", TestMusicRecDefaultsParsingUrlsAndHistory);

            Console.WriteLine("");
            Console.WriteLine("自测结果：通过 {0} 项，失败 {1} 项。", _passed, _failed);
            return _failed == 0 ? 0 : 1;
        }
    }
}
