// LargeFileTransferEngine.cs
// 右键菜单工具箱 — 超大文件零压缩流式切片 / .tbmanifest.json 清单 / IDM 批量入队 / 内置多线程 HTTP Range 下载 / 自动校验合并引擎
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ContextToolbox
{
    // 传输控制面：快速取消（主动 Abort 阻塞中的 HttpWebRequest）+ 暂停闸门 + 可取消等待。
    // CancellationToken 只能在循环检查点生效，阻塞的同步 GetResponse/Read/Write 必须靠 Abort() 立即打断。
    internal static class TransferControls
    {
        static readonly object Sync = new object();
        static readonly HashSet<HttpWebRequest> ActiveRequests = new HashSet<HttpWebRequest>();

        sealed class TrackRegistration : IDisposable
        {
            readonly HttpWebRequest _req;
            readonly CancellationTokenRegistration _ctr;
            bool _disposed;

            public TrackRegistration(HttpWebRequest req, CancellationTokenRegistration ctr)
            {
                _req = req;
                _ctr = ctr;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try { _ctr.Dispose(); } catch { }
                lock (Sync) { ActiveRequests.Remove(_req); }
            }
        }

        sealed class NullDisposable : IDisposable { public void Dispose() { } }
        static readonly IDisposable Noop = new NullDisposable();

        static void AbortRequest(HttpWebRequest req)
        {
            try { req.Abort(); } catch { }
        }

        // 注册后令牌一取消即 Abort 该请求，阻塞读/写立即抛异常；正常完成时 Dispose 注销。
        public static IDisposable Track(HttpWebRequest req, CancellationToken ct)
        {
            if (req == null) return Noop;
            lock (Sync) { ActiveRequests.Add(req); }
            if (!ct.CanBeCanceled)
                return new TrackRegistration(req, default(CancellationTokenRegistration));
            if (ct.IsCancellationRequested)
            {
                AbortRequest(req);
                return new TrackRegistration(req, default(CancellationTokenRegistration));
            }
            var ctr = ct.Register(state => AbortRequest((HttpWebRequest)state), req);
            return new TrackRegistration(req, ctr);
        }

        public static void WaitPause(ManualResetEventSlim pauseGate, CancellationToken ct)
        {
            if (pauseGate != null) pauseGate.Wait(ct);
            ct.ThrowIfCancellationRequested();
        }

        // 退避等待可被取消/暂停打断（等待期间暂停时不计时推进重试）。
        public static void SleepCancellable(int milliseconds, CancellationToken ct, ManualResetEventSlim pauseGate)
        {
            int remaining = Math.Max(0, milliseconds);
            while (remaining > 0)
            {
                WaitPause(pauseGate, ct);
                int slice = Math.Min(50, remaining);
                Thread.Sleep(slice);
                remaining -= slice;
            }
            ct.ThrowIfCancellationRequested();
        }
    }

    // 非同账号分享文本包：CTB-SHARE1: + Base64(UTF8 清单 JSON)。
    // 接收方无需同一云账号即可导入；S3 预签名直链天然免登录，GDrive/OneDrive/WebDAV 直链仍可能需要发送方账号授权（导入端会明确提示）。
    internal static class TransferShareText
    {
        public const string Prefix = "CTB-SHARE1:";

        public static string EncodeManifest(TransferManifestDto manifest)
        {
            string json = ChunkStreamEngine.SerializeManifest(manifest);
            return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        }

        public static TransferManifestDto Decode(string text)
        {
            if (string.IsNullOrEmpty(text)) throw new Exception("分享内容为空");
            string t = text.Trim().Trim('\uFEFF', ' ', '\r', '\n', '\t');
            if (t.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                string b64 = t.Substring(Prefix.Length).Trim();
                byte[] raw = Convert.FromBase64String(b64);
                t = Encoding.UTF8.GetString(raw);
            }
            return ChunkStreamEngine.ParseManifestJson(t);
        }

        public static bool IsShareText(string text)
        {
            return !string.IsNullOrEmpty(text) && text.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
        }
    }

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
        [DataMember(Name = "chunk_mode")] public string ChunkMode { get; set; } // "count" | "size" | "single"
        [DataMember(Name = "channel")] public string Channel { get; set; }       // "local" | "onedrive" | "gdrive" | "s3" | "onedrive_local"
        [DataMember(Name = "created_utc")] public string CreatedUtc { get; set; }
        [DataMember(Name = "sender_device_id", EmitDefaultValue = false)] public string SenderDeviceId { get; set; }
        [DataMember(Name = "sender_device_name", EmitDefaultValue = false)] public string SenderDeviceName { get; set; }
        [DataMember(Name = "target_device_id", EmitDefaultValue = false)] public string TargetDeviceId { get; set; } // "" or "ALL" = 所有其他已登录设备
        [DataMember(Name = "target_device_name", EmitDefaultValue = false)] public string TargetDeviceName { get; set; }
        [DataMember(Name = "cloud_folder_id", EmitDefaultValue = false)] public string CloudFolderId { get; set; }
        [DataMember(Name = "cloud_manifest_id", EmitDefaultValue = false)] public string CloudManifestId { get; set; }
        [DataMember(Name = "chunks")] public List<TransferChunkDto> Chunks { get; set; }
    }

    [DataContract]
    internal class DeviceCardDto
    {
        [DataMember(Name = "device_id")] public string DeviceId { get; set; }
        [DataMember(Name = "device_name")] public string DeviceName { get; set; }
        [DataMember(Name = "host_name", EmitDefaultValue = false)] public string HostName { get; set; }
        [DataMember(Name = "last_seen_utc")] public string LastSeenUtc { get; set; }
        [DataMember(Name = "inbox_dir", EmitDefaultValue = false)] public string InboxDir { get; set; }
    }

    internal class CloudInboxItem
    {
        public string Channel;
        public string RemoteManifestId;
        public string RemoteFolderId;
        public TransferManifestDto Manifest;
        public bool IsMine;
        public bool IsForMe;
        public bool AlreadyReceived;
    }

    [DataContract]
    internal class DeviceInboxLiveRecord
    {
        [DataMember(Name = "transfer_id")] public string TransferId { get; set; }
        [DataMember(Name = "file_name")] public string FileName { get; set; }
        [DataMember(Name = "total_bytes")] public long TotalBytes { get; set; }
        [DataMember(Name = "sender_name")] public string SenderName { get; set; }
        [DataMember(Name = "channel")] public string Channel { get; set; }
        [DataMember(Name = "status")] public string Status { get; set; } // "downloading" | "merging" | "done" | "error" | "idm_queued"
        [DataMember(Name = "percent")] public int Percent { get; set; }
        [DataMember(Name = "message", EmitDefaultValue = false)] public string Message { get; set; }
        [DataMember(Name = "output_path", EmitDefaultValue = false)] public string OutputPath { get; set; }
        [DataMember(Name = "updated_utc")] public string UpdatedUtc { get; set; }
    }

    [DataContract]
    internal class DeviceInboxStatusFile
    {
        [DataMember(Name = "last_poll_utc", EmitDefaultValue = false)] public string LastPollUtc { get; set; }
        [DataMember(Name = "last_poll_note", EmitDefaultValue = false)] public string LastPollNote { get; set; }
        [DataMember(Name = "records")] public List<DeviceInboxLiveRecord> Records { get; set; }

        public static string FilePath { get { return Path.Combine(AppPaths.AppDataDir, "device_inbox_status.json"); } }

        static readonly object StatusLock = new object();

        public static DeviceInboxStatusFile Load()
        {
            lock (StatusLock)
            {
                var st = AtomicFileStore.ReadJsonWithBak<DeviceInboxStatusFile>(FilePath);
                if (st == null) st = new DeviceInboxStatusFile();
                if (st.Records == null) st.Records = new List<DeviceInboxLiveRecord>();
                return st;
            }
        }

        public static void UpsertRecord(DeviceInboxLiveRecord rec)
        {
            if (rec == null || string.IsNullOrEmpty(rec.TransferId)) return;
            lock (StatusLock)
            {
                var st = Load();
                rec.UpdatedUtc = DateTime.UtcNow.ToString("o");
                st.Records.RemoveAll(r => r != null && string.Equals(r.TransferId, rec.TransferId, StringComparison.OrdinalIgnoreCase));
                st.Records.Insert(0, rec);
                if (st.Records.Count > 60) st.Records.RemoveRange(60, st.Records.Count - 60);
                AtomicFileStore.WriteJson(FilePath, st);
            }
        }

        public static void RemoveRecord(string transferId)
        {
            if (string.IsNullOrEmpty(transferId)) return;
            lock (StatusLock)
            {
                var st = Load();
                int removed = st.Records.RemoveAll(r => r != null && string.Equals(r.TransferId, transferId, StringComparison.OrdinalIgnoreCase));
                if (removed > 0) AtomicFileStore.WriteJson(FilePath, st);
            }
        }

        public static void UpdatePollNote(string note)
        {
            lock (StatusLock)
            {
                var st = Load();
                st.LastPollUtc = DateTime.UtcNow.ToString("o");
                st.LastPollNote = note ?? "";
                AtomicFileStore.WriteJson(FilePath, st);
            }
        }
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
        [DataMember(Name = "device_id", EmitDefaultValue = false)] public string DeviceId { get; set; }
        [DataMember(Name = "device_name", EmitDefaultValue = false)] public string DeviceName { get; set; }
        [DataMember(Name = "inbox_dir")] public string InboxDir { get; set; }
        [DataMember(Name = "onedrive_inbox_dir")] public string OneDriveInboxDir { get; set; }
        [DataMember(Name = "default_channel")] public string DefaultChannel { get; set; } // "gdrive" | "onedrive" | "s3" | "onedrive_local"
        [DataMember(Name = "split_mode")] public string SplitMode { get; set; }           // Tab2 本地切片: "count" | "size"
        [DataMember(Name = "send_split_mode", EmitDefaultValue = false)] public string SendSplitMode { get; set; } // Tab0 设备直传: "auto" | "count" | "size"
        [DataMember(Name = "split_parts")] public int SplitParts { get; set; }
        [DataMember(Name = "max_chunk_mb")] public int MaxChunkMb { get; set; }
        [DataMember(Name = "merge_small_tail")] public bool MergeSmallTail { get; set; }
        [DataMember(Name = "range_threads")] public int RangeThreads { get; set; }
        [DataMember(Name = "delete_parts_after_merge")] public bool DeletePartsAfterMerge { get; set; }
        [DataMember(Name = "auto_receive_cloud", EmitDefaultValue = false)] public bool? AutoReceiveCloud { get; set; }
        [DataMember(Name = "delete_cloud_after_receive", EmitDefaultValue = false)] public bool? DeleteCloudAfterReceive { get; set; }
        [DataMember(Name = "prefer_idm_auto_receive", EmitDefaultValue = false)] public bool? PreferIdmAutoReceive { get; set; }
        [DataMember(Name = "poll_interval_sec", EmitDefaultValue = false)] public int PollIntervalSeconds { get; set; }
        [DataMember(Name = "small_file_nosplit_mb", EmitDefaultValue = false)] public int SmallFileNoSplitMb { get; set; }
        [DataMember(Name = "received_transfer_ids", EmitDefaultValue = false)] public List<string> ReceivedTransferIds { get; set; }

        public bool IsAutoReceiveEnabled { get { return !AutoReceiveCloud.HasValue || AutoReceiveCloud.Value; } }
        public bool IsDeleteCloudAfterReceive { get { return !DeleteCloudAfterReceive.HasValue || DeleteCloudAfterReceive.Value; } }
        public bool IsPreferIdmAutoReceive { get { return PreferIdmAutoReceive.HasValue && PreferIdmAutoReceive.Value; } }

        static readonly object ConfigLock = new object();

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

        static string GetCleanHostPrefix()
        {
            string host = (Environment.MachineName ?? "PC").Trim();
            var sb = new StringBuilder();
            foreach (char c in host)
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
            string prefix = sb.Length > 0 ? sb.ToString() : "PC";
            if (prefix.Length > 18) prefix = prefix.Substring(0, 18);
            return prefix;
        }

        public static string BuildDeterministicDeviceId()
        {
            string prefix = GetCleanHostPrefix();
            string machineGuid = "";
            try
            {
                using (var rk = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
                {
                    if (rk != null) machineGuid = (rk.GetValue("MachineGuid") as string ?? "").Trim();
                }
            }
            catch { }
            string seed = (machineGuid + "|" + (Environment.MachineName ?? "") + "|" + (Environment.UserName ?? "")).ToLowerInvariant();
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(seed));
                string hex6 = BitConverter.ToString(hash, 0, 3).Replace("-", "").ToLowerInvariant();
                return prefix + "_" + hex6;
            }
        }

        public void Normalize()
        {
            string stableId = BuildDeterministicDeviceId();
            if (!string.Equals(DeviceId, stableId, StringComparison.OrdinalIgnoreCase))
                DeviceId = stableId;
            if (string.IsNullOrEmpty(DeviceName))
                DeviceName = Environment.MachineName ?? "我的电脑";
            if (string.IsNullOrEmpty(InboxDir))
                InboxDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "工具箱收件箱");
            if (string.IsNullOrEmpty(OneDriveInboxDir))
                OneDriveInboxDir = DetectDefaultOneDriveInboxDir();

            bool gdBound = false, odBound = false;
            try
            {
                var gd = CloudAccountStore.GetProfile("gdrive");
                gdBound = gd != null && gd.IsBound;
                var od = CloudAccountStore.GetProfile("onedrive");
                odBound = od != null && od.IsBound;
            }
            catch { }

            if (string.IsNullOrEmpty(DefaultChannel))
            {
                if (gdBound) DefaultChannel = "gdrive";
                else if (odBound) DefaultChannel = "onedrive";
                else if (!string.IsNullOrEmpty(OneDriveInboxDir)) DefaultChannel = "onedrive_local";
                else DefaultChannel = "gdrive";
            }
            if (string.IsNullOrEmpty(SplitMode)) SplitMode = "count";
            if (string.IsNullOrEmpty(SendSplitMode)) SendSplitMode = "auto";
            if (SplitParts < 1 || SplitParts > 200) SplitParts = 10;
            if (MaxChunkMb < 1 || MaxChunkMb > 4096) MaxChunkMb = 600;
            if (RangeThreads < 1 || RangeThreads > 16) RangeThreads = 8;
            if (!AutoReceiveCloud.HasValue) AutoReceiveCloud = true;
            if (!DeleteCloudAfterReceive.HasValue) DeleteCloudAfterReceive = true;
            if (!PreferIdmAutoReceive.HasValue) PreferIdmAutoReceive = false;
            if (PollIntervalSeconds < 8 || PollIntervalSeconds > 300) PollIntervalSeconds = 15;
            if (SmallFileNoSplitMb < 1 || SmallFileNoSplitMb > 4096) SmallFileNoSplitMb = 100;
            if (ReceivedTransferIds == null) ReceivedTransferIds = new List<string>();
        }

        public bool HasReceived(string transferId)
        {
            if (string.IsNullOrEmpty(transferId) || ReceivedTransferIds == null) return false;
            for (int i = 0; i < ReceivedTransferIds.Count; i++)
                if (string.Equals(ReceivedTransferIds[i], transferId, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static void MarkReceivedAndSave(string transferId)
        {
            if (string.IsNullOrEmpty(transferId)) return;
            lock (ConfigLock)
            {
                var cfg = Load();
                if (!cfg.HasReceived(transferId))
                {
                    cfg.ReceivedTransferIds.Insert(0, transferId);
                    if (cfg.ReceivedTransferIds.Count > 500)
                        cfg.ReceivedTransferIds.RemoveRange(500, cfg.ReceivedTransferIds.Count - 500);
                    cfg.Save();
                }
            }
        }

        public static DeviceTransferConfig Load()
        {
            lock (ConfigLock)
            {
                bool existed = File.Exists(ConfigPath);
                var cfg = AtomicFileStore.ReadJsonWithBak<DeviceTransferConfig>(ConfigPath);
                bool needSave = false;
                if (cfg == null)
                {
                    cfg = new DeviceTransferConfig { MergeSmallTail = true, DeletePartsAfterMerge = true };
                    needSave = true;
                }
                if (string.IsNullOrEmpty(cfg.DeviceId)) needSave = true;
                cfg.Normalize();
                if (needSave || !existed)
                {
                    try { AtomicFileStore.WriteJson(ConfigPath, cfg); }
                    catch (Exception ex) { DiagnosticLog.Warn("DeviceTransferConfig.Load", "写回设备直传配置失败", ex); }
                }
                return cfg;
            }
        }

        public void Save()
        {
            lock (ConfigLock)
            {
                Normalize();
                AtomicFileStore.WriteJson(ConfigPath, this);
            }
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

        /// <summary>
        /// 小文件直传专用（免拷贝到临时目录）：直接顺序计算原文件 SHA-256，生成单卷直传清单。
        /// </summary>
        public static TransferManifestDto BuildSingleFileManifest(string srcFile, CancellationToken ct, Action<long, long, string> onProgress)
        {
            var fi = new FileInfo(srcFile);
            if (!fi.Exists) throw new FileNotFoundException("找不到待发送文件", srcFile);
            long total = fi.Length;
            string origName = SanitizeSafeFileName(fi.Name);

            byte[] buf = new byte[1024 * 1024];
            long done = 0;
            string hex;
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024))
            {
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    sha.TransformBlock(buf, 0, n, null, 0);
                    done += n;
                    if (onProgress != null)
                        onProgress(done, total, string.Format("正在计算校验值：{0} ({1}/{2})", origName, FormatUtil.FormatBytes(done), FormatUtil.FormatBytes(total)));
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                hex = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }

            return new TransferManifestDto
            {
                Version = 1,
                TransferId = DateTime.Now.ToString("yyyyMMdd_HHmmss_") + Guid.NewGuid().ToString("N").Substring(0, 6),
                FileName = origName,
                TotalBytes = total,
                TotalSha256 = hex,
                ChunkMode = "single",
                Channel = "local",
                CreatedUtc = DateTime.UtcNow.ToString("o"),
                Chunks = new List<TransferChunkDto>
                {
                    new TransferChunkDto
                    {
                        Index = 1,
                        PartName = origName,
                        Size = total,
                        Sha256 = hex
                    }
                }
            };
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

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern void SHChangeNotify(uint wEventId, uint uFlags, string dwItem1, string dwItem2);

        static void NotifyShellDirectoryChanged(string filePath)
        {
            const uint SHCNE_CREATE = 0x00000002;
            const uint SHCNE_UPDATEDIR = 0x00001000;
            const uint SHCNF_PATHW = 0x0005;
            const uint SHCNF_FLUSHNOWAIT = 0x2000;
            try
            {
                if (string.IsNullOrEmpty(filePath)) return;
                SHChangeNotify(SHCNE_CREATE, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, filePath, null);
                string dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, dir, null);
                    string parent = Path.GetDirectoryName(dir);
                    if (!string.IsNullOrEmpty(parent))
                        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, parent, null);
                }
            }
            catch { }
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
                NotifyShellDirectoryChanged(finalPath);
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
                    catch (Exception ex) { DiagnosticLog.Warn("IDM.RefreshUrl", "刷新 OneDrive 分卷直链失败，回退旧 URL：" + c.PartName, ex); }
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
            DownloadFileEx(url, destPath, knownSize, bearerProvider, null, hubCfg, threads, ct, onProgress, null);
        }

        public static void DownloadFileEx(
            string url,
            string destPath,
            long knownSize,
            string bearerProvider,
            string customAuthHeader,
            ProxyHubConfig hubCfg,
            int threads,
            CancellationToken ct,
            Action<long, long> onProgress)
        {
            DownloadFileEx(url, destPath, knownSize, bearerProvider, customAuthHeader, hubCfg, threads, ct, onProgress, null);
        }

        public static void DownloadFileEx(
            string url,
            string destPath,
            long knownSize,
            string bearerProvider,
            string customAuthHeader,
            ProxyHubConfig hubCfg,
            int threads,
            CancellationToken ct,
            Action<long, long> onProgress,
            ManualResetEventSlim pauseGate)
        {
            string dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmpPath = destPath + ".tbpart";
            if (ServicePointManager.DefaultConnectionLimit < 64)
                ServicePointManager.DefaultConnectionLimit = 64;

            IWebProxy proxy = !string.IsNullOrEmpty(bearerProvider)
                ? CloudAuthClient.ResolveHttpProxy(hubCfg, bearerProvider)
                : WebRequest.DefaultWebProxy;

            TransferControls.WaitPause(pauseGate, ct);
            long total = knownSize;
            bool supportsRange = false;
            ProbeUrl(url, bearerProvider, customAuthHeader, hubCfg, proxy, ct, ref total, out supportsRange);

            int workerCount = (!supportsRange || total < 2L * 1024 * 1024) ? 1 : Math.Max(1, Math.Min(16, threads));
            if (workerCount == 1)
            {
                DownloadSingleStream(url, tmpPath, destPath, total, bearerProvider, customAuthHeader, hubCfg, proxy, ct, onProgress, pauseGate);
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
                                TransferControls.WaitPause(pauseGate, ct);
                                try
                                {
                                    DownloadRangeSegment(url, curPos, end, bearerProvider, customAuthHeader, hubCfg, proxy, ct, pauseGate, (pos, buf, count) =>
                                    {
                                        TransferControls.WaitPause(pauseGate, ct);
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
                                    TransferControls.SleepCancellable(500 * (attempt + 1), ct, pauseGate);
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

        static void ProbeUrl(string url, string provider, string customAuthHeader, ProxyHubConfig hubCfg, IWebProxy proxy, CancellationToken ct, ref long total, out bool supportsRange)
        {
            supportsRange = false;
            var req = (HttpWebRequest)WebRequest.Create(url);
            using (TransferControls.Track(req, ct))
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    req.Method = "HEAD";
                    req.Timeout = 15000;
                    req.UserAgent = "ContextToolbox/" + AppVersionInfo.Version;
                    if (proxy != null) req.Proxy = proxy;
                    if (!string.IsNullOrEmpty(customAuthHeader)) req.Headers["Authorization"] = customAuthHeader;
                    else
                    {
                        string tok = GetTokenIfNeeded(provider, hubCfg, false);
                        if (!string.IsNullOrEmpty(tok)) req.Headers["Authorization"] = "Bearer " + tok;
                    }
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        if (resp.ContentLength > 0) total = resp.ContentLength;
                        string ar = resp.Headers["Accept-Ranges"] ?? "";
                        supportsRange = string.Equals(ar, "bytes", StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    ct.ThrowIfCancellationRequested();
                    supportsRange = total >= 2L * 1024 * 1024;
                }
            }
        }

        static void DownloadSingleStream(string url, string tmpPath, string destPath, long total, string provider, string customAuthHeader, ProxyHubConfig hubCfg, IWebProxy proxy, CancellationToken ct, Action<long, long> onProgress, ManualResetEventSlim pauseGate)
        {
            IWebProxy curProxy = proxy;
            bool forceRefresh = false;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                TransferControls.WaitPause(pauseGate, ct);
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 60000;
                req.ReadWriteTimeout = 60000;
                req.UserAgent = "ContextToolbox/" + AppVersionInfo.Version;
                if (curProxy != null) req.Proxy = curProxy;
                if (!string.IsNullOrEmpty(customAuthHeader)) req.Headers["Authorization"] = customAuthHeader;
                else
                {
                    string tok = GetTokenIfNeeded(provider, hubCfg, forceRefresh);
                    if (!string.IsNullOrEmpty(tok)) req.Headers["Authorization"] = "Bearer " + tok;
                }

                using (TransferControls.Track(req, ct))
                {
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
                                TransferControls.WaitPause(pauseGate, ct);
                                fs.Write(buf, 0, n);
                                got += n;
                                if (onProgress != null) onProgress(got, Math.Max(got, expected));
                            }
                        }
                        if (File.Exists(destPath)) File.Delete(destPath);
                        File.Move(tmpPath, destPath);
                        return;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (WebException wex)
                    {
                        ct.ThrowIfCancellationRequested();
                        var er = wex.Response as HttpWebResponse;
                        int code = er != null ? (int)er.StatusCode : 0;
                        if (er != null) er.Dispose();
                        if (code == 401 && !forceRefresh && !string.IsNullOrEmpty(provider))
                        {
                            forceRefresh = true;
                            continue;
                        }
                        if (code == 403 || code == 404 || attempt >= 3) throw;
                        DiagnosticLog.Warn("RangeDownloader.Single", "单流下载瞬断，重试第 " + (attempt + 1) + " 次", wex);
                        TransferControls.SleepCancellable(1000 * (attempt + 1), ct, pauseGate);
                        if (!string.IsNullOrEmpty(provider))
                            curProxy = CloudAuthClient.ResolveHttpProxy(hubCfg, provider);
                    }
                    catch (IOException ioEx)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (attempt >= 3) throw;
                        DiagnosticLog.Warn("RangeDownloader.Single", "单流读写中断，重试第 " + (attempt + 1) + " 次", ioEx);
                        TransferControls.SleepCancellable(1000 * (attempt + 1), ct, pauseGate);
                        if (!string.IsNullOrEmpty(provider))
                            curProxy = CloudAuthClient.ResolveHttpProxy(hubCfg, provider);
                    }
                }
            }
        }

        static void DownloadRangeSegment(string url, long start, long end, string provider, string customAuthHeader, ProxyHubConfig hubCfg, IWebProxy proxy, CancellationToken ct, ManualResetEventSlim pauseGate, Action<long, byte[], int> onChunk)
        {
            long expectedLen = end - start + 1;
            long written = 0;
            IWebProxy curProxy = proxy;
            bool forceRefresh = false;

            for (int attempt = 0; attempt < 5 && written < expectedLen; attempt++)
            {
                TransferControls.WaitPause(pauseGate, ct);
                long segStart = start + written;
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 45000;
                req.ReadWriteTimeout = 45000;
                req.UserAgent = "ContextToolbox/" + AppVersionInfo.Version;
                if (curProxy != null) req.Proxy = curProxy;
                req.AddRange(segStart, end);
                if (!string.IsNullOrEmpty(customAuthHeader)) req.Headers["Authorization"] = customAuthHeader;
                else
                {
                    string tok = GetTokenIfNeeded(provider, hubCfg, forceRefresh);
                    if (!string.IsNullOrEmpty(tok)) req.Headers["Authorization"] = "Bearer " + tok;
                }

                using (TransferControls.Track(req, ct))
                {
                    try
                    {
                        using (var resp = (HttpWebResponse)req.GetResponse())
                        using (var rs = resp.GetResponseStream())
                        {
                            if (resp.StatusCode == HttpStatusCode.OK && segStart > 0)
                                throw new Exception("服务端未响应分段 Range (HTTP 200)");
                            byte[] buf = new byte[128 * 1024];
                            int n;
                            long pos = segStart;
                            while (rs != null && written < expectedLen && (n = rs.Read(buf, 0, (int)Math.Min(buf.Length, expectedLen - written))) > 0)
                            {
                                TransferControls.WaitPause(pauseGate, ct);
                                onChunk(pos, buf, n);
                                pos += n;
                                written += n;
                            }
                        }
                        if (written >= expectedLen) return;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (WebException wex)
                    {
                        ct.ThrowIfCancellationRequested();
                        var er = wex.Response as HttpWebResponse;
                        int code = er != null ? (int)er.StatusCode : 0;
                        if (er != null) er.Dispose();
                        if (code == 401 && !forceRefresh && !string.IsNullOrEmpty(provider))
                        {
                            forceRefresh = true;
                            continue;
                        }
                        if (code == 403 || code == 404 || attempt >= 4) throw;
                        DiagnosticLog.Warn("RangeDownloader.Segment", string.Format("分段 {0}-{1} 瞬断（已下 {2}B），重探代理并断点续传第 {3} 次", start, end, written, attempt + 1), wex);
                        TransferControls.SleepCancellable(1000 * (attempt + 1), ct, pauseGate);
                        if (!string.IsNullOrEmpty(provider))
                            curProxy = CloudAuthClient.ResolveHttpProxy(hubCfg, provider);
                    }
                    catch (IOException ioEx)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (attempt >= 4) throw;
                        DiagnosticLog.Warn("RangeDownloader.Segment", string.Format("分段 {0}-{1} IO中断（已下 {2}B），断点续传第 {3} 次", start, end, written, attempt + 1), ioEx);
                        TransferControls.SleepCancellable(1000 * (attempt + 1), ct, pauseGate);
                        if (!string.IsNullOrEmpty(provider))
                            curProxy = CloudAuthClient.ResolveHttpProxy(hubCfg, provider);
                    }
                }
            }
            if (written < expectedLen)
                throw new IOException(string.Format("分段下载不完整（期望 {0} B，实际 {1} B）", expectedLen, written));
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
            string ignoredFolder;
            UploadPartStreamingEx(channel, appCfg, hubCfg, devCfg, localPartPath, transferId, days, ct, onProgress, out outUrl, out outFileId, out outS3Key, out ignoredFolder);
        }

        public static void UploadPartStreamingEx(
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
            out string outS3Key,
            out string outFolderId)
        {
            UploadPartStreamingEx(channel, appCfg, hubCfg, devCfg, localPartPath, transferId, days, ct, onProgress, null,
                out outUrl, out outFileId, out outS3Key, out outFolderId);
        }

        public static void UploadPartStreamingEx(
            string channel,
            AppConfig appCfg,
            ProxyHubConfig hubCfg,
            DeviceTransferConfig devCfg,
            string localPartPath,
            string transferId,
            int days,
            CancellationToken ct,
            Action<long, long> onProgress,
            ManualResetEventSlim pauseGate,
            out string outUrl,
            out string outFileId,
            out string outS3Key,
            out string outFolderId)
        {
            TransferControls.WaitPause(pauseGate, ct);
            outUrl = null;
            outFileId = null;
            outS3Key = null;
            outFolderId = null;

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
                        TransferControls.WaitPause(pauseGate, ct);
                        outFs.Write(buf, 0, n);
                        copied += n;
                        if (onProgress != null) onProgress(copied, len);
                    }
                }
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                outUrl = dst;
                outFolderId = dstDir;
                return;
            }

            if (ch == "s3")
            {
                if (appCfg == null || !appCfg.HasCloudCredentials())
                    throw new Exception("请先在「⚙ 统一设置 → ☁ S3存储」填写有效的 S3 密钥。");
                var s3 = new S3Client(appCfg);
                string key = s3.UploadFile(localPartPath, partName, days > 0 ? days : 7, pauseGate, ct,
                    (sent, tot, msg) => { if (onProgress != null) onProgress(sent, tot); }, null);
                outS3Key = key;
                outUrl = s3.GeneratePresignedUrl(key, days > 0 ? days : 7);
                return;
            }

            if (ch == "onedrive")
            {
                UploadPartToOneDrive(hubCfg, localPartPath, transferId, partName, ct, onProgress, pauseGate, out outUrl, out outFileId);
                outFolderId = "ContextToolbox/DeviceInbox/" + transferId;
                return;
            }

            if (ch == "gdrive")
            {
                UploadPartToGDrive(hubCfg, localPartPath, transferId, partName, ct, onProgress, pauseGate, out outUrl, out outFileId, out outFolderId);
                return;
            }

            if (CloudDeviceInboxEngine.IsWebDavChannel(ch))
            {
                UploadPartToWebDav(hubCfg, ch, localPartPath, transferId, partName, ct, onProgress, pauseGate, out outUrl, out outFolderId);
                return;
            }

            throw new Exception("不支持的传输渠道：" + channel);
        }

        static void UploadPartToWebDav(
            ProxyHubConfig hubCfg, string channelKey, string localPath, string transferId, string partName,
            CancellationToken ct, Action<long, long> onProgress, ManualResetEventSlim pauseGate, out string outUrl, out string outFolderId)
        {
            TransferControls.WaitPause(pauseGate, ct);
            string baseDir, user, pass;
            if (!CloudDeviceInboxEngine.TryGetWebDavConfig(hubCfg, channelKey, out baseDir, out user, out pass))
                throw new Exception("请先在「🔑 账号与同步」中配置该 WebDAV 服务商的地址、账号与应用密码。");

            string inboxUrl = baseDir + "DeviceInbox/";
            string txDirUrl = inboxUrl + Uri.EscapeDataString(transferId) + "/";
            CloudBackupProviders.EnsureWebDavDir(baseDir, user, pass);
            CloudBackupProviders.EnsureWebDavDir(inboxUrl, user, pass);
            CloudBackupProviders.EnsureWebDavDir(txDirUrl, user, pass);

            string targetUrl = txDirUrl + Uri.EscapeDataString(partName);
            long total = new FileInfo(localPath).Length;

            var req = (HttpWebRequest)WebRequest.Create(targetUrl);
            req.Method = "PUT";
            req.AllowWriteStreamBuffering = false;
            req.ContentLength = total;
            req.ContentType = "application/octet-stream";
            req.Timeout = 300000;
            req.ReadWriteTimeout = 120000;
            req.UserAgent = "ContextToolbox/" + AppVersionInfo.Version;
            if (!string.IsNullOrEmpty(user))
                req.Headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + (pass ?? "")));

            byte[] buf = new byte[512 * 1024];
            long sent = 0;
            using (TransferControls.Track(req, ct))
            {
                try
                {
                    using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var rs = req.GetRequestStream())
                    {
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            TransferControls.WaitPause(pauseGate, ct);
                            rs.Write(buf, 0, n);
                            sent += n;
                            if (onProgress != null) onProgress(sent, total);
                        }
                    }
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        int code = (int)resp.StatusCode;
                        if (code < 200 || code >= 300) throw new Exception("WebDAV 上传分卷失败 HTTP " + code);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    ct.ThrowIfCancellationRequested();
                    throw;
                }
            }

            outUrl = targetUrl;
            outFolderId = txDirUrl;
        }

        static void UploadPartToOneDrive(
            ProxyHubConfig hubCfg, string localPath, string transferId, string partName,
            CancellationToken ct, Action<long, long> onProgress, ManualResetEventSlim pauseGate, out string outUrl, out string outFileId)
        {
            TransferControls.WaitPause(pauseGate, ct);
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

            const int chunkSz = 12 * 320 * 1024; // 3.75 MiB（Microsoft Graph 严格要求为 320 KiB 的精确倍数）
            const int streamSlice = 256 * 1024;
            byte[] buf = new byte[chunkSz];
            long offset = 0;
            GraphDriveItemWithUrlDto finalItem = null;

            using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                while (offset < total || total == 0)
                {
                    TransferControls.WaitPause(pauseGate, ct);
                    int read = total == 0 ? 0 : ReadExact(fs, buf, (int)Math.Min(chunkSz, total - offset));
                    if (total > 0 && read <= 0) break;

                    byte[] respBytes = null;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        var req = (HttpWebRequest)WebRequest.Create(sess.UploadUrl);
                        using (TransferControls.Track(req, ct))
                        try
                        {
                            req.Method = "PUT";
                            req.AllowWriteStreamBuffering = false;
                            req.Timeout = 120000;
                            req.ReadWriteTimeout = 120000;
                            req.ContentType = "application/octet-stream";
                            req.ContentLength = read;
                            if (proxy != null) req.Proxy = proxy;
                            req.Headers["Content-Range"] = total == 0
                                ? "bytes */0"
                                : string.Format("bytes {0}-{1}/{2}", offset, offset + read - 1, total);

                            if (read > 0)
                            {
                                using (var rs = req.GetRequestStream())
                                {
                                    int written = 0;
                                    while (written < read)
                                    {
                                        TransferControls.WaitPause(pauseGate, ct);
                                        int take = Math.Min(streamSlice, read - written);
                                        rs.Write(buf, written, take);
                                        written += take;
                                        if (onProgress != null) onProgress(offset + written, total);
                                    }
                                }
                            }

                            using (var resp = (HttpWebResponse)req.GetResponse())
                            using (var sr = resp.GetResponseStream())
                            {
                                if (sr != null)
                                {
                                    using (var ms = new MemoryStream()) { sr.CopyTo(ms); respBytes = ms.ToArray(); }
                                }
                            }
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (attempt >= 2) throw;
                            TransferControls.SleepCancellable(800 * (attempt + 1), ct, pauseGate);
                        }
                    }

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

        internal static string FindGDriveSubFolder(string token, IWebProxy proxy, string parentId, string name)
        {
            string q = Uri.EscapeDataString(string.Format("'{0}' in parents and name='{1}' and mimeType='application/vnd.google-apps.folder' and trashed=false", parentId, name.Replace("'", "\\'")));
            WebHeaderCollection rh;
            var res = CloudAuthClient.JsonDeserialize<GDriveFileListResp>(CloudAuthClient.HttpSend(
                "https://www.googleapis.com/drive/v3/files?q=" + q + "&orderBy=createdTime+asc&fields=files(id,name)", "GET", null,
                new Dictionary<string, string> { { "Authorization", "Bearer " + token } }, proxy, 30000, out rh));
            if (res != null && res.Files != null && res.Files.Count > 0) return res.Files[0].Id;
            return null;
        }

        static readonly object GDriveFolderLock = new object();

        internal static string EnsureGDriveSubFolder(string token, IWebProxy proxy, string parentId, string name)
        {
            lock (GDriveFolderLock)
            {
                string existing = FindGDriveSubFolder(token, proxy, parentId, name);
                if (!string.IsNullOrEmpty(existing)) return existing;

                byte[] meta = Encoding.UTF8.GetBytes(string.Format("{{\"name\":\"{0}\",\"mimeType\":\"application/vnd.google-apps.folder\",\"parents\":[\"{1}\"]}}",
                    name.Replace("\"", "\\\""), parentId));
                WebHeaderCollection rh;
                var created = CloudAuthClient.JsonDeserialize<GDriveFileDto>(CloudAuthClient.HttpSend(
                    "https://www.googleapis.com/drive/v3/files", "POST", meta,
                    new Dictionary<string, string> { { "Authorization", "Bearer " + token }, { "Content-Type", "application/json" } },
                    proxy, 30000, out rh));
                return created != null ? created.Id : "";
            }
        }

        static void UploadPartToGDrive(
            ProxyHubConfig hubCfg, string localPath, string transferId, string partName,
            CancellationToken ct, Action<long, long> onProgress, ManualResetEventSlim pauseGate, out string outUrl, out string outFileId, out string outFolderId)
        {
            TransferControls.WaitPause(pauseGate, ct);
            outUrl = null;
            outFileId = null;
            outFolderId = null;
            string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
            long total = new FileInfo(localPath).Length;

            // 先定位/创建 DeviceInbox/<transferId>（加锁防多卷并发创建重复目录）
            string inboxRootId = EnsureGDriveSubFolder(tok, proxy, "root", "ContextToolbox_DeviceInbox");
            string txFolderId = EnsureGDriveSubFolder(tok, proxy, inboxRootId, transferId);
            outFolderId = txFolderId;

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

            // 16 MB 分块（满足 Google Drive 256 KiB 整数倍要求）+ 流式 256KB 推送，大幅减少跨海代理 308 停等 RTT
            const int chunkSz = 16 * 1024 * 1024;
            const int streamSlice = 256 * 1024;
            byte[] buf = new byte[chunkSz];
            long offset = 0;
            GDriveFileDto finalDto = null;

            using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                while (offset < total || total == 0)
                {
                    TransferControls.WaitPause(pauseGate, ct);
                    int read = total == 0 ? 0 : ReadExact(fs, buf, (int)Math.Min(chunkSz, total - offset));
                    if (total > 0 && read <= 0) break;

                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        var req = (HttpWebRequest)WebRequest.Create(sessionUri);
                        using (TransferControls.Track(req, ct))
                        try
                        {
                            req.Method = "PUT";
                            req.AllowWriteStreamBuffering = false;
                            req.Timeout = 180000;
                            req.ReadWriteTimeout = 180000;
                            req.ContentType = "application/octet-stream";
                            req.ContentLength = read;
                            if (proxy != null) req.Proxy = proxy;
                            if (total > 0)
                                req.Headers["Content-Range"] = string.Format("bytes {0}-{1}/{2}", offset, offset + read - 1, total);

                            if (read > 0)
                            {
                                using (var rs = req.GetRequestStream())
                                {
                                    int written = 0;
                                    while (written < read)
                                    {
                                        TransferControls.WaitPause(pauseGate, ct);
                                        int take = Math.Min(streamSlice, read - written);
                                        rs.Write(buf, written, take);
                                        written += take;
                                        if (onProgress != null) onProgress(offset + written, total);
                                    }
                                }
                            }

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
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (attempt >= 2) throw;
                            TransferControls.SleepCancellable(800 * (attempt + 1), ct, pauseGate);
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

    // =========================================================================
    // 云端设备直传自动收件箱引擎（零人工干预：设备名片登记 / 云端清单发布 / 多通道巡检 / 静默下载合并 / 自动清理）
    // 支持同账号：Google Drive / OneDrive API / S3 桶 / OneDrive 本地同步目录
    // =========================================================================
    internal static class CloudDeviceInboxEngine
    {
        const string GDriveRootName = "ContextToolbox_DeviceInbox";
        const string GDriveManifestsDir = "_manifests";
        const string GDriveDevicesDir = "_devices";
        const string OneDriveRootRel = "ContextToolbox/DeviceInbox";
        const string S3ManifestPrefix = "device-inbox/_manifests/";
        const string S3DevicePrefix = "device-inbox/_devices/";

        public static bool IsWebDavChannel(string ch)
        {
            if (string.IsNullOrEmpty(ch)) return false;
            return string.Equals(ch, "webdav", StringComparison.OrdinalIgnoreCase)
                || ch.StartsWith("webdav:", StringComparison.OrdinalIgnoreCase);
        }

        public static string ParseWebDavProfileId(string ch)
        {
            if (string.IsNullOrEmpty(ch)) return null;
            if (ch.StartsWith("webdav:", StringComparison.OrdinalIgnoreCase) && ch.Length > 7)
                return ch.Substring(7).Trim().ToLowerInvariant();
            return null;
        }

        public static bool TryGetWebDavConfig(ProxyHubConfig hubCfg, out string baseDir, out string user, out string pass)
        {
            return TryGetWebDavConfig(hubCfg, null, out baseDir, out user, out pass);
        }

        public static bool TryGetWebDavConfig(ProxyHubConfig hubCfg, string channelOrProfileId, out string baseDir, out string user, out string pass)
        {
            baseDir = null; user = null; pass = null;
            try
            {
                var h = hubCfg ?? ProxyHubConfig.Load();
                string pid = ParseWebDavProfileId(channelOrProfileId) ?? (string.Equals(channelOrProfileId, "webdav", StringComparison.OrdinalIgnoreCase) ? null : channelOrProfileId);
                var prof = CloudAccountStore.GetWebDavProfileById(pid, h);
                if (prof != null && prof.IsConfigured)
                {
                    baseDir = CloudBackupProviders.NormalizeWebDavDir(prof.Url);
                    user = (prof.User ?? "").Trim();
                    pass = prof.Password ?? "";
                    return true;
                }

                if (!string.IsNullOrEmpty(pid)) return false;

                string url = (h.WebDavUrl ?? "").Trim();
                string u = (h.WebDavUser ?? "").Trim();
                string p = CloudAccountStore.Load().WebDavPassword ?? "";
                if (string.IsNullOrEmpty(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
                if (string.IsNullOrEmpty(u) && string.IsNullOrEmpty(p)) return false;
                baseDir = CloudBackupProviders.NormalizeWebDavDir(url);
                user = u;
                pass = p;
                return true;
            }
            catch { return false; }
        }

        public static List<string> ListReadyCloudChannels(AppConfig appCfg)
        {
            var list = new List<string>();
            try
            {
                var gd = CloudAccountStore.GetProfile("gdrive");
                if (gd != null && gd.IsBound) list.Add("gdrive");
            }
            catch { }
            try
            {
                var od = CloudAccountStore.GetProfile("onedrive");
                if (od != null && od.IsBound) list.Add("onedrive");
            }
            catch { }
            try
            {
                var wdList = CloudAccountStore.GetConfiguredWebDavProfiles(ProxyHubConfig.Load());
                foreach (var wp in wdList)
                    if (wp != null && wp.IsConfigured) list.Add("webdav:" + wp.Id);
            }
            catch { }
            try
            {
                if (appCfg != null && appCfg.Settings != null && appCfg.Settings.EnableAltare && appCfg.HasCloudCredentials())
                    list.Add("s3");
            }
            catch { }
            return list;
        }

        public static string GetChannelDisplayName(string ch)
        {
            string low = (ch ?? "").ToLowerInvariant();
            if (low.StartsWith("webdav:", StringComparison.Ordinal))
            {
                string pid = low.Substring(7);
                return "WebDAV (" + WebDavPresets.Get(pid).ShortName + ")";
            }
            switch (low)
            {
                case "gdrive": return "Google Drive";
                case "onedrive": return "OneDrive API";
                case "webdav": return "WebDAV";
                case "s3": return "S3 对象存储";
                case "onedrive_local": return "OneDrive 同步盘";
                default: return ch ?? "未知";
            }
        }

        static string UpsertGDriveTextFile(string tok, IWebProxy proxy, string parentFolderId, string fileName, string utf8Text)
        {
            byte[] data = Encoding.UTF8.GetBytes(utf8Text ?? "");
            string q = Uri.EscapeDataString(string.Format("'{0}' in parents and name='{1}' and trashed=false", parentFolderId, fileName.Replace("'", "\\'")));
            WebHeaderCollection rh;
            var found = CloudAuthClient.JsonDeserialize<GDriveFileListResp>(CloudAuthClient.HttpSend(
                "https://www.googleapis.com/drive/v3/files?q=" + q + "&fields=files(id,name)", "GET", null,
                new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 25000, out rh));

            if (found != null && found.Files != null && found.Files.Count > 0 && !string.IsNullOrEmpty(found.Files[0].Id))
            {
                string fid = found.Files[0].Id;
                CloudAuthClient.HttpSend(
                    "https://www.googleapis.com/upload/drive/v3/files/" + Uri.EscapeDataString(fid) + "?uploadType=media",
                    "PATCH", data,
                    new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Content-Type", "application/json; charset=UTF-8" } },
                    proxy, 30000, out rh);
                return fid;
            }

            string metaJson = string.Format("{{\"name\":\"{0}\",\"parents\":[\"{1}\"]}}", fileName.Replace("\"", "\\\""), parentFolderId);
            CloudAuthClient.HttpSend(
                "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=id,name",
                "POST", Encoding.UTF8.GetBytes(metaJson),
                new Dictionary<string, string> {
                    { "Authorization", "Bearer " + tok },
                    { "Content-Type", "application/json; charset=UTF-8" },
                    { "X-Upload-Content-Type", "application/json; charset=UTF-8" },
                    { "X-Upload-Content-Length", data.Length.ToString() }
                }, proxy, 25000, out rh);
            string sessionUri = rh != null ? rh["Location"] : null;
            if (string.IsNullOrEmpty(sessionUri)) throw new Exception("Google Drive 上传文本清单未返回 Location");
            WebHeaderCollection rh2;
            byte[] resp = CloudAuthClient.HttpSend(sessionUri, "PUT", data,
                new Dictionary<string, string> { { "Content-Type", "application/json; charset=UTF-8" } }, proxy, 30000, out rh2);
            var dto = CloudAuthClient.JsonDeserialize<GDriveFileDto>(resp);
            return dto != null ? dto.Id : "";
        }

        public static void HeartbeatDevice(string channel, AppConfig appCfg, ProxyHubConfig hubCfg, DeviceTransferConfig devCfg)
        {
            string ch = (channel ?? "").ToLowerInvariant();
            var card = new DeviceCardDto
            {
                DeviceId = devCfg.DeviceId,
                DeviceName = devCfg.DeviceName,
                HostName = Environment.MachineName ?? "",
                LastSeenUtc = DateTime.UtcNow.ToString("o"),
                InboxDir = devCfg.InboxDir
            };
            string json = Encoding.UTF8.GetString(CloudAuthClient.JsonSerialize(card));
            string fileName = "dev_" + ChunkStreamEngine.SanitizeSafeFileName(devCfg.DeviceId) + ".json";
            string hostPrefix = "dev_" + ChunkStreamEngine.SanitizeSafeFileName((Environment.MachineName ?? "PC").Trim());
            if (hostPrefix.Length > 22) hostPrefix = hostPrefix.Substring(0, 22);
            hostPrefix += "_";

            if (ch == "gdrive")
            {
                string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
                var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
                string rootId = CloudChunkTransferEngine.EnsureGDriveSubFolder(tok, proxy, "root", GDriveRootName);
                string devDirId = CloudChunkTransferEngine.EnsureGDriveSubFolder(tok, proxy, rootId, GDriveDevicesDir);
                UpsertGDriveTextFile(tok, proxy, devDirId, fileName, json);
                // 自动清理本机此前升级遗留的旧随机后缀名片，避免设备下拉框出现重复项
                try
                {
                    string q = Uri.EscapeDataString("'" + devDirId + "' in parents and trashed=false");
                    WebHeaderCollection rh;
                    var existing = CloudAuthClient.JsonDeserialize<GDriveFileListResp>(CloudAuthClient.HttpSend(
                        "https://www.googleapis.com/drive/v3/files?q=" + q + "&fields=files(id,name)", "GET", null,
                        new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 20000, out rh));
                    if (existing != null && existing.Files != null)
                    {
                        foreach (var f in existing.Files)
                        {
                            if (f == null || string.IsNullOrEmpty(f.Id) || string.IsNullOrEmpty(f.Name)) continue;
                            if (!string.Equals(f.Name, fileName, StringComparison.OrdinalIgnoreCase)
                                && f.Name.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase)
                                && f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                            {
                                try { CloudAuthClient.HttpSend("https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(f.Id), "DELETE", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 15000, out rh); } catch { }
                            }
                        }
                    }
                }
                catch { }
            }
            else if (ch == "onedrive")
            {
                string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
                var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
                string url = "https://graph.microsoft.com/v1.0/me/drive/special/approot:/" + OneDriveRootRel + "/_devices/" + Uri.EscapeDataString(fileName) + ":/content";
                WebHeaderCollection rh;
                CloudAuthClient.HttpSend(url, "PUT", Encoding.UTF8.GetBytes(json),
                    new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Content-Type", "application/json; charset=UTF-8" } },
                    proxy, 25000, out rh);
                try
                {
                    byte[] raw = CloudAuthClient.HttpSend("https://graph.microsoft.com/v1.0/me/drive/special/approot:/" + OneDriveRootRel + "/_devices:/children",
                        "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 20000, out rh);
                    var list = CloudAuthClient.JsonDeserialize<GraphItemListResp>(raw);
                    if (list != null && list.Value != null)
                    {
                        foreach (var it in list.Value)
                        {
                            if (it == null || string.IsNullOrEmpty(it.Id) || string.IsNullOrEmpty(it.Name)) continue;
                            if (!string.Equals(it.Name, fileName, StringComparison.OrdinalIgnoreCase)
                                && it.Name.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase)
                                && it.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                            {
                                try { CloudAuthClient.HttpSend("https://graph.microsoft.com/v1.0/me/drive/items/" + Uri.EscapeDataString(it.Id), "DELETE", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 15000, out rh); } catch { }
                            }
                        }
                    }
                }
                catch { }
            }
            else if (ch == "s3")
            {
                if (appCfg == null || !appCfg.HasCloudCredentials()) return;
                var s3 = new S3Client(appCfg);
                s3.RequestWithRetry("PUT", S3DevicePrefix + fileName, null, Encoding.UTF8.GetBytes(json), "application/json", null, null, CancellationToken.None, null, null);
                try
                {
                    foreach (var o in s3.ListObjects(CancellationToken.None))
                    {
                        if (o == null || string.IsNullOrEmpty(o.Key) || !o.Key.StartsWith(S3DevicePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string bn = o.Key.Substring(S3DevicePrefix.Length);
                        if (!string.Equals(bn, fileName, StringComparison.OrdinalIgnoreCase)
                            && bn.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase)
                            && bn.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        {
                            try { s3.DeleteObject(o.Key, CancellationToken.None); } catch { }
                        }
                    }
                }
                catch { }
            }
            else if (IsWebDavChannel(ch))
            {
                string baseDir, wu, wp;
                if (!TryGetWebDavConfig(hubCfg, ch, out baseDir, out wu, out wp)) return;
                string inboxUrl = baseDir + "DeviceInbox/";
                string devUrl = inboxUrl + "_devices/";
                CloudBackupProviders.EnsureWebDavDir(baseDir, wu, wp);
                CloudBackupProviders.EnsureWebDavDir(inboxUrl, wu, wp);
                CloudBackupProviders.EnsureWebDavDir(devUrl, wu, wp);
                CloudBackupProviders.WebDavUpload(devUrl, wu, wp, fileName, Encoding.UTF8.GetBytes(json));
                try
                {
                    foreach (var it in CloudBackupProviders.WebDavListAllFiles(devUrl, wu, wp, ".json"))
                    {
                        if (!string.Equals(it.Name, fileName, StringComparison.OrdinalIgnoreCase)
                            && it.Name.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            try { CloudBackupProviders.WebDavDelete(devUrl, wu, wp, it); } catch { }
                        }
                    }
                }
                catch { }
            }
            else if (ch == "onedrive_local")
            {
                if (string.IsNullOrEmpty(devCfg.OneDriveInboxDir)) return;
                string d = Path.Combine(devCfg.OneDriveInboxDir, "_devices");
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, fileName), json, new UTF8Encoding(false));
                try
                {
                    foreach (string f in Directory.GetFiles(d, hostPrefix + "*.json"))
                    {
                        string bn = Path.GetFileName(f);
                        if (!string.Equals(bn, fileName, StringComparison.OrdinalIgnoreCase))
                            try { File.Delete(f); } catch { }
                    }
                }
                catch { }
            }
        }

        public static void HeartbeatAllReadyChannels(AppConfig appCfg, ProxyHubConfig hubCfg, DeviceTransferConfig devCfg)
        {
            foreach (string ch in ListReadyCloudChannels(appCfg))
            {
                try { HeartbeatDevice(ch, appCfg, hubCfg, devCfg); } catch { }
            }
            if (!string.IsNullOrEmpty(devCfg.OneDriveInboxDir) && Directory.Exists(Path.GetDirectoryName(devCfg.OneDriveInboxDir) ?? ""))
            {
                try { HeartbeatDevice("onedrive_local", appCfg, hubCfg, devCfg); } catch { }
            }
        }

        public static List<DeviceCardDto> ListKnownDevices(string channel, AppConfig appCfg, ProxyHubConfig hubCfg, DeviceTransferConfig devCfg)
        {
            var result = new List<DeviceCardDto>();
            string ch = (channel ?? "").ToLowerInvariant();
            try
            {
                if (ch == "gdrive")
                {
                    string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
                    var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
                    string rootId = CloudChunkTransferEngine.FindGDriveSubFolder(tok, proxy, "root", GDriveRootName);
                    if (string.IsNullOrEmpty(rootId)) return result;
                    string devDirId = CloudChunkTransferEngine.FindGDriveSubFolder(tok, proxy, rootId, GDriveDevicesDir);
                    if (string.IsNullOrEmpty(devDirId)) return result;

                    string q = Uri.EscapeDataString("'" + devDirId + "' in parents and trashed=false");
                    WebHeaderCollection rh;
                    var list = CloudAuthClient.JsonDeserialize<GDriveFileListResp>(CloudAuthClient.HttpSend(
                        "https://www.googleapis.com/drive/v3/files?q=" + q + "&fields=files(id,name)", "GET", null,
                        new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 25000, out rh));
                    if (list != null && list.Files != null)
                    {
                        foreach (var f in list.Files)
                        {
                            if (f == null || string.IsNullOrEmpty(f.Id) || !f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                byte[] raw = CloudAuthClient.HttpSend("https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(f.Id) + "?alt=media",
                                    "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 15000, out rh);
                                var dc = CloudAuthClient.JsonDeserialize<DeviceCardDto>(raw);
                                if (dc != null && !string.IsNullOrEmpty(dc.DeviceId)) result.Add(dc);
                            }
                            catch { }
                        }
                    }
                }
                else if (ch == "onedrive")
                {
                    string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
                    var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
                    WebHeaderCollection rh;
                    byte[] raw;
                    try
                    {
                        raw = CloudAuthClient.HttpSend("https://graph.microsoft.com/v1.0/me/drive/special/approot:/" + OneDriveRootRel + "/_devices:/children",
                            "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 25000, out rh);
                    }
                    catch (Exception ex)
                    {
                        if (!ex.Message.Contains("HTTP 404"))
                            DiagnosticLog.Warn("CloudDeviceInbox.OneDriveDevices", "列举 OneDrive 设备目录失败", ex);
                        return result;
                    }
                    var list = CloudAuthClient.JsonDeserialize<GraphItemListResp>(raw);
                    if (list != null && list.Value != null)
                    {
                        foreach (var it in list.Value)
                        {
                            if (it == null || string.IsNullOrEmpty(it.Id) || !it.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                byte[] b = CloudAuthClient.HttpSend("https://graph.microsoft.com/v1.0/me/drive/items/" + Uri.EscapeDataString(it.Id) + "/content",
                                    "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 15000, out rh);
                                var dc = CloudAuthClient.JsonDeserialize<DeviceCardDto>(b);
                                if (dc != null && !string.IsNullOrEmpty(dc.DeviceId)) result.Add(dc);
                            }
                            catch (Exception ex)
                            {
                                DiagnosticLog.Warn("CloudDeviceInbox.OneDriveDevices", "读取 OneDrive 设备名片失败：" + it.Name, ex);
                            }
                        }
                    }
                }
                else if (ch == "s3" && appCfg != null && appCfg.HasCloudCredentials())
                {
                    var s3 = new S3Client(appCfg);
                    var objs = s3.ListObjects(CancellationToken.None);
                    foreach (var o in objs)
                    {
                        if (o == null || string.IsNullOrEmpty(o.Key) || !o.Key.StartsWith(S3DevicePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            var r = s3.RequestWithRetry("GET", o.Key, null, null, null, null, null, CancellationToken.None, null, null);
                            if (r.StatusCode >= 200 && r.StatusCode < 300)
                            {
                                var dc = CloudAuthClient.JsonDeserialize<DeviceCardDto>(r.Body);
                                if (dc != null && !string.IsNullOrEmpty(dc.DeviceId)) result.Add(dc);
                            }
                        }
                        catch { }
                    }
                }
                else if (IsWebDavChannel(ch))
                {
                    string baseDir, wu, wp;
                    if (TryGetWebDavConfig(hubCfg, ch, out baseDir, out wu, out wp))
                    {
                        string devUrl = baseDir + "DeviceInbox/_devices/";
                        foreach (var it in CloudBackupProviders.WebDavListAllFiles(devUrl, wu, wp, ".json"))
                        {
                            try
                            {
                                byte[] b = CloudBackupProviders.WebDavDownload(devUrl, wu, wp, it);
                                var dc = CloudAuthClient.JsonDeserialize<DeviceCardDto>(b);
                                if (dc != null && !string.IsNullOrEmpty(dc.DeviceId)) result.Add(dc);
                            }
                            catch { }
                        }
                    }
                }
                else if (ch == "onedrive_local" && !string.IsNullOrEmpty(devCfg.OneDriveInboxDir))
                {
                    string d = Path.Combine(devCfg.OneDriveInboxDir, "_devices");
                    if (Directory.Exists(d))
                    {
                        foreach (string f in Directory.GetFiles(d, "dev_*.json"))
                        {
                            try
                            {
                                var dc = CloudAuthClient.JsonDeserialize<DeviceCardDto>(File.ReadAllBytes(f));
                                if (dc != null && !string.IsNullOrEmpty(dc.DeviceId)) result.Add(dc);
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            result.Sort((a, b) => string.Compare(b.LastSeenUtc ?? "", a.LastSeenUtc ?? "", StringComparison.OrdinalIgnoreCase));

            // 按主机/设备名前缀去重（只保留最新一条），并过滤掉本机曾生成的旧随机 ID 名片
            string myHost = (Environment.MachineName ?? "").Trim();
            string myPrefix = myHost + "_";
            var dedup = new List<DeviceCardDto>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dc in result)
            {
                if (dc == null || string.IsNullOrEmpty(dc.DeviceId)) continue;
                if (string.Equals(dc.DeviceId, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(myHost) &&
                    (string.Equals(dc.HostName ?? "", myHost, StringComparison.OrdinalIgnoreCase)
                     || dc.DeviceId.StartsWith(myPrefix, StringComparison.OrdinalIgnoreCase)))
                    continue;

                string groupKey = !string.IsNullOrEmpty(dc.HostName) ? dc.HostName
                    : (dc.DeviceId.Contains("_") ? dc.DeviceId.Substring(0, dc.DeviceId.LastIndexOf('_')) : dc.DeviceId);
                if (seenKeys.Add(groupKey))
                    dedup.Add(dc);
            }
            return dedup;
        }

        public static void PublishManifest(string channel, AppConfig appCfg, ProxyHubConfig hubCfg, DeviceTransferConfig devCfg, TransferManifestDto manifest)
        {
            if (manifest == null) throw new Exception("传输清单为空");
            string ch = (channel ?? manifest.Channel ?? "gdrive").ToLowerInvariant();
            manifest.Channel = ch;
            manifest.SenderDeviceId = devCfg.DeviceId;
            manifest.SenderDeviceName = devCfg.DeviceName;
            if (string.IsNullOrEmpty(manifest.TargetDeviceId)) manifest.TargetDeviceId = "ALL";
            if (string.IsNullOrEmpty(manifest.TargetDeviceName)) manifest.TargetDeviceName = "全部已登录设备";

            string mfName = ChunkStreamEngine.SanitizeSafeFileName(manifest.TransferId) + ".tbmanifest.json";
            string json = ChunkStreamEngine.SerializeManifest(manifest);

            if (ch == "gdrive")
            {
                string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
                var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
                string rootId = CloudChunkTransferEngine.EnsureGDriveSubFolder(tok, proxy, "root", GDriveRootName);
                string mfDirId = CloudChunkTransferEngine.EnsureGDriveSubFolder(tok, proxy, rootId, GDriveManifestsDir);
                manifest.CloudManifestId = UpsertGDriveTextFile(tok, proxy, mfDirId, mfName, json);
            }
            else if (ch == "onedrive")
            {
                string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
                var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
                string url = "https://graph.microsoft.com/v1.0/me/drive/special/approot:/" + OneDriveRootRel + "/_manifests/" + Uri.EscapeDataString(mfName) + ":/content";
                WebHeaderCollection rh;
                byte[] resp = CloudAuthClient.HttpSend(url, "PUT", Encoding.UTF8.GetBytes(json),
                    new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Content-Type", "application/json; charset=UTF-8" } },
                    proxy, 30000, out rh);
                try
                {
                    var dto = CloudAuthClient.JsonDeserialize<GraphDriveItemWithUrlDto>(resp);
                    if (dto != null && !string.IsNullOrEmpty(dto.Id)) manifest.CloudManifestId = dto.Id;
                }
                catch { }
            }
            else if (ch == "s3")
            {
                if (appCfg == null || !appCfg.HasCloudCredentials()) throw new Exception("S3 凭据未配置");
                var s3 = new S3Client(appCfg);
                string key = S3ManifestPrefix + mfName;
                var r = s3.RequestWithRetry("PUT", key, null, Encoding.UTF8.GetBytes(json), "application/json", null, null, CancellationToken.None, null, null);
                if (r.StatusCode < 200 || r.StatusCode >= 300) throw new Exception("发布 S3 清单失败 HTTP " + r.StatusCode);
                manifest.CloudManifestId = key;
            }
            else if (IsWebDavChannel(ch))
            {
                string baseDir, wu, wp;
                if (!TryGetWebDavConfig(hubCfg, ch, out baseDir, out wu, out wp)) throw new Exception("WebDAV 未配置");
                string inboxUrl = baseDir + "DeviceInbox/";
                string mfUrl = inboxUrl + "_manifests/";
                CloudBackupProviders.EnsureWebDavDir(baseDir, wu, wp);
                CloudBackupProviders.EnsureWebDavDir(inboxUrl, wu, wp);
                CloudBackupProviders.EnsureWebDavDir(mfUrl, wu, wp);
                CloudBackupProviders.WebDavUpload(mfUrl, wu, wp, mfName, Encoding.UTF8.GetBytes(json));
                manifest.CloudManifestId = mfUrl + Uri.EscapeDataString(mfName);
            }
            else if (ch == "onedrive_local")
            {
                if (string.IsNullOrEmpty(devCfg.OneDriveInboxDir)) throw new Exception("未配置本地 OneDrive 同步目录");
                string odMf = Path.Combine(devCfg.OneDriveInboxDir, manifest.TransferId, manifest.FileName + ".tbmanifest.json");
                ChunkStreamEngine.SaveManifest(manifest, odMf);
                manifest.CloudManifestId = odMf;
            }
        }

        static bool CheckIsForMe(TransferManifestDto mf, DeviceTransferConfig devCfg)
        {
            if (mf == null) return false;
            string target = (mf.TargetDeviceId ?? "").Trim();
            if (string.IsNullOrEmpty(target) || string.Equals(target, "ALL", StringComparison.OrdinalIgnoreCase)) return true;
            return string.Equals(target, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase);
        }

        public static List<CloudInboxItem> ListPendingManifests(string channel, AppConfig appCfg, ProxyHubConfig hubCfg, DeviceTransferConfig devCfg)
        {
            var items = new List<CloudInboxItem>();
            string ch = (channel ?? "").ToLowerInvariant();

            if (ch == "gdrive")
            {
                string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
                var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
                string rootId = CloudChunkTransferEngine.FindGDriveSubFolder(tok, proxy, "root", GDriveRootName);
                if (string.IsNullOrEmpty(rootId)) return items;
                string mfDirId = CloudChunkTransferEngine.FindGDriveSubFolder(tok, proxy, rootId, GDriveManifestsDir);
                if (string.IsNullOrEmpty(mfDirId)) return items;

                string q = Uri.EscapeDataString("'" + mfDirId + "' in parents and trashed=false");
                WebHeaderCollection rh;
                var list = CloudAuthClient.JsonDeserialize<GDriveFileListResp>(CloudAuthClient.HttpSend(
                    "https://www.googleapis.com/drive/v3/files?q=" + q + "&orderBy=createdTime+desc&fields=files(id,name,size,modifiedTime)",
                    "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 25000, out rh));
                if (list == null || list.Files == null) return items;

                foreach (var f in list.Files)
                {
                    if (f == null || string.IsNullOrEmpty(f.Id) || !f.Name.EndsWith(".tbmanifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        byte[] raw = CloudAuthClient.HttpSend("https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(f.Id) + "?alt=media",
                            "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 25000, out rh);
                        var mf = ChunkStreamEngine.ParseManifestJson(Encoding.UTF8.GetString(raw));
                        mf.Channel = "gdrive";
                        mf.CloudManifestId = f.Id;
                        bool isMine = !string.IsNullOrEmpty(mf.SenderDeviceId) && string.Equals(mf.SenderDeviceId, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase);
                        items.Add(new CloudInboxItem
                        {
                            Channel = "gdrive",
                            RemoteManifestId = f.Id,
                            RemoteFolderId = mf.CloudFolderId,
                            Manifest = mf,
                            IsMine = isMine,
                            IsForMe = CheckIsForMe(mf, devCfg),
                            AlreadyReceived = devCfg.HasReceived(mf.TransferId)
                        });
                    }
                    catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Parse", "读取/解析 Google Drive 清单失败：" + f.Name, ex); }
                }
            }
            else if (ch == "onedrive")
            {
                string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
                var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
                WebHeaderCollection rh;
                byte[] raw;
                try
                {
                    raw = CloudAuthClient.HttpSend("https://graph.microsoft.com/v1.0/me/drive/special/approot:/" + OneDriveRootRel + "/_manifests:/children",
                        "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 25000, out rh);
                }
                catch (Exception ex) { if (ex.Message.Contains("HTTP 404")) return items; throw; }
                var list = CloudAuthClient.JsonDeserialize<GraphItemListResp>(raw);
                if (list == null || list.Value == null) return items;

                foreach (var it in list.Value)
                {
                    if (it == null || string.IsNullOrEmpty(it.Id) || !it.Name.EndsWith(".tbmanifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        byte[] b = CloudAuthClient.HttpSend("https://graph.microsoft.com/v1.0/me/drive/items/" + Uri.EscapeDataString(it.Id) + "/content",
                            "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 25000, out rh);
                        var mf = ChunkStreamEngine.ParseManifestJson(Encoding.UTF8.GetString(b));
                        mf.Channel = "onedrive";
                        mf.CloudManifestId = it.Id;
                        bool isMine = !string.IsNullOrEmpty(mf.SenderDeviceId) && string.Equals(mf.SenderDeviceId, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase);
                        items.Add(new CloudInboxItem
                        {
                            Channel = "onedrive",
                            RemoteManifestId = it.Id,
                            RemoteFolderId = OneDriveRootRel + "/" + mf.TransferId,
                            Manifest = mf,
                            IsMine = isMine,
                            IsForMe = CheckIsForMe(mf, devCfg),
                            AlreadyReceived = devCfg.HasReceived(mf.TransferId)
                        });
                    }
                    catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Parse", "读取/解析 OneDrive 清单失败：" + it.Name, ex); }
                }
            }
            else if (IsWebDavChannel(ch))
            {
                string baseDir, wu, wp;
                if (TryGetWebDavConfig(hubCfg, ch, out baseDir, out wu, out wp))
                {
                    string mfUrl = baseDir + "DeviceInbox/_manifests/";
                    foreach (var it in CloudBackupProviders.WebDavListAllFiles(mfUrl, wu, wp, ".tbmanifest.json"))
                    {
                        try
                        {
                            byte[] raw = CloudBackupProviders.WebDavDownload(mfUrl, wu, wp, it);
                            var mf = ChunkStreamEngine.ParseManifestJson(Encoding.UTF8.GetString(raw));
                            mf.Channel = ch;
                            mf.CloudManifestId = it.RemotePath;
                            bool isMine = !string.IsNullOrEmpty(mf.SenderDeviceId) && string.Equals(mf.SenderDeviceId, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase);
                            items.Add(new CloudInboxItem
                            {
                                Channel = ch,
                                RemoteManifestId = it.RemotePath,
                                RemoteFolderId = mf.CloudFolderId ?? (baseDir + "DeviceInbox/" + Uri.EscapeDataString(mf.TransferId) + "/"),
                                Manifest = mf,
                                IsMine = isMine,
                                IsForMe = CheckIsForMe(mf, devCfg),
                                AlreadyReceived = devCfg.HasReceived(mf.TransferId)
                            });
                        }
                        catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Parse", "读取/解析 WebDAV 清单失败：" + ch + " / " + it.Name, ex); }
                    }
                }
            }
            else if (ch == "s3" && appCfg != null && appCfg.HasCloudCredentials())
            {
                var s3 = new S3Client(appCfg);
                var objs = s3.ListObjects(CancellationToken.None);
                foreach (var o in objs)
                {
                    if (o == null || string.IsNullOrEmpty(o.Key) || !o.Key.StartsWith(S3ManifestPrefix, StringComparison.OrdinalIgnoreCase)
                        || !o.Key.EndsWith(".tbmanifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var r = s3.RequestWithRetry("GET", o.Key, null, null, null, null, null, CancellationToken.None, null, null);
                        if (r.StatusCode < 200 || r.StatusCode >= 300) continue;
                        var mf = ChunkStreamEngine.ParseManifestJson(Encoding.UTF8.GetString(r.Body));
                        mf.Channel = "s3";
                        mf.CloudManifestId = o.Key;
                        bool isMine = !string.IsNullOrEmpty(mf.SenderDeviceId) && string.Equals(mf.SenderDeviceId, devCfg.DeviceId, StringComparison.OrdinalIgnoreCase);
                        items.Add(new CloudInboxItem
                        {
                            Channel = "s3",
                            RemoteManifestId = o.Key,
                            Manifest = mf,
                            IsMine = isMine,
                            IsForMe = CheckIsForMe(mf, devCfg),
                            AlreadyReceived = devCfg.HasReceived(mf.TransferId)
                        });
                    }
                    catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Parse", "读取/解析 S3 清单失败：" + o.Key, ex); }
                }
            }

            items.Sort((a, b) => string.Compare(b.Manifest.CreatedUtc ?? "", a.Manifest.CreatedUtc ?? "", StringComparison.OrdinalIgnoreCase));
            return items;
        }

        public static void DeleteCloudTransfer(string channel, AppConfig appCfg, ProxyHubConfig hubCfg, DeviceTransferConfig devCfg, CloudInboxItem item)
        {
            if (item == null || item.Manifest == null) return;
            string ch = (channel ?? item.Channel ?? item.Manifest.Channel ?? "").ToLowerInvariant();

            if (ch == "gdrive")
            {
                string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
                var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
                var hdrs = new Dictionary<string, string> { { "Authorization", "Bearer " + tok } };
                WebHeaderCollection rh;

                // 1. 删除清单文件
                string mfId = item.RemoteManifestId ?? item.Manifest.CloudManifestId;
                if (!string.IsNullOrEmpty(mfId))
                {
                    try { CloudAuthClient.HttpSend("https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(mfId), "DELETE", null, hdrs, proxy, 25000, out rh); }
                    catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 Google Drive 清单失败：" + mfId, ex); }
                }
                // 2. 删除整个传输文件夹（包含全部 part 分卷）
                string folderId = item.RemoteFolderId ?? item.Manifest.CloudFolderId;
                if (string.IsNullOrEmpty(folderId))
                {
                    string rootId = CloudChunkTransferEngine.FindGDriveSubFolder(tok, proxy, "root", GDriveRootName);
                    if (!string.IsNullOrEmpty(rootId))
                        folderId = CloudChunkTransferEngine.FindGDriveSubFolder(tok, proxy, rootId, item.Manifest.TransferId);
                }
                if (!string.IsNullOrEmpty(folderId))
                {
                    try { CloudAuthClient.HttpSend("https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(folderId), "DELETE", null, hdrs, proxy, 25000, out rh); }
                    catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 Google Drive 传输目录失败：" + folderId, ex); }
                }
                else if (item.Manifest.Chunks != null)
                {
                    foreach (var c in item.Manifest.Chunks)
                    {
                        if (c == null || string.IsNullOrEmpty(c.FileId)) continue;
                        try { CloudAuthClient.HttpSend("https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(c.FileId), "DELETE", null, hdrs, proxy, 20000, out rh); }
                        catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 Google Drive 分卷失败：" + c.PartName, ex); }
                    }
                }
            }
            else if (ch == "onedrive")
            {
                string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
                var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
                var hdrs = new Dictionary<string, string> { { "Authorization", "Bearer " + tok } };
                WebHeaderCollection rh;

                string mfId = item.RemoteManifestId ?? item.Manifest.CloudManifestId;
                if (!string.IsNullOrEmpty(mfId))
                {
                    try { CloudAuthClient.HttpSend("https://graph.microsoft.com/v1.0/me/drive/items/" + Uri.EscapeDataString(mfId), "DELETE", null, hdrs, proxy, 25000, out rh); }
                    catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 OneDrive 清单失败：" + mfId, ex); }
                }
                try
                {
                    string folderUrl = "https://graph.microsoft.com/v1.0/me/drive/special/approot:/" + OneDriveRootRel + "/" + Uri.EscapeDataString(item.Manifest.TransferId);
                    CloudAuthClient.HttpSend(folderUrl, "DELETE", null, hdrs, proxy, 25000, out rh);
                }
                catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 OneDrive 传输目录失败：" + item.Manifest.TransferId, ex); }
            }
            else if (IsWebDavChannel(ch))
            {
                string baseDir, wu, wp;
                if (TryGetWebDavConfig(hubCfg, ch, out baseDir, out wu, out wp))
                {
                    string mfUrl = item.RemoteManifestId ?? item.Manifest.CloudManifestId;
                    if (!string.IsNullOrEmpty(mfUrl))
                    {
                        try { CloudBackupProviders.WebDavDelete(baseDir, wu, wp, new CloudBackupEntry { RemotePath = mfUrl }); }
                        catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 WebDAV 清单失败：" + mfUrl, ex); }
                    }
                    if (item.Manifest.Chunks != null)
                    {
                        foreach (var c in item.Manifest.Chunks)
                        {
                            if (c == null || string.IsNullOrEmpty(c.DownloadUrl)) continue;
                            try { CloudBackupProviders.WebDavDelete(baseDir, wu, wp, new CloudBackupEntry { RemotePath = c.DownloadUrl }); }
                            catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 WebDAV 分卷失败：" + c.PartName, ex); }
                        }
                    }
                    string txDir = item.RemoteFolderId ?? item.Manifest.CloudFolderId;
                    if (!string.IsNullOrEmpty(txDir))
                    {
                        try { CloudBackupProviders.WebDavDelete(baseDir, wu, wp, new CloudBackupEntry { RemotePath = txDir }); }
                        catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 WebDAV 传输目录失败：" + txDir, ex); }
                    }
                }
            }
            else if (ch == "s3" && appCfg != null && appCfg.HasCloudCredentials())
            {
                var s3 = new S3Client(appCfg);
                string mfKey = item.RemoteManifestId ?? item.Manifest.CloudManifestId;
                if (!string.IsNullOrEmpty(mfKey))
                {
                    try { s3.DeleteObject(mfKey, CancellationToken.None); }
                    catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 S3 清单失败：" + mfKey, ex); }
                }
                if (item.Manifest.Chunks != null)
                {
                    foreach (var c in item.Manifest.Chunks)
                    {
                        if (c == null || string.IsNullOrEmpty(c.S3Key)) continue;
                        try { s3.DeleteObject(c.S3Key, CancellationToken.None); }
                        catch (Exception ex) { DiagnosticLog.Warn("CloudInbox.Delete", "清理 S3 分卷失败：" + c.S3Key, ex); }
                    }
                }
            }
        }

        public static string DownloadAndMergeItem(
            CloudInboxItem item,
            AppConfig appCfg,
            ProxyHubConfig hubCfg,
            DeviceTransferConfig devCfg,
            CancellationToken ct,
            Action<int, string> onProgress)
        {
            return DownloadAndMergeItem(item, appCfg, hubCfg, devCfg, ct, onProgress, null);
        }

        public static string DownloadAndMergeItem(
            CloudInboxItem item,
            AppConfig appCfg,
            ProxyHubConfig hubCfg,
            DeviceTransferConfig devCfg,
            CancellationToken ct,
            Action<int, string> onProgress,
            ManualResetEventSlim pauseGate)
        {
            if (item == null || item.Manifest == null) throw new Exception("收件箱任务无效");
            var mf = item.Manifest;
            string ch = (item.Channel ?? mf.Channel ?? "gdrive").ToLowerInvariant();
            string saveDir = Path.Combine(devCfg.InboxDir, "_parts_" + ChunkStreamEngine.SanitizeSafeFileName(mf.TransferId ?? "task"));
            Directory.CreateDirectory(saveDir);

            // 若勾选优先 IDM 且通道支持 IDM（OneDrive API / S3），且本机已安装 IDM
            if (devCfg.IsPreferIdmAutoReceive && (ch == "onedrive" || ch == "s3"))
            {
                string idm = IdmBridge.FindIdmanExe();
                if (!string.IsNullOrEmpty(idm))
                {
                    IdmBridge.EnqueueParts(idm, mf, saveDir, hubCfg);
                    DeviceTransferConfig.MarkReceivedAndSave(mf.TransferId);
                    DeviceInboxStatusFile.UpsertRecord(new DeviceInboxLiveRecord
                    {
                        TransferId = mf.TransferId,
                        FileName = mf.FileName,
                        TotalBytes = mf.TotalBytes,
                        SenderName = mf.SenderDeviceName ?? "远端设备",
                        Channel = ch,
                        Status = "idm_queued",
                        Percent = 10,
                        Message = "已静默推入 IDM 队列，下载完自动校验合并"
                    });
                    return null; // 交由本地 InboxAutoMergeLoop 监听落盘后合并
                }
            }

            string bearer = ch == "gdrive" ? "gdrive" : (ch == "onedrive" ? "onedrive" : null);
            string customAuth = null;
            if (IsWebDavChannel(ch))
            {
                string bd, wu, wp;
                if (TryGetWebDavConfig(hubCfg, ch, out bd, out wu, out wp) && !string.IsNullOrEmpty(wu))
                    customAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(wu + ":" + (wp ?? "")));
            }
            int threads = Math.Max(1, Math.Min(16, devCfg.RangeThreads));
            long total = Math.Max(1, mf.TotalBytes);
            long doneSoFar = 0;

            DeviceInboxStatusFile.UpsertRecord(new DeviceInboxLiveRecord
            {
                TransferId = mf.TransferId,
                FileName = mf.FileName,
                TotalBytes = mf.TotalBytes,
                SenderName = mf.SenderDeviceName ?? "远端设备",
                Channel = ch,
                Status = "downloading",
                Percent = 1,
                Message = "准备下载..."
            });

            int lastReportedPct = -1;
            for (int i = 0; i < mf.Chunks.Count; i++)
            {
                TransferControls.WaitPause(pauseGate, ct);
                var c = mf.Chunks[i];
                string partPath = Path.Combine(saveDir, ChunkStreamEngine.SanitizeSafeFileName(c.PartName));
                if (File.Exists(partPath) && new FileInfo(partPath).Length == c.Size)
                {
                    doneSoFar += c.Size;
                    continue;
                }

                string url = c.DownloadUrl;
                if (ch == "gdrive" && string.IsNullOrEmpty(url) && !string.IsNullOrEmpty(c.FileId))
                    url = "https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(c.FileId) + "?alt=media";
                if (ch == "onedrive" && !string.IsNullOrEmpty(c.FileId))
                {
                    var odProf = CloudAccountStore.GetProfile("onedrive");
                    bool odBound = odProf != null && odProf.IsBound;
                    if (odBound || string.IsNullOrEmpty(url))
                    {
                        try
                        {
                            string freshUrl = CloudChunkTransferEngine.RefreshOneDriveDownloadUrl(c.FileId, hubCfg);
                            if (!string.IsNullOrEmpty(freshUrl)) url = freshUrl;
                        }
                        catch (Exception ex)
                        {
                            if (string.IsNullOrEmpty(url)) throw;
                            DiagnosticLog.Warn("CloudInbox.RefreshOneDrive", "刷新 OneDrive 分卷直链失败，回退清单预签名直链：" + c.PartName, ex);
                        }
                    }
                }

                int idx = i;
                MultiThreadHttpDownloader.DownloadFileEx(url, partPath, c.Size, ch == "onedrive" ? null : bearer, customAuth, hubCfg, threads, ct, (got, ptot) =>
                {
                    int pct = (int)Math.Min(85, (doneSoFar + got) * 85 / total);
                    string msg = string.Format("正在 {0} 线程下载 {1}/{2}：{3} ({4}/{5})",
                        threads, idx + 1, mf.Chunks.Count, c.PartName, FormatUtil.FormatBytes(got), FormatUtil.FormatBytes(ptot));
                    if (onProgress != null) onProgress(pct, msg);
                    if (pct >= lastReportedPct + 5)
                    {
                        lastReportedPct = pct;
                        DeviceInboxStatusFile.UpsertRecord(new DeviceInboxLiveRecord
                        {
                            TransferId = mf.TransferId,
                            FileName = mf.FileName,
                            TotalBytes = mf.TotalBytes,
                            SenderName = mf.SenderDeviceName ?? "远端设备",
                            Channel = ch,
                            Status = "downloading",
                            Percent = pct,
                            Message = msg
                        });
                    }
                }, pauseGate);
                doneSoFar += c.Size;
            }

            if (onProgress != null) onProgress(88, "全部分卷已下载，正在合并并校验 SHA-256...");
            DeviceInboxStatusFile.UpsertRecord(new DeviceInboxLiveRecord
            {
                TransferId = mf.TransferId,
                FileName = mf.FileName,
                TotalBytes = mf.TotalBytes,
                SenderName = mf.SenderDeviceName ?? "远端设备",
                Channel = ch,
                Status = "merging",
                Percent = 90,
                Message = "正在合并并校验 SHA-256..."
            });

            string outFile = ChunkStreamEngine.MergeAndVerify(mf, saveDir, devCfg.InboxDir, devCfg.DeletePartsAfterMerge, ct, (md, mt, msg) =>
            {
                int pct = 88 + (int)Math.Min(11, mt > 0 ? md * 11 / mt : 11);
                if (onProgress != null) onProgress(pct, msg);
            });

            if (devCfg.DeletePartsAfterMerge)
            {
                try { if (Directory.Exists(saveDir) && Directory.GetFiles(saveDir).Length == 0) Directory.Delete(saveDir, false); } catch { }
            }

            DeviceTransferConfig.MarkReceivedAndSave(mf.TransferId);

            if (devCfg.IsDeleteCloudAfterReceive && (!string.IsNullOrEmpty(item.RemoteManifestId) || !string.IsNullOrEmpty(item.RemoteFolderId)))
            {
                try { DeleteCloudTransfer(ch, appCfg, hubCfg, devCfg, item); }
                catch (Exception ex) { DiagnosticLog.Warn("CloudDeviceInbox.Cleanup", "接收后清理云端副本失败：" + ch + " / " + mf.FileName, ex); }
            }

            DeviceInboxStatusFile.UpsertRecord(new DeviceInboxLiveRecord
            {
                TransferId = mf.TransferId,
                FileName = mf.FileName,
                TotalBytes = mf.TotalBytes,
                SenderName = mf.SenderDeviceName ?? "远端设备",
                Channel = ch,
                Status = "done",
                Percent = 100,
                Message = "✔ 已通过 SHA-256 校验落盘收件箱",
                OutputPath = outFile
            });
            if (onProgress != null) onProgress(100, "✔ 已校验落盘：" + outFile);
            return outFile;
        }
    }
}
