// ShortLinkService.cs
// 干净短链生成器：
//   1. worker    ：自建 Cloudflare Worker 反代短链（如 https://v.yourdomain.com/v/d30/xxx.mp4，突破 7 天限制 + 自带播放器）
//   2. shortener ：零配置公用短链（优先 is.gd，失败自动切换 tinyurl.com，均失败平滑回退原预签名链接）
//   3. presigned ：原生 Altare U3 预签名链接
using System;
using System.IO;
using System.Net;
using System.Text;

namespace ContextToolbox
{
    internal class ShareLinkResult
    {
        public string ShareUrl;      // 最终推荐发给好友的链接（短链或 Worker 链或原链）
        public string RawPresigned;  // 原始预签名直链备用
        public string ModeUsed;      // "worker" | "shortener" | "presigned"
        public string Note;          // 有效期说明
    }

    internal static class ShortLinkService
    {
        public static ShareLinkResult BuildShareLink(AppConfig cfg, S3Client s3, string key, int days, Action<string> onLog)
        {
            int validDays = Math.Max(1, Math.Min(days > 0 ? days : 7, 7));
            string presigned = s3.GeneratePresignedUrl(key, validDays);
            string mode = (cfg != null && !string.IsNullOrEmpty(cfg.ShortLinkMode))
                ? cfg.ShortLinkMode.ToLowerInvariant()
                : "presigned";

            // 1. Cloudflare Worker 自建反代短链（突破 7 天限制）
            if (mode == "worker" && cfg != null && !string.IsNullOrEmpty(cfg.WorkerBaseUrl))
            {
                string baseUrl = cfg.WorkerBaseUrl.Trim().TrimEnd('/');
                if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    && !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    baseUrl = "https://" + baseUrl;
                string prefix = cfg.WorkerRawMode ? "/raw/" : "/v/";
                string workerUrl = baseUrl + prefix + key.TrimStart('/');
                if (onLog != null) onLog("已生成自建 Worker 短链：" + workerUrl);
                return new ShareLinkResult
                {
                    ShareUrl = workerUrl,
                    RawPresigned = presigned,
                    ModeUsed = "worker",
                    Note = days > 0 ? string.Format("自建短链 · 文件保留 {0} 天内一直有效", days) : "自建短链 · 文件长期保留有效"
                };
            }

            // 2. 零配置公用短链（is.gd -> tinyurl.com -> 失败平滑回退原链接）
            if (mode == "shortener")
            {
                string shortened = TryShorten(presigned, cfg != null && cfg.BypassSystemProxy, onLog);
                if (!string.IsNullOrEmpty(shortened))
                {
                    return new ShareLinkResult
                    {
                        ShareUrl = shortened,
                        RawPresigned = presigned,
                        ModeUsed = "shortener",
                        Note = days > 0 ? string.Format("已自动缩短 · 链接 {0} 天内有效", validDays) : "已自动缩短 · 链接 7 天内有效（文件长期保留）"
                    };
                }
                if (onLog != null) onLog("短链服务暂不可达，已平滑回退为原生预签名链接");
            }

            // 3. 原生预签名链接
            return new ShareLinkResult
            {
                ShareUrl = presigned,
                RawPresigned = presigned,
                ModeUsed = "presigned",
                Note = days > 0 ? string.Format("原生预签名链接 · {0} 天内有效", validDays) : "原生预签名链接 · 7 天内有效（文件长期保留）"
            };
        }

        static string TryShorten(string longUrl, bool bypassProxy, Action<string> onLog)
        {
            string encoded = Uri.EscapeDataString(longUrl);
            string[] apis = new[]
            {
                "https://is.gd/create.php?format=simple&url=" + encoded,
                "https://tinyurl.com/api-create.php?url=" + encoded
            };

            foreach (string api in apis)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(api);
                    req.Method = "GET";
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
                    req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) altare-video-share/2.1";
                    if (bypassProxy) req.Proxy = null;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string text = (sr.ReadToEnd() ?? "").Trim();
                        if ((int)resp.StatusCode == 200
                            && (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                            && text.Length < longUrl.Length)
                        {
                            if (onLog != null) onLog("已生成干净短链：" + text);
                            return text;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (onLog != null) onLog("短链接口重试切换：" + ex.Message);
                }
            }
            return null;
        }
    }
}
