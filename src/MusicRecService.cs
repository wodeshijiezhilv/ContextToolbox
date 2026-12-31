// MusicRecService.cs
// 听歌识曲核心调度层：FFmpeg 音视频切片 + MusicRecEngine.exe 侧车调用 + ProxyHub 代理分流 + SQLite 历史台账
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ContextToolbox
{
    [DataContract]
    internal class MusicRecTrackDto
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "title")] public string Title { get; set; }
        [DataMember(Name = "artist")] public string Artist { get; set; }
        [DataMember(Name = "album")] public string Album { get; set; }
        [DataMember(Name = "cover_url")] public string CoverUrl { get; set; }
        [DataMember(Name = "duration_ms")] public long DurationMs { get; set; }
        [DataMember(Name = "offset_ms")] public long OffsetMs { get; set; }
        [DataMember(Name = "score")] public double Score { get; set; }
        [DataMember(Name = "url")] public string Url { get; set; }
    }

    [DataContract]
    internal class MusicRecEngineResultDto
    {
        [DataMember(Name = "status")] public string Status { get; set; } // matched | no_match | skipped | timeout | error
        [DataMember(Name = "duration_ms")] public long DurationMs { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "track")] public MusicRecTrackDto Track { get; set; }
    }

    [DataContract]
    internal class MusicRecResponseDto
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "elapsed_ms")] public long ElapsedMs { get; set; }
        [DataMember(Name = "audio_sec")] public double AudioSec { get; set; }
        [DataMember(Name = "engines")] public Dictionary<string, MusicRecEngineResultDto> Engines { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; }

        public MusicRecEngineResultDto GetEngine(string name)
        {
            if (Engines == null) return null;
            MusicRecEngineResultDto res;
            if (Engines.TryGetValue(name, out res)) return res;
            return null;
        }

        public bool HasAnyMatch
        {
            get
            {
                var n = GetEngine("netease");
                var s = GetEngine("shazam");
                return (n != null && n.Status == "matched" && n.Track != null)
                    || (s != null && s.Status == "matched" && s.Track != null);
            }
        }
    }

    internal class MusicRecHistoryRecord
    {
        public long Id;
        public string CreatedUtc;
        public string SourceType;     // loopback | mic | file
        public string SourceLabel;
        public long ClipOffsetMs;
        public string MatchedEngines; // netease | shazam | netease,shazam
        public string Title;
        public string Artist;
        public string Album;
        public string CoverUrl;
        public string NcmId;
        public string NcmUrl;
        public string ShazamId;
        public string ShazamUrl;
        public long ElapsedMs;
    }

    internal static class MusicRecService
    {
        public static readonly string[] MediaExtensions = new[]
        {
            ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".ape",
            ".mp4", ".mkv", ".flv", ".avi", ".mov", ".webm", ".ts", ".m2ts", ".3gp", ".mpg", ".mpeg", ".wmv", ".m4v"
        };

        static readonly object CircuitLock = new object();
        static readonly Dictionary<string, int> _failCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, DateTime> _cooldownUntil = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public static string TempDir
        {
            get { return Path.Combine(Path.GetTempPath(), "ContextToolbox_MusicRec"); }
        }

        public static bool IsMediaExtension(string path)
        {
            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            if (string.IsNullOrEmpty(ext)) return false;
            foreach (string m in MediaExtensions)
                if (m == ext) return true;
            return false;
        }

        public static string BuildAppliesToFilter()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < MediaExtensions.Length; i++)
            {
                if (i > 0) sb.Append(" OR ");
                sb.Append("System.FileExtension:").Append(MediaExtensions[i]);
            }
            return sb.ToString();
        }

        public static string FindEngineExe()
        {
            string[] candidates = new[]
            {
                Path.Combine(AppPaths.ModulesDir, "music_rec", "MusicRecEngine.exe"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "modules", "music_rec", "MusicRecEngine.exe"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bin", "MusicRecEngine.exe"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MusicRecEngine.exe")
            };
            foreach (string c in candidates)
            {
                try { if (File.Exists(c)) return c; } catch { }
            }
            return "";
        }

        public static string CreateTempWavPath()
        {
            Directory.CreateDirectory(TempDir);
            return Path.Combine(TempDir, "rec_" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".wav");
        }

        public static void TryDeleteTempWav(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        public static void CleanupStaleTempFiles()
        {
            try
            {
                if (!Directory.Exists(TempDir)) return;
                DateTime cutoff = DateTime.UtcNow.AddHours(-1);
                foreach (string f in Directory.GetFiles(TempDir, "*.wav"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(f) < cutoff)
                            File.Delete(f);
                    }
                    catch { }
                }
            }
            catch { }
        }

        public static double ProbeMediaDurationSec(string ffmpegExe, string inputPath)
        {
            if (string.IsNullOrEmpty(ffmpegExe) || !File.Exists(ffmpegExe) || !File.Exists(inputPath))
                return -1;
            try
            {
                var psi = new ProcessStartInfo(ffmpegExe, string.Format("-hide_banner -i \"{0}\"", inputPath))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit(4000);
                    var m = Regex.Match(err, @"Duration:\s*(\d{2}):(\d{2}):(\d{2})\.(\d{2})");
                    if (m.Success)
                    {
                        int hh = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                        int mm = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                        int ss = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                        int cs = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
                        return hh * 3600.0 + mm * 60.0 + ss + cs / 100.0;
                    }
                }
            }
            catch { }
            return -1;
        }

        public static List<double> ComputeSmartOffsets(double totalDurationSec)
        {
            var list = new List<double>();
            if (totalDurationSec <= 20.0)
            {
                list.Add(0.0);
                return list;
            }
            if (totalDurationSec <= 60.0)
            {
                list.Add(Math.Round(totalDurationSec * 0.25, 1));
                list.Add(0.0);
                return list;
            }
            list.Add(Math.Round(Math.Min(30.0, totalDurationSec * 0.20), 1));
            list.Add(Math.Round(totalDurationSec * 0.45, 1));
            return list;
        }

        public static string ExtractClipToWav(string ffmpegExe, string inputPath, double offsetSec, double durationSec, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(ffmpegExe) || !File.Exists(ffmpegExe))
                throw new Exception("未找到 ffmpeg.exe，无法从音视频文件提取片段。");
            if (!File.Exists(inputPath))
                throw new FileNotFoundException("文件不存在", inputPath);

            double off = Math.Max(0.0, offsetSec);
            double dur = Math.Max(2.0, Math.Min(16.0, durationSec));
            string outWav = CreateTempWavPath();
            string args = string.Format(
                CultureInfo.InvariantCulture,
                "-v error -y -ss {0:F2} -t {1:F2} -i \"{2}\" -vn -ac 1 -ar 16000 -sample_fmt s16 \"{3}\"",
                off, dur, inputPath, outWav);

            var psi = new ProcessStartInfo(ffmpegExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8
            };

            Process proc = null;
            try
            {
                proc = Process.Start(psi);
                if (proc == null) throw new Exception("启动 FFmpeg 失败");
                using (ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
                {
                    string err = proc.StandardError.ReadToEnd();
                    proc.WaitForExit();
                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                    if (proc.ExitCode != 0 || !File.Exists(outWav) || new FileInfo(outWav).Length < 4000)
                        throw new Exception("FFmpeg 音频提取失败：" + (string.IsNullOrEmpty(err) ? "无可用音轨" : err.Trim()));
                }
                return outWav;
            }
            catch
            {
                TryDeleteTempWav(outWav);
                throw;
            }
            finally
            {
                if (proc != null) proc.Dispose();
            }
        }

        public static string ResolveProxyArg(bool useProxy, ProxyHubConfig hubCfg)
        {
            if (!useProxy) return "direct";
            var detected = ProxyLauncherEngine.DetectActiveProxy(hubCfg ?? ProxyHubConfig.Load());
            return (detected != null && detected.Found && !string.IsNullOrEmpty(detected.ProxyUrl))
                ? detected.ProxyUrl
                : "direct";
        }

        public static bool IsEngineCoolingDown(string engineName, out int remainSec)
        {
            remainSec = 0;
            lock (CircuitLock)
            {
                DateTime until;
                if (_cooldownUntil.TryGetValue(engineName, out until) && DateTime.UtcNow < until)
                {
                    remainSec = (int)Math.Ceiling((until - DateTime.UtcNow).TotalSeconds);
                    return true;
                }
                return false;
            }
        }

        static void UpdateCircuitBreaker(string engineName, MusicRecEngineResultDto res)
        {
            if (res == null || res.Status == "skipped") return;
            lock (CircuitLock)
            {
                if (res.Status == "matched" || res.Status == "no_match")
                {
                    _failCounts[engineName] = 0;
                    _cooldownUntil.Remove(engineName);
                }
                else if (res.Status == "error" || res.Status == "timeout")
                {
                    string err = (res.Error ?? "");
                    bool rateOrAuth = err.Contains("403") || err.Contains("429") || err.Contains("code 403") || err.Contains("code 429");
                    int count;
                    _failCounts.TryGetValue(engineName, out count);
                    count++;
                    _failCounts[engineName] = count;
                    if (rateOrAuth || count >= 3)
                    {
                        _cooldownUntil[engineName] = DateTime.UtcNow.AddSeconds(60);
                        _failCounts[engineName] = 0;
                    }
                }
            }
        }

        public static MusicRecResponseDto ParseResponseJson(string json)
        {
            if (string.IsNullOrEmpty(json))
                return new MusicRecResponseDto { Ok = false, Error = "引擎未返回内容" };

            int startIdx = json.IndexOf('{');
            int endIdx = json.LastIndexOf('}');
            if (startIdx >= 0 && endIdx > startIdx)
                json = json.Substring(startIdx, endIdx - startIdx + 1);

            var settings = new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true };
            var ser = new DataContractJsonSerializer(typeof(MusicRecResponseDto), settings);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var ms = new MemoryStream(bytes))
                return (MusicRecResponseDto)ser.ReadObject(ms);
        }

        public static MusicRecResponseDto RecognizeWav(
            string engineExe,
            string wavPath,
            string enginesMode, // "both" | "netease" | "shazam"
            string ncmProxy,
            string shazamProxy,
            int timeoutSec,
            CancellationToken ct)
        {
            return RecognizeWav(engineExe, wavPath, enginesMode, ncmProxy, shazamProxy, "", timeoutSec, ct);
        }

        public static MusicRecResponseDto RecognizeWav(
            string engineExe,
            string wavPath,
            string enginesMode, // "both" | "netease" | "shazam"
            string ncmProxy,
            string shazamProxy,
            string shazamFallbackProxy,
            int timeoutSec,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(engineExe) || !File.Exists(engineExe))
                return new MusicRecResponseDto { Ok = false, Error = "尚未安装识曲引擎 MusicRecEngine.exe" };
            if (string.IsNullOrEmpty(wavPath) || !File.Exists(wavPath))
                return new MusicRecResponseDto { Ok = false, Error = "临时音频文件不存在" };

            string fbArg = string.IsNullOrEmpty(shazamFallbackProxy)
                ? ""
                : string.Format(CultureInfo.InvariantCulture, " --shazam-fallback-proxy \"{0}\"", shazamFallbackProxy);

            string args = string.Format(
                CultureInfo.InvariantCulture,
                "recognize --input \"{0}\" --engines {1} --ncm-proxy \"{2}\" --shazam-proxy \"{3}\"{4} --timeout {5} --shazam-lang en-US --shazam-country US",
                wavPath,
                string.IsNullOrEmpty(enginesMode) ? "both" : enginesMode,
                string.IsNullOrEmpty(ncmProxy) ? "direct" : ncmProxy,
                string.IsNullOrEmpty(shazamProxy) ? "direct" : shazamProxy,
                fbArg,
                Math.Max(3, Math.Min(30, timeoutSec)));

            var psi = new ProcessStartInfo(engineExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            Process proc = null;
            try
            {
                proc = Process.Start(psi);
                if (proc == null)
                    return new MusicRecResponseDto { Ok = false, Error = "无法启动 MusicRecEngine.exe" };

                using (ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
                {
                    string stdout = proc.StandardOutput.ReadToEnd();
                    string stderr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit();
                    if (ct.IsCancellationRequested)
                        throw new OperationCanceledException(ct);

                    if (string.IsNullOrEmpty(stdout))
                    {
                        string msg = string.IsNullOrEmpty(stderr) ? ("引擎异常退出 (exit=" + proc.ExitCode + ")") : stderr.Trim();
                        DiagnosticLog.Warn("MusicRec", "侧车无标准输出: " + msg);
                        return new MusicRecResponseDto { Ok = false, Error = msg };
                    }

                    var dto = ParseResponseJson(stdout);
                    if (dto != null && dto.Engines != null)
                    {
                        foreach (string eng in new[] { "netease", "shazam" })
                        {
                            var er = dto.GetEngine(eng);
                            UpdateCircuitBreaker(eng, er);
                            if (er != null && (er.Status == "error" || er.Status == "timeout"))
                                DiagnosticLog.Warn("MusicRec", string.Format("[{0}] status={1} ms={2} err={3}", eng, er.Status, er.DurationMs, er.Error ?? ""));
                        }
                    }
                    if (!string.IsNullOrEmpty(stderr))
                        DiagnosticLog.Warn("MusicRec", "侧车诊断: " + stderr.Trim());
                    return dto;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new MusicRecResponseDto { Ok = false, Error = ex.Message };
            }
            finally
            {
                if (proc != null) proc.Dispose();
            }
        }

        public static string FormatTrackCopyText(MusicRecTrackDto track)
        {
            if (track == null) return "";
            string title = (track.Title ?? "").Trim();
            string artist = (track.Artist ?? "").Trim();
            if (string.IsNullOrEmpty(artist)) return title;
            if (string.IsNullOrEmpty(title)) return artist;
            return artist + " - " + title;
        }

        public static bool AreTracksProbablySame(MusicRecTrackDto a, MusicRecTrackDto b)
        {
            if (a == null || b == null) return false;
            string ta = NormalizeCompare(a.Title);
            string tb = NormalizeCompare(b.Title);
            if (string.IsNullOrEmpty(ta) || string.IsNullOrEmpty(tb)) return false;
            bool titleSame = (ta == tb);
            string aa = NormalizeCompare(a.Artist);
            string ab = NormalizeCompare(b.Artist);
            bool artistSame = (string.IsNullOrEmpty(aa) && string.IsNullOrEmpty(ab)) || (aa == ab);
            return titleSame && artistSame;
        }

        static string NormalizeCompare(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        static string BuildSearchQuery(string artist, string title)
        {
            return ((artist ?? "").Trim() + " " + (title ?? "").Trim()).Trim();
        }

        public static string BuildKugouSearchUrl(string artist, string title)
        {
            return "https://www.kugou.com/yy/html/search.html#searchType=song&searchKeyWord=" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string BuildQQMusicSearchUrl(string artist, string title)
        {
            return "https://y.qq.com/n/ryqq/search?w=" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string BuildNetEaseSearchUrl(string artist, string title)
        {
            return "https://music.163.com/#/search/m/?s=" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string BuildShazamSearchUrl(string artist, string title)
        {
            return "https://www.shazam.com/search/" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string BuildYouTubeSearchUrl(string artist, string title)
        {
            return "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string BuildYouTubeMusicSearchUrl(string artist, string title)
        {
            return "https://music.youtube.com/search?q=" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string BuildBilibiliSearchUrl(string artist, string title)
        {
            return "https://search.bilibili.com/all?keyword=" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string BuildDouyinSearchUrl(string artist, string title)
        {
            return "https://www.douyin.com/search/" + Uri.EscapeDataString(BuildSearchQuery(artist, title)) + "?type=general";
        }

        public static string BuildSpotifySearchUrl(string artist, string title)
        {
            return "https://open.spotify.com/search/" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string BuildAppleMusicSearchUrl(string artist, string title)
        {
            // 带 /cn/ 区域前缀，避免 music.apple.com/search 302 跳转至 /cn/new 时丢失 term 参数
            return "https://music.apple.com/cn/search?term=" + Uri.EscapeDataString(BuildSearchQuery(artist, title));
        }

        public static string FormatOffsetMs(long ms)
        {
            if (ms <= 0) return "00:00";
            int totalSec = (int)(ms / 1000);
            int m = totalSec / 60;
            int s = totalSec % 60;
            return string.Format("{0:D2}:{1:D2}", m, s);
        }

        public static Image LoadCoverImage(string url, bool useProxy, ProxyHubConfig hubCfg)
        {
            if (string.IsNullOrEmpty(url)) return null;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return null;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 4000;
                req.ReadWriteTimeout = 4000;
                req.UserAgent = "Mozilla/5.0 ContextToolbox";
                if (useProxy)
                {
                    var p = ProxyLauncherEngine.DetectActiveProxy(hubCfg ?? ProxyHubConfig.Load());
                    if (p != null && p.Found && string.Equals(p.Scheme, "http", StringComparison.OrdinalIgnoreCase))
                        req.Proxy = new WebProxy(p.Host, p.Port);
                }
                else
                {
                    req.Proxy = null;
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var rs = resp.GetResponseStream())
                using (var ms = new MemoryStream())
                {
                    byte[] buf = new byte[16384];
                    int n;
                    int total = 0;
                    while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += n;
                        if (total > 4 * 1024 * 1024) return null; // 防超大异常图
                        ms.Write(buf, 0, n);
                    }
                    ms.Position = 0;
                    using (var img = Image.FromStream(ms))
                        return new Bitmap(img);
                }
            }
            catch
            {
                return null;
            }
        }
    }

    internal static class MusicRecHistoryStore
    {
        static readonly object SyncLock = new object();
        internal static string DbPathOverrideForTest { get; set; }

        static string GetDbPath()
        {
            return !string.IsNullOrEmpty(DbPathOverrideForTest)
                ? DbPathOverrideForTest
                : AppPaths.AuditDbPath;
        }

        static IntPtr OpenDb()
        {
            string dbPath = GetDbPath();
            string dir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            IntPtr db;
            int flags = WinSqliteNative.SQLITE_OPEN_READWRITE | WinSqliteNative.SQLITE_OPEN_CREATE | WinSqliteNative.SQLITE_OPEN_FULLMUTEX;
            int rc = WinSqliteNative.sqlite3_open_v2(WinSqliteNative.ToUtf8Z(dbPath), out db, flags, IntPtr.Zero);
            if (rc != WinSqliteNative.SQLITE_OK || db == IntPtr.Zero)
            {
                if (db != IntPtr.Zero) WinSqliteNative.sqlite3_close_v2(db);
                return IntPtr.Zero;
            }
            ExecSql(db, "PRAGMA journal_mode=WAL;");
            ExecSql(db,
                "CREATE TABLE IF NOT EXISTS music_rec_history (" +
                "id INTEGER PRIMARY KEY AUTOINCREMENT," +
                "created_utc TEXT NOT NULL," +
                "source_type TEXT NOT NULL," +
                "source_label TEXT NOT NULL," +
                "clip_offset_ms INTEGER NOT NULL DEFAULT 0," +
                "matched_engines TEXT NOT NULL," +
                "title TEXT NOT NULL," +
                "artist TEXT NOT NULL," +
                "album TEXT NOT NULL DEFAULT ''," +
                "cover_url TEXT NOT NULL DEFAULT ''," +
                "ncm_id TEXT NOT NULL DEFAULT ''," +
                "ncm_url TEXT NOT NULL DEFAULT ''," +
                "shazam_id TEXT NOT NULL DEFAULT ''," +
                "shazam_url TEXT NOT NULL DEFAULT ''," +
                "elapsed_ms INTEGER NOT NULL DEFAULT 0);");
            ExecSql(db, "CREATE INDEX IF NOT EXISTS idx_music_rec_created ON music_rec_history(id DESC);");
            return db;
        }

        static void ExecSql(IntPtr db, string sql)
        {
            IntPtr err;
            WinSqliteNative.sqlite3_exec(db, WinSqliteNative.ToUtf8Z(sql), IntPtr.Zero, IntPtr.Zero, out err);
            if (err != IntPtr.Zero) WinSqliteNative.sqlite3_free(err);
        }

        static void BindText(IntPtr stmt, int idx, string val)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(val ?? "");
            WinSqliteNative.sqlite3_bind_text(stmt, idx, utf8, utf8.Length, WinSqliteNative.SQLITE_TRANSIENT);
        }

        static string ReadColText(IntPtr stmt, int col)
        {
            if (WinSqliteNative.sqlite3_column_type(stmt, col) == WinSqliteNative.SQLITE_NULL) return "";
            return WinSqliteNative.ReadUtf8Z(WinSqliteNative.sqlite3_column_text(stmt, col));
        }

        public static void Insert(MusicRecHistoryRecord rec)
        {
            if (rec == null || string.IsNullOrEmpty(rec.Title)) return;
            lock (SyncLock)
            {
                IntPtr db = IntPtr.Zero;
                IntPtr stmt = IntPtr.Zero;
                try
                {
                    db = OpenDb();
                    if (db == IntPtr.Zero) return;
                    const string sql =
                        "INSERT INTO music_rec_history " +
                        "(created_utc, source_type, source_label, clip_offset_ms, matched_engines, title, artist, album, cover_url, ncm_id, ncm_url, shazam_id, shazam_url, elapsed_ms) " +
                        "VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);";
                    IntPtr tail;
                    if (WinSqliteNative.sqlite3_prepare_v2(db, WinSqliteNative.ToUtf8Z(sql), -1, out stmt, out tail) != WinSqliteNative.SQLITE_OK)
                        return;
                    BindText(stmt, 1, string.IsNullOrEmpty(rec.CreatedUtc) ? DateTime.UtcNow.ToString("o") : rec.CreatedUtc);
                    BindText(stmt, 2, rec.SourceType ?? "");
                    BindText(stmt, 3, rec.SourceLabel ?? "");
                    WinSqliteNative.sqlite3_bind_int64(stmt, 4, rec.ClipOffsetMs);
                    BindText(stmt, 5, rec.MatchedEngines ?? "");
                    BindText(stmt, 6, rec.Title ?? "");
                    BindText(stmt, 7, rec.Artist ?? "");
                    BindText(stmt, 8, rec.Album ?? "");
                    BindText(stmt, 9, rec.CoverUrl ?? "");
                    BindText(stmt, 10, rec.NcmId ?? "");
                    BindText(stmt, 11, rec.NcmUrl ?? "");
                    BindText(stmt, 12, rec.ShazamId ?? "");
                    BindText(stmt, 13, rec.ShazamUrl ?? "");
                    WinSqliteNative.sqlite3_bind_int64(stmt, 14, rec.ElapsedMs);
                    WinSqliteNative.sqlite3_step(stmt);
                }
                catch { }
                finally
                {
                    if (stmt != IntPtr.Zero) try { WinSqliteNative.sqlite3_finalize(stmt); } catch { }
                    if (db != IntPtr.Zero) try { WinSqliteNative.sqlite3_close_v2(db); } catch { }
                }
            }
        }

        public static List<MusicRecHistoryRecord> QueryRecent(string keyword, int limit)
        {
            var list = new List<MusicRecHistoryRecord>();
            lock (SyncLock)
            {
                IntPtr db = IntPtr.Zero;
                IntPtr stmt = IntPtr.Zero;
                try
                {
                    db = OpenDb();
                    if (db == IntPtr.Zero) return list;

                    bool hasKw = !string.IsNullOrEmpty(keyword);
                    var sb = new StringBuilder();
                    sb.Append("SELECT id, created_utc, source_type, source_label, clip_offset_ms, matched_engines, title, artist, album, cover_url, ncm_id, ncm_url, shazam_id, shazam_url, elapsed_ms FROM music_rec_history WHERE 1=1");
                    if (hasKw) sb.Append(" AND (title LIKE ? OR artist LIKE ? OR album LIKE ? OR source_label LIKE ?)");
                    sb.Append(" ORDER BY id DESC LIMIT ?;");

                    IntPtr tail;
                    if (WinSqliteNative.sqlite3_prepare_v2(db, WinSqliteNative.ToUtf8Z(sb.ToString()), -1, out stmt, out tail) != WinSqliteNative.SQLITE_OK)
                        return list;

                    int idx = 1;
                    if (hasKw)
                    {
                        string pat = "%" + keyword.Trim() + "%";
                        for (int k = 0; k < 4; k++) BindText(stmt, idx++, pat);
                    }
                    WinSqliteNative.sqlite3_bind_int(stmt, idx, Math.Max(1, Math.Min(1000, limit)));

                    while (WinSqliteNative.sqlite3_step(stmt) == WinSqliteNative.SQLITE_ROW)
                    {
                        list.Add(new MusicRecHistoryRecord
                        {
                            Id = WinSqliteNative.sqlite3_column_int64(stmt, 0),
                            CreatedUtc = ReadColText(stmt, 1),
                            SourceType = ReadColText(stmt, 2),
                            SourceLabel = ReadColText(stmt, 3),
                            ClipOffsetMs = WinSqliteNative.sqlite3_column_int64(stmt, 4),
                            MatchedEngines = ReadColText(stmt, 5),
                            Title = ReadColText(stmt, 6),
                            Artist = ReadColText(stmt, 7),
                            Album = ReadColText(stmt, 8),
                            CoverUrl = ReadColText(stmt, 9),
                            NcmId = ReadColText(stmt, 10),
                            NcmUrl = ReadColText(stmt, 11),
                            ShazamId = ReadColText(stmt, 12),
                            ShazamUrl = ReadColText(stmt, 13),
                            ElapsedMs = WinSqliteNative.sqlite3_column_int64(stmt, 14)
                        });
                    }
                }
                catch { }
                finally
                {
                    if (stmt != IntPtr.Zero) try { WinSqliteNative.sqlite3_finalize(stmt); } catch { }
                    if (db != IntPtr.Zero) try { WinSqliteNative.sqlite3_close_v2(db); } catch { }
                }
            }
            return list;
        }

        public static void DeleteById(long id)
        {
            lock (SyncLock)
            {
                IntPtr db = IntPtr.Zero;
                IntPtr stmt = IntPtr.Zero;
                try
                {
                    db = OpenDb();
                    if (db == IntPtr.Zero) return;
                    IntPtr tail;
                    if (WinSqliteNative.sqlite3_prepare_v2(db, WinSqliteNative.ToUtf8Z("DELETE FROM music_rec_history WHERE id = ?;"), -1, out stmt, out tail) != WinSqliteNative.SQLITE_OK)
                        return;
                    WinSqliteNative.sqlite3_bind_int64(stmt, 1, id);
                    WinSqliteNative.sqlite3_step(stmt);
                }
                catch { }
                finally
                {
                    if (stmt != IntPtr.Zero) try { WinSqliteNative.sqlite3_finalize(stmt); } catch { }
                    if (db != IntPtr.Zero) try { WinSqliteNative.sqlite3_close_v2(db); } catch { }
                }
            }
        }

        public static void ClearAll()
        {
            lock (SyncLock)
            {
                IntPtr db = IntPtr.Zero;
                try
                {
                    db = OpenDb();
                    if (db == IntPtr.Zero) return;
                    ExecSql(db, "DELETE FROM music_rec_history;");
                }
                catch { }
                finally
                {
                    if (db != IntPtr.Zero) try { WinSqliteNative.sqlite3_close_v2(db); } catch { }
                }
            }
        }
    }
}
