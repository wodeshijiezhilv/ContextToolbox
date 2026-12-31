// FfmpegCompressor.cs
// FFmpeg 自动探测 + 视频压缩/转封装引擎（支持实时进度、速度、暂停/继续、取消与临时文件清理）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ContextToolbox
{
    internal class CompressionPresetInfo
    {
        public string Id;
        public string Name;
        public string Description;
        public string BuildArgs(string inputPath, string outputPath)
        {
            string commonIn = string.Format("-y -hide_banner -i \"{0}\" ", inputPath);
            string progressArgs = " -progress pipe:1 -nostats ";
            switch (Id)
            {
                case "wechat":
                    // 微信轻快：720p 上限 + H.264 CRF 26 + AAC 96k + faststart
                    return commonIn
                        + "-map 0:v:0 -map 0:a? -c:v libx264 -preset medium -crf 26 -pix_fmt yuv420p "
                        + "-vf \"scale='if(gt(ih,720),-2,trunc(iw/2)*2)':'if(gt(ih,720),720,trunc(ih/2)*2)'\" "
                        + "-c:a aac -b:a 96k -ac 2 -movflags +faststart"
                        + progressArgs + "\"" + outputPath + "\"";
                case "high":
                    // 高画质：保持原分辨率 + H.264 CRF 20 + AAC 192k + faststart
                    return commonIn
                        + "-map 0:v:0 -map 0:a? -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p "
                        + "-vf \"scale=trunc(iw/2)*2:trunc(ih/2)*2\" "
                        + "-c:a aac -b:a 192k -ac 2 -movflags +faststart"
                        + progressArgs + "\"" + outputPath + "\"";
                case "remux":
                    // 仅转 MP4 封装（不重编码，秒级完成 + faststart）
                    return commonIn
                        + "-map 0:v:0 -map 0:a? -c copy -movflags +faststart"
                        + progressArgs + "\"" + outputPath + "\"";
                default:
                    // 标准平衡（推荐）：1080p 上限 + H.264 CRF 23 + AAC 128k + faststart
                    return commonIn
                        + "-map 0:v:0 -map 0:a? -c:v libx264 -preset medium -crf 23 -pix_fmt yuv420p "
                        + "-vf \"scale='if(gt(ih,1080),-2,trunc(iw/2)*2)':'if(gt(ih,1080),1080,trunc(ih/2)*2)'\" "
                        + "-c:a aac -b:a 128k -ac 2 -movflags +faststart"
                        + progressArgs + "\"" + outputPath + "\"";
            }
        }
    }

    internal class CompressProgressInfo
    {
        public double Fraction;     // 0..1，未知总时长时为 -1
        public double SpeedX;       // 例如 2.4x
        public long CurrentBytes;   // 当前输出文件体积
        public double ElapsedSec;
        public double EtaSec;       // -1 表示未知
        public string StatusText;
    }

    internal class CompressResult
    {
        public string OutputPath;
        public long OrigSize;
        public long CompressedSize;
        public bool UsedCompressed; // 若压缩后反而比原 MP4 更大，自动回退原文件
        public string Summary;
    }

    internal static class FfmpegCompressor
    {
        [DllImport("ntdll.dll")]
        static extern int NtSuspendProcess(IntPtr processHandle);

        [DllImport("ntdll.dll")]
        static extern int NtResumeProcess(IntPtr processHandle);

        public static readonly CompressionPresetInfo[] Presets = new[]
        {
            new CompressionPresetInfo { Id = "balanced", Name = "标准平衡 (1080p · 推荐)", Description = "H.264 CRF 23 + 1080p 上限 + faststart，画质体积均衡" },
            new CompressionPresetInfo { Id = "wechat",   Name = "微信轻快 (720p · 极小)",  Description = "H.264 CRF 26 + 720p 上限 + AAC 96k，手机秒开省流" },
            new CompressionPresetInfo { Id = "high",     Name = "高清保留 (原画 · CRF20)", Description = "保持原始分辨率，轻度压缩并确保浏览器兼容" },
            new CompressionPresetInfo { Id = "remux",    Name = "极速转 MP4 (不重编码)",   Description = "仅重新封装为 MP4 + faststart，秒级完成" }
        };

        public static CompressionPresetInfo GetPreset(string id)
        {
            foreach (var p in Presets)
            {
                if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            }
            return Presets[0];
        }

        public static string FindFfmpeg(string configuredPath)
        {
            if (!string.IsNullOrEmpty(configuredPath) && File.Exists(configuredPath))
                return configuredPath;

            var candidates = new List<string>();
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string srcDir = AppPaths.GetSourceDir();
            candidates.Add(Path.Combine(baseDir, "ffmpeg.exe"));
            candidates.Add(Path.Combine(baseDir, @"bin\ffmpeg.exe"));
            candidates.Add(Path.Combine(baseDir, @"ffmpeg\ffmpeg.exe"));
            if (!string.IsNullOrEmpty(srcDir))
            {
                candidates.Add(Path.Combine(srcDir, "ffmpeg.exe"));
                candidates.Add(Path.Combine(srcDir, @"bin\ffmpeg.exe"));
                candidates.Add(Path.Combine(srcDir, @"ffmpeg\ffmpeg.exe"));
                candidates.Add(Path.Combine(srcDir, @"ffmpeg\bin\ffmpeg.exe"));
            }

            // 环境变量 PATH
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                string d = dir.Trim().Trim('"');
                if (string.IsNullOrEmpty(d)) continue;
                try { candidates.Add(Path.Combine(d, "ffmpeg.exe")); } catch { }
            }

            // 常见固定位置（Scoop / Chocolatey / 手动解压）
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(userProfile, @"scoop\shims\ffmpeg.exe"));
            candidates.Add(@"C:\ProgramData\chocolatey\bin\ffmpeg.exe");
            candidates.Add(@"C:\ffmpeg\bin\ffmpeg.exe");
            candidates.Add(@"D:\ffmpeg\bin\ffmpeg.exe");
            candidates.Add(Path.Combine(localApp, @"Microsoft\WinGet\Links\ffmpeg.exe"));

            foreach (string c in candidates)
            {
                try { if (File.Exists(c)) return c; } catch { }
            }

            // WinGet Packages 浅扫
            try
            {
                string wingetPkg = Path.Combine(localApp, @"Microsoft\WinGet\Packages");
                if (Directory.Exists(wingetPkg))
                {
                    foreach (string pkgDir in Directory.GetDirectories(wingetPkg, "*FFmpeg*"))
                    {
                        var found = Directory.GetFiles(pkgDir, "ffmpeg.exe", SearchOption.AllDirectories);
                        if (found.Length > 0) return found[0];
                    }
                }
            }
            catch { }

            return null;
        }

        public static CompressResult CompressVideo(
            string ffmpegExe,
            string inputPath,
            string presetId,
            ManualResetEventSlim pauseGate,
            CancellationToken ct,
            Action<CompressProgressInfo> onProgress,
            Action<string> onLog)
        {
            if (string.IsNullOrEmpty(ffmpegExe) || !File.Exists(ffmpegExe))
                throw new Exception("未找到 ffmpeg.exe，请在设置中指定路径或安装 FFmpeg。");

            var origInfo = new FileInfo(inputPath);
            if (!origInfo.Exists) throw new FileNotFoundException("源文件不存在", inputPath);

            var preset = GetPreset(presetId);
            string tempDir = Path.Combine(Path.GetTempPath(), "AltareVideoShare");
            Directory.CreateDirectory(tempDir);
            CleanupStaleTempFiles(tempDir);
            string outPath = Path.Combine(tempDir, "cmp_" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".mp4");
            string args = preset.BuildArgs(inputPath, outPath);

            if (onLog != null)
            {
                onLog(string.Format("启动 FFmpeg 压缩（预设：{0}）", preset.Name));
                onLog("命令: \"" + ffmpegExe + "\" " + args);
            }

            double totalDurationSec = -1;
            bool inputVideoDetected = false;
            bool inputIsH264Compatible = false;
            var durationRegex = new Regex(@"Duration:\s*(\d{2}):(\d{2}):(\d{2})\.(\d{2})", RegexOptions.Compiled);
            var errTail = new StringBuilder();
            var sw = Stopwatch.StartNew();

            var psi = new ProcessStartInfo(ffmpegExe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            object suspendLock = new object();
            bool suspended = false;
            Process proc = null;

            try
            {
                proc = Process.Start(psi);
                if (proc == null) throw new Exception("无法启动 ffmpeg 进程");

                // 后台监控暂停与取消信号
                var monitorDone = new ManualResetEventSlim(false);
                var monitorThread = new Thread(() =>
                {
                    while (!monitorDone.IsSet)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            lock (suspendLock)
                            {
                                try
                                {
                                    if (suspended) { NtResumeProcess(proc.Handle); suspended = false; }
                                    if (!proc.HasExited) proc.Kill();
                                }
                                catch { }
                            }
                            break;
                        }
                        if (pauseGate != null)
                        {
                            bool shouldPause = !pauseGate.IsSet;
                            lock (suspendLock)
                            {
                                if (shouldPause && !suspended)
                                {
                                    try { if (!proc.HasExited) { NtSuspendProcess(proc.Handle); suspended = true; } } catch { }
                                }
                                else if (!shouldPause && suspended)
                                {
                                    try { if (!proc.HasExited) { NtResumeProcess(proc.Handle); suspended = false; } } catch { }
                                }
                            }
                        }
                        Thread.Sleep(120);
                    }
                });
                monitorThread.IsBackground = true;
                monitorThread.Start();

                // 异步读取 stderr（提取总时长 & 输入视频编码格式 & 错误信息）
                var stderrDone = new ManualResetEventSlim(false);
                var stderrThread = new Thread(() =>
                {
                    try
                    {
                        string line;
                        while ((line = proc.StandardError.ReadLine()) != null)
                        {
                            if (totalDurationSec < 0)
                            {
                                var m = durationRegex.Match(line);
                                if (m.Success)
                                {
                                    int hh = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                                    int mm = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                                    int ss = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                                    int cs = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
                                    totalDurationSec = hh * 3600 + mm * 60 + ss + cs / 100.0;
                                    if (onLog != null)
                                        onLog(string.Format("检测到视频时长：{0}", FormatUtil.FormatDuration(totalDurationSec)));
                                }
                            }
                            if (!inputVideoDetected && line.IndexOf("Video:", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                inputVideoDetected = true;
                                inputIsH264Compatible =
                                    line.IndexOf("h264", StringComparison.OrdinalIgnoreCase) >= 0
                                    && line.IndexOf("yuv420p", StringComparison.OrdinalIgnoreCase) >= 0
                                    && line.IndexOf("10le", StringComparison.OrdinalIgnoreCase) < 0;
                            }
                            if (errTail.Length > 4000) errTail.Remove(0, 2000);
                            errTail.AppendLine(line);
                        }
                    }
                    catch { }
                    finally { stderrDone.Set(); }
                });
                stderrThread.IsBackground = true;
                stderrThread.Start();

                // 主循环读取 -progress pipe:1 键值对
                long outTimeUs = 0;
                long curBytes = 0;
                double speedX = 0;
                string pLine;
                while ((pLine = proc.StandardOutput.ReadLine()) != null)
                {
                    int eq = pLine.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = pLine.Substring(0, eq).Trim();
                    string v = pLine.Substring(eq + 1).Trim();

                    if (k == "out_time_us" || k == "out_time_ms")
                    {
                        long us;
                        if (long.TryParse(v, out us) && us >= 0) outTimeUs = us;
                    }
                    else if (k == "total_size")
                    {
                        long b;
                        if (long.TryParse(v, out b) && b >= 0) curBytes = b;
                    }
                    else if (k == "speed")
                    {
                        string num = v.Replace("x", "").Trim();
                        double sp;
                        if (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out sp))
                            speedX = sp;
                    }
                    else if (k == "progress")
                    {
                        double elapsed = sw.Elapsed.TotalSeconds;
                        double outSec = outTimeUs / 1000000.0;
                        double frac = (totalDurationSec > 0.1) ? Math.Min(1.0, Math.Max(0.0, outSec / totalDurationSec)) : -1;
                        double eta = -1;
                        if (totalDurationSec > 0.1 && speedX > 0.01)
                            eta = Math.Max(0, (totalDurationSec - outSec) / speedX);
                        else if (frac > 0.02 && elapsed > 0.5)
                            eta = elapsed * (1.0 - frac) / frac;

                        if (onProgress != null)
                        {
                            onProgress(new CompressProgressInfo
                            {
                                Fraction = (v == "end") ? 1.0 : frac,
                                SpeedX = speedX,
                                CurrentBytes = curBytes,
                                ElapsedSec = elapsed,
                                EtaSec = (v == "end") ? 0 : eta,
                                StatusText = string.Format("FFmpeg 压缩中 · 已输出 {0}（速率 {1:F1}x）",
                                    FormatUtil.FormatBytes(curBytes), speedX)
                            });
                        }
                    }
                }

                proc.WaitForExit();
                stderrDone.Wait(3000);
                monitorDone.Set();
                monitorThread.Join(1000);

                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ct);

                if (proc.ExitCode != 0 || !File.Exists(outPath))
                {
                    string tail = errTail.ToString().Trim();
                    if (tail.Length > 600) tail = tail.Substring(tail.Length - 600);
                    throw new Exception(string.Format("FFmpeg 压缩失败（退出码 {0}）：\n{1}", proc.ExitCode, tail));
                }

                long cmpSize = new FileInfo(outPath).Length;
                if (cmpSize <= 0)
                    throw new Exception("FFmpeg 输出了空文件");

                // 智能判定：仅当原本就是浏览器兼容的 H.264 + yuv420p MP4 且压缩后未变小时才自动改用原文件；
                // 若原 MP4 是 HEVC/H.265 或 10-bit 等不兼容编码，必须保留转码结果以确保手机/浏览器正常播放。
                bool origIsMp4 = string.Equals(Path.GetExtension(inputPath), ".mp4", StringComparison.OrdinalIgnoreCase);
                bool canFallbackOrig = !inputVideoDetected || inputIsH264Compatible;
                if (origIsMp4 && canFallbackOrig && cmpSize >= origInfo.Length && preset.Id != "remux")
                {
                    TryDelete(outPath);
                    string msg = string.Format("压缩后体积（{0}）未小于原 MP4（{1}），自动改用原文件上传",
                        FormatUtil.FormatBytes(cmpSize), FormatUtil.FormatBytes(origInfo.Length));
                    if (onLog != null) onLog(msg);
                    return new CompressResult
                    {
                        OutputPath = inputPath,
                        OrigSize = origInfo.Length,
                        CompressedSize = origInfo.Length,
                        UsedCompressed = false,
                        Summary = msg
                    };
                }

                double savePct = origInfo.Length > 0 ? (1.0 - (double)cmpSize / origInfo.Length) * 100.0 : 0;
                string summary = string.Format("压缩完成：{0} → {1}（{2}），耗时 {3}",
                    FormatUtil.FormatBytes(origInfo.Length),
                    FormatUtil.FormatBytes(cmpSize),
                    savePct >= 0 ? string.Format("节省 {0:F0}%", savePct) : string.Format("转封装 MP4"),
                    FormatUtil.FormatDuration(sw.Elapsed.TotalSeconds));
                if (onLog != null) onLog(summary);

                return new CompressResult
                {
                    OutputPath = outPath,
                    OrigSize = origInfo.Length,
                    CompressedSize = cmpSize,
                    UsedCompressed = true,
                    Summary = summary
                };
            }
            catch
            {
                TryDelete(outPath);
                throw;
            }
            finally
            {
                if (proc != null)
                {
                    lock (suspendLock)
                    {
                        try
                        {
                            if (suspended && !proc.HasExited) { NtResumeProcess(proc.Handle); suspended = false; }
                            if (!proc.HasExited) proc.Kill();
                        }
                        catch { }
                    }
                    proc.Dispose();
                }
            }
        }

        static void CleanupStaleTempFiles(string tempDir)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddHours(-24);
                foreach (string f in Directory.GetFiles(tempDir, "cmp_*.mp4"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f);
                    }
                    catch { }
                }
            }
            catch { }
        }

        public static void TryDelete(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }
}
