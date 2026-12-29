// ProxyLauncherEngine.cs
// 智能代理端口自动嗅探 + 万能代理化启动器（零 DLL 注入，兼容 V2rayN / Throne / Clash）
//   - 三层自动识别：Windows 系统代理注册表 -> 活跃代理进程优先端口探测 -> 常用端口池探测
//   - 注入全套 HTTP_PROXY / HTTPS_PROXY / ALL_PROXY + NO_PROXY 白名单
//   - 自动识别 Electron/Chromium 应用附加 --proxy-server 与 --proxy-bypass-list
//   - 自动识别 OpenCode 并静默同步 opencode service set env
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace ContextToolbox
{
    internal class DetectedProxyInfo
    {
        public bool Found;
        public string Scheme; // "socks5" | "http"
        public string Host;
        public int Port;
        public string Source; // 描述来源，如 "系统代理" / "V2rayN" / "Throne" / "手动指定"

        public string ProxyUrl
        {
            get { return Found ? string.Format("{0}://{1}:{2}", Scheme, Host, Port) : ""; }
        }

        public string DisplayText
        {
            get
            {
                if (!Found) return "未检测到活跃本地代理（请先启动 V2rayN / Throne / Clash）";
                return string.Format("{0} ({1})", Source, ProxyUrl);
            }
        }
    }

    [DataContract]
    internal class ProxyAppShortcut
    {
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "path")] public string Path { get; set; }
        [DataMember(Name = "extra_args", EmitDefaultValue = false)] public string ExtraArgs { get; set; }
        [DataMember(Name = "is_chromium")] public bool IsChromium { get; set; }
        [DataMember(Name = "is_opencode")] public bool IsOpenCode { get; set; }
    }

    [DataContract]
    internal class ProxyHubConfig
    {
        [DataMember(Name = "proxy_mode")] public string ProxyMode { get; set; } // "auto" | "manual"
        [DataMember(Name = "manual_proxy")] public string ManualProxy { get; set; } // e.g. "socks5://127.0.0.1:10808"
        [DataMember(Name = "no_proxy")] public string NoProxy { get; set; }
        [DataMember(Name = "v2rayn_dir")] public string V2rayNDir { get; set; }
        [DataMember(Name = "subprobe_dir")] public string SubProbeDir { get; set; }
        [DataMember(Name = "subprobe_port")] public int SubProbePort { get; set; }
        [DataMember(Name = "subprobe_direct_url", EmitDefaultValue = false)] public string SubProbeDirectUrl { get; set; }
        [DataMember(Name = "manifest_urls")] public List<string> ManifestUrls { get; set; }
        [DataMember(Name = "github_mirrors")] public List<string> GithubMirrors { get; set; }
        [DataMember(Name = "webdav_url")] public string WebDavUrl { get; set; }
        [DataMember(Name = "webdav_user")] public string WebDavUser { get; set; }
        [DataMember(Name = "sync_channel")] public string SyncChannel { get; set; } // "s3" | "webdav" | "local"
        [DataMember(Name = "local_sync_file")] public string LocalSyncFile { get; set; }
        [DataMember(Name = "custom_apps")] public List<ProxyAppShortcut> CustomApps { get; set; }

        public static string ConfigFilePath
        {
            get { return Path.Combine(AppPaths.AppDataDir, "proxy_hub.json"); }
        }

        public void Normalize()
        {
            if (string.IsNullOrEmpty(ProxyMode)) ProxyMode = "auto";
            if (string.IsNullOrEmpty(ManualProxy)) ManualProxy = "socks5://127.0.0.1:10808";
            if (string.IsNullOrEmpty(NoProxy))
                NoProxy = "localhost,127.0.0.1,::1,192.168.0.0/16,10.0.0.0/8";
            if (SubProbePort <= 0 || SubProbePort > 65535) SubProbePort = 18080;
            if (string.IsNullOrEmpty(V2rayNDir))
            {
                if (Directory.Exists(@"D:\v2rayN-windows-64")) V2rayNDir = @"D:\v2rayN-windows-64";
                else if (Directory.Exists(@"C:\v2rayN-windows-64")) V2rayNDir = @"C:\v2rayN-windows-64";
                else V2rayNDir = Path.Combine(AppPaths.ModulesDir, "v2rayn");
            }
            if (string.IsNullOrEmpty(SubProbeDir))
                SubProbeDir = Path.Combine(AppPaths.ModulesDir, "subprobe");
            if (ManifestUrls == null) ManifestUrls = new List<string>();
            if (GithubMirrors == null || GithubMirrors.Count == 0)
            {
                GithubMirrors = new List<string>
                {
                    "https://gh-proxy.com/",
                    "https://hk.gh-proxy.com/",
                    "" // 空字符串代表直连 GitHub 原链
                };
            }
            if (string.IsNullOrEmpty(SyncChannel)) SyncChannel = "s3";
            if (string.IsNullOrEmpty(LocalSyncFile))
            {
                string oneDrive = Environment.GetEnvironmentVariable("OneDrive");
                string baseDir = !string.IsNullOrEmpty(oneDrive) && Directory.Exists(oneDrive)
                    ? oneDrive
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                LocalSyncFile = Path.Combine(baseDir, "v2rayN_sync_backup.enc");
            }
            if (CustomApps == null) CustomApps = new List<ProxyAppShortcut>();
        }

        public static ProxyHubConfig Load()
        {
            var cfg = AtomicFileStore.ReadJsonWithBak<ProxyHubConfig>(ConfigFilePath);
            if (cfg == null) cfg = new ProxyHubConfig();
            cfg.Normalize();
            return cfg;
        }

        public void Save()
        {
            Normalize();
            AtomicFileStore.WriteJson(ConfigFilePath, this);
        }
    }

    internal static class ProxyLauncherEngine
    {
        public static bool IsTcpPortOpen(string host, int port, int timeoutMs)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(host, port, null, null);
                    bool ok = ar.AsyncWaitHandle.WaitOne(timeoutMs, false);
                    if (!ok) return false;
                    client.EndConnect(ar);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public static DetectedProxyInfo ParseProxyString(string raw, string sourceLabel)
        {
            var info = new DetectedProxyInfo { Found = false, Source = sourceLabel ?? "" };
            if (string.IsNullOrEmpty(raw)) return info;
            string s = raw.Trim();

            // 格式如 "http=127.0.0.1:10809;https=127.0.0.1:10809;socks=127.0.0.1:10808"
            if (s.Contains("="))
            {
                string socksPart = null;
                string httpPart = null;
                foreach (string seg in s.Split(';'))
                {
                    int eq = seg.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = seg.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = seg.Substring(eq + 1).Trim();
                    if (k.StartsWith("socks")) socksPart = v;
                    else if (k == "http" || k == "https") { if (httpPart == null) httpPart = v; }
                }
                if (!string.IsNullOrEmpty(socksPart))
                {
                    var p = ParseHostPort(socksPart, "socks5", sourceLabel);
                    if (p.Found) return p;
                }
                if (!string.IsNullOrEmpty(httpPart))
                {
                    var p = ParseHostPort(httpPart, "http", sourceLabel);
                    if (p.Found) return p;
                }
                return info;
            }

            string scheme = "http";
            if (s.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase)) { scheme = "socks5"; s = s.Substring(9); }
            else if (s.StartsWith("socks://", StringComparison.OrdinalIgnoreCase)) { scheme = "socks5"; s = s.Substring(8); }
            else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) { scheme = "http"; s = s.Substring(7); }
            else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { scheme = "http"; s = s.Substring(8); }

            return ParseHostPort(s, scheme, sourceLabel);
        }

        static DetectedProxyInfo ParseHostPort(string hostPort, string scheme, string sourceLabel)
        {
            var info = new DetectedProxyInfo { Found = false, Source = sourceLabel ?? "" };
            if (string.IsNullOrEmpty(hostPort)) return info;
            int slash = hostPort.IndexOf('/');
            if (slash >= 0) hostPort = hostPort.Substring(0, slash);
            int colon = hostPort.LastIndexOf(':');
            if (colon <= 0) return info;
            string host = hostPort.Substring(0, colon).Trim();
            int port;
            if (!int.TryParse(hostPort.Substring(colon + 1).Trim(), out port) || port <= 0 || port > 65535)
                return info;
            info.Found = true;
            info.Scheme = scheme;
            info.Host = host;
            info.Port = port;
            return info;
        }

        public static DetectedProxyInfo DetectActiveProxy(ProxyHubConfig cfg)
        {
            if (cfg == null) cfg = ProxyHubConfig.Load();

            // 手动锁定模式
            if (string.Equals(cfg.ProxyMode, "manual", StringComparison.OrdinalIgnoreCase))
            {
                var manual = ParseProxyString(cfg.ManualProxy, "手动指定");
                if (manual.Found) return manual;
            }

            // 第 1 层：读取 Windows 系统代理注册表并探活
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
                {
                    if (key != null)
                    {
                        object enObj = key.GetValue("ProxyEnable");
                        int enabled = enObj is int ? (int)enObj : 0;
                        string srv = key.GetValue("ProxyServer") as string;
                        if (enabled == 1 && !string.IsNullOrEmpty(srv))
                        {
                            var regProxy = ParseProxyString(srv, "系统代理");
                            if (regProxy.Found && IsTcpPortOpen(regProxy.Host, regProxy.Port, 80))
                            {
                                // V2rayN 系统代理通常是 HTTP 10809，但同机 10808 SOCKS5/Mixed 往往更兼容 Go/Node
                                if (regProxy.Port == 10809 && IsTcpPortOpen("127.0.0.1", 10808, 60))
                                    return new DetectedProxyInfo { Found = true, Scheme = "socks5", Host = "127.0.0.1", Port = 10808, Source = "V2rayN (系统代理联动)" };
                                return regProxy;
                            }
                        }
                    }
                }
            }
            catch { }

            // 第 2 层：按正在运行的代理客户端进程优先探测对应端口
            var runningNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try { runningNames.Add(p.ProcessName); } catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }

            var probes = new List<Tuple<string, string, int, bool>>
            {
                Tuple.Create("V2rayN",   "socks5", 10808, runningNames.Contains("v2rayN")),
                Tuple.Create("V2rayN",   "http",   10809, runningNames.Contains("v2rayN")),
                Tuple.Create("Throne",   "socks5", 2080,  runningNames.Contains("Throne") || runningNames.Contains("nekobox") || runningNames.Contains("nekoray")),
                Tuple.Create("Throne",   "http",   2081,  runningNames.Contains("Throne") || runningNames.Contains("nekobox") || runningNames.Contains("nekoray")),
                Tuple.Create("Clash",    "http",   7890,  runningNames.Contains("clash-verge") || runningNames.Contains("mihomo") || runningNames.Contains("Clash for Windows")),
                Tuple.Create("Clash",    "http",   7897,  runningNames.Contains("clash-verge") || runningNames.Contains("mihomo") || runningNames.Contains("FlClash"))
            };

            // 先测运行中进程匹配的端口
            foreach (var item in probes)
            {
                if (item.Item4 && IsTcpPortOpen("127.0.0.1", item.Item3, 70))
                    return new DetectedProxyInfo { Found = true, Scheme = item.Item2, Host = "127.0.0.1", Port = item.Item3, Source = item.Item1 + " 自动嗅探" };
            }
            // 再兜底扫描常用端口池
            foreach (var item in probes)
            {
                if (!item.Item4 && IsTcpPortOpen("127.0.0.1", item.Item3, 70))
                    return new DetectedProxyInfo { Found = true, Scheme = item.Item2, Host = "127.0.0.1", Port = item.Item3, Source = item.Item1 + " 端口嗅探" };
            }

            return new DetectedProxyInfo { Found = false, Source = "未找到活跃代理" };
        }

        public static string FindAntigravityExe()
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] dirs = new[]
            {
                Path.Combine(localApp, "Programs", "Antigravity IDE"),
                Path.Combine(localApp, "Programs", "Antigravity")
            };
            string[] names = new[] { "Antigravity IDE.exe", "Antigravity.exe" };
            foreach (string d in dirs)
            {
                if (!Directory.Exists(d)) continue;
                foreach (string n in names)
                {
                    string p = Path.Combine(d, n);
                    if (File.Exists(p)) return p;
                }
                foreach (string f in Directory.GetFiles(d, "*.exe"))
                {
                    string b = Path.GetFileName(f).ToLowerInvariant();
                    if (b.Contains("uninstall") || b.Contains("update")) continue;
                    if (b.Contains("antigravity")) return f;
                }
            }
            return "";
        }

        public static string FindOpenCodeExe()
        {
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] candidates = new[]
            {
                Path.Combine(localApp, "Programs", "ai.opencode.desktop", "OpenCode.exe"),
                Path.Combine(appData, "npm", "node_modules", "opencode-ai", "bin", "opencode.exe")
            };
            foreach (string p in candidates)
            {
                if (File.Exists(p)) return p;
            }
            return "";
        }

        public static string FindOpenCodeCli()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string p = Path.Combine(appData, "npm", "node_modules", "opencode-ai", "bin", "opencode.exe");
            return File.Exists(p) ? p : "";
        }

        public static string ResolveShortcutIfNeeded(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return path;
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return path;
                object shell = Activator.CreateInstance(shellType);
                object sc = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { path });
                string target = sc.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, sc, null) as string;
                if (!string.IsNullOrEmpty(target) && File.Exists(target)) return target;
            }
            catch { }
            return path;
        }

        static bool LooksLikeChromiumApp(string exePath)
        {
            string name = Path.GetFileName(exePath).ToLowerInvariant();
            if (name.Contains("antigravity") || name.Contains("code") || name.Contains("cursor")
                || name.Contains("chrome") || name.Contains("edge") || name.Contains("electron")
                || name.Contains("discord") || name.Contains("telegram"))
                return true;
            try
            {
                string dir = Path.GetDirectoryName(exePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    if (File.Exists(Path.Combine(dir, "chrome_100_percent.pak"))
                        || File.Exists(Path.Combine(dir, "resources.pak"))
                        || Directory.Exists(Path.Combine(dir, "resources")))
                        return true;
                }
            }
            catch { }
            return false;
        }

        public static List<ProxyAppShortcut> DiscoverCommonProxyApps()
        {
            var found = new List<ProxyAppShortcut>();
            string agy = FindAntigravityExe();
            if (!string.IsNullOrEmpty(agy))
                found.Add(new ProxyAppShortcut { Name = "Antigravity", Path = agy, IsChromium = true, IsOpenCode = false });
            string oc = FindOpenCodeExe();
            if (!string.IsNullOrEmpty(oc))
                found.Add(new ProxyAppShortcut { Name = "OpenCode", Path = oc, IsChromium = false, IsOpenCode = true });
            return found;
        }

        public static bool LaunchWithProxy(string rawTarget, ProxyHubConfig cfg, out string message, bool? forceChromium = null, bool? forceOpenCode = null, string extraArgs = null)
        {
            message = "";
            if (cfg == null) cfg = ProxyHubConfig.Load();
            string exePath = ResolveShortcutIfNeeded(rawTarget);
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                message = "目标程序不存在：" + (rawTarget ?? "");
                return false;
            }

            var proxy = DetectActiveProxy(cfg);
            if (!proxy.Found)
            {
                message = proxy.DisplayText;
                return false;
            }

            string proxyUrl = proxy.ProxyUrl;
            string noProxy = (cfg.NoProxy ?? "localhost,127.0.0.1,::1").Trim();
            bool isChromium = forceChromium.HasValue ? forceChromium.Value : LooksLikeChromiumApp(exePath);
            bool isOpenCode = forceOpenCode.HasValue ? forceOpenCode.Value : Path.GetFileName(exePath).ToLowerInvariant().Contains("opencode");

            // 若是 OpenCode，异步同步 opencode service env
            if (isOpenCode)
            {
                string cli = FindOpenCodeCli();
                if (!string.IsNullOrEmpty(cli))
                {
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        var kv = new Dictionary<string, string>
                        {
                            { "HTTP_PROXY", proxyUrl },
                            { "HTTPS_PROXY", proxyUrl },
                            { "ALL_PROXY", proxyUrl },
                            { "NO_PROXY", noProxy }
                        };
                        foreach (var pair in kv)
                        {
                            try
                            {
                                var p = Process.Start(new ProcessStartInfo
                                {
                                    FileName = cli,
                                    Arguments = string.Format("service set env {0} \"{1}\"", pair.Key, pair.Value),
                                    UseShellExecute = false,
                                    CreateNoWindow = true
                                });
                                if (p != null) p.WaitForExit(3000);
                            }
                            catch { }
                        }
                    });
                }
            }

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                UseShellExecute = false
            };

            psi.EnvironmentVariables["HTTP_PROXY"] = proxyUrl;
            psi.EnvironmentVariables["HTTPS_PROXY"] = proxyUrl;
            psi.EnvironmentVariables["ALL_PROXY"] = proxyUrl;
            psi.EnvironmentVariables["http_proxy"] = proxyUrl;
            psi.EnvironmentVariables["https_proxy"] = proxyUrl;
            psi.EnvironmentVariables["all_proxy"] = proxyUrl;
            psi.EnvironmentVariables["NO_PROXY"] = noProxy;
            psi.EnvironmentVariables["no_proxy"] = noProxy;

            var argParts = new List<string>();
            if (isChromium)
            {
                var bypassItems = new List<string>();
                foreach (string h in noProxy.Split(','))
                {
                    string t = h.Trim();
                    if (!string.IsNullOrEmpty(t) && !t.Contains("/")) bypassItems.Add(t);
                }
                string bypass = string.Join(";", bypassItems.ToArray());
                argParts.Add(string.Format("--proxy-server=\"{0}\" --proxy-bypass-list=\"{1}\"", proxyUrl, bypass));
            }
            if (!string.IsNullOrWhiteSpace(extraArgs))
                argParts.Add(extraArgs.Trim());
            if (argParts.Count > 0)
                psi.Arguments = string.Join(" ", argParts.ToArray());

            try
            {
                Process.Start(psi);
                message = string.Format("已通过 {0} 代理化启动：\n{1}", proxy.DisplayText, Path.GetFileName(exePath));
                AuditLedgerStore.Record("proxy_launcher", "launch", exePath, proxyUrl, proxy.Scheme, "", "", "ok", proxy.Source);
                return true;
            }
            catch (Exception ex)
            {
                message = "启动失败：" + ex.Message;
                return false;
            }
        }
    }
}
