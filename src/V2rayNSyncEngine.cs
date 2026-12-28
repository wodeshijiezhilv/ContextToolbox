// V2rayNSyncEngine.cs
// 全工具箱 + V2rayN + SubProbe 统一加密云同步引擎
// 特性：
//   - 利用 winsqlite3.dll 执行 SQLite 在线快照 (VACUUM INTO)，运行中热备 toolbox_audit.db & guiNDB.db 不锁死不损坏
//   - 可自由勾选同步范围：工具箱偏好/多云商密钥、SQLite 密钥台账、V2rayN 配置、SubProbe 订阅与精选节点
//   - 复用 ConfigCrypto (PBKDF2-SHA256 60万次 + HMAC-CTR + Encrypt-then-MAC) 全程端到端加密
//   - 支持 3 种渠道：S3（Altare/R2/甲骨文/AWS）、WebDAV（坚果云/Alist/Nextcloud）、本地/OneDrive 加密单文件
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Threading;

namespace ContextToolbox
{
    internal class SyncScopeOptions
    {
        public bool IncludeToolboxConfig = true; // settings.json + proxy_hub.json + secrets.local.json (多云商密钥)
        public bool IncludeAuditDb = true;       // toolbox_audit.db (图片混淆密钥与操作台账)
        public bool IncludeV2rayN = true;        // V2rayN guiConfigs (无锁热备 guiNDB.db + json)
        public bool IncludeSubProbe = true;      // SubProbe config.json + selected_nodes.json
    }

    internal static class V2rayNSyncEngine
    {
        public const string DefaultS3Key = "context-toolbox-backups/toolbox_full_sync.enc";

