// AutoUpdateEngine.cs
// 右键菜单工具箱 — 统一语义化版本号、GitHub Releases 联网检查、SHA-256 强制校验与无损热覆盖升级引擎
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("右键菜单工具箱 (ContextToolbox)")]
[assembly: AssemblyProduct("ContextToolbox")]
[assembly: AssemblyVersion("1.3.1.0")]
[assembly: AssemblyFileVersion("1.3.1.0")]
[assembly: AssemblyInformationalVersion("1.3.1")]

namespace ContextToolbox
{
    internal static class AppVersionInfo
    {
        public const string Version = "1.3.1";
        public const string RepoOwner = "wodeshijiezhilv";
        public const string RepoName = "ContextToolbox";

        public static string LatestApiUrl
        {
            get { return string.Format("https://api.github.com/repos/{0}/{1}/releases/latest", RepoOwner, RepoName); }
        }

        public static string ReleasesPageUrl
        {
            get { return string.Format("https://github.com/{0}/{1}/releases", RepoOwner, RepoName); }
        }
    }

    [DataContract]
    internal class GitHubReleaseAssetDto
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "browser_download_url")] public string BrowserDownloadUrl { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
    }

    [DataContract]
    internal class GitHubReleaseDto
    {
        [DataMember(Name = "tag_name")] public string TagName { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "body")] public string Body { get; set; }
        [DataMember(Name = "html_url")] public string HtmlUrl { get; set; }
        [DataMember(Name = "draft")] public bool Draft { get; set; }
        [DataMember(Name = "prerelease")] public bool Prerelease { get; set; }
        [DataMember(Name = "assets")] public List<GitHubReleaseAssetDto> Assets { get; set; }
    }

    internal class UpdateCheckResult
    {
        public bool HasUpdate;
        public string CurrentVersion;
        public string LatestVersion;
        public string TagName;
        public string ReleaseName;
        public string ReleaseNotes;
        public string HtmlUrl;
        public string BinZipUrl;
        public string BinZipName;
        public long BinZipSize;
        public string SetupExeUrl;
        public string SetupExeName;
        public long SetupExeSize;
        public string ChecksumUrl;
        public string UsedSource;
    }

    internal static class AutoUpdateEngine
    {
        public static Version ParseComparableVersion(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int dash = s.IndexOf('-');
            if (dash > 0) s = s.Substring(0, dash);
            int plus = s.IndexOf('+');
            if (plus > 0) s = s.Substring(0, plus);
            s = s.Trim();
            if (string.IsNullOrEmpty(s)) return new Version(0, 0, 0, 0);

            string[] parts = s.Split('.');
            int a = 0, b = 0, c = 0, d = 0;
            if (parts.Length > 0) int.TryParse(parts[0], out a);
            if (parts.Length > 1) int.TryParse(parts[1], out b);
            if (parts.Length > 2) int.TryParse(parts[2], out c);
            if (parts.Length > 3) int.TryParse(parts[3], out d);
            return new Version(Math.Max(0, a), Math.Max(0, b), Math.Max(0, c), Math.Max(0, d));
        }

        public static string GetBackupRootDir()
        {
            return AppPaths.IsPortableMode
                ? Path.Combine(AppPaths.PortableRoot, "backups")
                : Path.Combine(AppPaths.AppDataDir, "backups");
        }

        public static string BackupConfigsBeforeUpgrade(string prefixTag)
        {
            string tag = (string.IsNullOrEmpty(prefixTag) ? "pre_upgrade_" : prefixTag) + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string dst = Path.Combine(GetBackupRootDir(), tag);
            Directory.CreateDirectory(dst);

            var candidates = new List<string>
            {
                AppPaths.SettingsPath,
                Path.Combine(AppPaths.AppDataDir, "proxy_hub.json"),
                Path.Combine(AppPaths.IsPortableMode ? Path.Combine(AppPaths.PortableRoot, "config") : AppPaths.AppDataDir, "cloud_accounts.json"),
                AppPaths.GetPreferredSecretPath(),
                AppPaths.AuditDbPath,
                Path.Combine(AppPaths.AppDataDir, "undo_tree.db")
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string src in candidates)
            {
                try
                {
                    if (string.IsNullOrEmpty(src) || !File.Exists(src) || !seen.Add(src)) continue;
                    string name = Path.GetFileName(src);
                    File.Copy(src, Path.Combine(dst, name), true);
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Warn("AutoUpdate.Backup", "升级前备份文件失败：" + src, ex);
                }
            }
            return dst;
        }

        public static UpdateCheckResult CheckLatestRelease(ProxyHubConfig hubCfg, out string err)
        {
            err = null;
            string apiUrl = AppVersionInfo.LatestApiUrl;
            var attempts = new List<KeyValuePair<string, IWebProxy>>();
            IWebProxy activeProxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "broker");
            attempts.Add(new KeyValuePair<string, IWebProxy>(apiUrl, activeProxy));
            if (activeProxy != WebRequest.DefaultWebProxy)
                attempts.Add(new KeyValuePair<string, IWebProxy>(apiUrl, WebRequest.DefaultWebProxy));
            attempts.Add(new KeyValuePair<string, IWebProxy>("https://gh-proxy.com/" + apiUrl, WebRequest.DefaultWebProxy));
            attempts.Add(new KeyValuePair<string, IWebProxy>("https://hk.gh-proxy.com/" + apiUrl, WebRequest.DefaultWebProxy));

            var hdrs = new Dictionary<string, string>
            {
                { "Accept", "application/vnd.github+json" },
                { "User-Agent", "ContextToolbox/" + AppVersionInfo.Version }
            };

            GitHubReleaseDto dto = null;
            string usedSource = "";
            Exception lastEx = null;
            bool saw404 = false;

            foreach (var at in attempts)
            {
                try
                {
                    WebHeaderCollection rh;
                    byte[] raw = CloudAuthClient.HttpSend(at.Key, "GET", null, hdrs, at.Value, 12000, out rh);
                    dto = CloudAuthClient.JsonDeserialize<GitHubReleaseDto>(raw);
                    if (dto != null && !string.IsNullOrEmpty(dto.TagName))
                    {
                        usedSource = at.Key.Contains("gh-proxy.com") ? "镜像加速" : "GitHub 直连/代理";
                        break;
                    }
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    if (ex.Message != null && ex.Message.Contains("HTTP 404")) saw404 = true;
                }
            }

            if (dto == null || string.IsNullOrEmpty(dto.TagName))
            {
                err = saw404
                    ? "GitHub 仓库尚未发布任何正式 Release（当前版本为 v" + AppVersionInfo.Version + "）"
                    : ("检查更新失败：" + (lastEx != null ? lastEx.Message : "无法连接 GitHub Releases"));
                return null;
            }

            Version curVer = ParseComparableVersion(AppVersionInfo.Version);
            Version latVer = ParseComparableVersion(dto.TagName);
            string latestClean = dto.TagName.Trim().TrimStart('v', 'V');

            var res = new UpdateCheckResult
            {
                HasUpdate = latVer > curVer && !dto.Draft && !dto.Prerelease,
                CurrentVersion = AppVersionInfo.Version,
                LatestVersion = latestClean,
                TagName = dto.TagName,
                ReleaseName = string.IsNullOrEmpty(dto.Name) ? dto.TagName : dto.Name,
                ReleaseNotes = string.IsNullOrEmpty(dto.Body) ? "该版本未附带更新说明。" : dto.Body,
                HtmlUrl = string.IsNullOrEmpty(dto.HtmlUrl) ? AppVersionInfo.ReleasesPageUrl : dto.HtmlUrl,
                UsedSource = usedSource
            };

            SelectReleaseAssets(dto, res);
            return res;
        }

        internal static void SelectReleaseAssets(GitHubReleaseDto dto, UpdateCheckResult res)
        {
            if (dto == null || dto.Assets == null || res == null) return;
            foreach (var a in dto.Assets)
            {
                if (a == null || string.IsNullOrEmpty(a.Name) || string.IsNullOrEmpty(a.BrowserDownloadUrl)) continue;
                string n = a.Name.ToLowerInvariant();
                if (n == "sha256sums.txt" || n.EndsWith(".sha256") || n == "sha256sums")
                {
                    res.ChecksumUrl = a.BrowserDownloadUrl;
                }
                else if (n.StartsWith("contexttoolbox-", StringComparison.Ordinal) && n.EndsWith("-win64-bin.zip", StringComparison.Ordinal))
                {
                    res.BinZipUrl = a.BrowserDownloadUrl;
                    res.BinZipName = a.Name;
                    res.BinZipSize = a.Size;
                }
                else if (string.IsNullOrEmpty(res.BinZipUrl) && n.StartsWith("contexttoolbox", StringComparison.Ordinal) && n.Contains("win64") && n.EndsWith(".zip", StringComparison.Ordinal))
                {
                    res.BinZipUrl = a.BrowserDownloadUrl;
                    res.BinZipName = a.Name;
                    res.BinZipSize = a.Size;
                }
                else if (n == "contexttoolbox_amd64-setup.exe" || n == "contexttoolbox-setup.exe" || n.StartsWith("contexttoolbox", StringComparison.Ordinal) && n.EndsWith("-setup.exe", StringComparison.Ordinal) || n == "右键工具箱.exe")
                {
                    res.SetupExeUrl = a.BrowserDownloadUrl;
                    res.SetupExeName = a.Name;
                    res.SetupExeSize = a.Size;
                }
            }
        }

        public static List<KeyValuePair<string, IWebProxy>> BuildDownloadAttempts(string url, ProxyHubConfig hubCfg)
        {
            var list = new List<KeyValuePair<string, IWebProxy>>();
            IWebProxy proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "broker");
            list.Add(new KeyValuePair<string, IWebProxy>(url, proxy));
            if (proxy != WebRequest.DefaultWebProxy)
                list.Add(new KeyValuePair<string, IWebProxy>(url, WebRequest.DefaultWebProxy));
            if (url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new KeyValuePair<string, IWebProxy>("https://gh-proxy.com/" + url, WebRequest.DefaultWebProxy));
                list.Add(new KeyValuePair<string, IWebProxy>("https://hk.gh-proxy.com/" + url, WebRequest.DefaultWebProxy));
            }
            return list;
        }

        public static byte[] DownloadSmallWithMirrors(string url, ProxyHubConfig hubCfg)
        {
            var hdrs = new Dictionary<string, string> { { "User-Agent", "ContextToolbox/" + AppVersionInfo.Version } };
            Exception last = null;
            foreach (var at in BuildDownloadAttempts(url, hubCfg))
            {
                try
                {
                    WebHeaderCollection rh;
                    byte[] data = CloudAuthClient.HttpSend(at.Key, "GET", null, hdrs, at.Value, 20000, out rh);
                    if (data == null || data.Length == 0)
                        throw new Exception("返回内容为空（HTTP 200/302 空正文）");
                    return data;
                }
                catch (Exception ex) { last = ex; }
            }
            throw new Exception("下载清单失败：" + (last != null ? last.Message : url));
        }

        public static void DownloadFileWithMirrors(string url, string destPath, ProxyHubConfig hubCfg, Action<int> onPct)
        {
            Exception last = null;
            foreach (var at in BuildDownloadAttempts(url, hubCfg))
            {
                try
                {
                    DownloadFileSingleAttempt(at.Key, destPath, at.Value, onPct);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
                }
            }
            throw new Exception("下载更新包失败：" + (last != null ? last.Message : url));
        }

        static void DownloadFileSingleAttempt(string url, string destPath, IWebProxy proxy, Action<int> onPct)
        {
            string curUrl = url;
            for (int hop = 0; hop < 8; hop++)
            {
                var req = (HttpWebRequest)WebRequest.Create(curUrl);
                req.Method = "GET";
                req.UserAgent = "ContextToolbox/" + AppVersionInfo.Version;
                req.Timeout = 30000;
                req.ReadWriteTimeout = 30000;
                req.AllowAutoRedirect = false;
                if (proxy != null) req.Proxy = proxy;

                HttpWebResponse resp = null;
                try
                {
                    resp = (HttpWebResponse)req.GetResponse();
                    int okCode = (int)resp.StatusCode;
                    if (okCode >= 300 && okCode < 400)
                    {
                        // .NET Framework 4.x 下 AllowAutoRedirect=false 收到 302 走正常返回分支而非 WebException
                        string loc = resp.Headers["Location"];
                        if (string.IsNullOrEmpty(loc)) throw new Exception("HTTP " + okCode + " 重定向缺少 Location");
                        curUrl = new Uri(new Uri(curUrl), loc).ToString();
                        continue;
                    }
                    long total = resp.ContentLength;
                    string pdir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(pdir)) Directory.CreateDirectory(pdir);

                    long got = 0;
                    using (var rs = resp.GetResponseStream())
                    using (var fs = File.Create(destPath))
                    {
                        byte[] buf = new byte[65536];
                        int n;
                        int lastPct = -1;
                        while (rs != null && (n = rs.Read(buf, 0, buf.Length)) > 0)
                        {
                            fs.Write(buf, 0, n);
                            got += n;
                            if (total > 0 && onPct != null)
                            {
                                int pct = (int)Math.Min(100, got * 100 / total);
                                if (pct != lastPct) { lastPct = pct; onPct(pct); }
                            }
                        }
                    }
                    if (got <= 0) throw new Exception("下载结果为空文件（0 字节）");
                    return;
                }
                catch (WebException wex)
                {
                    var errResp = wex.Response as HttpWebResponse;
                    if (errResp == null) throw;
                    int code = (int)errResp.StatusCode;
                    if (code >= 300 && code < 400)
                    {
                        string loc = errResp.Headers["Location"];
                        errResp.Dispose();
                        if (string.IsNullOrEmpty(loc)) throw new Exception("HTTP " + code + " 重定向缺少 Location");
                        curUrl = new Uri(new Uri(curUrl), loc).ToString();
                        continue;
                    }
                    errResp.Dispose();
                    throw new Exception("HTTP " + code + ": " + curUrl);
                }
                finally { if (resp != null) resp.Dispose(); }
            }
            throw new Exception("下载重定向次数过多");
        }

        public static string ComputeFileSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(fs);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        public static string ParseExpectedSha256(string sumsText, string targetFileName)
        {
            if (string.IsNullOrEmpty(sumsText) || string.IsNullOrEmpty(targetFileName)) return null;
            string cleanTarget = Path.GetFileName(targetFileName).Trim();
            foreach (string rawLine in sumsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim().TrimStart('\uFEFF');
                if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                int sp = line.IndexOfAny(new[] { ' ', '\t' });
                if (sp <= 0) continue;
                string hex = line.Substring(0, sp).Trim();
                string fn = line.Substring(sp).Trim().TrimStart('*');
                fn = Path.GetFileName(fn);
                if (hex.Length == 64 && string.Equals(fn, cleanTarget, StringComparison.OrdinalIgnoreCase))
                    return hex.ToLowerInvariant();
            }
            return null;
        }

        public static void DownloadAndApplyUpdate(UpdateCheckResult upd, ProxyHubConfig hubCfg, Action<string, int> onStatus)
        {
            if (upd == null) throw new Exception("更新信息为空");
            if (string.IsNullOrEmpty(upd.ChecksumUrl))
                throw new Exception("该 Release 缺少 SHA256SUMS.txt 校验文件，为保障安全已中止自动更新。");

            bool useZip = !string.IsNullOrEmpty(upd.BinZipUrl);
            string dlUrl = useZip ? upd.BinZipUrl : upd.SetupExeUrl;
            string dlName = useZip ? upd.BinZipName : upd.SetupExeName;
            if (string.IsNullOrEmpty(dlUrl))
                throw new Exception("该 Release 未包含可用的更新包资产（*-win64-bin.zip 或 Setup.exe）。");

            if (onStatus != null) onStatus("正在获取 SHA256SUMS.txt 校验摘要...", 8);
            string sumsText = Encoding.UTF8.GetString(DownloadSmallWithMirrors(upd.ChecksumUrl, hubCfg));
            string expectedSha = ParseExpectedSha256(sumsText, dlName);
            if (string.IsNullOrEmpty(expectedSha))
                throw new Exception("SHA256SUMS.txt 中未找到 " + dlName + " 的哈希条目，已拒绝安装。");

            string workRoot = Path.Combine(Path.GetTempPath(), "ctb_upd_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(workRoot);
            string pkgPath = Path.Combine(workRoot, Path.GetFileName(dlName));

            if (onStatus != null) onStatus("正在下载更新包 " + dlName + "...", 15);
            DownloadFileWithMirrors(dlUrl, pkgPath, hubCfg, pct =>
            {
                if (onStatus != null) onStatus(string.Format("正在下载 {0} ({1}%)...", dlName, pct), 15 + pct * 60 / 100);
            });

            if (onStatus != null) onStatus("正在强制校验 SHA-256 完整性...", 80);
            string actualSha = ComputeFileSha256(pkgPath);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                try { Directory.Delete(workRoot, true); } catch { }
                throw new Exception(string.Format("SHA-256 校验失败！\n预期：{0}\n实际：{1}\n文件可能已损坏或被篡改，已中止。", expectedSha, actualSha));
            }

            if (onStatus != null) onStatus("正在备份本机配置与台账...", 88);
            string installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            BackupConfigsBeforeUpgrade("pre_upgrade_v" + upd.LatestVersion + "_");

            if (!useZip)
            {
                if (onStatus != null) onStatus("校验通过，正在启动静默无损安装器...", 96);
                Process.Start(new ProcessStartInfo(pkgPath, "--silent-upgrade \"" + installDir + "\"")
                {
                    UseShellExecute = false
                });
                return;
            }

            string stageDir = Path.Combine(workRoot, "stage");
            Directory.CreateDirectory(stageDir);
            ZipFile.ExtractToDirectory(pkgPath, stageDir);
            if (!File.Exists(Path.Combine(stageDir, "ContextToolbox.exe")))
                throw new Exception("更新压缩包中缺少核心主程序 ContextToolbox.exe，已中止。");

            if (onStatus != null) onStatus("校验通过，正在触发原子热覆盖升级...", 96);
            LaunchDetachedZipUpdater(stageDir, installDir, workRoot);
        }

        static void LaunchDetachedZipUpdater(string stageDir, string installDir, string workRoot)
        {
            string psPath = Path.Combine(workRoot, "apply_upgrade.ps1");
            string script = @"#requires -version 5.1
param([string]$StageDir, [string]$InstallDir, [string]$WorkRoot)
$ErrorActionPreference = 'Stop'
$mainExe = Join-Path $InstallDir 'ContextToolbox.exe'
if (Test-Path -LiteralPath $mainExe) {
    try { Start-Process -FilePath $mainExe -ArgumentList '--quit-daemon' -WindowStyle Hidden -Wait -ErrorAction SilentlyContinue } catch {}
}
for ($i = 0; $i -lt 20; $i++) {
    $alive = Get-Process ContextToolbox,ClipGuard,ClipProbe,FastCopyEngine -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) }
    if (-not $alive) { break }
    Start-Sleep -Milliseconds 150
}
Get-Process ContextToolbox,ClipGuard,ClipProbe,FastCopyEngine -ErrorAction SilentlyContinue | Where-Object { -not $_.Path -or $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 250

$backed = @()
try {
    foreach ($f in (Get-ChildItem -LiteralPath $StageDir -File)) {
        $dst = Join-Path $InstallDir $f.Name
        if (Test-Path -LiteralPath $dst) {
            $bak = $dst + '.bak'
            Copy-Item -LiteralPath $dst -Destination $bak -Force
            $backed += ,@($dst, $bak)
        }
        Copy-Item -LiteralPath $f.FullName -Destination $dst -Force
    }
    foreach ($pair in $backed) {
        if (Test-Path -LiteralPath $pair[1]) { Remove-Item -LiteralPath $pair[1] -Force -ErrorAction SilentlyContinue }
    }
} catch {
    foreach ($pair in $backed) {
        if (Test-Path -LiteralPath $pair[1]) { Copy-Item -LiteralPath $pair[1] -Destination $pair[0] -Force -ErrorAction SilentlyContinue }
    }
    throw
}

if (Test-Path -LiteralPath $mainExe) {
    try { Start-Process -FilePath $mainExe -ArgumentList '--register-menu' -WindowStyle Hidden -Wait -ErrorAction SilentlyContinue } catch {}
    Start-Process -FilePath $mainExe -ArgumentList '--daemon' -WorkingDirectory $InstallDir
    Start-Sleep -Milliseconds 350
    Start-Process -FilePath $mainExe -ArgumentList '--center','--just-upgraded' -WorkingDirectory $InstallDir
}
try { Remove-Item -LiteralPath $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue } catch {}
";
            File.WriteAllText(psPath, script, new UTF8Encoding(true));

            string cmdArgs = string.Format(
                "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{0}\" -StageDir \"{1}\" -InstallDir \"{2}\" -WorkRoot \"{3}\"",
                psPath, stageDir, installDir, workRoot);
            Process.Start(new ProcessStartInfo("powershell.exe", cmdArgs)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }

        public static void CheckAndShowDialog(IWin32Window owner, bool silentMode)
        {
            var hubCfg = ProxyHubConfig.Load();
            string err;
            var res = CheckLatestRelease(hubCfg, out err);

            var st = ToolboxSettings.Load();
            st.LastUpdateCheckUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            st.Save();

            Action showUi = () =>
            {
                if (res == null)
                {
                    if (!silentMode)
                        ModernDialog.Show(owner, "检查更新", err ?? "检查更新失败", ModernDialogType.Info);
                    return;
                }
                if (!res.HasUpdate)
                {
                    if (!silentMode)
                        ModernDialog.Show(owner, "已是最新版本",
                            string.Format("当前版本 v{0} 已是最新正式版（GitHub 最新：{1}，来源：{2}）。",
                                res.CurrentVersion, res.TagName, res.UsedSource),
                            ModernDialogType.Success);
                    return;
                }
                if (silentMode && string.Equals(st.SkippedUpdateVersion, res.LatestVersion, StringComparison.OrdinalIgnoreCase))
                    return;

                using (var dlg = new UpdateDialogForm(res, hubCfg))
                {
                    dlg.ShowDialog(owner);
                }
            };

            var ctrl = owner as Control;
            if (ctrl != null && ctrl.InvokeRequired) ctrl.BeginInvoke(showUi);
            else showUi();
        }
    }

    internal class UpdateDialogForm : Form
    {
        readonly UpdateCheckResult _upd;
        readonly ProxyHubConfig _hubCfg;
        ProgressBar _bar;
        Label _lblStatus;
        Button _btnUpgrade, _btnSkip, _btnLater;

        public UpdateDialogForm(UpdateCheckResult upd, ProxyHubConfig hubCfg)
        {
            _upd = upd;
            _hubCfg = hubCfg ?? ProxyHubConfig.Load();
            UiTheme.ApplyFormBase(this);
            Text = "发现新版本 — 右键菜单工具箱 " + upd.TagName;
            ClientSize = new Size(540, 380);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            var lblHead = new Label
            {
                Location = new Point(18, 16),
                Size = new Size(504, 26),
                Font = UiTheme.FontBold(11F),
                ForeColor = UiTheme.Primary,
                Text = string.Format("🎉 发现新版本：{0}（当前 v{1} → 最新 v{2}）", upd.ReleaseName, upd.CurrentVersion, upd.LatestVersion)
            };
            var lblHint = new Label
            {
                Location = new Point(18, 44),
                Size = new Size(504, 20),
                Font = UiTheme.FontRegular(8.3F),
                ForeColor = UiTheme.Success,
                Text = "✔ 无损热覆盖升级：自动备份并保留全部本机设置、S3/OAuth 密钥、SQLite 台账与已下载组件"
            };

            var txtNotes = new TextBox
            {
                Location = new Point(18, 72),
                Size = new Size(504, 196),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.White,
                Font = UiTheme.FontRegular(9F),
                Text = (upd.ReleaseNotes ?? "").Replace("\n", "\r\n").Replace("\r\r\n", "\r\n")
            };

            _bar = new ProgressBar { Location = new Point(18, 280), Size = new Size(504, 14), Minimum = 0, Maximum = 100 };
            _lblStatus = new Label
            {
                Location = new Point(18, 300),
                Size = new Size(504, 20),
                Font = UiTheme.FontRegular(8.3F),
                ForeColor = UiTheme.TextSub,
                Text = string.Format("通道：{0}  |  大小：{1}", upd.UsedSource,
                    upd.BinZipSize > 0 ? FormatUtil.FormatBytes(upd.BinZipSize) : FormatUtil.FormatBytes(upd.SetupExeSize))
            };

            var lnkPage = new LinkLabel
            {
                Location = new Point(18, 338),
                Size = new Size(140, 22),
                Text = "在 GitHub 查看发行页"
            };
            lnkPage.LinkClicked += (s, e) => { try { Process.Start(new ProcessStartInfo(upd.HtmlUrl) { UseShellExecute = true }); } catch { } };

            _btnSkip = UiTheme.CreateButton("跳过此版本", 180, 330, 102, 34, UiTheme.BtnNeutral, UiTheme.TextSub, false);
            _btnSkip.Click += (s, e) =>
            {
                var st = ToolboxSettings.Load();
                st.SkippedUpdateVersion = _upd.LatestVersion;
                st.Save();
                Close();
            };

            _btnLater = UiTheme.CreateButton("稍后提醒", 290, 330, 92, 34, UiTheme.BtnNeutral, UiTheme.TextMain, false);
            _btnLater.Click += (s, e) => Close();

            _btnUpgrade = UiTheme.CreateButton("🚀 立即无损升级", 390, 330, 132, 34, UiTheme.Primary, Color.White, true);
            _btnUpgrade.Click += OnUpgradeClick;

            Controls.AddRange(new Control[] { lblHead, lblHint, txtNotes, _bar, _lblStatus, lnkPage, _btnSkip, _btnLater, _btnUpgrade });
        }

        void OnUpgradeClick(object sender, EventArgs e)
        {
            _btnUpgrade.Enabled = false;
            _btnSkip.Enabled = false;
            _btnLater.Enabled = false;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    AutoUpdateEngine.DownloadAndApplyUpdate(_upd, _hubCfg, (msg, pct) =>
                    {
                        if (IsDisposed || !IsHandleCreated) return;
                        BeginInvoke((Action)(() =>
                        {
                            _bar.Value = Math.Max(0, Math.Min(100, pct));
                            _lblStatus.ForeColor = UiTheme.Primary;
                            _lblStatus.Text = msg;
                        }));
                    });
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            _bar.Value = 100;
                            _lblStatus.ForeColor = UiTheme.Success;
                            _lblStatus.Text = "正在退出当前窗口并应用新版，数秒后自动重启...";
                            Application.Exit();
                        }));
                    }
                }
                catch (Exception ex)
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke((Action)(() =>
                        {
                            _btnUpgrade.Enabled = true;
                            _btnSkip.Enabled = true;
                            _btnLater.Enabled = true;
                            _lblStatus.ForeColor = UiTheme.Danger;
                            _lblStatus.Text = "❌ 升级失败：" + FormatUtil.Ellipsis(ex.Message, 68);
                            ModernDialog.Show(this, "自动更新失败", ex.Message, ModernDialogType.Error);
                        }));
                    }
                }
            });
        }
    }
}
