// LargeFileTransferEngine.cs
// 右键菜单工具箱 — 超大文件零压缩流式切片 / .tbmanifest.json 清单 / IDM 批量入队 / 内置多线程 HTTP Range 下载 / 自动校验合并引擎
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ContextToolbox
{
    [DataContract]
    internal class TransferChunkDto
    {
        [DataMember(Name = "index")] public int Index { get; set; }
        [DataMember(Name = "part_name")] public string PartName { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
        [DataMember(Name = "sha256")] public string Sha256 { get; set; }
        [DataMember(Name = "download_url", EmitDefaultValue = false)] public string DownloadUrl { get; set; }
        [DataMember(Name = "file_id", EmitDefaultValue = false)] public string FileId { get; set; }
        [DataMember(Name = "s3_key", EmitDefaultValue = false)] public string S3Key { get; set; }
    }

    [DataContract]
    internal class TransferManifestDto
    {
        [DataMember(Name = "version")] public int Version { get; set; }
        [DataMember(Name = "transfer_id")] public string TransferId { get; set; }
        [DataMember(Name = "file_name")] public string FileName { get; set; }
        [DataMember(Name = "total_bytes")] public long TotalBytes { get; set; }
        [DataMember(Name = "total_sha256")] public string TotalSha256 { get; set; }
        [DataMember(Name = "chunk_mode")] public string ChunkMode { get; set; } // "count" | "size"
        [DataMember(Name = "channel")] public string Channel { get; set; }       // "local" | "onedrive" | "gdrive" | "s3" | "onedrive_local"
        [DataMember(Name = "created_utc")] public string CreatedUtc { get; set; }
        [DataMember(Name = "chunks")] public List<TransferChunkDto> Chunks { get; set; }
    }

    [DataContract]
    internal class GraphDriveItemWithUrlDto
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
        [DataMember(Name = "@microsoft.graph.downloadUrl")] public string DownloadUrl { get; set; }
    }

    [DataContract]
    internal class DeviceTransferConfig
    {
        [DataMember(Name = "inbox_dir")] public string InboxDir { get; set; }
        [DataMember(Name = "onedrive_inbox_dir")] public string OneDriveInboxDir { get; set; }
        [DataMember(Name = "default_channel")] public string DefaultChannel { get; set; } // "s3" | "onedrive" | "gdrive" | "onedrive_local"
        [DataMember(Name = "split_mode")] public string SplitMode { get; set; }           // "count" | "size"
        [DataMember(Name = "split_parts")] public int SplitParts { get; set; }
        [DataMember(Name = "max_chunk_mb")] public int MaxChunkMb { get; set; }
        [DataMember(Name = "merge_small_tail")] public bool MergeSmallTail { get; set; }
        [DataMember(Name = "range_threads")] public int RangeThreads { get; set; }
        [DataMember(Name = "delete_parts_after_merge")] public bool DeletePartsAfterMerge { get; set; }

        public static string ConfigPath
        {
            get { return Path.Combine(AppPaths.AppDataDir, "device_transfer.json"); }
        }

        public static string DetectDefaultOneDriveInboxDir()
        {
            foreach (string env in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                try
                {
                    string v = Environment.GetEnvironmentVariable(env);
                    if (!string.IsNullOrEmpty(v) && Directory.Exists(v))
                        return Path.Combine(v.TrimEnd('\\'), "ContextToolbox设备收件箱");
                }
                catch { }
            }
            return "";
        }

        public void Normalize()
        {
            if (string.IsNullOrEmpty(InboxDir))
                InboxDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "工具箱收件箱");
            if (string.IsNullOrEmpty(OneDriveInboxDir))
                OneDriveInboxDir = DetectDefaultOneDriveInboxDir();
            if (string.IsNullOrEmpty(DefaultChannel)) DefaultChannel = "onedrive";
            if (string.IsNullOrEmpty(SplitMode)) SplitMode = "count";
            if (SplitParts < 1 || SplitParts > 200) SplitParts = 10;
            if (MaxChunkMb < 1 || MaxChunkMb > 4096) MaxChunkMb = 600;
            if (RangeThreads < 1 || RangeThreads > 16) RangeThreads = 8;
        }

        public static DeviceTransferConfig Load()
        {
            var cfg = AtomicFileStore.ReadJsonWithBak<DeviceTransferConfig>(ConfigPath);
            if (cfg == null)
            {
                cfg = new DeviceTransferConfig { MergeSmallTail = true, DeletePartsAfterMerge = true };
            }
            cfg.Normalize();
            return cfg;
        }

        public void Save()
        {
            Normalize();
            AtomicFileStore.WriteJson(ConfigPath, this);
        }
    }

    internal static class ChunkStreamEngine
    {
        public static List<long> ComputeSplitSizes(long totalBytes, bool useCountMode, int countN, long maxChunkBytes, bool mergeSmallTail)
        {
            var sizes = new List<long>();
            if (totalBytes <= 0)
            {
                sizes.Add(0);
                return sizes;
            }

            if (useCountMode)
            {
                int n = Math.Max(1, Math.Min(countN, 500));
                if (totalBytes <= n)
                {
                    sizes.Add(totalBytes);
                    return sizes;
                }
                long baseSz = (totalBytes + n - 1) / n;
                long rem = totalBytes;
                while (rem > 0)
                {
                    long take = Math.Min(baseSz, rem);
                    sizes.Add(take);
                    rem -= take;
                }
                return sizes;
            }

            long cap = Math.Max(1024L * 1024L, maxChunkBytes);
            if (totalBytes <= cap)
            {
                sizes.Add(totalBytes);
                return sizes;
            }
            long left = totalBytes;
            while (left > 0)
            {
                long take = Math.Min(cap, left);
                sizes.Add(take);
                left -= take;
            }
            if (mergeSmallTail && sizes.Count >= 2)
            {
                long last = sizes[sizes.Count - 1];
                if (last * 100 < cap * 35)
                {
                    sizes[sizes.Count - 2] += last;
                    sizes.RemoveAt(sizes.Count - 1);
                }
            }
            return sizes;
        }

        public static string SanitizeSafeFileName(string name)
        {
            string n = Path.GetFileName((name ?? "").Trim().Replace('/', '\\'));
            if (string.IsNullOrEmpty(n) || n == "." || n == "..")
                throw new Exception("非法文件名（触发路径穿越拦截）：" + name);
            if (n.IndexOf("..", StringComparison.Ordinal) >= 0)
            {
                foreach (char c in Path.GetInvalidFileNameChars())
                    n = n.Replace(c, '_');
            }
            return n;
        }

        public static string BuildSafeUniqueTarget(string outputDir, string origFileName)
        {
            Directory.CreateDirectory(outputDir);
            string safe = SanitizeSafeFileName(origFileName);
            string cand = Path.Combine(outputDir, safe);
            if (!File.Exists(cand) && !Directory.Exists(cand)) return cand;

            string stem = Path.GetFileNameWithoutExtension(safe);
            string ext = Path.GetExtension(safe);
            for (int i = 1; i < 9999; i++)
            {
                string next = Path.Combine(outputDir, string.Format("{0}_接收{1}{2}", stem, i, ext));
                if (!File.Exists(next) && !Directory.Exists(next)) return next;
            }
            return Path.Combine(outputDir, stem + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
        }

        public static string SerializeManifest(TransferManifestDto manifest)
        {
            var ser = new DataContractJsonSerializer(typeof(TransferManifestDto));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, manifest);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static TransferManifestDto ParseManifestJson(string json)
        {
            if (string.IsNullOrEmpty(json)) throw new Exception("清单内容为空");
            byte[] raw = Encoding.UTF8.GetBytes(json.Trim());
            var ser = new DataContractJsonSerializer(typeof(TransferManifestDto));
            using (var ms = new MemoryStream(raw))
            {
                var m = ser.ReadObject(ms) as TransferManifestDto;
                if (m == null || string.IsNullOrEmpty(m.FileName) || m.Chunks == null || m.Chunks.Count == 0)
                    throw new Exception("清单格式无效：缺少文件名或分卷列表");
                return m;
            }
        }

        public static TransferManifestDto LoadManifest(string path)
        {
            string txt = File.ReadAllText(path, Encoding.UTF8);
            return ParseManifestJson(txt);
        }

        public static void SaveManifest(TransferManifestDto manifest, string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, SerializeManifest(manifest), new UTF8Encoding(false));
        }

        public static TransferManifestDto SplitFile(
            string srcFile,
            string outDir,
            bool useCountMode,
            int countN,
            long maxChunkBytes,
            bool mergeSmallTail,
            CancellationToken ct,
            Action<long, long, string> onProgress)
        {
            var fi = new FileInfo(srcFile);
            if (!fi.Exists) throw new FileNotFoundException("找不到待切片文件", srcFile);
            Directory.CreateDirectory(outDir);

            long total = fi.Length;
            string origName = SanitizeSafeFileName(fi.Name);
            var sizes = ComputeSplitSizes(total, useCountMode, countN, maxChunkBytes, mergeSmallTail);

            var manifest = new TransferManifestDto
            {
                Version = 1,
                TransferId = DateTime.Now.ToString("yyyyMMdd_HHmmss_") + Guid.NewGuid().ToString("N").Substring(0, 6),
                FileName = origName,
                TotalBytes = total,
                ChunkMode = useCountMode ? "count" : "size",
                Channel = "local",
                CreatedUtc = DateTime.UtcNow.ToString("o"),
                Chunks = new List<TransferChunkDto>()
            };

            byte[] buf = new byte[1024 * 1024];
            long doneTotal = 0;

            using (var wholeSha = SHA256.Create())
            using (var srcFs = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024))
            {
                for (int i = 0; i < sizes.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    long targetSz = sizes[i];
                    string partName = string.Format("{0}.part{1:D3}", origName, i + 1);
                    string partPath = Path.Combine(outDir, partName);

                    using (var partSha = SHA256.Create())
                    using (var dstFs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024))
                    {
                        long left = targetSz;
                        while (left > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            int toRead = (int)Math.Min(buf.Length, left);
                            int n = srcFs.Read(buf, 0, toRead);
                            if (n <= 0) break;
                            dstFs.Write(buf, 0, n);
                            partSha.TransformBlock(buf, 0, n, null, 0);
                            wholeSha.TransformBlock(buf, 0, n, null, 0);
                            left -= n;
                            doneTotal += n;
                            if (onProgress != null)
                                onProgress(doneTotal, total, string.Format("正在切片 {0} ({1}/{2})", partName, i + 1, sizes.Count));
                        }
                        partSha.TransformFinalBlock(new byte[0], 0, 0);
                        string pHex = BitConverter.ToString(partSha.Hash).Replace("-", "").ToLowerInvariant();
                        manifest.Chunks.Add(new TransferChunkDto
                        {
                            Index = i + 1,
                            PartName = partName,
                            Size = targetSz - left,
                            Sha256 = pHex
                        });
                    }
                }
                wholeSha.TransformFinalBlock(new byte[0], 0, 0);
                manifest.TotalSha256 = BitConverter.ToString(wholeSha.Hash).Replace("-", "").ToLowerInvariant();
            }

            string manifestPath = Path.Combine(outDir, origName + ".tbmanifest.json");
            SaveManifest(manifest, manifestPath);
            if (onProgress != null) onProgress(total, total, string.Format("✔ 切片完成：共 {0} 卷（已写清单元数据）", sizes.Count));
            return manifest;
        }

        public static bool VerifyPartsReadyToMerge(TransferManifestDto manifest, string partsDir, out string reason)
        {
            reason = null;
            if (manifest == null || manifest.Chunks == null || manifest.Chunks.Count == 0)
            {
                reason = "清单为空";
                return false;
            }
            if (!Directory.Exists(partsDir))
            {
                reason = "目录不存在：" + partsDir;
                return false;
            }

            try
            {
                SanitizeSafeFileName(manifest.FileName);
            }
            catch (Exception ex) { reason = ex.Message; return false; }

            foreach (var c in manifest.Chunks)
            {
                string safePart = SanitizeSafeFileName(c.PartName);
                string p = Path.Combine(partsDir, safePart);
                if (!File.Exists(p))
                {
                    reason = "缺少分卷：" + safePart;
                    return false;
                }
                foreach (string ext in new[] { ".tmp", ".idm", ".tbpart" })
                {
                    if (File.Exists(p + ext))
                    {
                        reason = "分卷仍在下载中：" + safePart + ext;
                        return false;
                    }
                }
                var fi = new FileInfo(p);
                if (fi.Length != c.Size)
                {
                    reason = string.Format("分卷 {0} 大小未就绪（{1}/{2}）", safePart, fi.Length, c.Size);
                    return false;
                }
                try
                {
                    using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                }
                catch
                {
                    reason = "分卷被外部进程占用中：" + safePart;
                    return false;
                }
            }
            return true;
        }

        public static string MergeAndVerify(
            TransferManifestDto manifest,
            string partsDir,
            string outputDir,
            bool deletePartsAfterMerge,
            CancellationToken ct,
            Action<long, long, string> onProgress)
        {
            string notReady;
            if (!VerifyPartsReadyToMerge(manifest, partsDir, out notReady))
                throw new Exception(notReady);

            Directory.CreateDirectory(outputDir);
            string finalPath = BuildSafeUniqueTarget(outputDir, manifest.FileName);
            string mergingPath = finalPath + ".merging";

            var ordered = new List<TransferChunkDto>(manifest.Chunks);
            ordered.Sort((a, b) => a.Index.CompareTo(b.Index));

            byte[] buf = new byte[1024 * 1024];
            long done = 0;

            try
            {
                using (var wholeSha = SHA256.Create())
                using (var outFs = new FileStream(mergingPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024))
                {
                    for (int i = 0; i < ordered.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var c = ordered[i];
                        string safePart = SanitizeSafeFileName(c.PartName);
                        string partPath = Path.Combine(partsDir, safePart);

                        using (var partSha = SHA256.Create())
                        using (var inFs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024))
                        {
                            int n;
                            while ((n = inFs.Read(buf, 0, buf.Length)) > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                outFs.Write(buf, 0, n);
                                partSha.TransformBlock(buf, 0, n, null, 0);
                                wholeSha.TransformBlock(buf, 0, n, null, 0);
                                done += n;
                                if (onProgress != null)
                                    onProgress(done, manifest.TotalBytes, string.Format("正在合并校验 {0} ({1}/{2})", safePart, i + 1, ordered.Count));
                            }
                            partSha.TransformFinalBlock(new byte[0], 0, 0);
                            string pHex = BitConverter.ToString(partSha.Hash).Replace("-", "").ToLowerInvariant();
                            if (!string.IsNullOrEmpty(c.Sha256) && !string.Equals(pHex, c.Sha256, StringComparison.OrdinalIgnoreCase))
                                throw new Exception(string.Format("分卷 {0} SHA-256 校验失败！", safePart));
                        }
                    }
                    wholeSha.TransformFinalBlock(new byte[0], 0, 0);
                    string wHex = BitConverter.ToString(wholeSha.Hash).Replace("-", "").ToLowerInvariant();
                    if (!string.IsNullOrEmpty(manifest.TotalSha256) && !string.Equals(wHex, manifest.TotalSha256, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("整文件 SHA-256 校验失败，已中止落盘。");
                }

                if (File.Exists(finalPath)) finalPath = BuildSafeUniqueTarget(outputDir, manifest.FileName);
                File.Move(mergingPath, finalPath);
            }
            catch
            {
                try { if (File.Exists(mergingPath)) File.Delete(mergingPath); } catch { }
                throw;
            }

            if (deletePartsAfterMerge)
            {
                foreach (var c in ordered)
                {
                    try
                    {
                        string p = Path.Combine(partsDir, SanitizeSafeFileName(c.PartName));
                        if (File.Exists(p)) File.Delete(p);
                    }
                    catch { }
                }
                try
                {
                    string mf = Path.Combine(partsDir, SanitizeSafeFileName(manifest.FileName) + ".tbmanifest.json");
                    if (File.Exists(mf)) File.Delete(mf);
                }
                catch { }
            }

            if (onProgress != null)
                onProgress(manifest.TotalBytes, manifest.TotalBytes, "✔ 合并完成并通过 SHA-256 校验：" + finalPath);
            return finalPath;
        }
    }

    internal static class IdmBridge
    {
        public static string FindIdmanExe()
        {
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using (var rk = root.OpenSubKey(@"Software\DownloadManager", false))
                    {
                        if (rk != null)
                        {
                            string p = rk.GetValue("ExePath") as string;
                            if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                        }
                    }
                }
                catch { }
            }
            foreach (string cand in new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Internet Download Manager", "IDMan.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Internet Download Manager", "IDMan.exe"),
                @"C:\Program Files (x86)\Internet Download Manager\IDMan.exe",
                @"C:\Program Files\Internet Download Manager\IDMan.exe"
            })
            {
                if (!string.IsNullOrEmpty(cand) && File.Exists(cand)) return cand;
            }
            return null;
        }

        public static void EnqueueParts(string idmanExe, TransferManifestDto manifest, string saveDir, ProxyHubConfig hubCfg)
        {
            if (string.IsNullOrEmpty(idmanExe) || !File.Exists(idmanExe))
                throw new Exception("未检测到 IDMan.exe，请改用内置多线程下载。");
            Directory.CreateDirectory(saveDir);

            // 先在本地落盘清单，方便守护进程/面板在 IDM 下载完成后自动合并
            string mfPath = Path.Combine(saveDir, ChunkStreamEngine.SanitizeSafeFileName(manifest.FileName) + ".tbmanifest.json");
            ChunkStreamEngine.SaveManifest(manifest, mfPath);

            int queued = 0;
            foreach (var c in manifest.Chunks)
            {
                string url = c.DownloadUrl;
                if (string.Equals(manifest.Channel, "onedrive", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.FileId))
                {
                    try { url = CloudChunkTransferEngine.RefreshOneDriveDownloadUrl(c.FileId, hubCfg); c.DownloadUrl = url; }
                    catch { }
                }
                if (string.IsNullOrEmpty(url))
                    throw new Exception("分卷 " + c.PartName + " 缺少直接下载 URL（如 Google Drive 请使用内置多线程下载）。");

                string safePart = ChunkStreamEngine.SanitizeSafeFileName(c.PartName);
                string args = string.Format("/d \"{0}\" /p \"{1}\" /f \"{2}\" /n /a", url, saveDir, safePart);
                var p = Process.Start(new ProcessStartInfo(idmanExe, args) { UseShellExecute = false });
                if (p != null) p.WaitForExit(4000);
                queued++;
            }
            if (queued > 0)
            {
                ChunkStreamEngine.SaveManifest(manifest, mfPath);
                Process.Start(new ProcessStartInfo(idmanExe, "/s") { UseShellExecute = false });
            }
        }
    }

    internal static class MultiThreadHttpDownloader
    {
        public static void DownloadFile(
            string url,
            string destPath,
            long knownSize,
            string bearerProvider,
            ProxyHubConfig hubCfg,
            int threads,
            CancellationToken ct,
            Action<long, long> onProgress)
        {
            string dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmpPath = destPath + ".tbpart";

            IWebProxy proxy = !string.IsNullOrEmpty(bearerProvider)
                ? CloudAuthClient.ResolveHttpProxy(hubCfg, bearerProvider)
                : WebRequest.DefaultWebProxy;

            long total = knownSize;
            bool supportsRange = false;
            ProbeUrl(url, bearerProvider, hubCfg, proxy, ref total, out supportsRange);

            int workerCount = (!supportsRange || total < 2L * 1024 * 1024) ? 1 : Math.Max(1, Math.Min(16, threads));
            if (workerCount == 1)
            {
                DownloadSingleStream(url, tmpPath, destPath, total, bearerProvider, hubCfg, proxy, ct, onProgress);
                return;
            }

            long segSize = (total + workerCount - 1) / workerCount;
            long doneBytes = 0;
            Exception firstErr = null;
            var fsLock = new object();

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 256 * 1024))
            {
                fs.SetLength(total);
                var wg = new ManualResetEventSlim[workerCount];
                for (int w = 0; w < workerCount; w++)
                {
                    wg[w] = new ManualResetEventSlim(false);
                    int idx = w;
                    long start = idx * segSize;
                    long end = Math.Min(total - 1, (idx + 1) * segSize - 1);
                    if (start > end) { wg[idx].Set(); continue; }

                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            long curPos = start;
                            for (int attempt = 0; attempt < 3 && curPos <= end; attempt++)
                            {
                                ct.ThrowIfCancellationRequested();
                                try
                                {
                                    DownloadRangeSegment(url, curPos, end, bearerProvider, hubCfg, proxy, ct, (pos, buf, count) =>
                                    {
                                        lock (fsLock)
                                        {
                                            fs.Position = pos;
                                            fs.Write(buf, 0, count);
                                        }
                                        curPos = pos + count;
                                        long tot = Interlocked.Add(ref doneBytes, count);
                                        if (onProgress != null) onProgress(Math.Min(total, tot), total);
                                    });
                                    break;
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception)
                                {
                                    if (attempt == 2) throw;
                                    Thread.Sleep(500 * (attempt + 1));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            if (firstErr == null) Interlocked.CompareExchange(ref firstErr, ex, null);
                        }
                        finally { wg[idx].Set(); }
                    });
                }

                for (int w = 0; w < workerCount; w++)
                {
                    wg[w].Wait(ct);
                    wg[w].Dispose();
                }
            }

            if (firstErr != null) throw firstErr;
            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(tmpPath, destPath);
        }

        static string GetTokenIfNeeded(string provider, ProxyHubConfig hubCfg, bool forceRefresh)
        {
            if (string.IsNullOrEmpty(provider)) return null;
            if (forceRefresh)
            {
                var p = CloudAccountStore.GetProfile(provider);
                if (p != null) { p.ExpiresAt = 1; CloudAccountStore.UpsertProfile(p); }
            }
            return CloudAuthClient.EnsureAccessToken(provider, hubCfg);
        }

        static void ProbeUrl(string url, string provider, ProxyHubConfig hubCfg, IWebProxy proxy, ref long total, out bool supportsRange)
        {
            supportsRange = false;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "HEAD";
                req.Timeout = 15000;
                req.UserAgent = "ContextToolbox/" + AppVersionInfo.Version;
                if (proxy != null) req.Proxy = proxy;
                string tok = GetTokenIfNeeded(provider, hubCfg, false);
                if (!string.IsNullOrEmpty(tok)) req.Headers["Authorization"] = "Bearer " + tok;
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    if (resp.ContentLength > 0) total = resp.ContentLength;
                    string ar = resp.Headers["Accept-Ranges"] ?? "";
                    supportsRange = string.Equals(ar, "bytes", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                supportsRange = total >= 2L * 1024 * 1024;
            }
        }

        static void DownloadSingleStream(string url, string tmpPath, string destPath, long total, string provider, ProxyHubConfig hubCfg, IWebProxy proxy, CancellationToken ct, Action<long, long> onProgress)
        {
            for (int authRetry = 0; authRetry < 2; authRetry++)
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 60000;
                req.ReadWriteTimeout = 60000;
                req.UserAgent = "ContextToolbox/" + AppVersionInfo.Version;
                if (proxy != null) req.Proxy = proxy;
                string tok = GetTokenIfNeeded(provider, hubCfg, authRetry > 0);
                if (!string.IsNullOrEmpty(tok)) req.Headers["Authorization"] = "Bearer " + tok;

                try
                {
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var rs = resp.GetResponseStream())
                    using (var fs = File.Create(tmpPath))
                    {
                        long expected = resp.ContentLength > 0 ? resp.ContentLength : total;
                        byte[] buf = new byte[65536];
                        int n;
                        long got = 0;
                        while (rs != null && (n = rs.Read(buf, 0, buf.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            fs.Write(buf, 0, n);
                            got += n;
                            if (onProgress != null) onProgress(got, Math.Max(got, expected));
                        }
                    }
                    if (File.Exists(destPath)) File.Delete(destPath);
                    File.Move(tmpPath, destPath);
                    return;
                }
                catch (WebException wex)
                {
                    var er = wex.Response as HttpWebResponse;
                    if (authRetry == 0 && er != null && (int)er.StatusCode == 401 && !string.IsNullOrEmpty(provider))
                    {
                        er.Dispose();
                        continue;
                    }
                    if (er != null) er.Dispose();
                    throw;
                }
            }
        }

        static void DownloadRangeSegment(string url, long start, long end, string provider, ProxyHubConfig hubCfg, IWebProxy proxy, CancellationToken ct, Action<long, byte[], int> onChunk)
        {
            for (int authRetry = 0; authRetry < 2; authRetry++)
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 45000;
                req.ReadWriteTimeout = 45000;
                req.UserAgent = "ContextToolbox/" + AppVersionInfo.Version;
                if (proxy != null) req.Proxy = proxy;
                req.AddRange(start, end);
                string tok = GetTokenIfNeeded(provider, hubCfg, authRetry > 0);
                if (!string.IsNullOrEmpty(tok)) req.Headers["Authorization"] = "Bearer " + tok;

                try
                {
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var rs = resp.GetResponseStream())
                    {
                        byte[] buf = new byte[128 * 1024];
                        int n;
                        long pos = start;
                        while (rs != null && (n = rs.Read(buf, 0, buf.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            onChunk(pos, buf, n);
                            pos += n;
                        }
                    }
                    return;
                }
                catch (WebException wex)
                {
                    var er = wex.Response as HttpWebResponse;
                    if (authRetry == 0 && er != null && (int)er.StatusCode == 401 && !string.IsNullOrEmpty(provider))
                    {
                        er.Dispose();
                        continue;
                    }
                    if (er != null) er.Dispose();
                    throw;
                }
            }
        }
    }

    internal static class CloudChunkTransferEngine
    {
        public static string RefreshOneDriveDownloadUrl(string fileId, ProxyHubConfig hubCfg)
        {
            string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
            string url = "https://graph.microsoft.com/v1.0/me/drive/items/" + Uri.EscapeDataString(fileId) + "?select=id,name,size,@microsoft.graph.downloadUrl";
            WebHeaderCollection rh;
            var item = CloudAuthClient.JsonDeserialize<GraphDriveItemWithUrlDto>(
                CloudAuthClient.HttpSend(url, "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 25000, out rh));
            if (item == null || string.IsNullOrEmpty(item.DownloadUrl))
                throw new Exception("无法刷新 OneDrive 预签名直链");
            return item.DownloadUrl;
        }

        public static void UploadPartStreaming(
            string channel,
            AppConfig appCfg,
            ProxyHubConfig hubCfg,
            DeviceTransferConfig devCfg,
            string localPartPath,
            string transferId,
            int days,
            CancellationToken ct,
            Action<long, long> onProgress,
            out string outUrl,
            out string outFileId,
            out string outS3Key)
        {
            outUrl = null;
            outFileId = null;
            outS3Key = null;

            string ch = (channel ?? "s3").ToLowerInvariant();
            string partName = Path.GetFileName(localPartPath);

            if (ch == "onedrive_local")
            {
                string root = devCfg.OneDriveInboxDir;
                if (string.IsNullOrEmpty(root)) throw new Exception("未配置本地 OneDrive 同步收件箱路径。");
                string dstDir = Path.Combine(root, transferId);
                Directory.CreateDirectory(dstDir);
                string dst = Path.Combine(dstDir, partName);
                string tmp = dst + ".tmp";
                long len = new FileInfo(localPartPath).Length;
                byte[] buf = new byte[1024 * 1024];
                long copied = 0;
                using (var inFs = new FileStream(localPartPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var outFs = File.Create(tmp))
                {
                    int n;
                    while ((n = inFs.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        outFs.Write(buf, 0, n);
                        copied += n;
                        if (onProgress != null) onProgress(copied, len);
                    }
                }
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                outUrl = dst;
                return;
            }

            if (ch == "s3")
            {
                if (appCfg == null || !appCfg.HasCloudCredentials())
                    throw new Exception("请先在「⚙ 统一设置 → ☁ S3存储」填写有效的 S3 密钥。");
                var s3 = new S3Client(appCfg);
                string key = s3.UploadFile(localPartPath, partName, days > 0 ? days : 7, null, ct,
                    (sent, tot, msg) => { if (onProgress != null) onProgress(sent, tot); }, null);
                outS3Key = key;
                outUrl = s3.GeneratePresignedUrl(key, days > 0 ? days : 7);
                return;
            }

            if (ch == "onedrive")
            {
                UploadPartToOneDrive(hubCfg, localPartPath, transferId, partName, ct, onProgress, out outUrl, out outFileId);
                return;
            }

            if (ch == "gdrive")
            {
                UploadPartToGDrive(hubCfg, localPartPath, transferId, partName, ct, onProgress, out outUrl, out outFileId);
                return;
            }

            throw new Exception("不支持的传输渠道：" + channel);
        }

        static void UploadPartToOneDrive(
            ProxyHubConfig hubCfg, string localPath, string transferId, string partName,
            CancellationToken ct, Action<long, long> onProgress, out string outUrl, out string outFileId)
        {
            outUrl = null;
            outFileId = null;
            string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
            long total = new FileInfo(localPath).Length;

            string rel = "ContextToolbox/DeviceInbox/" + Uri.EscapeDataString(transferId) + "/" + Uri.EscapeDataString(partName);
            string sessUrl = "https://graph.microsoft.com/v1.0/me/drive/special/approot:/" + rel + ":/createUploadSession";
            WebHeaderCollection rh;
            var sess = CloudAuthClient.JsonDeserialize<GraphUploadSessionResp>(CloudAuthClient.HttpSend(
                sessUrl, "POST", Encoding.UTF8.GetBytes("{\"item\":{\"@microsoft.graph.conflictBehavior\":\"replace\"}}"),
                new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Content-Type", "application/json" } },
                proxy, 30000, out rh));
            if (sess == null || string.IsNullOrEmpty(sess.UploadUrl))
                throw new Exception("无法创建 OneDrive 分块上传会话");

            const int chunkSz = 4 * 1024 * 1024; // 320KiB 的精确倍数
            byte[] buf = new byte[chunkSz];
            long offset = 0;
            GraphDriveItemWithUrlDto finalItem = null;

            using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                while (offset < total || total == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = total == 0 ? 0 : ReadExact(fs, buf, (int)Math.Min(chunkSz, total - offset));
                    if (total > 0 && read <= 0) break;

                    byte[] slice = buf;
                    if (read != buf.Length)
                    {
                        slice = new byte[read];
                        Buffer.BlockCopy(buf, 0, slice, 0, read);
                    }
                    var hdrs = new Dictionary<string, string>
                    {
                        { "Content-Range", total == 0 ? "bytes */0" : string.Format("bytes {0}-{1}/{2}", offset, offset + read - 1, total) },
                        { "Content-Type", "application/octet-stream" }
                    };
                    WebHeaderCollection rh2;
                    byte[] respBytes = CloudAuthClient.HttpSend(sess.UploadUrl, "PUT", slice, hdrs, proxy, 120000, out rh2);
                    offset += read;
                    if (onProgress != null) onProgress(offset, total);
                    if (offset >= total && respBytes != null && respBytes.Length > 0)
                    {
                        try { finalItem = CloudAuthClient.JsonDeserialize<GraphDriveItemWithUrlDto>(respBytes); } catch { }
                    }
                    if (total == 0) break;
                }
            }

            if (finalItem != null)
            {
                outFileId = finalItem.Id;
                outUrl = !string.IsNullOrEmpty(finalItem.DownloadUrl)
                    ? finalItem.DownloadUrl
                    : (!string.IsNullOrEmpty(finalItem.Id) ? RefreshOneDriveDownloadUrl(finalItem.Id, hubCfg) : null);
            }
        }

        static string EnsureGDriveSubFolder(string token, IWebProxy proxy, string parentId, string name)
        {
            string q = Uri.EscapeDataString(string.Format("'{0}' in parents and name='{1}' and mimeType='application/vnd.google-apps.folder' and trashed=false", parentId, name.Replace("'", "\\'")));
            WebHeaderCollection rh;
            var res = CloudAuthClient.JsonDeserialize<GDriveFileListResp>(CloudAuthClient.HttpSend(
                "https://www.googleapis.com/drive/v3/files?q=" + q + "&fields=files(id,name)", "GET", null,
                new Dictionary<string, string> { { "Authorization", "Bearer " + token } }, proxy, 30000, out rh));
            if (res != null && res.Files != null && res.Files.Count > 0) return res.Files[0].Id;

            byte[] meta = Encoding.UTF8.GetBytes(string.Format("{{\"name\":\"{0}\",\"mimeType\":\"application/vnd.google-apps.folder\",\"parents\":[\"{1}\"]}}",
                name.Replace("\"", "\\\""), parentId));
            var created = CloudAuthClient.JsonDeserialize<GDriveFileDto>(CloudAuthClient.HttpSend(
                "https://www.googleapis.com/drive/v3/files", "POST", meta,
                new Dictionary<string, string> { { "Authorization", "Bearer " + token }, { "Content-Type", "application/json" } },
                proxy, 30000, out rh));
            return created != null ? created.Id : "";
        }

        static void UploadPartToGDrive(
            ProxyHubConfig hubCfg, string localPath, string transferId, string partName,
            CancellationToken ct, Action<long, long> onProgress, out string outUrl, out string outFileId)
        {
            outUrl = null;
            outFileId = null;
            string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
            long total = new FileInfo(localPath).Length;

            // 先定位/创建 DeviceInbox/<transferId>
            string inboxRootId = EnsureGDriveSubFolder(tok, proxy, "root", "ContextToolbox_DeviceInbox");
            string txFolderId = EnsureGDriveSubFolder(tok, proxy, inboxRootId, transferId);

            string metaJson = string.Format("{{\"name\":\"{0}\",\"parents\":[\"{1}\"]}}", partName.Replace("\"", "\\\""), txFolderId);
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend(
                "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=id,name,size",
                "POST", Encoding.UTF8.GetBytes(metaJson),
                new Dictionary<string, string> {
                    { "Authorization", "Bearer " + tok },
                    { "Content-Type", "application/json; charset=UTF-8" },
                    { "X-Upload-Content-Type", "application/octet-stream" },
                    { "X-Upload-Content-Length", total.ToString() }
                }, proxy, 30000, out rh);
            string sessionUri = rh != null ? rh["Location"] : null;
            if (string.IsNullOrEmpty(sessionUri)) throw new Exception("Google Drive 未返回上传会话 Location");

            const int chunkSz = 4 * 1024 * 1024; // Google Drive 必须为 256 KiB 的整数倍
            byte[] buf = new byte[chunkSz];
            long offset = 0;
            GDriveFileDto finalDto = null;

            using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                while (offset < total || total == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = total == 0 ? 0 : ReadExact(fs, buf, (int)Math.Min(chunkSz, total - offset));
                    if (total > 0 && read <= 0) break;

                    var req = (HttpWebRequest)WebRequest.Create(sessionUri);
                    req.Method = "PUT";
                    req.Timeout = 120000;
                    req.ReadWriteTimeout = 120000;
                    req.ContentType = "application/octet-stream";
                    req.ContentLength = read;
                    if (proxy != null) req.Proxy = proxy;
                    if (total > 0)
                        req.Headers["Content-Range"] = string.Format("bytes {0}-{1}/{2}", offset, offset + read - 1, total);

                    if (read > 0)
                        using (var rs = req.GetRequestStream()) rs.Write(buf, 0, read);

                    try
                    {
                        using (var resp = (HttpWebResponse)req.GetResponse())
                        using (var sr = resp.GetResponseStream())
                        {
                            if (sr != null)
                            {
                                using (var ms = new MemoryStream()) { sr.CopyTo(ms); finalDto = CloudAuthClient.JsonDeserialize<GDriveFileDto>(ms.ToArray()); }
                            }
                        }
                    }
                    catch (WebException wex)
                    {
                        var er = wex.Response as HttpWebResponse;
                        if (er != null && (int)er.StatusCode == 308)
                        {
                            er.Dispose(); // 308 Resume Incomplete 是正常分块续传状态
                        }
                        else
                        {
                            if (er != null) er.Dispose();
                            throw;
                        }
                    }

                    offset += read;
                    if (onProgress != null) onProgress(offset, total);
                    if (total == 0) break;
                }
            }

            if (finalDto != null && !string.IsNullOrEmpty(finalDto.Id))
            {
                outFileId = finalDto.Id;
                outUrl = "https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(finalDto.Id) + "?alt=media";
            }
        }

        static int ReadExact(FileStream fs, byte[] buf, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int r = fs.Read(buf, totalRead, count - totalRead);
                if (r <= 0) break;
                totalRead += r;
            }
            return totalRead;
        }
    }
}