        /// <summary>
        /// 使用系统内置 winsqlite3.dll 执行在线安全快照，若失败则降级为只读流拷贝。
        /// </summary>
        static void SafeBackupSqliteDb(string srcDbPath, string destDbPath)
        {
            if (File.Exists(destDbPath)) File.Delete(destDbPath);
            bool vacuumOk = false;
            try
            {
                IntPtr db;
                int flags = WinSqliteNative.SQLITE_OPEN_READWRITE | WinSqliteNative.SQLITE_OPEN_FULLMUTEX;
                int rc = WinSqliteNative.sqlite3_open_v2(WinSqliteNative.ToUtf8Z(srcDbPath), out db, flags, IntPtr.Zero);
                if (rc == WinSqliteNative.SQLITE_OK && db != IntPtr.Zero)
                {
                    try
                    {
                        string escaped = destDbPath.Replace("'", "''");
                        IntPtr errPtr;
                        int execRc = WinSqliteNative.sqlite3_exec(db, WinSqliteNative.ToUtf8Z("VACUUM INTO '" + escaped + "';"), IntPtr.Zero, IntPtr.Zero, out errPtr);
                        if (errPtr != IntPtr.Zero) WinSqliteNative.sqlite3_free(errPtr);
                        if (execRc == WinSqliteNative.SQLITE_OK && File.Exists(destDbPath))
                            vacuumOk = true;
                    }
                    finally
                    {
                        WinSqliteNative.sqlite3_close_v2(db);
                    }
                }
            }
            catch { }

            if (!vacuumOk)
            {
                using (var src = new FileStream(srcDbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var dst = File.Create(destDbPath))
                    src.CopyTo(dst);
            }
        }

        public static byte[] CreateEncryptedSnapshot(ProxyHubConfig hubCfg, string password, SyncScopeOptions scope, out string summary)
        {
            if (scope == null) scope = new SyncScopeOptions();
            if (string.IsNullOrEmpty(password) || password.Length < 4)
                throw new Exception("请设置至少 4 位加密口令（用于保护云端密钥、订阅链接与图片混淆密钥）");

            string stage = Path.Combine(Path.GetTempPath(), "ctb_sync_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            string tmpZip = stage + ".zip";
            var included = new List<string>();

            try
            {
                Directory.CreateDirectory(stage);

                // 1) 右键菜单工具箱自身配置 + 多云商密钥
                if (scope.IncludeToolboxConfig)
                {
                    string dstTb = Path.Combine(stage, "ContextToolbox");
                    Directory.CreateDirectory(dstTb);
                    if (File.Exists(AppPaths.SettingsPath))
                    {
                        File.Copy(AppPaths.SettingsPath, Path.Combine(dstTb, "settings.json"), true);
                        included.Add("工具箱/settings.json");
                    }
                    if (File.Exists(ProxyHubConfig.ConfigFilePath))
                    {
                        File.Copy(ProxyHubConfig.ConfigFilePath, Path.Combine(dstTb, "proxy_hub.json"), true);
                        included.Add("工具箱/proxy_hub.json");
                    }
                    string secPath = AppPaths.GetPreferredSecretPath();
                    if (!string.IsNullOrEmpty(secPath) && File.Exists(secPath))
                    {
                        File.Copy(secPath, Path.Combine(dstTb, "secrets.local.json"), true);
                        included.Add("工具箱/多云商密钥");
                    }
                }

                // 2) SQLite 统一操作台账与图片混淆密钥库（热备）
                if (scope.IncludeAuditDb && File.Exists(AppPaths.AuditDbPath))
                {
                    string dstTb = Path.Combine(stage, "ContextToolbox");
                    Directory.CreateDirectory(dstTb);
                    SafeBackupSqliteDb(AppPaths.AuditDbPath, Path.Combine(dstTb, "toolbox_audit.db"));
                    included.Add("工具箱/toolbox_audit.db(热备)");
                }

                // 3) V2rayN guiConfigs（跳过大体积临时文件与日志）
                if (scope.IncludeV2rayN)
                {
                    string v2Dir = (hubCfg.V2rayNDir ?? "").Trim();
                    string guiCfgDir = Path.Combine(v2Dir, "guiConfigs");
                    if (Directory.Exists(guiCfgDir))
                    {
                        string dstV2 = Path.Combine(stage, "v2rayN_guiConfigs");
                        Directory.CreateDirectory(dstV2);
                        foreach (string file in Directory.GetFiles(guiCfgDir))
                        {
                            string name = Path.GetFileName(file);
                            string low = name.ToLowerInvariant();
                            if (low.EndsWith(".log") || low.EndsWith(".tmp") || low.EndsWith(".bak")
                                || low.EndsWith("-wal") || low.EndsWith("-shm") || low.EndsWith("-journal"))
                                continue;
                            if (low == "guindb.db")
                            {
                                SafeBackupSqliteDb(file, Path.Combine(dstV2, name));
                                included.Add("V2rayN/guiNDB.db(热备)");
                            }
                            else if (!low.EndsWith(".dat"))
                            {
                                var fi = new FileInfo(file);
                                if (fi.Length <= 20L * 1024 * 1024)
                                {
                                    File.Copy(file, Path.Combine(dstV2, name), true);
                                    included.Add("V2rayN/" + name);
                                }
                            }
                        }
                    }
                }

                // 4) SubProbe 配置与精选节点
                if (scope.IncludeSubProbe)
                {
                    string spDir = (hubCfg.SubProbeDir ?? "").Trim();
                    string[] spCandidates = new[]
                    {
                        spDir,
                        Path.Combine(Path.GetDirectoryName(AppPaths.GetSourceDir() ?? "") ?? "", "SubProbe")
                    };
                    foreach (string d in spCandidates)
                    {
                        if (string.IsNullOrEmpty(d) || !Directory.Exists(d)) continue;
                        string cfgFile = Path.Combine(d, "config.json");
                        string selFile = Path.Combine(d, "data", "selected_nodes.json");
                        if (File.Exists(cfgFile) || File.Exists(selFile))
                        {
                            string dstSp = Path.Combine(stage, "SubProbe");
                            Directory.CreateDirectory(dstSp);
                            if (File.Exists(cfgFile))
                            {
                                File.Copy(cfgFile, Path.Combine(dstSp, "config.json"), true);
                                included.Add("SubProbe/config.json");
                            }
                            if (File.Exists(selFile))
                            {
                                Directory.CreateDirectory(Path.Combine(dstSp, "data"));
                                File.Copy(selFile, Path.Combine(dstSp, "data", "selected_nodes.json"), true);
                                included.Add("SubProbe/selected_nodes.json");
                            }
                            break;
                        }
                    }
                }

                if (included.Count == 0)
                    throw new Exception("当前勾选的同步范围内未找到任何配置文件，请检查路径或勾选项。");

                ZipFile.CreateFromDirectory(stage, tmpZip, CompressionLevel.Optimal, false);
                byte[] plainZip = File.ReadAllBytes(tmpZip);
                byte[] encrypted = ConfigCrypto.EncryptBytes(plainZip, password);
                summary = string.Format("共打包 {0} 项（明文 {1} -> 密文 {2}）：{3}",
                    included.Count, FormatUtil.FormatBytes(plainZip.Length), FormatUtil.FormatBytes(encrypted.Length),
                    string.Join(", ", included.ToArray()));
                return encrypted;
            }
            finally
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        }

        public static void PushBackup(AppConfig appCfg, ProxyHubConfig hubCfg, string password, string webDavPass, SyncScopeOptions scope, out string resultMsg)
        {
            string summary;
            byte[] encBytes = CreateEncryptedSnapshot(hubCfg, password, scope, out summary);
            string ch = (hubCfg.SyncChannel ?? "s3").ToLowerInvariant();

            if (ch == "local")
            {
                string path = (hubCfg.LocalSyncFile ?? "").Trim();
                if (string.IsNullOrEmpty(path)) throw new Exception("请指定本地/OneDrive 加密备份文件路径");
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(path, encBytes);
                resultMsg = "已导出加密快照至：" + path + "\n" + summary;
                AuditLedgerStore.Record("cloud_sync", "backup", "local", path, "enc", "", "", "ok", summary);
                return;
            }

            if (ch == "webdav")
            {
                string url = (hubCfg.WebDavUrl ?? "").Trim();
                if (string.IsNullOrEmpty(url)) throw new Exception("请先填写 WebDAV 文件直链（如 https://dav.jianguoyun.com/dav/toolbox_sync.enc）");
                WebDavPut(url, hubCfg.WebDavUser, webDavPass, encBytes);
                resultMsg = "已加密上传至 WebDAV：" + url + "\n" + summary;
                AuditLedgerStore.Record("cloud_sync", "backup", "webdav", url, "enc", "", "", "ok", summary);
                return;
            }

            // 默认：S3（Altare / Cloudflare R2 / 甲骨文 / AWS）
            if (appCfg == null || !appCfg.HasCloudCredentials())
                throw new Exception("尚未配置 S3 云端凭证（可在统一设置中配置，或切换为 WebDAV / 本地 OneDrive 同步）");

            var s3 = new S3Client(appCfg);
            var resp = s3.RequestWithRetry("PUT", DefaultS3Key, null, encBytes, "application/octet-stream", null, null, CancellationToken.None, null, null);
            if (resp.StatusCode < 200 || resp.StatusCode >= 300)
                throw new Exception(string.Format("S3 上传失败 HTTP {0}: {1}", resp.StatusCode, resp.BodyText));
            resultMsg = string.Format("已加密上传至 {0} ({1})：{2}\n{3}", appCfg.ProviderShortName, appCfg.Bucket, DefaultS3Key, summary);
            AuditLedgerStore.Record("cloud_sync", "backup", appCfg.ProviderShortName, DefaultS3Key, "s3", "", "", "ok", summary);
        }

        public static void PullAndRestore(AppConfig appCfg, ProxyHubConfig hubCfg, string password, string webDavPass, SyncScopeOptions scope, bool closeV2rayNIfRunning, out string resultMsg)
        {
            if (scope == null) scope = new SyncScopeOptions();
            if (string.IsNullOrEmpty(password)) throw new Exception("请输入解密口令");
            string ch = (hubCfg.SyncChannel ?? "s3").ToLowerInvariant();
            byte[] encBytes;

            if (ch == "local")
            {
                string path = (hubCfg.LocalSyncFile ?? "").Trim();
                if (!File.Exists(path)) throw new Exception("找不到本地加密备份文件：" + path);
                encBytes = File.ReadAllBytes(path);
            }
            else if (ch == "webdav")
            {
                string url = (hubCfg.WebDavUrl ?? "").Trim();
                if (string.IsNullOrEmpty(url)) throw new Exception("请填写 WebDAV 文件地址");
                encBytes = WebDavGet(url, hubCfg.WebDavUser, webDavPass);
            }
            else
            {
                if (appCfg == null || !appCfg.HasCloudCredentials())
                    throw new Exception("尚未配置 S3 云端凭证");
                var s3 = new S3Client(appCfg);
                var resp = s3.RequestWithRetry("GET", DefaultS3Key, null, null, null, null, null, CancellationToken.None, null, null);
                // 兼容旧版备份 Key
                if (resp.StatusCode == 404)
                    resp = s3.RequestWithRetry("GET", "context-toolbox-backups/v2rayn_subprobe_sync.enc", null, null, null, null, null, CancellationToken.None, null, null);
                if (resp.StatusCode < 200 || resp.StatusCode >= 300)
                    throw new Exception(string.Format("S3 下载失败 HTTP {0}（请确认已先执行过上传备份）", resp.StatusCode));
                encBytes = resp.Body;
            }

            byte[] plainZip = ConfigCrypto.DecryptBytes(encBytes, password);
            if (plainZip == null || plainZip.Length < 4)
                throw new Exception("解密失败：口令错误或备份文件已损坏");

            if (scope.IncludeV2rayN && closeV2rayNIfRunning)
            {
                foreach (string procName in new[] { "v2rayN", "xray", "sing-box" })
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try { p.Kill(); p.WaitForExit(2000); } catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                Thread.Sleep(400);
            }

            string stage = Path.Combine(Path.GetTempPath(), "ctb_res_" + Guid.NewGuid().ToString("N").Substring(0, 6));
            string tmpZip = stage + ".zip";
            var restored = new List<string>();
            try
            {
                File.WriteAllBytes(tmpZip, plainZip);
                ZipFile.ExtractToDirectory(tmpZip, stage);

                // 1) 还原工具箱配置与多云商密钥
                string srcTb = Path.Combine(stage, "ContextToolbox");
                if (Directory.Exists(srcTb))
                {
                    Directory.CreateDirectory(AppPaths.AppDataDir);
                    if (scope.IncludeToolboxConfig)
                    {
                        string fSet = Path.Combine(srcTb, "settings.json");
                        if (File.Exists(fSet)) { File.Copy(fSet, AppPaths.SettingsPath, true); restored.Add("工具箱/settings.json"); }
                        string fHub = Path.Combine(srcTb, "proxy_hub.json");
                        if (File.Exists(fHub)) { File.Copy(fHub, ProxyHubConfig.ConfigFilePath, true); restored.Add("工具箱/proxy_hub.json"); }
                        string fSec = Path.Combine(srcTb, "secrets.local.json");
                        if (File.Exists(fSec))
                        {
                            string secTarget = AppPaths.GetPreferredSecretPath();
                            string sd = Path.GetDirectoryName(secTarget);
                            if (!string.IsNullOrEmpty(sd)) Directory.CreateDirectory(sd);
                            File.Copy(fSec, secTarget, true);
                            restored.Add("工具箱/多云商密钥");
                        }
                    }
                    if (scope.IncludeAuditDb)
                    {
                        string fDb = Path.Combine(srcTb, "toolbox_audit.db");
                        if (File.Exists(fDb))
                        {
                            File.Copy(fDb, AppPaths.AuditDbPath, true);
                            restored.Add("工具箱/toolbox_audit.db");
                        }
                    }
                }

                // 2) 还原 V2rayN
                string srcV2 = Path.Combine(stage, "v2rayN_guiConfigs");
                if (scope.IncludeV2rayN && Directory.Exists(srcV2))
                {
                    string v2CfgDir = Path.Combine((hubCfg.V2rayNDir ?? "").Trim(), "guiConfigs");
                    if (Directory.Exists(v2CfgDir))
                    {
                        string bak = v2CfgDir + "_bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                        try
                        {
                            Directory.CreateDirectory(bak);
                            foreach (string f in Directory.GetFiles(v2CfgDir))
                                File.Copy(f, Path.Combine(bak, Path.GetFileName(f)), true);
                        }
                        catch { }
                    }
                    Directory.CreateDirectory(v2CfgDir);
                    foreach (string f in Directory.GetFiles(srcV2))
                    {
                        string name = Path.GetFileName(f);
                        File.Copy(f, Path.Combine(v2CfgDir, name), true);
                        restored.Add("V2rayN/" + name);
                    }
                }

                // 3) 还原 SubProbe
                string srcSp = Path.Combine(stage, "SubProbe");
                if (scope.IncludeSubProbe && Directory.Exists(srcSp))
                {
                    string dstSp = (hubCfg.SubProbeDir ?? "").Trim();
                    if (!string.IsNullOrEmpty(dstSp))
                    {
                        Directory.CreateDirectory(dstSp);
                        string c = Path.Combine(srcSp, "config.json");
                        if (File.Exists(c)) { File.Copy(c, Path.Combine(dstSp, "config.json"), true); restored.Add("SubProbe/config.json"); }
                        string s = Path.Combine(srcSp, "data", "selected_nodes.json");
                        if (File.Exists(s))
                        {
                            Directory.CreateDirectory(Path.Combine(dstSp, "data"));
                            File.Copy(s, Path.Combine(dstSp, "data", "selected_nodes.json"), true);
                            restored.Add("SubProbe/selected_nodes.json");
                        }
                    }
                }

                // 还原后自动刷新右键菜单与后台守护
                if (scope.IncludeToolboxConfig)
                {
                    try { RegistryMenuManager.ApplyMenus(ToolboxSettings.Load(), System.Windows.Forms.Application.ExecutablePath); } catch { }
                    if (DaemonClient.IsDaemonRunning())
                        DaemonClient.SendCommand(new DaemonCommand { Action = "reload_config" }, false);
                }

                resultMsg = string.Format("还原成功！共恢复 {0} 个文件：\n{1}\n（右键菜单与后台配置已自动重载）",
                    restored.Count, string.Join(", ", restored.ToArray()));
                AuditLedgerStore.Record("cloud_sync", "restore", ch, "", "enc", "", "", "ok", resultMsg);
            }
            finally
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        }

        static void WebDavPut(string url, string user, string pass, byte[] data)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "PUT";
            req.ContentType = "application/octet-stream";
            req.Timeout = 30000;
            if (!string.IsNullOrEmpty(user))
            {
                string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + (pass ?? "")));
                req.Headers["Authorization"] = "Basic " + token;
            }
            req.ContentLength = data.Length;
            using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
            using (var resp = (HttpWebResponse)req.GetResponse())
            {
                int code = (int)resp.StatusCode;
                if (code < 200 || code >= 300) throw new Exception("WebDAV PUT HTTP " + code);
            }
        }

        static byte[] WebDavGet(string url, string user, string pass)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 30000;
            if (!string.IsNullOrEmpty(user))
            {
                string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + (pass ?? "")));
                req.Headers["Authorization"] = "Basic " + token;
            }
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[32768];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                return ms.ToArray();
            }
        }
    }
}
