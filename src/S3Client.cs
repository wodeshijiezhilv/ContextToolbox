// S3Client.cs
// Altare U3 (S3 兼容) SigV4 传输引擎
// 特性：
//   - 修复分片上传 Content-Type 缺失，确保 >8MB 视频手机浏览器直接在线播放
//   - 附带 x-amz-meta-orig-name 元数据，跨电脑管理面板也能还原原始文件名
//   - 64KB 流式分块写入 + AllowWriteStreamBuffering=false，实现真正字节级平滑进度与即时取消/暂停
//   - 指数退避重试（覆盖网络抖动 / 429 限流 / 5xx）
//   - 支持 ListObjectsV2 全量分页、HEAD 元数据查询、ListMultipartUploads 与残片清理
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml;

namespace ContextToolbox
{
    internal class S3Response
    {
        public int StatusCode;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];

        public string BodyText
        {
            get { return Body != null && Body.Length > 0 ? Encoding.UTF8.GetString(Body) : ""; }
        }
    }

    internal class S3Client
    {
        public const long MultipartThreshold = 8L * 1024 * 1024; // >8MB 分片
        public const int PartSize = 8 * 1024 * 1024;             // 8MB/片
        public const int ParallelParts = 4;                      // 4 线程并行
        public const int StreamSliceSize = 64 * 1024;            // 64KB 字节级进度上报粒度
        public const int MaxRetries = 4;

        // Altare 前面有 Cloudflare，会拦截默认 UA，需使用常规 UA
        const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) altare-video-share/2.0";

        readonly AppConfig _cfg;

        public S3Client(AppConfig cfg)
        {
            _cfg = cfg.Clone();
            _cfg.Normalize();
        }

        // ---------------------------------------------------------------- SigV4 辅助

        static string AwsUrlEncode(string value, bool encodeSlash)
        {
            if (string.IsNullOrEmpty(value)) return "";
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
            {
                bool unreserved = (b >= 'A' && b <= 'Z')
                    || (b >= 'a' && b <= 'z')
                    || (b >= '0' && b <= '9')
                    || b == '-' || b == '_' || b == '.' || b == '~';
                if (unreserved || (!encodeSlash && b == '/'))
                    sb.Append((char)b);
                else
                    sb.AppendFormat("%{0:X2}", b);
            }
            return sb.ToString();
        }

        static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
                return ToHexLower(sha.ComputeHash(data ?? new byte[0]));
        }

        static string Sha256Hex(string text)
        {
            return Sha256Hex(Encoding.UTF8.GetBytes(text ?? ""));
        }

        static byte[] HmacSha256(byte[] key, string msg)
        {
            using (var h = new HMACSHA256(key))
                return h.ComputeHash(Encoding.UTF8.GetBytes(msg));
        }

        static string ToHexLower(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        static byte[] GetSigningKey(string secretKey, string dateStamp, string region)
        {
            byte[] kDate = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
            byte[] kRegion = HmacSha256(kDate, region);
            byte[] kService = HmacSha256(kRegion, "s3");
            return HmacSha256(kService, "aws4_request");
        }

        static string BuildCanonicalQuery(IDictionary<string, string> query)
        {
            if (query == null || query.Count == 0) return "";
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var kv in query)
                pairs.Add(new KeyValuePair<string, string>(AwsUrlEncode(kv.Key, true), AwsUrlEncode(kv.Value ?? "", true)));
            pairs.Sort((a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Key, b.Key);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Value, b.Value);
            });
            var sb = new StringBuilder();
            for (int i = 0; i < pairs.Count; i++)
            {
                if (i > 0) sb.Append('&');
                sb.Append(pairs[i].Key).Append('=').Append(pairs[i].Value);
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------- 核心签名请求

        void BuildRequestTarget(string key, out string host, out string canonicalUri, out string baseUrl)
        {
            string endpoint = _cfg.Endpoint.TrimEnd('/');
            var epUri = new Uri(endpoint);
            string cleanKey = string.IsNullOrEmpty(key) ? "" : key.TrimStart('/');

            if (_cfg.CloudPathStyle)
            {
                host = epUri.IsDefaultPort ? epUri.Host : (epUri.Host + ":" + epUri.Port);
                string rawPath = "/" + _cfg.Bucket + (string.IsNullOrEmpty(cleanKey) ? "" : ("/" + cleanKey));
                canonicalUri = AwsUrlEncode(rawPath, false);
                baseUrl = endpoint + canonicalUri;
            }
            else
            {
                string targetHost = epUri.Host.StartsWith(_cfg.Bucket + ".", StringComparison.OrdinalIgnoreCase)
                    ? epUri.Host
                    : (_cfg.Bucket + "." + epUri.Host);
                host = epUri.IsDefaultPort ? targetHost : (targetHost + ":" + epUri.Port);
                string rawPath = "/" + cleanKey;
                canonicalUri = AwsUrlEncode(rawPath, false);
                baseUrl = epUri.Scheme + "://" + host + canonicalUri;
            }
        }

        public S3Response SignedRequest(
            string method,
            string key,
            IDictionary<string, string> query,
            byte[] payload,
            string contentType,
            IDictionary<string, string> extraHeaders,
            ManualResetEventSlim pauseGate,
            CancellationToken cancelToken,
            Action<long> onBytesSent)
        {
            cancelToken.ThrowIfCancellationRequested();
            if (pauseGate != null) pauseGate.Wait(cancelToken);

            string host, canonicalUri, baseUrl;
            BuildRequestTarget(key, out host, out canonicalUri, out baseUrl);
            string canonicalQuery = BuildCanonicalQuery(query);

            DateTime now = DateTime.UtcNow;
            string amzDate = now.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
            string dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            byte[] bodyBytes = payload ?? new byte[0];
            string payloadHash = Sha256Hex(bodyBytes);

            var signHeaders = new SortedDictionary<string, string>(StringComparer.Ordinal);
            signHeaders["host"] = host;
            signHeaders["x-amz-content-sha256"] = payloadHash;
            signHeaders["x-amz-date"] = amzDate;
            if (!string.IsNullOrEmpty(contentType))
                signHeaders["content-type"] = contentType;
            if (extraHeaders != null)
            {
                foreach (var kv in extraHeaders)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                        signHeaders[kv.Key.ToLowerInvariant()] = kv.Value.Trim();
                }
            }

            var sbCanonHeaders = new StringBuilder();
            var signedHeaderNames = new List<string>();
            foreach (var kv in signHeaders)
            {
                sbCanonHeaders.Append(kv.Key).Append(':').Append(kv.Value).Append('\n');
                signedHeaderNames.Add(kv.Key);
            }
            string signedHeaders = string.Join(";", signedHeaderNames.ToArray());

            string canonicalRequest = string.Join("\n", new[]
            {
                method,
                canonicalUri,
                canonicalQuery,
                sbCanonHeaders.ToString(),
                signedHeaders,
                payloadHash
            });

            string scope = string.Format("{0}/{1}/s3/aws4_request", dateStamp, _cfg.Region);
            string stringToSign = string.Join("\n", new[]
            {
                "AWS4-HMAC-SHA256",
                amzDate,
                scope,
                Sha256Hex(canonicalRequest)
            });

            byte[] signingKey = GetSigningKey(_cfg.SecretKey, dateStamp, _cfg.Region);
            string signature = ToHexLower(HmacSha256(signingKey, stringToSign));

            string url = baseUrl + (string.IsNullOrEmpty(canonicalQuery) ? "" : ("?" + canonicalQuery));
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.UserAgent = UserAgent;
            req.Timeout = 120000;
            req.ReadWriteTimeout = 120000;
            req.KeepAlive = true;
            req.AutomaticDecompression = DecompressionMethods.None;
            req.ServicePoint.UseNagleAlgorithm = false;
            req.ServicePoint.Expect100Continue = false;
            if (_cfg.BypassSystemProxy)
                req.Proxy = null;

            if (!string.IsNullOrEmpty(contentType))
                req.ContentType = contentType;

            foreach (var kv in signHeaders)
            {
                if (kv.Key == "host" || kv.Key == "content-type") continue;
                req.Headers[kv.Key] = kv.Value;
            }

            req.Headers["Authorization"] = string.Format(
                "AWS4-HMAC-SHA256 Credential={0}/{1}, SignedHeaders={2}, Signature={3}",
                _cfg.AccessKey, scope, signedHeaders, signature);

            using (cancelToken.Register(() => { try { req.Abort(); } catch { } }))
            {
                if (method == "PUT" || method == "POST")
                {
                    req.AllowWriteStreamBuffering = false;
                    req.ContentLength = bodyBytes.Length;
                    if (bodyBytes.Length > 0)
                    {
                        using (Stream rs = req.GetRequestStream())
                        {
                            int off = 0;
                            while (off < bodyBytes.Length)
                            {
                                cancelToken.ThrowIfCancellationRequested();
                                if (pauseGate != null) pauseGate.Wait(cancelToken);
                                int len = Math.Min(StreamSliceSize, bodyBytes.Length - off);
                                rs.Write(bodyBytes, off, len);
                                off += len;
                                if (onBytesSent != null) onBytesSent(len);
                            }
                            rs.Flush();
                        }
                    }
                    else
                    {
                        // 空 body POST（如 ?uploads=）也需显式发送 Content-Length: 0
                        req.ContentLength = 0;
                    }
                }

                try
                {
                    using (var resp = (HttpWebResponse)req.GetResponse())
                        return ReadHttpResponse(resp);
                }
                catch (WebException ex)
                {
                    if (cancelToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancelToken);
                    var errResp = ex.Response as HttpWebResponse;
                    if (errResp != null)
                    {
                        using (errResp)
                            return ReadHttpResponse(errResp);
                    }
                    throw;
                }
            }
        }

        static S3Response ReadHttpResponse(HttpWebResponse resp)
        {
            var r = new S3Response { StatusCode = (int)resp.StatusCode };
            foreach (string hKey in resp.Headers.AllKeys)
            {
                if (!string.IsNullOrEmpty(hKey))
                    r.Headers[hKey] = resp.Headers[hKey];
            }
            using (Stream s = resp.GetResponseStream())
            {
                if (s != null)
                {
                    using (var ms = new MemoryStream())
                    {
                        byte[] buf = new byte[16384];
                        int n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                        r.Body = ms.ToArray();
                    }
                }
            }
            return r;
        }

        public S3Response RequestWithRetry(
            string method,
            string key,
            IDictionary<string, string> query,
            byte[] payload,
            string contentType,
            IDictionary<string, string> extraHeaders,
            ManualResetEventSlim pauseGate,
            CancellationToken cancelToken,
            Action<long> onBytesSent,
            Action<string> onLog)
        {
            Exception lastErr = null;
            for (int attempt = 1; attempt <= MaxRetries; attempt++)
            {
                cancelToken.ThrowIfCancellationRequested();
                long sentThisAttempt = 0;
                Action<long> wrappedProgress = null;
                if (onBytesSent != null)
                {
                    wrappedProgress = n =>
                    {
                        sentThisAttempt += n;
                        onBytesSent(n);
                    };
                }

                try
                {
                    var resp = SignedRequest(method, key, query, payload, contentType, extraHeaders, pauseGate, cancelToken, wrappedProgress);
                    if (resp.StatusCode < 500 && resp.StatusCode != 429)
                        return resp;

                    lastErr = new Exception(string.Format("HTTP {0}: {1}", resp.StatusCode, Truncate(resp.BodyText, 240)));
                    if (onLog != null)
                        onLog(string.Format("服务端返回 HTTP {0}（第 {1}/{2} 次），准备退避重试...", resp.StatusCode, attempt, MaxRetries));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                    if (onLog != null)
                        onLog(string.Format("网络异常（第 {0}/{1} 次）: {2}", attempt, MaxRetries, ex.Message));
                }

                // 若本次尝试已上报部分字节但失败了，回退这部分计数以免进度超过 100%
                if (sentThisAttempt > 0 && onBytesSent != null)
                    onBytesSent(-sentThisAttempt);

                if (attempt < MaxRetries)
                {
                    int delayMs = 1000 * (1 << (attempt - 1)); // 1s, 2s, 4s
                    SleepCancellable(delayMs, cancelToken);
                }
            }
            throw new Exception("请求多次重试失败: " + (lastErr != null ? lastErr.Message : "未知错误"));
        }

        static void SleepCancellable(int ms, CancellationToken ct)
        {
            int step = 100;
            for (int elapsed = 0; elapsed < ms; elapsed += step)
            {
                ct.ThrowIfCancellationRequested();
                Thread.Sleep(Math.Min(step, ms - elapsed));
            }
        }

        static void EnsureOk(S3Response resp, string action)
        {
            if (resp.StatusCode >= 300)
                throw new Exception(string.Format("{0}失败 (HTTP {1}): {2}", action, resp.StatusCode, Truncate(resp.BodyText, 360)));
        }

        static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }

        // ---------------------------------------------------------------- 业务接口

        public string TestConnection()
        {
            var q = new Dictionary<string, string> { { "list-type", "2" }, { "max-keys", "1" } };
            var resp = RequestWithRetry("GET", "", q, null, null, null, null, CancellationToken.None, null, null);
            EnsureOk(resp, "连接测试");
            return string.Format("连接正常！桶 {0} 可读写（{1} · {2}）。",
                _cfg.Bucket, _cfg.ProviderShortName, _cfg.CloudPathStyle ? "Path-Style" : "Virtual-Hosted");
        }

        public List<S3ObjectItem> ListObjects(CancellationToken ct)
        {
            var result = new List<S3ObjectItem>();
            string token = null;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var q = new Dictionary<string, string> { { "list-type", "2" }, { "max-keys", "1000" } };
                if (!string.IsNullOrEmpty(token)) q["continuation-token"] = token;

                var resp = RequestWithRetry("GET", "", q, null, null, null, null, ct, null, null);
                EnsureOk(resp, "列出文件");

                var doc = new XmlDocument();
                doc.LoadXml(resp.BodyText);

                foreach (XmlNode node in doc.GetElementsByTagName("Contents"))
                {
                    var item = new S3ObjectItem();
                    foreach (XmlNode child in node.ChildNodes)
                    {
                        switch (child.LocalName)
                        {
                            case "Key": item.Key = child.InnerText; break;
                            case "Size":
                                long sz;
                                if (long.TryParse(child.InnerText, out sz)) item.Size = sz;
                                break;
                            case "LastModified":
                                DateTime dt;
                                if (DateTime.TryParse(child.InnerText, CultureInfo.InvariantCulture,
                                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                                    item.LastModifiedUtc = dt;
                                break;
                            case "ETag": item.ETag = child.InnerText; break;
                        }
                    }
                    if (!string.IsNullOrEmpty(item.Key)) result.Add(item);
                }

                string isTrunc = GetFirstXmlText(doc, "IsTruncated");
                if (string.Equals(isTrunc, "true", StringComparison.OrdinalIgnoreCase))
                {
                    token = GetFirstXmlText(doc, "NextContinuationToken");
                    if (string.IsNullOrEmpty(token)) break;
                }
                else
                {
                    break;
                }
            }
            return result;
        }

        public string HeadOrigFileName(string key, CancellationToken ct)
        {
            var resp = SignedRequest("HEAD", key, null, null, null, null, null, ct, null);
            if (resp.StatusCode >= 300) return null;
            string encoded;
            if (resp.Headers.TryGetValue("x-amz-meta-orig-name", out encoded) && !string.IsNullOrEmpty(encoded))
            {
                try { return Uri.UnescapeDataString(encoded); }
                catch { return encoded; }
            }
            return null;
        }

        public void DeleteObject(string key, CancellationToken ct)
        {
            var resp = RequestWithRetry("DELETE", key, null, null, null, null, null, ct, null, null);
            EnsureOk(resp, "删除文件");
        }

        public List<MultipartUploadItem> ListMultipartUploads(CancellationToken ct)
        {
            var list = new List<MultipartUploadItem>();
            var q = new Dictionary<string, string> { { "uploads", "" } };
            var resp = RequestWithRetry("GET", "", q, null, null, null, null, ct, null, null);
            EnsureOk(resp, "查询未完成分片");

            var doc = new XmlDocument();
            doc.LoadXml(resp.BodyText);
            foreach (XmlNode node in doc.GetElementsByTagName("Upload"))
            {
                var u = new MultipartUploadItem();
                foreach (XmlNode child in node.ChildNodes)
                {
                    switch (child.LocalName)
                    {
                        case "Key": u.Key = child.InnerText; break;
                        case "UploadId": u.UploadId = child.InnerText; break;
                        case "Initiated":
                            DateTime dt;
                            if (DateTime.TryParse(child.InnerText, CultureInfo.InvariantCulture,
                                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                                u.InitiatedUtc = dt;
                            break;
                    }
                }
                if (!string.IsNullOrEmpty(u.Key) && !string.IsNullOrEmpty(u.UploadId))
                    list.Add(u);
            }
            return list;
        }

        public void AbortMultipartUpload(string key, string uploadId)
        {
            try
            {
                var q = new Dictionary<string, string> { { "uploadId", uploadId } };
                SignedRequest("DELETE", key, q, null, null, null, null, CancellationToken.None, null);
            }
            catch { }
        }

        public string MakeObjectKey(string filePath, int days)
        {
            string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
            string stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            byte[] rnd = new byte[10];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(rnd);
            string token = ToHexLower(rnd);
            if (days <= 0)
                return string.Format("keep/{0}-{1}{2}", stamp, token, ext);
            return string.Format("d{0}/{1}-{2}{3}", days, stamp, token, ext);
        }

        public string GeneratePresignedUrl(string key, int days)
        {
            int validDays = Math.Max(1, Math.Min(days > 0 ? days : 7, 7));
            int expires = validDays * 86400;
            string host, canonicalUri, baseUrl;
            BuildRequestTarget(key, out host, out canonicalUri, out baseUrl);

            DateTime now = DateTime.UtcNow;
            string amzDate = now.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
            string dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string scope = string.Format("{0}/{1}/s3/aws4_request", dateStamp, _cfg.Region);

            var query = new Dictionary<string, string>
            {
                { "X-Amz-Algorithm", "AWS4-HMAC-SHA256" },
                { "X-Amz-Credential", _cfg.AccessKey + "/" + scope },
                { "X-Amz-Date", amzDate },
                { "X-Amz-Expires", expires.ToString(CultureInfo.InvariantCulture) },
                { "X-Amz-SignedHeaders", "host" }
            };
            string canonicalQuery = BuildCanonicalQuery(query);

            string canonicalRequest = string.Join("\n", new[]
            {
                "GET",
                canonicalUri,
                canonicalQuery,
                "host:" + host + "\n",
                "host",
                "UNSIGNED-PAYLOAD"
            });

            string stringToSign = string.Join("\n", new[]
            {
                "AWS4-HMAC-SHA256",
                amzDate,
                scope,
                Sha256Hex(canonicalRequest)
            });

            byte[] signingKey = GetSigningKey(_cfg.SecretKey, dateStamp, _cfg.Region);
            string signature = ToHexLower(HmacSha256(signingKey, stringToSign));

            return string.Format("{0}?{1}&X-Amz-Signature={2}", baseUrl, canonicalQuery, signature);
        }

        public static string GuessMimeType(string filePath)
        {
            string ext = (Path.GetExtension(filePath) ?? "").ToLowerInvariant();
            switch (ext)
            {
                case ".mp4":
                case ".m4v": return "video/mp4";
                case ".webm": return "video/webm";
                case ".mov": return "video/quicktime";
                case ".mkv": return "video/x-matroska";
                case ".avi": return "video/x-msvideo";
                case ".wmv": return "video/x-ms-wmv";
                case ".flv": return "video/x-flv";
                case ".ts":
                case ".m2ts": return "video/mp2t";
                case ".mp3": return "audio/mpeg";
                case ".m4a": return "audio/mp4";
                case ".wav": return "audio/wav";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".png": return "image/png";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                case ".pdf": return "application/pdf";
                case ".zip": return "application/zip";
                default: return "application/octet-stream";
            }
        }

        public string UploadFile(
            string uploadPath,
            string origFileName,
            int days,
            ManualResetEventSlim pauseGate,
            CancellationToken ct,
            Action<long, long, string> onProgress,
            Action<string> onLog)
        {
            var fi = new FileInfo(uploadPath);
            if (!fi.Exists) throw new FileNotFoundException("找不到要上传的文件", uploadPath);

            long totalSize = fi.Length;
            string key = MakeObjectKey(uploadPath, days);
            string contentType = GuessMimeType(uploadPath);
            var extraHeaders = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(origFileName))
                extraHeaders["x-amz-meta-orig-name"] = AwsUrlEncode(origFileName, true);

            if (onLog != null)
                onLog(string.Format("开始上传：{0}（{1}）→ {2}  Content-Type={3}",
                    origFileName, FormatUtil.FormatBytes(totalSize), key, contentType));

            long sentTotal = 0;

            if (totalSize <= MultipartThreshold)
            {
                byte[] data = File.ReadAllBytes(uploadPath);
                var resp = RequestWithRetry(
                    "PUT", key, null, data, contentType, extraHeaders, pauseGate, ct,
                    delta =>
                    {
                        long cur = Interlocked.Add(ref sentTotal, delta);
                        if (onProgress != null) onProgress(Math.Max(0, Math.Min(totalSize, cur)), totalSize, "正在直传文件...");
                    },
                    onLog);
                EnsureOk(resp, "单文件上传");
                if (onProgress != null) onProgress(totalSize, totalSize, "上传完成");
                return key;
            }

            // 分片上传（>8MB）：初始化时必须带 Content-Type 和原文件名元数据！
            var initQuery = new Dictionary<string, string> { { "uploads", "" } };
            var initResp = RequestWithRetry("POST", key, initQuery, new byte[0], contentType, extraHeaders, pauseGate, ct, null, onLog);
            EnsureOk(initResp, "初始化分片上传");
            var initDoc = new XmlDocument();
            initDoc.LoadXml(initResp.BodyText);
            string uploadId = GetFirstXmlText(initDoc, "UploadId");
            if (string.IsNullOrEmpty(uploadId))
                throw new Exception("服务端未返回 UploadId");

            int partCount = (int)((totalSize + PartSize - 1) / PartSize);
            int maxParallel = Math.Max(2, Math.Min(8, _cfg.ParallelParts > 0 ? _cfg.ParallelParts : ParallelParts));
            if (onLog != null)
                onLog(string.Format("已创建分片任务（共 {0} 片，每片 8 MB，{1} 线程并行，{2}）",
                    partCount, maxParallel, _cfg.BypassSystemProxy ? "强制直连" : "跟随系统代理"));

            var partEtags = new string[partCount];
            int nextPartIdx = 0;
            int completedParts = 0;
            Exception workerError = null;
            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            try
            {
                int workerCount = Math.Min(maxParallel, partCount);
                var threads = new Thread[workerCount];
                for (int w = 0; w < workerCount; w++)
                {
                    threads[w] = new Thread(() =>
                    {
                        try
                        {
                            while (!linkedCts.IsCancellationRequested)
                            {
                                int idx = Interlocked.Increment(ref nextPartIdx) - 1;
                                if (idx >= partCount) break;

                                int partNo = idx + 1;
                                long offset = (long)idx * PartSize;
                                int len = (int)Math.Min(PartSize, totalSize - offset);
                                byte[] chunk = new byte[len];
                                using (var fs = new FileStream(uploadPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                                {
                                    fs.Seek(offset, SeekOrigin.Begin);
                                    int readSum = 0;
                                    while (readSum < len)
                                    {
                                        int r = fs.Read(chunk, readSum, len - readSum);
                                        if (r <= 0) break;
                                        readSum += r;
                                    }
                                }

                                var pQuery = new Dictionary<string, string>
                                {
                                    { "partNumber", partNo.ToString(CultureInfo.InvariantCulture) },
                                    { "uploadId", uploadId }
                                };

                                var pResp = RequestWithRetry(
                                    "PUT", key, pQuery, chunk, null, null, pauseGate, linkedCts.Token,
                                    delta =>
                                    {
                                        long cur = Interlocked.Add(ref sentTotal, delta);
                                        int doneP = Thread.VolatileRead(ref completedParts);
                                        if (onProgress != null)
                                            onProgress(Math.Max(0, Math.Min(totalSize, cur)), totalSize,
                                                string.Format("并行上传中 · 已完成 {0}/{1} 片（{2} 线程）", doneP, partCount, workerCount));
                                    },
                                    onLog);

                                EnsureOk(pResp, string.Format("上传第 {0} 片", partNo));
                                string etag;
                                if (!pResp.Headers.TryGetValue("ETag", out etag) || string.IsNullOrEmpty(etag))
                                    throw new Exception(string.Format("第 {0} 片未返回 ETag", partNo));
                                partEtags[idx] = etag;
                                int doneNow = Interlocked.Increment(ref completedParts);
                                if (onLog != null)
                                    onLog(string.Format("分片 {0}/{1} 完成", doneNow, partCount));
                            }
                        }
                        catch (Exception ex)
                        {
                            if (Interlocked.CompareExchange(ref workerError, ex, null) == null)
                                linkedCts.Cancel();
                        }
                    });
                    threads[w].IsBackground = true;
                    threads[w].Start();
                }

                for (int w = 0; w < workerCount; w++) threads[w].Join();

                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ct);
                if (workerError != null)
                    throw workerError;

                if (onProgress != null) onProgress(totalSize, totalSize, "正在合并云端分片...");
                var sbXml = new StringBuilder("<CompleteMultipartUpload>");
                for (int i = 0; i < partCount; i++)
                {
                    sbXml.AppendFormat("<Part><PartNumber>{0}</PartNumber><ETag>{1}</ETag></Part>",
                        i + 1, EscapeXml(partEtags[i]));
                }
                sbXml.Append("</CompleteMultipartUpload>");

                var compQuery = new Dictionary<string, string> { { "uploadId", uploadId } };
                var compResp = RequestWithRetry("POST", key, compQuery, Encoding.UTF8.GetBytes(sbXml.ToString()),
                    "application/xml", null, pauseGate, ct, null, onLog);
                EnsureOk(compResp, "合并分片");
                if (compResp.BodyText.IndexOf("<Error>", StringComparison.OrdinalIgnoreCase) >= 0)
                    throw new Exception("合并分片返回错误: " + Truncate(compResp.BodyText, 300));

                if (onLog != null) onLog("所有分片合并成功！");
                return key;
            }
            catch
            {
                if (onLog != null) onLog("上传中断，正在通知服务端清理未完成分片...");
                AbortMultipartUpload(key, uploadId);
                throw;
            }
            finally
            {
                linkedCts.Dispose();
            }
        }

        static string GetFirstXmlText(XmlDocument doc, string localName)
        {
            var nodes = doc.GetElementsByTagName(localName);
            if (nodes != null && nodes.Count > 0) return nodes[0].InnerText;
            return null;
        }

        static string EscapeXml(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }
    }
}
