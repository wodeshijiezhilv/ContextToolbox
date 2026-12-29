// CloudAccountEngine.cs
// 统一云端账号绑定（Cloudflare Auth Broker）、Win32 DPAPI 凭据加密落盘，以及多网盘版本备份读写接口
// 支持：OneDrive / Google Drive / 百度网盘 / Dropbox / WebDAV / S3
// 零第三方依赖：仅使用 .NET Framework 4.x 原生 HttpWebRequest、DataContractJsonSerializer 与 crypt32.dll DPAPI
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
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;

namespace ContextToolbox
{
    internal static class DpapiHelper
    {
        const string Prefix = "dpapi:v1:";
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ContextToolbox.CloudAccounts.v1");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn, string szDataDescr, ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn, StringBuilder ppszDataDescr, ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr hMem);

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            if (plain.StartsWith(Prefix, StringComparison.Ordinal)) return plain;
            try
            {
                byte[] input = Encoding.UTF8.GetBytes(plain);
                byte[] enc = Crypt(input, true);
                if (enc == null) return plain;
                return Prefix + Convert.ToBase64String(enc);
            }
            catch { return plain; }
        }

        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            if (!stored.StartsWith(Prefix, StringComparison.Ordinal)) return stored;
            try
            {
                byte[] raw = Convert.FromBase64String(stored.Substring(Prefix.Length));
                byte[] dec = Crypt(raw, false);
                return dec == null ? "" : Encoding.UTF8.GetString(dec);
            }
            catch { return ""; }
        }

        static byte[] Crypt(byte[] data, bool protect)
        {
            var inBlob = new DATA_BLOB();
            var entBlob = new DATA_BLOB();
            var outBlob = new DATA_BLOB();
            try
            {
                inBlob.cbData = data.Length;
                inBlob.pbData = Marshal.AllocHGlobal(Math.Max(1, data.Length));
                if (data.Length > 0) Marshal.Copy(data, 0, inBlob.pbData, data.Length);

                entBlob.cbData = Entropy.Length;
                entBlob.pbData = Marshal.AllocHGlobal(Entropy.Length);
                Marshal.Copy(Entropy, 0, entBlob.pbData, Entropy.Length);

                const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;
                bool ok = protect
                    ? CryptProtectData(ref inBlob, null, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob)
                    : CryptUnprotectData(ref inBlob, null, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob);
                if (!ok || outBlob.pbData == IntPtr.Zero || outBlob.cbData <= 0) return null;

                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
                if (entBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
    }

    internal class CloudBackupEntry
    {
        public string Name;
        public long Size;
        public string UploadedAt;
        public string FileId;
        public string RemotePath;
    }

    [DataContract]
    internal class CloudOAuthProfile
    {
        [DataMember(Name = "provider")] public string Provider { get; set; }
        [DataMember(Name = "access_token", EmitDefaultValue = false)] public string AccessToken { get; set; }
        [DataMember(Name = "refresh_token", EmitDefaultValue = false)] public string RefreshToken { get; set; }
        [DataMember(Name = "expires_at")] public long ExpiresAt { get; set; }
        [DataMember(Name = "account_label", EmitDefaultValue = false)] public string AccountLabel { get; set; }
        [DataMember(Name = "broker_url", EmitDefaultValue = false)] public string BrokerUrl { get; set; }
        [DataMember(Name = "folder_id", EmitDefaultValue = false)] public string FolderId { get; set; }

        public bool IsBound { get { return !string.IsNullOrEmpty(AccessToken) || !string.IsNullOrEmpty(RefreshToken); } }

        public CloudOAuthProfile Clone() { return (CloudOAuthProfile)MemberwiseClone(); }
    }

    [DataContract]
    internal class CloudAccountsFile
    {
        [DataMember(Name = "auth_broker_url", EmitDefaultValue = false)] public string AuthBrokerUrl { get; set; }
        [DataMember(Name = "webdav_pass", EmitDefaultValue = false)] public string WebDavPassword { get; set; }
        [DataMember(Name = "sync_passphrase", EmitDefaultValue = false)] public string SyncPassphrase { get; set; }
        [DataMember(Name = "accounts", EmitDefaultValue = false)] public List<CloudOAuthProfile> Accounts { get; set; }
    }

    internal static class CloudAccountStore
    {
        public const string DefaultBrokerUrl = "";
        static readonly object SyncLock = new object();

        public static string FilePath
        {
            get
            {
                if (AppPaths.IsPortableMode)
                    return Path.Combine(AppPaths.PortableRoot, "config", "cloud_accounts.json");
                return Path.Combine(AppPaths.AppDataDir, "cloud_accounts.json");
            }
        }

        public static CloudAccountsFile Load()
        {
            lock (SyncLock)
            {
                CloudAccountsFile cfg = null;
                try
                {
                    string path = FilePath;
                    if (File.Exists(path))
                    {
                        byte[] bytes = File.ReadAllBytes(path);
                        int off = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
                        var ser = new DataContractJsonSerializer(typeof(CloudAccountsFile));
                        using (var ms = new MemoryStream(bytes, off, bytes.Length - off))
                            cfg = ser.ReadObject(ms) as CloudAccountsFile;
                    }
                }
                catch { }
                if (cfg == null) cfg = new CloudAccountsFile();
                if (string.IsNullOrEmpty(cfg.AuthBrokerUrl)) cfg.AuthBrokerUrl = DefaultBrokerUrl;
                cfg.WebDavPassword = DpapiHelper.Unprotect(cfg.WebDavPassword);
                cfg.SyncPassphrase = DpapiHelper.Unprotect(cfg.SyncPassphrase);
                if (cfg.Accounts == null) cfg.Accounts = new List<CloudOAuthProfile>();
                foreach (var a in cfg.Accounts)
                {
                    if (a == null) continue;
                    a.AccessToken = DpapiHelper.Unprotect(a.AccessToken);
                    a.RefreshToken = DpapiHelper.Unprotect(a.RefreshToken);
                }
                return cfg;
            }
        }

        public static void Save(CloudAccountsFile cfg)
        {
            if (cfg == null) return;
            lock (SyncLock)
            {
                var disk = new CloudAccountsFile
                {
                    AuthBrokerUrl = string.IsNullOrEmpty(cfg.AuthBrokerUrl) ? DefaultBrokerUrl : cfg.AuthBrokerUrl.Trim().TrimEnd('/'),
                    WebDavPassword = DpapiHelper.Protect(cfg.WebDavPassword),
                    SyncPassphrase = DpapiHelper.Protect(cfg.SyncPassphrase),
                    Accounts = new List<CloudOAuthProfile>()
                };
                if (cfg.Accounts != null)
                {
                    foreach (var a in cfg.Accounts)
                    {
                        if (a == null || string.IsNullOrEmpty(a.Provider)) continue;
                        var c = a.Clone();
                        c.AccessToken = DpapiHelper.Protect(a.AccessToken);
                        c.RefreshToken = DpapiHelper.Protect(a.RefreshToken);
                        disk.Accounts.Add(c);
                    }
                }

                string path = FilePath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var ser = new DataContractJsonSerializer(typeof(CloudAccountsFile));
                byte[] payload;
                using (var ms = new MemoryStream())
                {
                    ser.WriteObject(ms, disk);
                    payload = ms.ToArray();
                }
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, payload);
                if (File.Exists(path)) File.Replace(tmp, path, null, true);
                else File.Move(tmp, path);
            }
        }

        public static CloudOAuthProfile GetProfile(string provider)
        {
            var cfg = Load();
            foreach (var a in cfg.Accounts)
            {
                if (a != null && string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase))
                    return a;
            }
            return null;
        }

        public static void UpsertProfile(CloudOAuthProfile prof)
        {
            if (prof == null || string.IsNullOrEmpty(prof.Provider)) return;
            lock (SyncLock)
            {
                var cfg = Load();
                cfg.Accounts.RemoveAll(a => a != null && string.Equals(a.Provider, prof.Provider, StringComparison.OrdinalIgnoreCase));
                cfg.Accounts.Add(prof.Clone());
                Save(cfg);
            }
        }

        public static void RemoveProfile(string provider)
        {
            lock (SyncLock)
            {
                var cfg = Load();
                cfg.Accounts.RemoveAll(a => a != null && string.Equals(a.Provider, provider, StringComparison.OrdinalIgnoreCase));
                Save(cfg);
            }
        }

        public static void SaveSyncCredentials(string brokerUrl, string webDavPass, string syncPassphrase)
        {
            lock (SyncLock)
            {
                var cfg = Load();
                if (!string.IsNullOrEmpty(brokerUrl)) cfg.AuthBrokerUrl = brokerUrl.Trim().TrimEnd('/');
                if (webDavPass != null) cfg.WebDavPassword = webDavPass;
                if (syncPassphrase != null) cfg.SyncPassphrase = syncPassphrase;
                Save(cfg);
            }
        }
    }

    // ---------------------------------------------------------------- JSON DTOs
    [DataContract]
    internal class BrokerStatusResp
    {
        [DataMember(Name = "status")] public string Status { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "access_token")] public string AccessToken { get; set; }
        [DataMember(Name = "refresh_token")] public string RefreshToken { get; set; }
        [DataMember(Name = "expires_in")] public int ExpiresIn { get; set; }
    }

    [DataContract]
    internal class BrokerRefreshReq
    {
        [DataMember(Name = "netDiskType")] public string NetDiskType { get; set; }
        [DataMember(Name = "refresh_token")] public string RefreshToken { get; set; }
    }

    [DataContract]
    internal class GraphUserResp
    {
        [DataMember(Name = "userPrincipalName")] public string UserPrincipalName { get; set; }
        [DataMember(Name = "mail")] public string Mail { get; set; }
        [DataMember(Name = "displayName")] public string DisplayName { get; set; }
    }

    [DataContract]
    internal class GraphItemListResp
    {
        [DataMember(Name = "value")] public List<GraphItemDto> Value { get; set; }
        [DataMember(Name = "@odata.nextLink")] public string NextLink { get; set; }
    }

    [DataContract]
    internal class GraphItemDto
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
        [DataMember(Name = "lastModifiedDateTime")] public string LastModifiedDateTime { get; set; }
    }

    [DataContract]
    internal class GraphUploadSessionResp
    {
        [DataMember(Name = "uploadUrl")] public string UploadUrl { get; set; }
    }

    [DataContract]
    internal class GoogleUserResp
    {
        [DataMember(Name = "email")] public string Email { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
    }

    [DataContract]
    internal class GDriveFileListResp
    {
        [DataMember(Name = "files")] public List<GDriveFileDto> Files { get; set; }
        [DataMember(Name = "nextPageToken")] public string NextPageToken { get; set; }
    }

    [DataContract]
    internal class GDriveFileDto
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "size")] public string Size { get; set; }
        [DataMember(Name = "modifiedTime")] public string ModifiedTime { get; set; }
    }

    [DataContract]
    internal class BaiduUinfoResp
    {
        [DataMember(Name = "baidu_name")] public string BaiduName { get; set; }
        [DataMember(Name = "netdisk_name")] public string NetdiskName { get; set; }
    }

    [DataContract]
    internal class BaiduListResp
    {
        [DataMember(Name = "errno")] public int Errno { get; set; }
        [DataMember(Name = "list")] public List<BaiduFileDto> List { get; set; }
    }

    [DataContract]
    internal class BaiduFileDto
    {
        [DataMember(Name = "fs_id")] public long FsId { get; set; }
        [DataMember(Name = "server_filename")] public string ServerFilename { get; set; }
        [DataMember(Name = "path")] public string Path { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
        [DataMember(Name = "isdir")] public int IsDir { get; set; }
        [DataMember(Name = "server_mtime")] public long ServerMtime { get; set; }
    }

    [DataContract]
    internal class BaiduPrecreateResp
    {
        [DataMember(Name = "errno")] public int Errno { get; set; }
        [DataMember(Name = "uploadid")] public string UploadId { get; set; }
    }

    [DataContract]
    internal class BaiduCreateResp
    {
        [DataMember(Name = "errno")] public int Errno { get; set; }
        [DataMember(Name = "fs_id")] public long FsId { get; set; }
        [DataMember(Name = "path")] public string Path { get; set; }
    }

    [DataContract]
    internal class BaiduMetasResp
    {
        [DataMember(Name = "errno")] public int Errno { get; set; }
        [DataMember(Name = "list")] public List<BaiduMetaDto> List { get; set; }
    }

    [DataContract]
    internal class BaiduMetaDto
    {
        [DataMember(Name = "dlink")] public string Dlink { get; set; }
    }

    [DataContract]
    internal class DropboxUserResp
    {
        [DataMember(Name = "email")] public string Email { get; set; }
    }

    [DataContract]
    internal class DropboxListResp
    {
        [DataMember(Name = "entries")] public List<DropboxEntryDto> Entries { get; set; }
        [DataMember(Name = "cursor")] public string Cursor { get; set; }
        [DataMember(Name = "has_more")] public bool HasMore { get; set; }
    }

    [DataContract]
    internal class DropboxEntryDto
    {
        [DataMember(Name = ".tag")] public string Tag { get; set; }
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "name")] public string Name { get; set; }
        [DataMember(Name = "path_lower")] public string PathLower { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
        [DataMember(Name = "server_modified")] public string ServerModified { get; set; }
    }

    // ---------------------------------------------------------------- OAuth Broker & Cloud HTTP 客户端
    internal static class CloudAuthClient
    {
        const int MaxResponseBytes = 66 * 1024 * 1024;
        static readonly object RefreshLock = new object();

        public static string GetNetDiskType(string provider)
        {
            switch ((provider ?? "").ToLowerInvariant())
            {
                case "gdrive": return "googledrive";
                case "onedrive": return "onedrive";
                case "dropbox": return "dropbox";
                case "baidu": return "baidu";
                default: return "";
            }
        }

        public static string GetProviderLabel(string provider)
        {
            switch ((provider ?? "").ToLowerInvariant())
            {
                case "onedrive": return "OneDrive";
                case "gdrive": return "Google Drive";
                case "baidu": return "百度网盘";
                case "dropbox": return "Dropbox";
                case "webdav": return "WebDAV";
                case "s3": return "S3 对象存储";
                default: return provider ?? "";
            }
        }

        public static string ResolveBrokerUrl(string raw)
        {
            string u = (raw ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(u)) u = CloudAccountStore.Load().AuthBrokerUrl;
            if (string.IsNullOrEmpty(u)) u = CloudAccountStore.DefaultBrokerUrl;
            if (string.IsNullOrEmpty(u))
                throw new Exception("请先填写 OAuth Auth 中转服务地址（如自建 Cloudflare Auth Broker HTTPS 地址）。");
            if (!u.Contains("://")) u = "https://" + u;
            Uri uri;
            if (!Uri.TryCreate(u, UriKind.Absolute, out uri) || (uri.Scheme != "https" && !IsLoopback(uri.Host)))
                throw new Exception("Auth 中转服务地址必须使用 HTTPS：" + u);
            return uri.ToString().TrimEnd('/');
        }

        static bool IsLoopback(string host)
        {
            string h = (host ?? "").ToLowerInvariant();
            return h == "localhost" || h == "127.0.0.1" || h == "::1" || h.StartsWith("127.");
        }

        public static IWebProxy ResolveHttpProxy(ProxyHubConfig hubCfg, string provider)
        {
            // OneDrive、百度、WebDAV 优先直连免耗代理；Google Drive / Dropbox / Broker 优先关联活跃代理
            bool preferProxy = (provider == "gdrive" || provider == "dropbox" || provider == "broker");
            if (!preferProxy) return WebRequest.DefaultWebProxy;

            try
            {
                var p = ProxyLauncherEngine.DetectActiveProxy(hubCfg ?? ProxyHubConfig.Load());
                if (p.Found)
                {
                    if (string.Equals(p.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                        return new WebProxy(p.Host, p.Port);
                    if (string.Equals(p.Scheme, "socks5", StringComparison.OrdinalIgnoreCase)
                        && ProxyLauncherEngine.IsTcpPortOpen(p.Host, p.Port + 1, 100))
                        return new WebProxy(p.Host, p.Port + 1);
                }
            }
            catch { }
            return WebRequest.DefaultWebProxy;
        }

        public static byte[] HttpSend(
            string url,
            string method,
            byte[] body,
            Dictionary<string, string> headers,
            IWebProxy proxy,
            int timeoutMs,
            out WebHeaderCollection respHeaders)
        {
            string curUrl = url;
            for (int hop = 0; hop < 6; hop++)
            {
                var req = (HttpWebRequest)WebRequest.Create(curUrl);
                req.Method = method ?? "GET";
                req.Timeout = timeoutMs > 0 ? timeoutMs : 30000;
                req.ReadWriteTimeout = req.Timeout;
                req.AllowAutoRedirect = false;
                if (proxy != null) req.Proxy = proxy;
                if (headers != null)
                {
                    foreach (var kv in headers)
                    {
                        if (string.Equals(kv.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)) req.ContentType = kv.Value;
                        else if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase)) req.UserAgent = kv.Value;
                        else if (string.Equals(kv.Key, "Accept", StringComparison.OrdinalIgnoreCase)) req.Accept = kv.Value;
                        else if (string.Equals(kv.Key, "Referer", StringComparison.OrdinalIgnoreCase)) req.Referer = kv.Value;
                        else if (string.Equals(kv.Key, "Expect", StringComparison.OrdinalIgnoreCase)) req.Expect = kv.Value;
                        else if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase)) req.Host = kv.Value;
                        else if (string.Equals(kv.Key, "Connection", StringComparison.OrdinalIgnoreCase))
                        {
                            if (string.Equals(kv.Value, "keep-alive", StringComparison.OrdinalIgnoreCase)) req.KeepAlive = true;
                            else if (string.Equals(kv.Value, "close", StringComparison.OrdinalIgnoreCase)) req.KeepAlive = false;
                        }
                        else if (string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) { }
                        else req.Headers[kv.Key] = kv.Value;
                    }
                }
                if (body != null)
                {
                    req.ContentLength = body.Length;
                    if (body.Length > 0)
                        using (var rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
                }
                else if (method == "POST" || method == "PUT")
                {
                    req.ContentLength = 0;
                }

                HttpWebResponse resp = null;
                try
                {
                    resp = (HttpWebResponse)req.GetResponse();
                    respHeaders = resp.Headers;
                    return ReadStreamCapped(resp.GetResponseStream(), MaxResponseBytes);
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
                        if (string.IsNullOrEmpty(loc)) throw new Exception("HTTP " + code + " 重定向缺少目标");
                        Uri nextUri = new Uri(new Uri(curUrl), loc);
                        Uri oldUri = new Uri(curUrl);
                        if (!string.Equals(oldUri.Host, nextUri.Host, StringComparison.OrdinalIgnoreCase)
                            || (oldUri.Scheme == "https" && nextUri.Scheme == "http"))
                        {
                            // 跨源重定向剥离敏感认证头，防止 Token 泄露
                            if (headers != null)
                            {
                                var cleaned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var kv in headers)
                                    if (!string.Equals(kv.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
                                        cleaned[kv.Key] = kv.Value;
                                headers = cleaned;
                            }
                        }
                        curUrl = nextUri.ToString();
                        continue;
                    }
                    string errBody = "";
                    try
                    {
                        byte[] eb = ReadStreamCapped(errResp.GetResponseStream(), 65536);
                        errBody = Encoding.UTF8.GetString(eb);
                    }
                    catch { }
                    errResp.Dispose();
                    throw new Exception(string.Format("HTTP {0} ({1}): {2}", code, curUrl, FormatUtil.Ellipsis(errBody, 200)));
                }
                finally
                {
                    if (resp != null) resp.Dispose();
                }
            }
            throw new Exception("重定向次数过多：" + url);
        }

        static byte[] ReadStreamCapped(Stream s, int cap)
        {
            if (s == null) return new byte[0];
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[32768];
                int n, total = 0;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    total += n;
                    if (total > cap) throw new Exception("响应体超出安全上限 " + FormatUtil.FormatBytes(cap));
                    ms.Write(buf, 0, n);
                }
                return ms.ToArray();
            }
        }

        public static T JsonDeserialize<T>(byte[] data) where T : class
        {
            if (data == null || data.Length == 0) return null;
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream(data)) return ser.ReadObject(ms) as T;
        }

        public static byte[] JsonSerialize<T>(T obj)
        {
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream()) { ser.WriteObject(ms, obj); return ms.ToArray(); }
        }

        static string RandomUrlToken(int bytesLen)
        {
            byte[] b = new byte[bytesLen];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        public static CloudOAuthProfile LoginWithBroker(
            string provider, string brokerUrlRaw, ProxyHubConfig hubCfg, CancellationToken ct, Action<string> onProgress)
        {
            string diskType = GetNetDiskType(provider);
            if (string.IsNullOrEmpty(diskType)) throw new Exception("不支持 OAuth 登录的服务商：" + provider);

            string baseUrl = ResolveBrokerUrl(brokerUrlRaw);
            string session = RandomUrlToken(24);
            string pollSecret = RandomUrlToken(24);

            string startUrl = string.Format("{0}/api/v1/auth/net-disk?netDiskType={1}&session={2}&poll_secret={3}",
                baseUrl, Uri.EscapeDataString(diskType), Uri.EscapeDataString(session), Uri.EscapeDataString(pollSecret));
            string statusUrl = string.Format("{0}/api/v1/auth/net-disk/status?session={1}&poll_secret={2}",
                baseUrl, Uri.EscapeDataString(session), Uri.EscapeDataString(pollSecret));

            if (onProgress != null) onProgress("正在打开系统浏览器前往授权页面...");
            Process.Start(new ProcessStartInfo(startUrl) { UseShellExecute = true });

            var hdrs = new Dictionary<string, string> { { "Accept", "application/json" }, { "User-Agent", "ContextToolbox/1.0" } };
            var proxy = ResolveHttpProxy(hubCfg, "broker");
            var sw = Stopwatch.StartNew();
            int errs = 0;

            while (sw.Elapsed.TotalSeconds < 180)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(1200);
                ct.ThrowIfCancellationRequested();

                try
                {
                    WebHeaderCollection rh;
                    byte[] raw = HttpSend(statusUrl, "GET", null, hdrs, proxy, 15000, out rh);
                    var st = JsonDeserialize<BrokerStatusResp>(raw);
                    errs = 0;
                    if (st == null || st.Status == "pending") continue;
                    if (st.Status == "error") throw new Exception(string.IsNullOrEmpty(st.Error) ? "授权失败" : st.Error);
                    if (st.Status == "ok")
                    {
                        if (string.IsNullOrEmpty(st.AccessToken)) throw new Exception("Auth 服务返回空 access_token");
                        var prof = new CloudOAuthProfile
                        {
                            Provider = provider.ToLowerInvariant(),
                            AccessToken = st.AccessToken,
                            RefreshToken = st.RefreshToken ?? "",
                            ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (st.ExpiresIn > 0 ? st.ExpiresIn : 3600),
                            BrokerUrl = baseUrl,
                            AccountLabel = FetchAccountLabel(provider, st.AccessToken, hubCfg)
                        };
                        CloudAccountStore.UpsertProfile(prof);
                        return prof;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (ex.Message.Contains("HTTP 400") || ex.Message.Contains("HTTP 403") || ex.Message.Contains("HTTP 404") || ex.Message.Contains("授权"))
                        throw;
                    errs++;
                    if (errs >= 6) throw new Exception("轮询 Auth 服务失败：" + ex.Message);
                }
            }
            throw new Exception("等待浏览器授权超时（180 秒），请重试。");
        }

        static string FetchAccountLabel(string provider, string token, ProxyHubConfig hubCfg)
        {
            try
            {
                WebHeaderCollection rh;
                var proxy = ResolveHttpProxy(hubCfg, provider);
                var hdrs = new Dictionary<string, string> { { "Authorization", "Bearer " + token } };
                if (provider == "onedrive")
                {
                    var u = JsonDeserialize<GraphUserResp>(HttpSend("https://graph.microsoft.com/v1.0/me?$select=userPrincipalName,mail,displayName", "GET", null, hdrs, proxy, 10000, out rh));
                    if (u != null) return u.UserPrincipalName ?? u.Mail ?? u.DisplayName ?? "OneDrive 账号";
                }
                else if (provider == "gdrive")
                {
                    var u = JsonDeserialize<GoogleUserResp>(HttpSend("https://www.googleapis.com/oauth2/v2/userinfo", "GET", null, hdrs, proxy, 10000, out rh));
                    if (u != null) return u.Email ?? u.Name ?? "Google 账号";
                }
                else if (provider == "dropbox")
                {
                    var u = JsonDeserialize<DropboxUserResp>(HttpSend("https://api.dropboxapi.com/2/users/get_current_account", "POST", new byte[0], hdrs, proxy, 10000, out rh));
                    if (u != null && !string.IsNullOrEmpty(u.Email)) return u.Email;
                }
                else if (provider == "baidu")
                {
                    var u = JsonDeserialize<BaiduUinfoResp>(HttpSend("https://pan.baidu.com/rest/2.0/xpan/nas?method=uinfo&access_token=" + Uri.EscapeDataString(token), "GET", null, null, proxy, 10000, out rh));
                    if (u != null) return u.BaiduName ?? u.NetdiskName ?? "百度账号";
                }
            }
            catch { }
            return "已绑定";
        }

        public static string EnsureAccessToken(string provider, ProxyHubConfig hubCfg)
        {
            lock (RefreshLock)
            {
                var prof = CloudAccountStore.GetProfile(provider);
                if (prof == null || !prof.IsBound)
                    throw new Exception("尚未绑定 " + GetProviderLabel(provider) + " 账号，请先点击「登录绑定账号」。");

                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (!string.IsNullOrEmpty(prof.AccessToken) && (prof.ExpiresAt == 0 || now < prof.ExpiresAt - 60))
                    return prof.AccessToken;

                if (string.IsNullOrEmpty(prof.RefreshToken))
                {
                    if (!string.IsNullOrEmpty(prof.AccessToken)) return prof.AccessToken;
                    throw new Exception(GetProviderLabel(provider) + " 登录凭证已过期，请重新登录。");
                }

                string diskType = GetNetDiskType(provider);
                string baseUrl = ResolveBrokerUrl(prof.BrokerUrl);
                var reqBody = JsonSerialize(new BrokerRefreshReq { NetDiskType = diskType, RefreshToken = prof.RefreshToken });
                WebHeaderCollection rh;
                var hdrs = new Dictionary<string, string> { { "Content-Type", "application/json" } };
                byte[] respRaw = HttpSend(baseUrl + "/api/v1/auth/net-disk/refresh", "POST", reqBody, hdrs, ResolveHttpProxy(hubCfg, "broker"), 25000, out rh);
                var res = JsonDeserialize<BrokerStatusResp>(respRaw);
                if (res == null || string.IsNullOrEmpty(res.AccessToken))
                    throw new Exception("刷新 " + GetProviderLabel(provider) + " 令牌失败，请重新登录绑定账号。");

                prof.AccessToken = res.AccessToken;
                if (!string.IsNullOrEmpty(res.RefreshToken)) prof.RefreshToken = res.RefreshToken;
                prof.ExpiresAt = now + (res.ExpiresIn > 0 ? res.ExpiresIn : 3600);
                CloudAccountStore.UpsertProfile(prof);
                return prof.AccessToken;
            }
        }
    }

    // ---------------------------------------------------------------- 多渠道云备份读写器
    internal static class CloudBackupProviders
    {
        public static bool IsBackupFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.StartsWith("ContextToolbox_backup_", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "toolbox_full_sync.enc", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "v2rayn_subprobe_sync.enc", StringComparison.OrdinalIgnoreCase);
        }

        // ---------------- OneDrive (Microsoft Graph AppFolder /ContextToolbox)
        public static List<CloudBackupEntry> OneDriveList(ProxyHubConfig hubCfg)
        {
            string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
            var hdrs = new Dictionary<string, string> { { "Authorization", "Bearer " + tok } };
            var res = new List<CloudBackupEntry>();
            string next = "https://graph.microsoft.com/v1.0/me/drive/special/approot:/ContextToolbox:/children";
            bool first = true;
            while (!string.IsNullOrEmpty(next))
            {
                WebHeaderCollection rh;
                byte[] raw;
                try { raw = CloudAuthClient.HttpSend(next, "GET", null, hdrs, proxy, 30000, out rh); }
                catch (Exception ex) { if (first && ex.Message.Contains("HTTP 404")) return res; throw; }
                first = false;
                var list = CloudAuthClient.JsonDeserialize<GraphItemListResp>(raw);
                if (list != null && list.Value != null)
                {
                    foreach (var it in list.Value)
                    {
                        if (it == null || !IsBackupFileName(it.Name)) continue;
                        res.Add(new CloudBackupEntry { Name = it.Name, Size = it.Size, UploadedAt = it.LastModifiedDateTime ?? "", FileId = it.Id });
                    }
                }
                next = (list != null) ? list.NextLink : null;
            }
            res.Sort((a, b) => string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase));
            return res;
        }

        public static void OneDriveUpload(ProxyHubConfig hubCfg, string fileName, byte[] data)
        {
            string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
            if (data.Length <= 4 * 1024 * 1024)
            {
                string url = "https://graph.microsoft.com/v1.0/me/drive/special/approot:/ContextToolbox/" + Uri.EscapeDataString(fileName) + ":/content";
                WebHeaderCollection rh;
                CloudAuthClient.HttpSend(url, "PUT", data, new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Content-Type", "application/octet-stream" } }, proxy, 120000, out rh);
                return;
            }
            // >4MB 走 Graph Resumable Upload Session
            string sessUrl = "https://graph.microsoft.com/v1.0/me/drive/special/approot:/ContextToolbox/" + Uri.EscapeDataString(fileName) + ":/createUploadSession";
            byte[] sessBody = Encoding.UTF8.GetBytes("{\"item\":{\"@microsoft.graph.conflictBehavior\":\"replace\"}}");
            WebHeaderCollection rh2;
            var sess = CloudAuthClient.JsonDeserialize<GraphUploadSessionResp>(CloudAuthClient.HttpSend(sessUrl, "POST", sessBody,
                new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Content-Type", "application/json" } }, proxy, 30000, out rh2));
            if (sess == null || string.IsNullOrEmpty(sess.UploadUrl)) throw new Exception("无法创建 OneDrive 分块上传会话");

            const int chunk = 4 * 1024 * 1024;
            for (int offset = 0; offset < data.Length; offset += chunk)
            {
                int take = Math.Min(chunk, data.Length - offset);
                byte[] slice = new byte[take];
                Buffer.BlockCopy(data, offset, slice, 0, take);
                var chHdrs = new Dictionary<string, string>
                {
                    { "Content-Range", string.Format("bytes {0}-{1}/{2}", offset, offset + take - 1, data.Length) },
                    { "Content-Type", "application/octet-stream" }
                };
                WebHeaderCollection rh3;
                CloudAuthClient.HttpSend(sess.UploadUrl, "PUT", slice, chHdrs, proxy, 120000, out rh3);
            }
        }

        public static byte[] OneDriveDownload(ProxyHubConfig hubCfg, CloudBackupEntry entry)
        {
            string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
            string url = !string.IsNullOrEmpty(entry.FileId)
                ? ("https://graph.microsoft.com/v1.0/me/drive/items/" + Uri.EscapeDataString(entry.FileId) + "/content")
                : ("https://graph.microsoft.com/v1.0/me/drive/special/approot:/ContextToolbox/" + Uri.EscapeDataString(entry.Name) + ":/content");
            WebHeaderCollection rh;
            return CloudAuthClient.HttpSend(url, "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 120000, out rh);
        }

        public static void OneDriveDelete(ProxyHubConfig hubCfg, CloudBackupEntry entry)
        {
            string tok = CloudAuthClient.EnsureAccessToken("onedrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "onedrive");
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend("https://graph.microsoft.com/v1.0/me/drive/items/" + Uri.EscapeDataString(entry.FileId),
                "DELETE", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 30000, out rh);
        }

        // ---------------- Google Drive (ContextToolbox_Backups)
        static string EnsureGDriveFolder(string token, IWebProxy proxy)
        {
            var prof = CloudAccountStore.GetProfile("gdrive");
            if (prof != null && !string.IsNullOrEmpty(prof.FolderId)) return prof.FolderId;

            var hdrs = new Dictionary<string, string> { { "Authorization", "Bearer " + token } };
            string q = Uri.EscapeDataString("name='ContextToolbox_Backups' and mimeType='application/vnd.google-apps.folder' and trashed=false");
            WebHeaderCollection rh;
            var res = CloudAuthClient.JsonDeserialize<GDriveFileListResp>(CloudAuthClient.HttpSend(
                "https://www.googleapis.com/drive/v3/files?q=" + q + "&fields=files(id,name)", "GET", null, hdrs, proxy, 30000, out rh));
            string fid = (res != null && res.Files != null && res.Files.Count > 0) ? res.Files[0].Id : null;
            if (string.IsNullOrEmpty(fid))
            {
                byte[] meta = Encoding.UTF8.GetBytes("{\"name\":\"ContextToolbox_Backups\",\"mimeType\":\"application/vnd.google-apps.folder\"}");
                var crHdrs = new Dictionary<string, string> { { "Authorization", "Bearer " + token }, { "Content-Type", "application/json" } };
                var created = CloudAuthClient.JsonDeserialize<GDriveFileDto>(CloudAuthClient.HttpSend(
                    "https://www.googleapis.com/drive/v3/files", "POST", meta, crHdrs, proxy, 30000, out rh));
                fid = created != null ? created.Id : "";
            }
            if (string.IsNullOrEmpty(fid)) throw new Exception("无法创建 Google Drive ContextToolbox_Backups 目录");
            if (prof != null) { prof.FolderId = fid; CloudAccountStore.UpsertProfile(prof); }
            return fid;
        }

        public static List<CloudBackupEntry> GDriveList(ProxyHubConfig hubCfg)
        {
            string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
            string fid = EnsureGDriveFolder(tok, proxy);
            var hdrs = new Dictionary<string, string> { { "Authorization", "Bearer " + tok } };
            string q = Uri.EscapeDataString("'" + fid + "' in parents and trashed=false");
            var res = new List<CloudBackupEntry>();
            string page = null;
            do
            {
                string url = "https://www.googleapis.com/drive/v3/files?q=" + q + "&fields=files(id,name,size,modifiedTime),nextPageToken"
                    + (string.IsNullOrEmpty(page) ? "" : ("&pageToken=" + Uri.EscapeDataString(page)));
                WebHeaderCollection rh;
                var list = CloudAuthClient.JsonDeserialize<GDriveFileListResp>(CloudAuthClient.HttpSend(url, "GET", null, hdrs, proxy, 30000, out rh));
                if (list != null && list.Files != null)
                {
                    foreach (var f in list.Files)
                    {
                        if (f == null || !IsBackupFileName(f.Name)) continue;
                        long sz; long.TryParse(f.Size ?? "0", out sz);
                        res.Add(new CloudBackupEntry { Name = f.Name, Size = sz, UploadedAt = f.ModifiedTime ?? "", FileId = f.Id });
                    }
                }
                page = list != null ? list.NextPageToken : null;
            } while (!string.IsNullOrEmpty(page));
            res.Sort((a, b) => string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase));
            return res;
        }

        public static void GDriveUpload(ProxyHubConfig hubCfg, string fileName, byte[] data)
        {
            string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
            string fid = EnsureGDriveFolder(tok, proxy);
            string metaJson = string.Format("{{\"name\":\"{0}\",\"parents\":[\"{1}\"]}}",
                fileName.Replace("\"", "\\\""), fid);
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend(
                "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=id,name,size,modifiedTime",
                "POST", Encoding.UTF8.GetBytes(metaJson),
                new Dictionary<string, string> {
                    { "Authorization", "Bearer " + tok },
                    { "Content-Type", "application/json; charset=UTF-8" },
                    { "X-Upload-Content-Type", "application/octet-stream" },
                    { "X-Upload-Content-Length", data.Length.ToString() }
                }, proxy, 30000, out rh);
            string uploadUrl = rh != null ? rh["Location"] : null;
            if (string.IsNullOrEmpty(uploadUrl)) throw new Exception("Google Drive 未返回上传会话 Location");
            WebHeaderCollection rh2;
            CloudAuthClient.HttpSend(uploadUrl, "PUT", data,
                new Dictionary<string, string> { { "Content-Type", "application/octet-stream" } }, proxy, 120000, out rh2);
        }

        public static byte[] GDriveDownload(ProxyHubConfig hubCfg, CloudBackupEntry entry)
        {
            string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
            WebHeaderCollection rh;
            return CloudAuthClient.HttpSend(
                "https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(entry.FileId) + "?alt=media",
                "GET", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 120000, out rh);
        }

        public static void GDriveDelete(ProxyHubConfig hubCfg, CloudBackupEntry entry)
        {
            string tok = CloudAuthClient.EnsureAccessToken("gdrive", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "gdrive");
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend("https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(entry.FileId),
                "DELETE", null, new Dictionary<string, string> { { "Authorization", "Bearer " + tok } }, proxy, 30000, out rh);
        }

        // ---------------- 百度网盘 (xpan: /apps/SnapLens/ContextToolbox)
        const string BaiduDir = "/apps/SnapLens/ContextToolbox";

        public static List<CloudBackupEntry> BaiduList(ProxyHubConfig hubCfg)
        {
            string tok = CloudAuthClient.EnsureAccessToken("baidu", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "baidu");
            string url = string.Format("https://pan.baidu.com/rest/2.0/xpan/file?method=list&access_token={0}&dir={1}&order=time&desc=1",
                Uri.EscapeDataString(tok), Uri.EscapeDataString(BaiduDir));
            WebHeaderCollection rh;
            var j = CloudAuthClient.JsonDeserialize<BaiduListResp>(
                CloudAuthClient.HttpSend(url, "GET", null, new Dictionary<string, string> { { "User-Agent", "pan.baidu.com" } }, proxy, 30000, out rh));
            var res = new List<CloudBackupEntry>();
            if (j == null || j.Errno == -9) return res;
            if (j.Errno != 0) throw new Exception("百度网盘返回错误码 errno=" + j.Errno);
            if (j.List != null)
            {
                foreach (var it in j.List)
                {
                    if (it == null || it.IsDir != 0 || !IsBackupFileName(it.ServerFilename)) continue;
                    string ts = it.ServerMtime > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(it.ServerMtime).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                        : "";
                    res.Add(new CloudBackupEntry { Name = it.ServerFilename, Size = it.Size, UploadedAt = ts, FileId = it.FsId.ToString(), RemotePath = it.Path });
                }
            }
            return res;
        }

        public static void BaiduUpload(ProxyHubConfig hubCfg, string fileName, byte[] data)
        {
            string tok = CloudAuthClient.EnsureAccessToken("baidu", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "baidu");
            const int blockSz = 4 * 1024 * 1024;
            var md5s = new List<string>();
            var slices = new List<byte[]>();
            if (data.Length == 0) { slices.Add(new byte[0]); md5s.Add("d41d8cd98f00b204e9800998ecf8427e"); }
            else
            {
                using (var md5 = MD5.Create())
                {
                    for (int off = 0; off < data.Length; off += blockSz)
                    {
                        int take = Math.Min(blockSz, data.Length - off);
                        byte[] s = new byte[take];
                        Buffer.BlockCopy(data, off, s, 0, take);
                        slices.Add(s);
                        md5s.Add("\"" + BitConverter.ToString(md5.ComputeHash(s)).Replace("-", "").ToLowerInvariant() + "\"");
                    }
                }
            }
            string blockJson = "[" + string.Join(",", md5s.ToArray()) + "]";
            string remotePath = BaiduDir + "/" + fileName;

            WebHeaderCollection rh;
            string preBody = string.Format("path={0}&size={1}&isdir=0&autoinit=1&block_list={2}",
                Uri.EscapeDataString(remotePath), data.Length, Uri.EscapeDataString(blockJson));
            var pre = CloudAuthClient.JsonDeserialize<BaiduPrecreateResp>(CloudAuthClient.HttpSend(
                "https://pan.baidu.com/rest/2.0/xpan/file?method=precreate&access_token=" + Uri.EscapeDataString(tok),
                "POST", Encoding.UTF8.GetBytes(preBody),
                new Dictionary<string, string> { { "Content-Type", "application/x-www-form-urlencoded" }, { "User-Agent", "pan.baidu.com" } },
                proxy, 30000, out rh));
            if (pre == null || pre.Errno != 0) throw new Exception("百度网盘 precreate 失败：" + (pre != null ? pre.Errno.ToString() : "null"));

            for (int seq = 0; seq < slices.Count; seq++)
            {
                string boundary = "----CtbBaidu" + Guid.NewGuid().ToString("N").Substring(0, 10);
                byte[] head = Encoding.UTF8.GetBytes(string.Format("--{0}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{1}\"\r\nContent-Type: application/octet-stream\r\n\r\n", boundary, fileName));
                byte[] tail = Encoding.UTF8.GetBytes("\r\n--" + boundary + "--\r\n");
                byte[] mp = new byte[head.Length + slices[seq].Length + tail.Length];
                Buffer.BlockCopy(head, 0, mp, 0, head.Length);
                Buffer.BlockCopy(slices[seq], 0, mp, head.Length, slices[seq].Length);
                Buffer.BlockCopy(tail, 0, mp, head.Length + slices[seq].Length, tail.Length);

                string upUrl = string.Format("https://d.pcs.baidu.com/rest/2.0/pcs/superfile2?method=upload&access_token={0}&type=tmpfile&path={1}&uploadid={2}&partseq={3}",
                    Uri.EscapeDataString(tok), Uri.EscapeDataString(remotePath), Uri.EscapeDataString(pre.UploadId ?? ""), seq);
                CloudAuthClient.HttpSend(upUrl, "POST", mp,
                    new Dictionary<string, string> { { "Content-Type", "multipart/form-data; boundary=" + boundary }, { "User-Agent", "pan.baidu.com" } },
                    proxy, 120000, out rh);
            }

            string crBody = string.Format("path={0}&size={1}&isdir=0&uploadid={2}&block_list={3}&rtype=3",
                Uri.EscapeDataString(remotePath), data.Length, Uri.EscapeDataString(pre.UploadId ?? ""), Uri.EscapeDataString(blockJson));
            var cr = CloudAuthClient.JsonDeserialize<BaiduCreateResp>(CloudAuthClient.HttpSend(
                "https://pan.baidu.com/rest/2.0/xpan/file?method=create&access_token=" + Uri.EscapeDataString(tok),
                "POST", Encoding.UTF8.GetBytes(crBody),
                new Dictionary<string, string> { { "Content-Type", "application/x-www-form-urlencoded" }, { "User-Agent", "pan.baidu.com" } },
                proxy, 30000, out rh));
            if (cr == null || cr.Errno != 0) throw new Exception("百度网盘 create 失败：" + (cr != null ? cr.Errno.ToString() : "null"));
        }

        public static byte[] BaiduDownload(ProxyHubConfig hubCfg, CloudBackupEntry entry)
        {
            string tok = CloudAuthClient.EnsureAccessToken("baidu", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "baidu");
            string metaUrl = string.Format("https://pan.baidu.com/rest/2.0/xpan/multimedia?method=filemetas&access_token={0}&fsids=[{1}]&dlink=1",
                Uri.EscapeDataString(tok), entry.FileId);
            WebHeaderCollection rh;
            var meta = CloudAuthClient.JsonDeserialize<BaiduMetasResp>(CloudAuthClient.HttpSend(metaUrl, "GET", null,
                new Dictionary<string, string> { { "User-Agent", "pan.baidu.com" } }, proxy, 30000, out rh));
            string dlink = (meta != null && meta.List != null && meta.List.Count > 0) ? meta.List[0].Dlink : null;
            if (string.IsNullOrEmpty(dlink)) throw new Exception("无法获取百度网盘下载直链");
            Uri u = new Uri(dlink);
            if (u.Scheme != "https" || (!u.Host.EndsWith(".baidu.com", StringComparison.OrdinalIgnoreCase) && !u.Host.EndsWith(".baidupcs.com", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("百度网盘下载链接域名校验失败");
            string dlUrl = dlink + (dlink.Contains("?") ? "&" : "?") + "access_token=" + Uri.EscapeDataString(tok);
            return CloudAuthClient.HttpSend(dlUrl, "GET", null, new Dictionary<string, string> { { "User-Agent", "pan.baidu.com" } }, proxy, 120000, out rh);
        }

        public static void BaiduDelete(ProxyHubConfig hubCfg, CloudBackupEntry entry)
        {
            string tok = CloudAuthClient.EnsureAccessToken("baidu", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "baidu");
            string target = !string.IsNullOrEmpty(entry.RemotePath) ? entry.RemotePath : (BaiduDir + "/" + entry.Name);
            string body = "async=0&filelist=" + Uri.EscapeDataString("[\"" + target.Replace("\"", "\\\"") + "\"]");
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend("https://pan.baidu.com/rest/2.0/xpan/file?method=filemanager&access_token=" + Uri.EscapeDataString(tok) + "&opera=delete",
                "POST", Encoding.UTF8.GetBytes(body),
                new Dictionary<string, string> { { "Content-Type", "application/x-www-form-urlencoded" }, { "User-Agent", "pan.baidu.com" } },
                proxy, 30000, out rh);
        }

        // ---------------- Dropbox (/ContextToolbox)
        public static List<CloudBackupEntry> DropboxList(ProxyHubConfig hubCfg)
        {
            string tok = CloudAuthClient.EnsureAccessToken("dropbox", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "dropbox");
            var hdrs = new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Content-Type", "application/json" } };
            var res = new List<CloudBackupEntry>();
            string cursor = null;
            bool first = true;
            while (true)
            {
                WebHeaderCollection rh;
                byte[] raw;
                try
                {
                    raw = first
                        ? CloudAuthClient.HttpSend("https://api.dropboxapi.com/2/files/list_folder", "POST", Encoding.UTF8.GetBytes("{\"path\":\"/ContextToolbox\"}"), hdrs, proxy, 30000, out rh)
                        : CloudAuthClient.HttpSend("https://api.dropboxapi.com/2/files/list_folder/continue", "POST", Encoding.UTF8.GetBytes("{\"cursor\":\"" + cursor + "\"}"), hdrs, proxy, 30000, out rh);
                }
                catch (Exception ex) { if (first && ex.Message.Contains("not_found")) return res; throw; }
                first = false;
                var list = CloudAuthClient.JsonDeserialize<DropboxListResp>(raw);
                if (list != null && list.Entries != null)
                {
                    foreach (var it in list.Entries)
                    {
                        if (it == null || it.Tag != "file" || !IsBackupFileName(it.Name)) continue;
                        res.Add(new CloudBackupEntry { Name = it.Name, Size = it.Size, UploadedAt = it.ServerModified ?? "", FileId = it.Id, RemotePath = it.PathLower });
                    }
                }
                if (list == null || !list.HasMore || string.IsNullOrEmpty(list.Cursor)) break;
                cursor = list.Cursor;
            }
            res.Sort((a, b) => string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase));
            return res;
        }

        public static void DropboxUpload(ProxyHubConfig hubCfg, string fileName, byte[] data)
        {
            string tok = CloudAuthClient.EnsureAccessToken("dropbox", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "dropbox");
            string arg = string.Format("{{\"path\":\"/ContextToolbox/{0}\",\"mode\":\"overwrite\",\"autorename\":false}}", fileName.Replace("\"", "\\\""));
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend("https://content.dropboxapi.com/2/files/upload", "POST", data,
                new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Dropbox-API-Arg", arg }, { "Content-Type", "application/octet-stream" } },
                proxy, 120000, out rh);
        }

        public static byte[] DropboxDownload(ProxyHubConfig hubCfg, CloudBackupEntry entry)
        {
            string tok = CloudAuthClient.EnsureAccessToken("dropbox", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "dropbox");
            string path = !string.IsNullOrEmpty(entry.RemotePath) ? entry.RemotePath : ("/ContextToolbox/" + entry.Name);
            string arg = string.Format("{{\"path\":\"{0}\"}}", path.Replace("\"", "\\\""));
            WebHeaderCollection rh;
            return CloudAuthClient.HttpSend("https://content.dropboxapi.com/2/files/download", "POST", new byte[0],
                new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Dropbox-API-Arg", arg } }, proxy, 120000, out rh);
        }

        public static void DropboxDelete(ProxyHubConfig hubCfg, CloudBackupEntry entry)
        {
            string tok = CloudAuthClient.EnsureAccessToken("dropbox", hubCfg);
            var proxy = CloudAuthClient.ResolveHttpProxy(hubCfg, "dropbox");
            string path = !string.IsNullOrEmpty(entry.RemotePath) ? entry.RemotePath : ("/ContextToolbox/" + entry.Name);
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend("https://api.dropboxapi.com/2/files/delete_v2", "POST",
                Encoding.UTF8.GetBytes(string.Format("{{\"path\":\"{0}\"}}", path.Replace("\"", "\\\""))),
                new Dictionary<string, string> { { "Authorization", "Bearer " + tok }, { "Content-Type", "application/json" } }, proxy, 30000, out rh);
        }

        // ---------------- WebDAV (目录 URL 下管理多版本或兼容单文件 URL)
        static string NormalizeWebDavDir(string url)
        {
            string u = (url ?? "").Trim();
            if (u.EndsWith(".enc", StringComparison.OrdinalIgnoreCase))
            {
                int idx = u.LastIndexOf('/');
                if (idx > 8) return u.Substring(0, idx + 1);
            }
            return u.EndsWith("/") ? u : (u + "/");
        }

        static Dictionary<string, string> WebDavHeaders(string user, string pass)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(user))
                d["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + (pass ?? "")));
            return d;
        }

        public static List<CloudBackupEntry> WebDavList(string rawUrl, string user, string pass)
        {
            if (string.IsNullOrEmpty(rawUrl)) throw new Exception("请填写 WebDAV 目录或文件地址");
            string dirUrl = NormalizeWebDavDir(rawUrl);
            var hdrs = WebDavHeaders(user, pass);
            hdrs["Depth"] = "1";
            hdrs["Content-Type"] = "application/xml; charset=utf-8";
            byte[] body = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>");
            WebHeaderCollection rh;
            byte[] resp = CloudAuthClient.HttpSend(dirUrl, "PROPFIND", body, hdrs, null, 25000, out rh);

            var res = new List<CloudBackupEntry>();
            var doc = new XmlDocument();
            doc.LoadXml(Encoding.UTF8.GetString(resp));
            string dirPath = new Uri(dirUrl).AbsolutePath.TrimEnd('/');
            foreach (XmlNode node in doc.GetElementsByTagName("response", "*"))
            {
                string href = "";
                string lenStr = "0";
                string mod = "";
                foreach (XmlNode ch in node.ChildNodes)
                {
                    if (ch.LocalName == "href") href = ch.InnerText ?? "";
                    else if (ch.LocalName == "propstat")
                    {
                        foreach (XmlNode p in ch.ChildNodes)
                        {
                            if (p.LocalName != "prop") continue;
                            foreach (XmlNode pv in p.ChildNodes)
                            {
                                if (pv.LocalName == "getcontentlength") lenStr = pv.InnerText ?? "0";
                                else if (pv.LocalName == "getlastmodified") mod = pv.InnerText ?? "";
                            }
                        }
                    }
                }
                string decodedHref = Uri.UnescapeDataString(href.TrimEnd('/'));
                if (string.Equals(decodedHref, Uri.UnescapeDataString(dirPath), StringComparison.OrdinalIgnoreCase)) continue;
                string name = decodedHref.Contains("/") ? decodedHref.Substring(decodedHref.LastIndexOf('/') + 1) : decodedHref;
                if (!IsBackupFileName(name)) continue;
                long sz; long.TryParse(lenStr, out sz);
                res.Add(new CloudBackupEntry { Name = name, Size = sz, UploadedAt = mod, RemotePath = dirUrl + Uri.EscapeDataString(name) });
            }
            res.Sort((a, b) => string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase));
            return res;
        }

        public static void WebDavUpload(string rawUrl, string user, string pass, string fileName, byte[] data)
        {
            string targetUrl = NormalizeWebDavDir(rawUrl) + Uri.EscapeDataString(fileName);
            var hdrs = WebDavHeaders(user, pass);
            hdrs["Content-Type"] = "application/octet-stream";
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend(targetUrl, "PUT", data, hdrs, null, 60000, out rh);
        }

        public static byte[] WebDavDownload(string rawUrl, string user, string pass, CloudBackupEntry entry)
        {
            string url = !string.IsNullOrEmpty(entry.RemotePath) ? entry.RemotePath : (NormalizeWebDavDir(rawUrl) + Uri.EscapeDataString(entry.Name));
            WebHeaderCollection rh;
            return CloudAuthClient.HttpSend(url, "GET", null, WebDavHeaders(user, pass), null, 60000, out rh);
        }

        public static void WebDavDelete(string rawUrl, string user, string pass, CloudBackupEntry entry)
        {
            string url = !string.IsNullOrEmpty(entry.RemotePath) ? entry.RemotePath : (NormalizeWebDavDir(rawUrl) + Uri.EscapeDataString(entry.Name));
            WebHeaderCollection rh;
            CloudAuthClient.HttpSend(url, "DELETE", null, WebDavHeaders(user, pass), null, 30000, out rh);
        }
    }
}
