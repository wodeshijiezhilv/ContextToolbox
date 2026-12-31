// ResourceCenterEngine.cs
// 右键菜单工具箱 — 资源下载中心（多直链容错与加速 + SHA256 校验 + 自动解压 + SubProbe 后台服务管理）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ContextToolbox
{
    [DataContract]
    internal class ResourcePackageItem
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "version")] public string Version { get; set; }
        [DataMember(Name = "description")] public string Description { get; set; }
        [DataMember(Name = "filename")] public string Filename { get; set; }
        [DataMember(Name = "sha256")] public string Sha256 { get; set; }
        [DataMember(Name = "entry_exe")] public string EntryExe { get; set; }
        [DataMember(Name = "launch_args")] public string LaunchArgs { get; set; }
        [DataMember(Name = "install_subdir")] public string InstallSubdir { get; set; }
        [DataMember(Name = "urls")] public List<string> Urls { get; set; }
    }

    [DataContract]
    internal class ResourceManifest
    {
        [DataMember(Name = "schema_version")] public int SchemaVersion { get; set; }
        [DataMember(Name = "updated_at")] public string UpdatedAt { get; set; }
        [DataMember(Name = "packages")] public List<ResourcePackageItem> Packages { get; set; }
    }

    [DataContract]
    internal class InstalledRecord
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "version")] public string Version { get; set; }
        [DataMember(Name = "installed_utc")] public string InstalledUtc { get; set; }
        [DataMember(Name = "install_dir")] public string InstallDir { get; set; }
        [DataMember(Name = "entry_exe")] public string EntryExe { get; set; }
    }

    [DataContract]
    internal class InstalledRegistryFile
    {
        [DataMember(Name = "items")] public List<InstalledRecord> Items { get; set; }
    }

    internal static class ResourceCenterEngine
    {
        public static string ModulesRoot
        {
            get { return AppPaths.ModulesDir; }
        }

        public static string RegistryPath
        {
            get { return Path.Combine(ModulesRoot, "installed.json"); }
        }

        public static List<ResourcePackageItem> GetDefaultCatalog()
        {
            return new List<ResourcePackageItem>
            {
                new ResourcePackageItem
                {
                    Id = "subprobe",
                    Name = "SubProbe 节点纯净度 & AI解锁引擎",
                    Version = "0.2.1",
                    Description = "免 Python 环境独立包：防403测速 + IP纯净度S/A/B/C/D + AI/Antigravity/OpenCode 解锁 + 本地订阅",
                    Filename = "SubProbe-v0.2.1-win64.zip",
                    Sha256 = "",
                    EntryExe = "SubProbe.exe",
                    LaunchArgs = "serve --open",
                    InstallSubdir = "subprobe",
                    Urls = new List<string>
                    {
                        "https://github.com/wodeshijiezhilv/SubProbe/releases/latest/download/SubProbe-win64.zip",
                        "https://github.com/wodeshijiezhilv/SubProbe/releases/download/v0.2.1/SubProbe-v0.2.1-win64.zip"
                    }
                },
                new ResourcePackageItem
                {
                    Id = "sing-box",
                    Name = "sing-box 核心 (锁定兼容版 1.11.4)",
                    Version = "1.11.4",
                    Description = "配合 SubProbe 批测节点使用，支持 VLESS/VMess/Trojan/SS/Hysteria2/TUIC",
                    Filename = "sing-box-1.11.4-windows-amd64.zip",
                    Sha256 = "",
                    EntryExe = "sing-box.exe",
                    LaunchArgs = "",
                    InstallSubdir = @"subprobe\bin",
                    Urls = new List<string>
                    {
                        "https://github.com/SagerNet/sing-box/releases/download/v1.11.4/sing-box-1.11.4-windows-amd64.zip"
                    }
                },
                new ResourcePackageItem
                {
                    Id = "v2rayn",
                    Name = "V2rayN 客户端 (Windows 64 绿色版)",
                    Version = "latest",
                    Description = "主力代理客户端（绕过大陆规则稳定），支持定时订阅 SubProbe 本地清洗地址",
                    Filename = "v2rayN-windows-64.zip",
                    Sha256 = "",
                    EntryExe = "v2rayN.exe",
                    LaunchArgs = "",
                    InstallSubdir = "v2rayn",
                    Urls = new List<string>
                    {
                        "https://github.com/2dust/v2rayN/releases/latest/download/v2rayN-windows-64.zip"
                    }
                },
                new ResourcePackageItem
                {
                    Id = "throne",
                    Name = "Throne 代理客户端 (原 NekoRay)",
                    Version = "1.4.7",
                    Description = "基于 sing-box 的桌面客户端，备用测速与 TUN 模式工具",
                    Filename = "Throne-1.4.7-windows64.zip",
                    Sha256 = "",
                    EntryExe = "Throne.exe",
                    LaunchArgs = "",
                    InstallSubdir = "throne",
                    Urls = new List<string>
                    {
                        "https://github.com/throneproj/Throne/releases/download/1.4.7/Throne-1.4.7-windows64.zip"
                    }
                },
                new ResourcePackageItem
                {
                    Id = "context-menu-manager",
                    Name = "Windows 右键管理 (ContextMenuManager)",
                    Version = "3.3.3.1",
                    Description = "蓝点lilac 开源单文件工具（仅 540KB），彻底管理与清理系统杂乱右键菜单",
                    Filename = "ContextMenuManager.NET.4.0.exe",
                    Sha256 = "",
                    EntryExe = "ContextMenuManager.exe",
                    LaunchArgs = "",
                    InstallSubdir = "context-menu-manager",
                    Urls = new List<string>
                    {
                        "https://github.com/BluePointLilac/ContextMenuManager/releases/download/3.3.3.1/ContextMenuManager.NET.4.0.exe",
                        "https://github.com/BluePointLilac/ContextMenuManager/releases/latest/download/ContextMenuManager.NET.4.0.exe"
                    }
                },
                new ResourcePackageItem
                {
                    Id = "music_rec",
                    Name = "听歌识曲双引擎 (MusicRecEngine)",
                    Version = "0.1.0",
                    Description = "纯 Go 单文件双引擎侧车（压缩包约 3.2 MB / 解压 7.5 MB）：整合网易云音乐 + Shazam 逆向指纹，无 Python / WASM 依赖",
                    Filename = "MusicRecEngine-v0.1.0-amd64-addon.zip",
                    Sha256 = "d2f5188c99e4599b938297bd1e4283b7dc902408de1d489fcd69d8bb73076a7b",
                    EntryExe = "MusicRecEngine.exe",
                    LaunchArgs = "version",
                    InstallSubdir = "music_rec",
                    Urls = new List<string>
                    {
                        "https://github.com/wodeshijiezhilv/ContextToolbox/releases/download/v1.3.1/MusicRecEngine-v0.1.0-amd64-addon.zip"
                    }
                }
            };
        }

        public static List<ResourcePackageItem> LoadCatalog(ProxyHubConfig cfg, bool tryRemoteManifest, Action<string> onLog)
        {
            var items = GetDefaultCatalog();
            // 优先填入用户在设置里手动保存的 SubProbe 直链（支持 GitHub Release / CF R2 / Alist 等）
            if (cfg != null && !string.IsNullOrEmpty(cfg.SubProbeDirectUrl))
            {
                var sp = items.Find(x => x.Id == "subprobe");
                if (sp != null)
                {
                    if (sp.Urls == null) sp.Urls = new List<string>();
                    foreach (string line in cfg.SubProbeDirectUrl.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string u = line.Trim();
                        if (!string.IsNullOrEmpty(u) && !sp.Urls.Contains(u)) sp.Urls.Add(u);
                    }
                }
            }
            // 自动补充本地工作区或 OneDrive 同步目录中打包好的 SubProbe zip 与 manifest
            TryMergeLocalSubProbeManifest(items);
            TryMergeLocalMusicRecBinary(items);

            if (tryRemoteManifest && cfg != null && cfg.ManifestUrls != null && cfg.ManifestUrls.Count > 0)
            {
                foreach (string rawUrl in cfg.ManifestUrls)
                {
                    string u = (rawUrl ?? "").Trim();
                    if (string.IsNullOrEmpty(u)) continue;
                    try
                    {
                        byte[] data = DownloadBytesWithFallback(ExpandMirrorUrls(new[] { u }, cfg), null, CancellationToken.None, onLog);
                        if (data != null && data.Length > 0)
                        {
                            var remote = ParseManifest(data);
                            if (remote != null && remote.Packages != null)
                            {
                                MergePackages(items, remote.Packages);
                                if (onLog != null) onLog("已拉取远程资源清单：" + u);
                                break;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (onLog != null) onLog("清单源跳过 (" + u + "): " + ex.Message);
                    }
                }
            }
            return items;
        }

        static void TryMergeLocalSubProbeManifest(List<ResourcePackageItem> catalog)
        {
            try
            {
                var candidateParents = new List<string>();
                string srcDir = AppPaths.GetSourceDir();
                if (!string.IsNullOrEmpty(srcDir))
                {
                    string p = Path.GetDirectoryName(srcDir);
                    if (!string.IsNullOrEmpty(p)) candidateParents.Add(p);
                }
                foreach (string envVar in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
                {
                    string od = Environment.GetEnvironmentVariable(envVar);
                    if (!string.IsNullOrEmpty(od) && Directory.Exists(od))
                        candidateParents.Add(Path.Combine(od, "【自制脚本合集】"));
                }

                foreach (string parent in candidateParents)
                {
                    string mf = Path.Combine(parent, "SubProbe", "dist", "manifest.json");
                    if (!File.Exists(mf)) continue;
                    byte[] bytes = File.ReadAllBytes(mf);
                    var local = ParseManifest(bytes);
                    if (local == null || local.Packages == null) continue;
                    foreach (var p in local.Packages)
                    {
                        string localZip = Path.Combine(parent, "SubProbe", "dist", p.Filename ?? "");
                        if (File.Exists(localZip))
                        {
                            if (p.Urls == null) p.Urls = new List<string>();
                            p.Urls.Insert(0, localZip);
                        }
                    }
                    MergePackages(catalog, local.Packages);
                    return;
                }
            }
            catch { }
        }

        static void TryMergeLocalMusicRecBinary(List<ResourcePackageItem> catalog)
        {
            try
            {
                var mr = catalog.Find(x => string.Equals(x.Id, "music_rec", StringComparison.OrdinalIgnoreCase));
                if (mr == null) return;
                var roots = new List<string>();
                string srcDir = AppPaths.GetSourceDir();
                if (!string.IsNullOrEmpty(srcDir)) roots.Add(srcDir);
                foreach (string envVar in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
                {
                    string od = Environment.GetEnvironmentVariable(envVar);
                    if (!string.IsNullOrEmpty(od) && Directory.Exists(od))
                        roots.Add(Path.Combine(od, "【自制脚本合集】", "右键菜单工具箱"));
                }
                foreach (string r in roots)
                {
                    string localZip = Path.Combine(r, "dist", "MusicRecEngine-v0.1.0-amd64-addon.zip");
                    if (File.Exists(localZip))
                    {
                        if (mr.Urls == null) mr.Urls = new List<string>();
                        if (!mr.Urls.Contains(localZip)) mr.Urls.Insert(0, localZip);
                        return;
                    }
                }
            }
            catch { }
        }

        static ResourceManifest ParseManifest(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            int offset = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
            var ser = new DataContractJsonSerializer(typeof(ResourceManifest));
            using (var ms = new MemoryStream(bytes, offset, bytes.Length - offset))
                return ser.ReadObject(ms) as ResourceManifest;
        }

        static void MergePackages(List<ResourcePackageItem> baseList, List<ResourcePackageItem> incoming)
        {
            foreach (var p in incoming)
            {
                if (p == null || string.IsNullOrEmpty(p.Id)) continue;
                int idx = baseList.FindIndex(x => string.Equals(x.Id, p.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    if (!string.IsNullOrEmpty(p.Version)) baseList[idx].Version = p.Version;
                    if (!string.IsNullOrEmpty(p.Filename)) baseList[idx].Filename = p.Filename;
                    if (!string.IsNullOrEmpty(p.Sha256)) baseList[idx].Sha256 = p.Sha256;
                    if (!string.IsNullOrEmpty(p.EntryExe)) baseList[idx].EntryExe = p.EntryExe;
                    if (!string.IsNullOrEmpty(p.LaunchArgs)) baseList[idx].LaunchArgs = p.LaunchArgs;
                    if (p.Urls != null && p.Urls.Count > 0) baseList[idx].Urls = p.Urls;
                }
                else
                {
                    if (string.IsNullOrEmpty(p.InstallSubdir)) p.InstallSubdir = p.Id;
                    baseList.Add(p);
                }
            }
        }

        public static List<string> ExpandMirrorUrls(IEnumerable<string> rawUrls, ProxyHubConfig cfg)
        {
            var result = new List<string>();
            var mirrors = (cfg != null && cfg.GithubMirrors != null && cfg.GithubMirrors.Count > 0)
                ? cfg.GithubMirrors
                : new List<string> { "https://gh-proxy.com/", "https://hk.gh-proxy.com/", "" };

            foreach (string raw in rawUrls)
            {
                string u = (raw ?? "").Trim();
                if (string.IsNullOrEmpty(u)) continue;
                if (u.Contains("<YOUR_")) continue; // 跳过占位模板链接

                if (File.Exists(u))
                {
                    result.Add(u);
                    continue;
                }

                if (u.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
                    || u.StartsWith("https://raw.githubusercontent.com/", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string m in mirrors)
                    {
                        string prefix = (m ?? "").Trim();
                        string candidate = string.IsNullOrEmpty(prefix) ? u : (prefix.TrimEnd('/') + "/" + u);
                        if (!result.Contains(candidate)) result.Add(candidate);
                    }
                }
                else
                {
                    if (!result.Contains(u)) result.Add(u);
                }
            }
            return result;
        }

        public static Dictionary<string, InstalledRecord> LoadInstalledMap()
        {
            var map = new Dictionary<string, InstalledRecord>(StringComparer.OrdinalIgnoreCase);
            var reg = AtomicFileStore.ReadJsonWithBak<InstalledRegistryFile>(RegistryPath);
            if (reg != null && reg.Items != null)
            {
                foreach (var it in reg.Items)
                {
                    if (it != null && !string.IsNullOrEmpty(it.Id)) map[it.Id] = it;
                }
            }
            return map;
        }

        public static void SaveInstalledRecord(InstalledRecord rec)
        {
            var map = LoadInstalledMap();
            map[rec.Id] = rec;
            Directory.CreateDirectory(ModulesRoot);
            AtomicFileStore.WriteJson(RegistryPath, new InstalledRegistryFile { Items = new List<InstalledRecord>(map.Values) });
        }

        public static string GetInstallDir(ResourcePackageItem pkg, ProxyHubConfig cfg)
        {
            if (pkg.Id == "subprobe" && cfg != null && !string.IsNullOrEmpty(cfg.SubProbeDir))
                return cfg.SubProbeDir;
            string sub = !string.IsNullOrEmpty(pkg.InstallSubdir) ? pkg.InstallSubdir : pkg.Id;
            return Path.Combine(ModulesRoot, sub);
        }

        public static string FindInstalledExe(ResourcePackageItem pkg, ProxyHubConfig cfg)
        {
            string dir = GetInstallDir(pkg, cfg);
            if (!Directory.Exists(dir) || string.IsNullOrEmpty(pkg.EntryExe)) return "";
            string direct = Path.Combine(dir, pkg.EntryExe);
            if (File.Exists(direct)) return direct;
            try
            {
                string[] hits = Directory.GetFiles(dir, pkg.EntryExe, SearchOption.AllDirectories);
                if (hits.Length > 0) return hits[0];
            }
            catch { }
            return "";
        }

        public static string ComputeSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        static byte[] DownloadBytesWithFallback(List<string> urls, Action<int> onPct, CancellationToken ct, Action<string> onLog)
        {
            Exception lastErr = null;
            foreach (string u in urls)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (File.Exists(u)) return File.ReadAllBytes(u);
                    var req = (HttpWebRequest)WebRequest.Create(u);
                    req.UserAgent = "Mozilla/5.0 ContextToolbox/2.0";
                    req.Timeout = 15000;
                    req.ReadWriteTimeout = 30000;
                    using (ct.Register(() => { try { req.Abort(); } catch { } }))
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var s = resp.GetResponseStream())
                    using (var ms = new MemoryStream())
                    {
                        byte[] buf = new byte[32768];
                        int n;
                        long total = resp.ContentLength;
                        long got = 0;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            ms.Write(buf, 0, n);
                            got += n;
                            if (onPct != null && total > 0) onPct((int)Math.Min(100, got * 100 / total));
                        }
                        return ms.ToArray();
                    }
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                    if (onLog != null) onLog("源不可用，自动切换下一个：" + u + " (" + ex.Message + ")");
                }
            }
            if (lastErr != null) throw lastErr;
            throw new Exception("未配置可用的下载直链");
        }

        public static void DownloadAndInstallPackage(
            ResourcePackageItem pkg,
            ProxyHubConfig cfg,
            string localZipOverride,
            Action<int, string> onProgress,
            CancellationToken ct)
        {
            string tmpFile = null;
            bool deleteTmp = false;
            bool isSingleExe = (!string.IsNullOrEmpty(pkg.Filename) && pkg.Filename.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(localZipOverride) && localZipOverride.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            try
            {
                if (!string.IsNullOrEmpty(localZipOverride) && File.Exists(localZipOverride))
                {
                    tmpFile = localZipOverride;
                    if (onProgress != null) onProgress(30, "使用本地文件：" + Path.GetFileName(localZipOverride));
                }
                else
                {
                    var urls = ExpandMirrorUrls(pkg.Urls ?? new List<string>(), cfg);
                    if (urls.Count == 0)
                        throw new Exception("该组件尚未配置直链（可点击「本地 ZIP」导入，或在「镜像/清单」中填入 GitHub/自建直链）");

                    string ext = isSingleExe ? ".exe" : ".zip";
                    tmpFile = Path.Combine(Path.GetTempPath(), "ctb_res_" + pkg.Id + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ext);
                    deleteTmp = true;

                    Exception lastErr = null;
                    bool downloaded = false;
                    for (int i = 0; i < urls.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        string u = urls[i];
                        try
                        {
                            if (File.Exists(u))
                            {
                                if (onProgress != null) onProgress(40, "读取本地分发包：" + Path.GetFileName(u));
                                File.Copy(u, tmpFile, true);
                                downloaded = true;
                                break;
                            }
                            if (onProgress != null) onProgress(5, string.Format("正在下载（源 {0}/{1}）：{2}", i + 1, urls.Count, u));
                            DownloadFileStream(u, tmpFile, pct =>
                            {
                                if (onProgress != null) onProgress(5 + (int)(pct * 0.70), string.Format("下载中 {0}%（源 {1}/{2}）", pct, i + 1, urls.Count));
                            }, ct);
                            downloaded = true;
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            lastErr = ex;
                            if (onProgress != null) onProgress(5, string.Format("源 {0} 失败({1})，尝试备用直链...", i + 1, ex.Message));
                        }
                    }
                    if (!downloaded)
                        throw new Exception("所有下载源均失败：" + (lastErr != null ? lastErr.Message : "未知错误"));
                }

                // SHA256 校验（如有）
                if (!string.IsNullOrEmpty(pkg.Sha256) && string.IsNullOrEmpty(localZipOverride))
                {
                    if (onProgress != null) onProgress(78, "正在校验 SHA256 完整性...");
                    string actual = ComputeSha256(tmpFile);
                    if (!string.Equals(actual, pkg.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        throw new Exception(string.Format("SHA256 校验不匹配！\n期望: {0}\n实际: {1}", pkg.Sha256, actual));
                }

                // 安装（支持单文件 .exe 直装或 .zip 智能解压）
                string targetDir = GetInstallDir(pkg, cfg);
                Directory.CreateDirectory(targetDir);

                if (pkg.Id == "subprobe") StopSubProbeIfRunning();

                if (isSingleExe)
                {
                    string exeName = !string.IsNullOrEmpty(pkg.EntryExe) ? pkg.EntryExe : Path.GetFileName(tmpFile);
                    string destExe = Path.Combine(targetDir, exeName);
                    if (onProgress != null) onProgress(88, "正在写入单文件程序到 " + destExe + " ...");
                    File.Copy(tmpFile, destExe, true);
                }
                else
                {
                    if (onProgress != null) onProgress(85, "正在解压安装到 " + targetDir + " ...");
                    string stageDir = Path.Combine(Path.GetTempPath(), "ctb_stage_" + Guid.NewGuid().ToString("N").Substring(0, 6));
                    try
                    {
                        ZipFile.ExtractToDirectory(tmpFile, stageDir);
                        string copySource = stageDir;
                        string[] topFiles = Directory.GetFiles(stageDir);
                        string[] topDirs = Directory.GetDirectories(stageDir);
                        if (topFiles.Length == 0 && topDirs.Length == 1)
                            copySource = topDirs[0];
                        CopyDirectoryOverwrite(copySource, targetDir);
                    }
                    finally
                    {
                        try { Directory.Delete(stageDir, true); } catch { }
                    }
                }

                SaveInstalledRecord(new InstalledRecord
                {
                    Id = pkg.Id,
                    Version = pkg.Version ?? "custom",
                    InstalledUtc = DateTime.UtcNow.ToString("o"),
                    InstallDir = targetDir,
                    EntryExe = pkg.EntryExe ?? ""
                });
                AuditLedgerStore.Record("resource_center", "install", pkg.Id, targetDir, pkg.Version ?? "", "", "", "ok", pkg.Name ?? "");

                if (onProgress != null) onProgress(100, "安装完成：" + pkg.Name);
            }
            finally
            {
                if (deleteTmp && !string.IsNullOrEmpty(tmpFile))
                {
                    try { File.Delete(tmpFile); } catch { }
                }
            }
        }

        static void DownloadFileStream(string url, string destPath, Action<int> onPct, CancellationToken ct)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ContextToolbox/2.0";
            req.Timeout = 20000;
            req.ReadWriteTimeout = 60000;
            req.AllowAutoRedirect = true;

            using (ct.Register(() => { try { req.Abort(); } catch { } }))
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var rs = resp.GetResponseStream())
            using (var fs = File.Create(destPath))
            {
                long total = resp.ContentLength;
                long got = 0;
                byte[] buf = new byte[65536];
                int n;
                int lastPct = -1;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    fs.Write(buf, 0, n);
                    got += n;
                    if (total > 0 && onPct != null)
                    {
                        int pct = (int)Math.Min(100, got * 100 / total);
                        if (pct != lastPct) { lastPct = pct; onPct(pct); }
                    }
                }
            }
        }

        static void CopyDirectoryOverwrite(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            foreach (string file in Directory.GetFiles(srcDir))
            {
                string name = Path.GetFileName(file);
                // 保留用户已有的 config.json 不被升级覆盖
                string dest = Path.Combine(dstDir, name);
                if (string.Equals(name, "config.json", StringComparison.OrdinalIgnoreCase) && File.Exists(dest))
                    continue;
                File.Copy(file, dest, true);
            }
            foreach (string sub in Directory.GetDirectories(srcDir))
            {
                CopyDirectoryOverwrite(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
            }
        }

        // ---------------------------------------------------------------- SubProbe 服务控制
        public static bool IsSubProbeAlive(ProxyHubConfig cfg)
        {
            int port = cfg != null ? cfg.SubProbePort : 18080;
            return ProxyLauncherEngine.IsTcpPortOpen("127.0.0.1", port, 120);
        }

        public static void StopSubProbeIfRunning()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("SubProbe"))
                {
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }

        public static bool StartSubProbe(ProxyHubConfig cfg, bool openBrowser, out string message)
        {
            message = "";
            if (cfg == null) cfg = ProxyHubConfig.Load();
            int port = cfg.SubProbePort;
            string url = string.Format("http://127.0.0.1:{0}/", port);

            if (IsSubProbeAlive(cfg))
            {
                if (openBrowser)
                {
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                }
                message = "SubProbe 已在运行：" + url;
                return true;
            }

            // 优先启动已安装到工具箱 modules\subprobe\SubProbe.exe 的打包版
            string exe = Path.Combine(cfg.SubProbeDir ?? "", "SubProbe.exe");
            if (!File.Exists(exe))
            {
                // 其次探测同级工作区打包好的 dist\SubProbe\SubProbe.exe
                string parent = Path.GetDirectoryName(AppPaths.GetSourceDir() ?? "") ?? "";
                string devExe = Path.Combine(parent, "SubProbe", "dist", "SubProbe", "SubProbe.exe");
                if (File.Exists(devExe)) exe = devExe;
            }

            if (File.Exists(exe))
            {
                try
                {
                    string args = string.Format("serve --port {0}{1}", port, openBrowser ? " --open" : "");
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = args,
                        WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    message = "已静默启动 SubProbe.exe，面板地址：" + url;
                    return true;
                }
                catch (Exception ex)
                {
                    message = "启动 SubProbe.exe 失败：" + ex.Message;
                    return false;
                }
            }

            // 最后兜底：若存在源码 subprobe.py 且本机有 python
            string parentDir = Path.GetDirectoryName(AppPaths.GetSourceDir() ?? "") ?? "";
            string pyScript = Path.Combine(parentDir, "SubProbe", "subprobe.py");
            if (File.Exists(pyScript))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "python",
                        Arguments = string.Format("\"{0}\" serve --port {1}{2}", pyScript, port, openBrowser ? " --open" : ""),
                        WorkingDirectory = Path.GetDirectoryName(pyScript) ?? "",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    message = "已通过 Python 启动 SubProbe，面板地址：" + url;
                    return true;
                }
                catch (Exception ex)
                {
                    message = "未找到打包版 SubProbe.exe，且 Python 启动失败：" + ex.Message;
                    return false;
                }
            }

            message = "尚未安装 SubProbe！请在左侧「资源下载中心」点击一键下载或本地安装。";
            return false;
        }
    }
}
