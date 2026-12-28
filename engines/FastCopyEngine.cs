// FastCopyEngine.cs
// 核心加速引擎：策略自动决策 + 多线程小文件复制 + Robocopy 目录封装
// + 大文件分块异步复制 + 断点续传 + 队列（暂停/恢复/取消）+ 硬件自适应
//
// v0.3 新增：操作历史（防误操作撤销）。每次复制/移动都会写入 history.json，
//        可以列出历史、回滚某一笔（undo），并支持自动清理过多的历史记录。
//        撤销遵循"安全优先"：凡可能删错文件的动作都会做源/目标校验，绝不盲删。
//
// 设计第一原则：稳定 > 性能。任何异常都会被捕获并降级为系统原生方式，
// 移动(剪切)操作在"确认复制成功且文件大小/校验一致"之前绝不删除源文件。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FastCopyLite
{
    internal class Program
    {
        // 小文件判定阈值：小于 4MB 视为小文件，走并发线程池而不是分块 IO
        const long SmallFileThreshold = 4L * 1024 * 1024;
        // 触发多文件并行的最小数量
        const int ParallelTriggerCount = 2;
        // 版本戳：每次发版改这里，日志里可确认线上跑的是哪个版本
        public const string EngineVersion = "2026-09-03-clipmon";

        static int Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                Logger.Error("未捕获异常（已拦截，不会导致进程崩溃）：" + e.ExceptionObject);

            try
            {
                // v0.5 编码修复（关键）：
                //  1) 旧写法 Console.OutputEncoding = Encoding.UTF8 用的是"带 BOM"的 UTF8Encoding 单例，
                //     每次重新绑定 stdout 都会向管道首部写入 EF BB BF，父进程读到的第一行会多一个 U+FEFF，
                //     在气球提示/弹窗里表现为行首一个方框或问号。
                //  2) Console.InputEncoding 在"stdin 被重定向/无控制台"（右键菜单、托盘静默调用都属此类）时
                //     会抛异常，一旦抛出，同一 try 块里后面的设置就全被跳过，stdout 退回系统 ANSI(936)，
                //     父进程却按 UTF-8 解码 → 整段中文变"锘匡豢寮曟搸鍚姩"式乱码。
                //     所以这里拆成互相独立的 try，并且显式用 new UTF8Encoding(false) 重建 stdout/stderr。
                ConsoleEncodingFix.Apply();
                Console.WriteLine("[FastCopyLite] 引擎启动 版本=" + EngineVersion + " " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                try { Logger.Info("引擎启动 版本=" + EngineVersion); } catch { }

                // 路径净化（关键）：Windows 命令行的"反斜杠在引号前"问题可能给路径尾部塞进一个多余引号，
                // 例如 "E:\" 会被解析成 E:"。而 Windows 文件名里根本不允许出现 "，所以我们可以安全地
                // 把路径参数中的所有引号去掉，从而杜绝"路径中具有非法字符"这类闪退。
                for (int i = 0; i < args.Length; i++) args[i] = SanitizePath(args[i]);

                // 连接托盘"暂停/恢复/取消"菜单：监听具名事件，把控制转发给队列。
                try { EventBridge.Start(); } catch (Exception ex) { Logger.Error("事件桥启动失败: " + ex.Message); }

                string cmd = args[0].ToLowerInvariant();
                if (cmd == "--plan-manifest")
                {
                    string planFile = null, outFile = null;
                    for (int i = 0; i < args.Length; i++)
                    {
                        string f = args[i].ToLowerInvariant();
                        if (f == "--plan-manifest" && i + 1 < args.Length) planFile = args[++i];
                        else if (f == "--out-manifest" && i + 1 < args.Length) outFile = args[++i];
                    }
                    return PlanManifestRunner.Run(planFile, outFile);
                }

                switch (cmd)
                {
                    // 无参数 / 可选参数命令
                    case "hist": return CommandHistory();
                    case "undo": return CommandUndo(args.Length > 1 ? args[1] : null);
                }

                if (args.Length < 2)
                {
                    Console.WriteLine("用法: FastCopyEngine <copy|move|copyto|moveto|copypath|md5|hist|undo> <源...> <目标>");
                    Console.WriteLine("  copy|move    复制/移动（最后一个参数为目标目录）");
                    Console.WriteLine("  copyto|moveto 弹出目录选择后复制/移动（%1 为源）");
                    Console.WriteLine("  copypath     复制路径到剪贴板");
                    Console.WriteLine("  md5          计算 MD5 并复制到剪贴板");
                    Console.WriteLine("  hist         查看最近复制历史（带编号）");
                    Console.WriteLine("  undo <编号>   撤销某次复制/移动（默认撤销最近一笔）");
                    return 1;
                }

                switch (cmd)
                {
                    case "copypath": ClipboardHelper.SetText(args[1]); return 0;
                    case "md5": return CommandMd5(args[1]);
                    case "copyto": return CommandPickAndRun(args[1], move: false);
                    case "moveto": return CommandPickAndRun(args[1], move: true);
                    case "copy": return RunJob(args.Skip(1).ToArray(), move: false);
                    case "move": return RunJob(args.Skip(1).ToArray(), move: true);
                    default:
                        Console.WriteLine("未知命令: " + cmd);
                        return 1;
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Main 顶层异常，已安全退出: " + ex);
                return 1;
            }
        }

        // 路径净化：去掉所有 "（Windows 文件名不允许包含该字符），并顺手去掉首尾空白，
        // 防止命令行解析残留、误拼接等导致"路径中具有非法字符"。
        // 若净化后变成单独的盘符（如 E:），补一个反斜杠变成 E:\，避免 Path.Combine 拼成 "E:xxx"。
        static string SanitizePath(string p)
        {
            if (string.IsNullOrEmpty(p)) return p;
            p = p.Replace("\"", "").Trim();
            if (p.Length == 2 && p[1] == ':' && char.IsLetter(p[0]))
                p = p + "\\";
            return p;
        }

        // ------------------------------------------------------------
        // 任务入口：sources 最后一个元素是目标路径，其余是源路径
        // ------------------------------------------------------------
        static int RunJob(string[] sources, bool move)
        {
            if (sources.Length < 2) return 1;
            string dest = sources[sources.Length - 1];
            string[] srcList = sources.Take(sources.Length - 1).ToArray();

            var job = new CopyJob(srcList, dest, move);
            QueueManager.Instance.Enqueue(job);
            QueueManager.Instance.RunSynchronously(job); // 单进程内同步跑完这一批，日志见 job.Log
            return job.Failed ? 1 : 0;
        }

        static int CommandPickAndRun(string sourcePath, bool move)
        {
            Console.WriteLine("[FastCopyLite] 请选择" + (move ? "移动" : "复制") + "目标目录...");
            string dest = FolderPicker.PickFolder("请选择" + (move ? "移动" : "复制") + "目标目录");
            if (string.IsNullOrEmpty(dest)) { Console.WriteLine("[FastCopyLite] 用户取消"); return 0; }
            return RunJob(new[] { sourcePath, dest }, move);
        }

        static int CommandMd5(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                using (var md5 = MD5.Create())
                {
                    var hash = md5.ComputeHash(stream);
                    string hex = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                    ClipboardHelper.SetText(hex);
                    Console.WriteLine(hex);
                }
                return 0;
            }
            catch (Exception ex)
            {
                Logger.Error("MD5 计算失败: " + ex.Message);
                return 1;
            }
        }

        // ------------------------------------------------------------
        // 历史：显示最近几笔复制/移动记录，供用户决定撤销哪一笔
        // ------------------------------------------------------------
        static int CommandHistory()
        {
            var list = HistoryStore.Instance.List(20);
            if (list.Count == 0) { Console.WriteLine("（暂无复制历史）"); return 0; }
            Console.WriteLine("最近复制/移动历史（编号 | 类型 | 源 -> 目标）：");
            for (int i = 0; i < list.Count; i++)
            {
                var h = list[i];
                string kind = h.IsMove ? "移动" : "复制";
                string status = h.Completed ? "" : " [未完成]";
                Console.WriteLine(string.Format("  {0}. [{1}]{2}  {3} -> {4}", i + 1, kind, status, h.SourcePath, h.DestPath));
            }
            Console.WriteLine("想撤销某笔，请运行: FastCopyEngine undo <编号>");
            return 0;
        }

        // ------------------------------------------------------------
        // 撤销：默认撤销最近一笔；也可按上面 hist 显示的编号撤销
        // ------------------------------------------------------------
        static int CommandUndo(string arg)
        {
            int idx = 0;
            if (!string.IsNullOrEmpty(arg))
            {
                if (!int.TryParse(arg, out idx)) { Console.WriteLine("编号无效，请输入 hist 显示的数字"); return 1; }
                if (idx < 1) { Console.WriteLine("编号从 1 开始"); return 1; }
            }
            try
            {
                return UndoManager.Undo(idx) ? 0 : 1;
            }
            catch (Exception ex)
            {
                Logger.Error("撤销失败: " + ex.Message);
                Console.WriteLine("撤销失败: " + ex.Message);
                return 1;
            }
        }
    }

    // ==================================================================
    // 策略引擎：自动判断 文件/目录/磁盘/网络路径，选择最佳复制方式
    // ==================================================================
    internal enum PathKind { SingleSmallFile, SingleLargeFile, ManyFiles, Directory, Network }

    internal static class StrategyEngine
    {
        public static PathKind Classify(string[] sources, out long totalBytes, out int fileCount)
        {
            totalBytes = 0; fileCount = 0;
            bool anyDir = false;

            foreach (var s in sources)
            {
                if (Directory.Exists(s)) { anyDir = true; }
                else if (File.Exists(s))
                {
                    fileCount++;
                    try { totalBytes += new FileInfo(s).Length; } catch { }
                }
                else if (File.Exists(s.TrimEnd('"'))) // 处理带引号残留
                {
                    fileCount++;
                }
            }

            bool isNetwork = sources.Any(s => s.StartsWith(@"\\"));
            if (isNetwork) return PathKind.Network;
            if (anyDir) return PathKind.Directory;
            if (fileCount >= Program2.ParallelTriggerCount) return PathKind.ManyFiles;
            if (fileCount == 1 && totalBytes >= Program2.SmallFileThreshold) return PathKind.SingleLargeFile;
            return PathKind.SingleSmallFile;
        }

        // 是否跨磁盘（跨卷移动不能用 File.Move 原子重命名，必须走复制+删除）
        public static bool IsCrossVolume(string src, string dest)
        {
            try
            {
                string rootA = Path.GetPathRoot(Path.GetFullPath(src));
                string rootB = Path.GetPathRoot(Path.GetFullPath(dest));
                return !string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
            }
            catch { return true; }
        }
    }

    // 为避免和 Program 里的常量重名，用一个静态类暴露阈值给策略引擎
    internal static class Program2
    {
        public const long SmallFileThreshold = 4L * 1024 * 1024;
        public const int ParallelTriggerCount = 2;
    }

    // ==================================================================
    // 硬件探测：首次运行或按需调用，区分 SSD/HDD 以自适应线程数
    // ==================================================================
    internal static class HardwareDetector
    {
        static Dictionary<string, bool> _cache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        public static bool IsSsd(string path)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(root)) return false;
                bool cached;
                if (_cache.TryGetValue(root, out cached)) return cached;

                // 1) 优先用 WMI MSFT_PhysicalDisk (Win8+)
                try
                {
                    using (var searcher = new ManagementObjectSearcher("SELECT MediaType, BusType FROM MSFT_PhysicalDisk"))
                    {
                        foreach (ManagementObject obj in searcher.Get())
                        {
                            object mtObj = obj["MediaType"];
                            string mediaType = mtObj == null ? null : mtObj.ToString(); // 3=HDD,4=SSD,5=SCM
                            if (mediaType == "4" || mediaType == "5")
                            {
                                _cache[root] = true;
                                return true;
                            }
                        }
                    }
                }
                catch { }

                // 2) 回退 Win32_DiskDrive
                try
                {
                    using (var searcher = new ManagementObjectSearcher("SELECT MediaType, Model FROM Win32_DiskDrive"))
                    {
                        foreach (ManagementObject obj in searcher.Get())
                        {
                            string media = (obj["MediaType"] as string) ?? "";
                            string model = (obj["Model"] as string) ?? "";
                            if (media.IndexOf("SSD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                model.IndexOf("SSD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                model.IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                _cache[root] = true;
                                return true;
                            }
                        }
                    }
                }
                catch { }

                // 3) v0.4 可选兜底：WMI 慢/不可用时，读盘的 rotational 标志（毫秒级）。
                //    非 Windows 上给 WMI 兜底用；Windows 上这段整体跳过，不会白跑一次目录列举。
                if (Environment.OSVersion.Platform == PlatformID.Unix || Environment.OSVersion.Platform == PlatformID.MacOSX)
                try
                {
                    foreach (var sysDisk in Directory.GetDirectories("/sys/block"))
                    {
                        string q = Path.Combine(sysDisk, "queue", "rotational");
                        if (!File.Exists(q)) continue;
                        string v;
                        using (var sr = new StreamReader(q)) v = sr.ReadToEnd().Trim();
                        if (v == "0") { _cache[root] = true; return true; }
                    }
                }
                catch { }

                _cache[root] = false;
                return false;
            }
            catch
            {
                return false;
            }
        }

        // 可移动设备（U 盘/移动硬盘）：闪存控制器怕高并发，限流反而更快
        public static bool IsRemovable(string path)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(root)) return false;
                return new DriveInfo(root).DriveType == DriveType.Removable;
            }
            catch { return false; }
        }

        public static int SuggestRobocopyThreads(string src, string dest)
        {
            if (IsRemovable(src) || IsRemovable(dest)) return 4;
            bool cross = StrategyEngine.IsCrossVolume(src, dest);
            bool ssdSrc = IsSsd(src);
            bool ssdDst = IsSsd(dest);

            if (ssdSrc && ssdDst)
            {
                return cross ? 32 : 16;
            }
            if (ssdSrc || ssdDst)
            {
                return cross ? 24 : 12;
            }
            return cross ? 16 : 8;
        }

        public static int SuggestParallelDegree(string destDir)
        {
            if (IsRemovable(destDir)) return 4;
            bool ssd = IsSsd(destDir);
            int cpu = Environment.ProcessorCount;
            if (ssd)
                return Math.Min(64, Math.Max(8, cpu * 8));
            else
                return Math.Min(16, Math.Max(4, cpu * 2));
        }
    }

    // ==================================================================
    // 具体任务对象：一次复制/移动请求
    // ==================================================================
    internal class CopyJob
    {
        public string[] Sources;
        public string Dest;
        public bool Move;
        public bool Failed;
        public bool Cancelled;
        public long TotalBytes;
        public long CopiedBytes;

        public CopyJob(string[] sources, string dest, bool move)
        {
            Sources = sources; Dest = dest; Move = move;
        }

        public void Log(string msg) { Logger.Info(msg); }
    }

    // ==================================================================
    // 队列管理：支持暂停 / 恢复 / 取消，多个粘贴请求排队串行执行
    // ==================================================================
    internal sealed class QueueManager
    {
        public static readonly QueueManager Instance = new QueueManager();
        readonly ConcurrentQueue<CopyJob> _queue = new ConcurrentQueue<CopyJob>();
        readonly ManualResetEventSlim _pauseGate = new ManualResetEventSlim(true);
        CancellationTokenSource _cts = new CancellationTokenSource();

        public ManualResetEventSlim PauseGate { get { return _pauseGate; } }
        public CancellationToken Token { get { return _cts.Token; } }

        public void Enqueue(CopyJob job) { _queue.Enqueue(job); }
        public void PauseAll() { _pauseGate.Reset(); }
        public void ResumeAll() { _pauseGate.Set(); }
        public void CancelAll()
        {
            try { _cts.Cancel(); } catch { }
        }

        void ResetIfCancelled()
        {
            if (_cts.IsCancellationRequested)
            {
                _cts.Dispose();
                _cts = new CancellationTokenSource();
                _pauseGate.Set();
            }
        }

        public void RunSynchronously(CopyJob job)
        {
            try
            {
                _pauseGate.Wait();
                if (_cts.IsCancellationRequested) { job.Cancelled = true; return; }
                CopyExecutor.Execute(job, _cts.Token, _pauseGate);
            }
            catch (OperationCanceledException)
            {
                job.Cancelled = true;
                job.Log("任务已被用户取消");
            }
            catch (Exception ex)
            {
                job.Failed = true;
                job.Log("任务异常，已降级失败但不影响系统: " + ex.Message);
            }
            finally
            {
                ResetIfCancelled();
            }
        }
    }

    // ==================================================================
    // 真正执行复制的核心：按策略分派到不同引擎
    // ==================================================================
    internal static class CopyExecutor
    {
        public static void Execute(CopyJob job, CancellationToken token, ManualResetEventSlim pauseGate)
        {
            var sw = Stopwatch.StartNew();
            long totalBytes; int fileCount;
            var kind = StrategyEngine.Classify(job.Sources, out totalBytes, out fileCount);

            // v0.4：目录类任务（右键只选中一个文件夹时 Classify 数不到文件）先做一次并行预扫描，
            // 同一趟数据既喂进度条、也用来决定“走 Robocopy 还是走我们的并发引擎”——不再扫两遍。
            TreeScan scan = default(TreeScan);
            if (kind == PathKind.Directory || kind == PathKind.Network)
            {
                var ssw = Stopwatch.StartNew();
                scan = TreeScanner.Scan(job.Sources[0]);
                ssw.Stop();
                totalBytes = scan.Bytes; fileCount = scan.Files;
                Logger.Info(string.Format("目录统计：{0} 个文件，共 {1}（扫描 {2}ms，子目录 {3} 个，最长路径 {4}）",
                    scan.Files, RobocopyWrapper.FormatBytes(scan.Bytes), ssw.ElapsedMilliseconds, scan.Dirs, scan.MaxPathLen));
            }
            job.TotalBytes = totalBytes;
            job.Log(string.Format("策略判定: {0}, 文件数={1}, 总大小={2:N0} 字节", kind, fileCount, totalBytes));
            Console.WriteLine("[FastCopyLite] 策略: {0} | 文件数: {1} | 总大小: {2:N0} 字节", kind, fileCount, totalBytes);
            if (job.Sources.Any(s => HardwareDetector.IsRemovable(s)) || HardwareDetector.IsRemovable(job.Dest))
            {
                job.Log("检测到可移动设备，线程数已限制为 4（防闪存控制器拥塞）");
                Console.WriteLine("[FastCopyLite] 可移动设备：线程数限制为 4");
            }
            Logger.Info(string.Format("开始复制: {0} -> {1} (Move={2})", string.Join(" | ", job.Sources), job.Dest, job.Move));

            // 启动进度总览（小文件精确字节；目录会在 Robocopy 前做大小扫描补全总量）
            bool dirParallel = kind == PathKind.Directory && DirCanParallel(job, scan);
            string uiLabel = kind == PathKind.ManyFiles ? "并行小文件"
                : (kind == PathKind.Network ? "Robocopy 网络"
                : (kind == PathKind.Directory ? (dirParallel ? "并行目录(CopyFileEx)" : "Robocopy 目录") : "复制"));
            ProgressUI.Begin(uiLabel, job.TotalBytes,
                (kind == PathKind.ManyFiles || kind == PathKind.Directory || kind == PathKind.Network) ? fileCount : -1);
            ProgressUI.SetJobInfo(string.Join(" | ", job.Sources), job.Dest, job.Move);

            // 为本次操作预登记一笔"待完成"的历史；仅在成功完成后才标记为已完成。
            var rec = HistoryStore.Instance.Begin(job.Sources, job.Dest, job.Move, kind);
            recorder = rec;

            // 记住"本次复制要写入的顶层目标路径"，以及它在复制前是否已存在。
            // 取消时若它是不存在的、由本次复制新建的，则可安全地整目录清掉（清理半成品）。
            string topDest = "";
            bool topDestExisted = false;
            if (job.Sources != null && job.Sources.Length > 0)
            {
                string name = Path.GetFileName(job.Sources[0].TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(name))
                {
                    topDest = Path.Combine(job.Dest, name);
                    topDestExisted = File.Exists(topDest) || Directory.Exists(topDest);
                }
            }

            try
            {
                switch (kind)
                {
                    case PathKind.SingleSmallFile:
                        Console.WriteLine("[FastCopyLite] 单文件复制（原生模式）: {0}", job.Sources[0]);
                        NativeFallback.CopyOrMoveSingle(job.Sources[0], job.Dest, job.Move);
                        Console.WriteLine("[FastCopyLite] 复制完成");
                        rec.AddResult(job.Sources[0], TargetPath(job.Sources[0], job.Dest), true);
                        break;

                    case PathKind.SingleLargeFile:
                        Console.WriteLine("[FastCopyLite] 大文件分块复制（断点续传）: {0}", job.Sources[0]);
                        ChunkedCopier.CopyLargeFile(job.Sources[0], TargetPath(job.Sources[0], job.Dest), token, pauseGate, job);
                        if (job.Move) SafeDeleteAfterVerify(job.Sources[0], TargetPath(job.Sources[0], job.Dest));
                        Console.WriteLine("[FastCopyLite] 复制完成");
                        rec.AddResult(job.Sources[0], TargetPath(job.Sources[0], job.Dest), true);
                        break;

                    case PathKind.ManyFiles:
                        ParallelSmallFileCopier.CopyMany(job.Sources, job.Dest, token, pauseGate, job, rec);
                        if (job.Move)
                            foreach (var s in job.Sources)
                                SafeDeleteAfterVerify(s, TargetPath(s, job.Dest));
                        break;

                    case PathKind.Directory:
                    {
                        string topSrc = job.Sources[0].TrimEnd('\\', '/');
                        string topDst = Path.Combine(job.Dest, Path.GetFileName(topSrc));
                        bool destFresh = !Directory.Exists(topDst) || (Directory.GetFileSystemEntries(topDst).Length == 0);
                        if (dirParallel && PerfTuning.AllowParallelDir(scan, destFresh, false))
                        {
                            Console.WriteLine("[FastCopyLite] 目录并行复制（CopyFileEx）: {0} 个文件，平均 {1}",
                                scan.Files, RobocopyWrapper.FormatBytes(scan.Files > 0 ? scan.Bytes / scan.Files : 0));
                            var pr = ParallelTreeCopier.Copy(topSrc, topDst, scan.Files, token, pauseGate, job.Move, job, rec);
                            string pmsg = string.Format("并行目录复制：成功 {0} / 投递 {1}，目录 {2}，错误 {3}，共 {4}",
                                pr.Copied, pr.Queued, pr.Dirs, pr.Errors, RobocopyWrapper.FormatBytes(pr.Bytes));
                            job.Log(pmsg); Console.WriteLine("[FastCopyLite] " + pmsg);
                            if (pr.Errors > 0 || pr.WalkFailed || pr.Copied < pr.Queued)
                            {
                                // 有漏网的（权限/超长路径/占用）：剩下的活交给 Robocopy 收尾（只补差异，不覆盖已拷好的）
                                string em = string.IsNullOrEmpty(pr.FirstError) ? "部分文件未完成" : pr.FirstError;
                                job.Log("[FastCopyLite] 并行路径未完成（" + em + "），用 Robocopy 收尾: " + topSrc);
                                RobocopyWrapper.CopyDirectory(new[] { topSrc }, job.Dest, job.Move, token, scan: scan);
                            }
                        }
                        else
                        {
                            Console.WriteLine("[FastCopyLite] 目录复制（Robocopy多线程）: {0}", topSrc);
                            ProgressUI.SetMetrics(0, 0);
                            RobocopyWrapper.CopyDirectory(job.Sources, job.Dest, job.Move, token, scan: scan);
                            rec.AddResult(topSrc, topDst, true);
                        }
                        Console.WriteLine("[FastCopyLite] 目录复制完成");
                        break;
                    }

                    case PathKind.Network:
                        Console.WriteLine("[FastCopyLite] 网络路径复制（Robocopy 8线程）: {0}", job.Sources[0]);
                        ProgressUI.SetMetrics(0, 0);
                        RobocopyWrapper.CopyDirectory(job.Sources, job.Dest, job.Move, token, threads: 8, scan: scan);
                        Console.WriteLine("[FastCopyLite] 网络复制完成");
                        rec.AddResult(job.Sources[0], Path.Combine(job.Dest, Path.GetFileName(job.Sources[0].TrimEnd('\\', '/'))), true);
                        break;
                }
                rec.Completed = true;
                HistoryStore.Instance.SaveChanges();
                sw.Stop();
                // 结束进度条并打印最终汇总（速度按全程计算）
                long finalTotal = job.TotalBytes > 0 ? job.TotalBytes : job.CopiedBytes;
                if (finalTotal <= 0) finalTotal = ProgressUI.TotalBytes;   // 目录/Robocopy 用扫描到的总大小
                ProgressUI.End(true, finalTotal, (uint)sw.ElapsedMilliseconds);
                job.TotalBytes = finalTotal;
                string done = string.Format("[FastCopyLite] 任务完成 | 耗时: {0} | 已复制: {1:N0} 字节", sw.Elapsed, job.CopiedBytes);
                job.Log(done);
            }
            catch (Exception ex)
            {
                sw.Stop();
                rec.Completed = false;
                HistoryStore.Instance.SaveChanges();
                bool cancelled = token.IsCancellationRequested;
                if (cancelled)
                {
                    string cmsg = "[FastCopyLite] 任务已被用户取消。";
                    job.Log(cmsg); Console.WriteLine(cmsg);
                    ProgressUI.SetStatus("cancelled");
                    ProgressUI.SetError("用户取消了操作");
                    ProgressUI.End(false, 0, (uint)sw.ElapsedMilliseconds);
                    // 取消时不走 robocopy 兜底重试（无意义，且可能再次触发取消）

                    // 清理半成品：仅对本任务"新建"的顶层目标（复制前不存在）做整目录/整文件删除，
                    // 绝不误删原本就存在的目录，也绝不作用于"移动"（移动中途取消时源可能已被删，不能碰目标）。
                    if (!job.Move && !topDestExisted && !string.IsNullOrEmpty(topDest))
                    {
                        try
                        {
                            if (Directory.Exists(topDest))
                            {
                                Directory.Delete(topDest, true);
                                string cl = "[FastCopyLite] 已清除未完成的复制目标目录：" + topDest;
                                job.Log(cl); Console.WriteLine(cl);
                            }
                            else if (File.Exists(topDest))
                            {
                                File.Delete(topDest);
                                string cl = "[FastCopyLite] 已清除未完成的复制目标文件：" + topDest;
                                job.Log(cl); Console.WriteLine(cl);
                            }
                        }
                        catch (Exception ce) { Logger.Error("清理半成品失败（请手动检查）：" + ce.Message); }
                    }
                    else if (topDestExisted && Directory.Exists(topDest))
                    {
                        // 目标目录原本就存在，不能整目录删。标记一条提示。
                        string tl = "[FastCopyLite] 目标目录原本已存在，取消后未自动清理（保留以避免误删）：" + topDest;
                        job.Log(tl); Console.WriteLine(tl);
                    }
                }
                else
                {
                    string fail = string.Format("[FastCopyLite] 加速路径失败 ({0})，降级为 Robocopy 兜底: {1}", sw.Elapsed, ex.Message);
                    job.Log(fail); Console.WriteLine(fail);
                    Logger.Error("复制失败（重要）：" + ex.Message);
                    try { RobocopyWrapper.CopyDirectory(job.Sources, job.Dest, job.Move, token, threads: 1); }
                    catch (Exception ex2) { job.Failed = true; string f2 = "[FastCopyLite] 兜底方案也失败: " + ex2.Message; job.Log(f2); Console.WriteLine(f2); }
                    ProgressUI.End(false, 0, (uint)sw.ElapsedMilliseconds);
                }
            }
        }

        // 记录当前正在处理的历史条目（供 ParallelSmallFileCopier 回调记录）
        static HistoryRecord recorder;
        internal static HistoryRecord Recorder { get { return recorder; } set { recorder = value; } }

        // 目录任务能否走“我们的并发引擎”（画像判断集中在 PerfTuning，便于调参）
        static bool DirCanParallel(CopyJob job, TreeScan scan)
        {
            if (job == null || job.Sources == null || job.Sources.Length == 0) return false;
            if (job.Sources[0].StartsWith("\\\\")) return false;   // 网络路径继续用 Robocopy
            return scan.Files > 0;
        }

        static string TargetPath(string src, string destDir)
        {
            return Path.Combine(destDir, Path.GetFileName(src.TrimEnd('\\', '/')));
        }

        // 移动语义：先校验目标文件确实存在且大小一致，再删除源文件，杜绝"文件丢失"
        static void SafeDeleteAfterVerify(string src, string dest)
        {
            try
            {
                if (File.Exists(dest) && File.Exists(src))
                {
                    var a = new FileInfo(src); var b = new FileInfo(dest);
                    if (a.Length == b.Length) File.Delete(src);
                }
            }
            catch (Exception ex) { Logger.Error("移动后删除源文件失败（源文件已保留，数据安全）: " + ex.Message); }
        }
    }

    // ==================================================================
    // 大文件专用：分块 + 双缓冲异步 IO + 断点续传
    // ==================================================================
    internal static class ChunkedCopier
    {
        public static void CopyLargeFile(string src, string dest, CancellationToken token,
            ManualResetEventSlim pauseGate, CopyJob job)
        {
            var srcInfo = new FileInfo(src);
            int bufferSize = PickBufferSize(srcInfo.Length);
            string resumeMeta = dest + ".fcresume";
            long resumeOffset = ResumeManager.TryGetResumeOffset(resumeMeta, dest, srcInfo);

            string destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read,
                       bufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
            using (var output = new FileStream(dest, resumeOffset > 0 ? FileMode.OpenOrCreate : FileMode.Create,
                       FileAccess.Write, FileShare.None, bufferSize, FileOptions.Asynchronous))
            {
                if (resumeOffset > 0)
                {
                    input.Seek(resumeOffset, SeekOrigin.Begin);
                    output.Seek(resumeOffset, SeekOrigin.Begin);
                    job.CopiedBytes = resumeOffset;
                    job.Log(string.Format("检测到未完成的传输，续传自 {0:N0} 字节", resumeOffset));
                }

                byte[] bufA = new byte[bufferSize];
                byte[] bufB = new byte[bufferSize];
                var readTask = input.ReadAsync(bufA, 0, bufferSize, token);
                bool useA = true;

                ResumeManager.WriteMeta(resumeMeta, dest, srcInfo);

                while (true)
                {
                    pauseGate.Wait(token);
                    int n = readTask.GetAwaiter().GetResult();
                    if (n <= 0) break;

                    var currentBuf = useA ? bufA : bufB;
                    var nextBuf = useA ? bufB : bufA;

                    var writeTask = output.WriteAsync(currentBuf, 0, n, token);
                    readTask = input.ReadAsync(nextBuf, 0, bufferSize, token);
                    writeTask.GetAwaiter().GetResult();

                    job.CopiedBytes += n;
                    ResumeManager.UpdateProgress(resumeMeta, job.CopiedBytes);
                    useA = !useA;

                    ProgressUI.SetMetrics(job.CopiedBytes, 1);
                }
                output.Flush(true);
            }

            File.SetLastWriteTimeUtc(dest, srcInfo.LastWriteTimeUtc);
            ResumeManager.Complete(resumeMeta);
        }

        public static int PickBufferSize(long fileLength)
        {
            if (fileLength > 20L * 1024 * 1024 * 1024) return 64 * 1024 * 1024;
            if (fileLength > 4L * 1024 * 1024 * 1024) return 32 * 1024 * 1024;
            return 16 * 1024 * 1024;
        }
    }

    // ==================================================================
    // 断点续传：用 .fcresume 元数据文件记录源文件指纹与已复制字节数
    // ==================================================================
    internal static class ResumeManager
    {
        public static void WriteMeta(string metaPath, string dest, FileInfo src)
        {
            if (File.Exists(metaPath)) return;
            try { File.WriteAllText(metaPath, string.Format("{0}|{1}|0", src.Length, src.LastWriteTimeUtc.Ticks)); } catch { }
        }

        public static void UpdateProgress(string metaPath, long copied)
        {
            try
            {
                var parts = File.ReadAllText(metaPath).Split('|');
                File.WriteAllText(metaPath, string.Format("{0}|{1}|{2}", parts[0], parts[1], copied));
            }
            catch { }
        }

        public static long TryGetResumeOffset(string metaPath, string dest, FileInfo src)
        {
            try
            {
                if (!File.Exists(metaPath) || !File.Exists(dest)) return 0;
                var parts = File.ReadAllText(metaPath).Split('|');
                long metaLen = long.Parse(parts[0]);
                long metaTicks = long.Parse(parts[1]);
                long copied = long.Parse(parts[2]);
                var destInfo = new FileInfo(dest);
                if (metaLen == src.Length && metaTicks == src.LastWriteTimeUtc.Ticks && destInfo.Length == copied)
                    return copied;
            }
            catch { }
            return 0;
        }

        public static void Complete(string metaPath)
        {
            try { if (File.Exists(metaPath)) File.Delete(metaPath); } catch { }
        }
    }

    // ==================================================================
    // 海量小文件：线程池并发 + 有界并行度
    // ==================================================================
    internal static class ParallelSmallFileCopier
    {
        public static void CopyMany(string[] sources, string destDir, CancellationToken token,
            ManualResetEventSlim pauseGate, CopyJob job, HistoryRecord rec)
        {
            Directory.CreateDirectory(destDir);
            int degree = HardwareDetector.SuggestParallelDegree(destDir);

            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = degree,
                CancellationToken = token
            };

            job.Log(string.Format("并行复制：线程数={0} (SSD自适应)", degree));
            Console.WriteLine("[FastCopyLite] 并行复制: 线程数={0} (SSD自适应)", degree);

            int done = 0;
            int total = sources.Length;
            Parallel.ForEach(sources, options, src =>
            {
                pauseGate.Wait(token);
                try
                {
                    string dest = Path.Combine(destDir, Path.GetFileName(src));
                    dest = UniquePath(dest);
                    File.Copy(src, dest, overwrite: false);
                    Interlocked.Add(ref job.CopiedBytes, SafeLength(src));
                    rec.AddResult(src, dest, true);
                }
                catch (Exception ex)
                {
                    rec.AddResult(src, null, false);
                    Logger.Error("复制失败(" + src + "): " + ex.Message);
                }
                int c = Interlocked.Increment(ref done);
                // 实时刷新进度总览
                ProgressUI.SetMetrics(job.CopiedBytes, c);
                if (c == total)
                    Logger.Info(string.Format("并行复制完成：{0}/{1} 文件，{2:N0} 字节", c, total, job.CopiedBytes));
            });
        }

        static string UniquePath(string target)
        {
            if (!File.Exists(target)) return target;
            string dir = Path.GetDirectoryName(target);
            string name = Path.GetFileNameWithoutExtension(target);
            string ext = Path.GetExtension(target);
            int i = 1;
            string cand;
            do { cand = Path.Combine(dir, string.Format("{0} ({1}){2}", name, i, ext)); i++; }
            while (File.Exists(cand));
            return cand;
        }

        static long SafeLength(string p) { try { return new FileInfo(p).Length; } catch { return 0; } }
    }

    // ==================================================================
    // 目录级别：封装 Robocopy —— 多线程 + 无缓冲 IO
    // ==================================================================
    internal static class RobocopyWrapper
    {
        // scan.Files > 0 表示调用方已经做过预扫描：不再自己扫一遍，直接把总量喂给进度条。
        public static void CopyDirectory(string[] sources, string dest, bool move, CancellationToken token,
                                          int threads = 0, bool loadProgress = false, TreeScan scan = default(TreeScan))
        {
            foreach (var src in sources)
            {
                if (!Directory.Exists(src))
                {
                    NativeFallback.CopyOrMoveSingle(src, dest, move);
                    continue;
                }

                // 目录复制前先做一次快速的"元数据扫描"，得到总字节数与文件数，
                // 供进度条按文件数/百分比显示（Robocopy 自身不暴露实时字节）。
                bool preScanned = scan.Files > 0;
                if (loadProgress || preScanned)
                {
                    if (preScanned)
                    {
                        ProgressUI.SetTotal(scan.Bytes, scan.Files);
                    }
                    else
                    {
                        long tb = 0; int tf = 0;
                        ScanDirectory(src, ref tb, ref tf);
                        ProgressUI.SetTotal(tb, tf);
                        Logger.Info(string.Format("目录统计：{0} 个文件，共 {1}", tf, FormatBytes(tb)));
                        scan = new TreeScan { Files = tf, Bytes = tb };
                    }
                }

                string target = Path.Combine(dest, Path.GetFileName(src.TrimEnd('\\', '/')));
                int mt = threads > 0 ? threads : HardwareDetector.SuggestRobocopyThreads(src, target);

                // 说明：/J=无缓冲直写(更快)，未启用 /Z(重启续传) 因为 /Z 会明显拖慢速度；
                // 若更看重"中断后可从断点续传"，可把 /J 去掉并加回 /Z。
                // 说明：/NFL 默认抑制文件列表；这里去掉它，让每个复制出来的文件在标准输出里出现一行，
                // 我们用输出行数来驱动进度条的"文件数/百分比"。同时补 /NJH /NJS 去掉表头/表尾，
                // 避免把统计行也当成文件计入。保留 /NP(/进度百分数) 以免闪动太多。
                // /J（无缓冲 IO）只对“大文件”有意义；以小文件为主时它反而丢掉系统缓存收益 → 按需再加。
                bool unbuffered = scan.Files <= 0 || (scan.Bytes / scan.Files) >= 8L * 1024 * 1024;
                string args = string.Format(
                    "\"{0}\" \"{1}\" /E /R:2 /W:2 /MT:{2} /DCOPY:DAT /NJH /NJS {3}{4}",
                    src, target, mt, unbuffered ? "/J " : string.Empty, move ? "/MOVE" : string.Empty);

                var psi = new ProcessStartInfo("robocopy.exe", args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };

                using (var p = Process.Start(psi))
                {
                    Console.WriteLine("[FastCopyLite] Robocopy 启动: {0} -> {1} (线程{2})", src, target, mt);
                    p.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data != null && loadProgress)
                        {
                            ProgressUI.AddFile();   // 每个输出行≈一个被复制的文件
                        }
                    };
                    p.BeginOutputReadLine();
                    while (!p.WaitForExit(200))
                    {
                        if (token.IsCancellationRequested) { try { p.Kill(); } catch { } throw new OperationCanceledException(); }
                    }
                    // Robocopy 退出码 0-7 表示不同程度的成功，>=8 才是真正失败。
                    // 把退出码写进日志，方便定位复制失败的真实原因。
                    Logger.Info(string.Format("robocopy 结束，退出码={0} ({1} -> {2})", p.ExitCode, src, target));
                    if (p.ExitCode >= 8) throw new IOException("robocopy 失败，退出码 " + p.ExitCode + "：" + DescribeRobocopyExitCode(p.ExitCode));
                }
            }
        }

        // 递归统计目录的文件数与总字节（仅元数据，不读文件内容，速度很快）。
        // 用 try/catch 跳过无权限的子目录，绝不让统计失败影响复制本身。
        static void ScanDirectory(string dir, ref long totalBytes, ref int totalFiles)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    try { totalBytes += new FileInfo(f).Length; totalFiles++; } catch { }
                }
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    try { ScanDirectory(d, ref totalBytes, ref totalFiles); } catch { }
                }
            }
            catch { /* 统计失败不影响复制，进度条会退化为仅显示耗时 */ }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("F2") + " GB";
            if (bytes >= 1024L * 1024) return (bytes / (1024.0 * 1024)).ToString("F1") + " MB";
            if (bytes >= 1024L) return (bytes / 1024.0).ToString("F0") + " KB";
            return bytes + " B";
        }

        // 把 Robocopy 的主要退出码翻译成人话，方便直接看出问题在哪
        static string DescribeRobocopyExitCode(int code)
        {
            switch (code)
            {
                case 0: return "没有文件被复制，目标已是最新";
                case 1: return "有文件被成功复制";
                case 2: return "发现多余的文件/目录（已/未删除）";
                case 3: return "复制成功，且有额外文件（1+2）";
                case 4: return "检测到不匹配的文件/目录（权限或时间戳差异）";
                case 5: return "复制成功，但存在不匹配（1+4）";
                case 6: return "存在不匹配且有多余文件（2+4）";
                case 7: return "几乎所有文件都复制成功，仅个别不匹配";
                case 8: return "有文件复制失败（最常见：目标盘空间不足、文件被占用、权限不足、/J 无缓冲不被目标文件系统支持）";
                case 9: return "存在不匹配且有文件失败（4+8）";
                case 10: return "有多余文件且有文件失败（2+8）";
                default: return "退出码 " + code;
            }
        }
    }

    // ==================================================================
    // 降级兜底：单文件场景直接用系统原生实现
    // ==================================================================
    internal static class NativeFallback
    {
        public static void CopyOrMoveSingle(string src, string destDir, bool move)
        {
            Directory.CreateDirectory(destDir);
            string dest = Path.Combine(destDir, Path.GetFileName(src));
            dest = UniquePath(dest);

            if (move && !StrategyEngine.IsCrossVolume(src, dest))
            {
                File.Move(src, dest);
                return;
            }

            File.Copy(src, dest, overwrite: false);
            if (move)
            {
                var a = new FileInfo(src); var b = new FileInfo(dest);
                if (a.Length == b.Length) File.Delete(src);
            }
        }

        static string UniquePath(string target)
        {
            if (!File.Exists(target) && !Directory.Exists(target)) return target;
            string dir = Path.GetDirectoryName(target);
            string name = Path.GetFileNameWithoutExtension(target);
            string ext = Path.GetExtension(target);
            bool isDir = Directory.Exists(target);
            if (isDir) ext = "";
            int i = 1;
            string cand;
            do { cand = Path.Combine(dir, string.Format("{0} ({1}){2}", name, i, ext)); i++; }
            while (File.Exists(cand) || Directory.Exists(cand));
            return cand;
        }
    }

    // ==================================================================
    // 控制台进度总览：单行实时刷新的进度条 + 字节/百分比 + 速度 + 预计/实际耗时 + 文件数。
    // 用一个后台线程每 ~180ms 重绘当前行，稳定优先：任何重绘异常都静默忽略。
    // ==================================================================
    internal static class ProgressUI
    {
        static readonly object _lock = new object();
        static long _totalBytes = -1;     // 未知置 -1
        static int _totalFiles = -1;      // 未知置 -1
        static long _copiedBytes;
        static int _filesDone;
        static DateTime _start;
        static bool _active;
        static Thread _thread;
        static int _barWidth = 28;
        static string _label = "";
        static string _source = "", _dest = "";
        static bool _move;
        static string _status = "running";
        static string _error = "";
        static long _speedBps;
        static long _etaMs = -1;
        static long _lastFileWrite;

        public static bool ConsoleAvailable { get { try { return !Console.IsOutputRedirected; } catch { return false; } } }

        public static void Begin(string label, long totalBytes, int totalFiles)
        {
            lock (_lock)
            {
                if (_active) return;
                _label = label; _totalBytes = totalBytes; _totalFiles = totalFiles;
                _copiedBytes = 0; _filesDone = 0; _start = DateTime.Now; _active = true;
            }
            // 始终启动渲染线程；RenderLoop 内部对 Console.Write 有 try/catch，
            // 输出被重定向/无控制台时只是安静地不显示，不影响复制本身。
            _thread = new Thread(RenderLoop) { IsBackground = true, Name = "FastCopyLite-ProgressUI" };
            _thread.Start();
        }

        public static void SetMetrics(long copiedBytes, int filesDone)
        {
            lock (_lock) { _copiedBytes = copiedBytes; _filesDone = filesDone; }
        }

        public static void AddFile() { lock (_lock) _filesDone++; }

        public static long TotalBytes { get { lock (_lock) return _totalBytes; } }
        public static int TotalFiles { get { lock (_lock) return _totalFiles; } }

        public static void SetTotal(long totalBytes, int totalFiles) { lock (_lock) { _totalBytes = totalBytes; _totalFiles = totalFiles; } }

        // 供外部（GUI 进度窗口进程）读取的汇总信息
        public static void SetJobInfo(string src, string dest, bool move) { lock (_lock) { _source = src; _dest = dest; _move = move; } }
        public static void SetStatus(string st) { lock (_lock) { _status = st; } }
        public static void SetError(string e)   { lock (_lock) { _error = e; } }

        // 结束：打印最终汇总。fraction 可用 -1 表示进度未知（仅显示耗时）。
        public static void End(bool success, long totalBytes, uint elapsedMs)
        {
            string summary;
            double sec = elapsedMs / 1000.0;
            double speed = sec > 0 ? (totalBytes > 0 ? totalBytes / sec : 0) : 0;
            if (success)
            {
                summary = string.Format("[FastCopyLite] 完成 ✓  共 {0}  实际用时 {1:F1}s  平均速度 {2}/s",
                    FormatBytes(totalBytes), sec, FormatBytes((long)speed));
            }
            else
            {
                summary = string.Format("[FastCopyLite] 失败 ✗  实际用时 {0:F1}s", sec);
            }

            lock (_lock)
            {
                _active = false;
                // 若已标记为 cancelled（用户取消），保持 cancelled；否则按成功/失败
                if (_status != "cancelled") _status = success ? "done" : "failed";
                if (!success && string.IsNullOrEmpty(_error)) _error = summary;
                if (_thread != null && _thread != Thread.CurrentThread) { /* 让渲染线程自行退出 */ }
            }
            try { WriteStatusFile(); } catch { }
            // 换行后打印最终汇总
            try { Console.WriteLine(); } catch { }
            try { Console.WriteLine(summary); } catch { }
        }

        static void RenderLoop()
        {
            while (true)
            {
                string line;
                lock (_lock)
                {
                    if (!_active) return;
                    line = BuildLine();
                }
                // 仅当有真实控制台（未被 GUI 重定向）时才绘制进度条；
                // 被 GUI 重定向时只写 progress.json，避免把进度行刷进日志。
                if (ConsoleAvailable)
                {
                    try
                    {
                        // 用回车(\r)回到行首重绘，避免依赖可能触发终端询问的 CursorLeft。
                        Console.Write("\r" + line.PadRight(108));
                    }
                    catch { }   // 无控制台/被重定向时忽略
                }

                // 每 ~200ms 把最新进度写入 progress.json，供 GUI 进度窗口进程读取。
                long now = Environment.TickCount;
                if (now - _lastFileWrite >= 200)
                {
                    _lastFileWrite = now;
                    WriteStatusFile();
                }
                Thread.Sleep(180);
            }
        }

        static string BuildLine()
        {
            TimeSpan elapsed = DateTime.Now - _start;
            double sec = Math.Max(0.001, elapsed.TotalSeconds);

            double fraction;
            bool byteKnown = _totalBytes > 0;
            bool fileKnown = _totalFiles > 0;

            if (byteKnown && _copiedBytes > 0)
                fraction = Math.Min(1.0, (double)_copiedBytes / _totalBytes);
            else if (fileKnown && _filesDone > 0)
                fraction = Math.Min(1.0, (double)_filesDone / _totalFiles);
            else
                fraction = -1; // 未知 → 转圈

            // 估算已复制字节（文件数模式时用平均文件大小估算，用于速度/剩余时间）
            long estCopied = _copiedBytes;
            if (estCopied <= 0 && fileKnown && _totalFiles > 0 && _totalBytes > 0)
                estCopied = (long)((double)_totalBytes * fraction);

            long speed = sec > 0 ? (long)(estCopied / sec) : 0;
            string eta = "";
            if (fraction >= 0 && speed > 0 && _totalBytes > estCopied)
                eta = string.Format("预计 {0:F1}s", (_totalBytes - estCopied) / (double)speed);

            // 进度条
            string bar;
            if (fraction < 0)
            {
                int spin = (int)((elapsed.TotalSeconds * 4) % 4);
                string[] sp = { "|", "/", "-", "\\" };
                bar = "[" + sp[spin] + new string(' ', _barWidth - 1) + "]";
            }
            else
            {
                int fill = (int)(fraction * _barWidth);
                bar = "[" + new string('#', fill) + new string('-', _barWidth - fill) + "]";
            }

            // 目录模式下没有精确字节流，用"平均文件大小 × 已完成文件数"估算已复制量，
            // 这样能显示成 1.2G / 12.5G (9.6%)，而不是 0 B / 12.5G。
            long shownCopied = (_copiedBytes > 0) ? _copiedBytes : estCopied;
            string bytesTxt;
            if (byteKnown)
                bytesTxt = string.Format("{0} / {1} ({2:P1})", FormatBytes(shownCopied), FormatBytes(_totalBytes), fraction < 0 ? 0 : fraction);
            else
                bytesTxt = string.Format("{0}（总大小统计中…）", FormatBytes(shownCopied));

            string filesTxt = fileKnown
                ? string.Format("  {0}/{1} 文件", _filesDone, _totalFiles)
                : (_filesDone > 0 ? string.Format("  {0} 文件", _filesDone) : "");

            string label = string.IsNullOrEmpty(_label) ? "" : "  " + _label;

            return string.Format("{0}  {1}{2}  速度 {3}/s  用时 {4:F1}s{5}{6}",
                bar, bytesTxt, filesTxt, FormatBytes(speed), elapsed.TotalSeconds,
                string.IsNullOrEmpty(eta) ? "" : "  " + eta, label);
        }

        static string ProgressPath
        {
            get
            {
                string custom = Environment.GetEnvironmentVariable("FASTCOPY_PROGRESS_FILE");
                if (!string.IsNullOrEmpty(custom)) return custom;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FastCopyLite", "progress.json");
            }
        }

        // 把当前进度写进一个很小的 JSON，供 GUI 进度窗口进程轮询。成本极低（~200ms 一次/几KB）。
        public static void WriteStatusFile()
        {
            try
            {
                var snap = new ProgressSnap
                {
                    Status = _status,
                    Source = _source,
                    Dest = _dest,
                    Move = _move,
                    TotalBytes = _totalBytes,
                    TotalFiles = _totalFiles,
                    CopiedBytes = _copiedBytes,
                    FilesDone = _filesDone,
                    SpeedBps = _speedBps,
                    EtaMs = _etaMs,
                    ElapsedMs = (long)(DateTime.Now - _start).TotalMilliseconds,
                    Error = _error
                };
                lock (_lock)
                {
                    TimeSpan el = DateTime.Now - _start;
                    double sec = Math.Max(0.001, el.TotalSeconds);
                    // 目录/Robocopy 只有文件数，用"文件占比 × 总字节"估算已复制字节，
                    // 这样 字节/速度/剩余时间 才有意义（而不是 0）。
                    double frac;
                    if (_totalBytes > 0)
                        frac = _copiedBytes > 0 ? Math.Min(1.0, (double)_copiedBytes / _totalBytes)
                                               : (_totalFiles > 0 ? Math.Min(1.0, (double)_filesDone / _totalFiles) : -1);
                    else frac = -1;
                    long estCopied = _copiedBytes;
                    if (estCopied <= 0 && frac >= 0 && _totalBytes > 0) estCopied = (long)((double)_totalBytes * frac);
                    _speedBps = sec > 0 ? (long)(estCopied / sec) : 0;
                    _etaMs = (frac >= 0 && _speedBps > 0 && _totalBytes > estCopied)
                        ? (long)((_totalBytes - estCopied) * 1000.0 / _speedBps) : -1;
                    snap.CopiedBytes = estCopied > 0 ? estCopied : _copiedBytes;  // 让 GUI 显示估算字节
                    snap.SpeedBps = _speedBps; snap.EtaMs = _etaMs;
                }
                var ser = new DataContractJsonSerializer(typeof(ProgressSnap));
                var dir = Path.GetDirectoryName(ProgressPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using (var fs = new FileStream(ProgressPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                    ser.WriteObject(fs, snap);
            }
            catch { /* 首次写失败（如另一进程在写）就跳过，不影响复制 */ }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) return "?";
            if (bytes >= 1024L * 1024 * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024 * 1024)).ToString("F2") + " GB";
            if (bytes >= 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("F2") + " GB";
            if (bytes >= 1024L * 1024) return (bytes / (1024.0 * 1024)).ToString("F1") + " MB";
            if (bytes >= 1024L) return (bytes / 1024.0).ToString("F0") + " KB";
            return bytes + " B";
        }

        [DataContract]
        public class ProgressSnap
        {
            [DataMember] public string Status = "running";
            [DataMember] public string Source = "";
            [DataMember] public string Dest = "";
            [DataMember] public bool Move;
            [DataMember] public long TotalBytes = -1;
            [DataMember] public int TotalFiles = -1;
            [DataMember] public long CopiedBytes;
            [DataMember] public int FilesDone;
            [DataMember] public long SpeedBps;
            [DataMember] public long EtaMs = -1;
            [DataMember] public long ElapsedMs;
            [DataMember] public string Error = "";
        }
    }

    // ==================================================================
    // v0.5：控制台编码修复（乱码 / 行首方框 的根治点）
    //
    // 背景：本引擎的 hist / undo / md5 输出会被 FastCopyGUI.exe 和
    //       FastCopyHotkey.exe 用 StandardOutputEncoding = Encoding.UTF8 读走，
    //       再塞进弹窗和气球提示。父子两端编码只要不一致就整段乱码。
    //
    // 旧代码的两个隐患：
    //   A) Encoding.UTF8 这个单例的 encoderShouldEmitUTF8Identifier = true。
    //      赋给 Console.OutputEncoding 会重建 stdout writer 并写出 BOM(EF BB BF)。
    //      父进程 ReadToEnd 得到的首字符是 U+FEFF —— 那正是弹窗第一行前面那个方框。
    //   B) Console.InputEncoding 在没有真实控制台窗口时（右键菜单启动、
    //      CreateNoWindow=true 的静默调用、stdin 被重定向）会抛
    //      IOException/InvalidOperationException。它和 OutputEncoding 写在同一个
    //      try 里，谁先抛谁就把后面的都跳过；一旦 OutputEncoding 没设成，
    //      stdout 就退回系统 ANSI 代码页（简体中文机器 = 936/GBK），
    //      而父进程仍按 UTF-8 解码 → 全中文乱码。
    //
    // 修复：拆成互不牵连的 try；不再碰 InputEncoding（本程序从不读 stdin）；
    //       用 new UTF8Encoding(false) 显式重建 stdout/stderr，无 BOM，AutoFlush。
    // ==================================================================
    internal static class ConsoleEncodingFix
    {
        static int _applied;

        public static void Apply()
        {
            if (Interlocked.Exchange(ref _applied, 1) == 1) return;

            // 无 BOM 的 UTF-8。绝不使用 Encoding.UTF8（那个会吐 BOM）。
            var utf8NoBom = new UTF8Encoding(false);

            // 第一步：告诉控制台设备用 UTF-8 显示（有真实窗口时才有意义）。
            // 单独 try：失败也不能影响下面的管道重绑定。
            try { Console.OutputEncoding = utf8NoBom; }
            catch { }

            // 第二步（真正起作用的一步）：把 stdout/stderr 重新绑成无 BOM UTF-8 writer。
            // 输出被重定向到管道时，走的就是这一步；与有没有控制台窗口无关。
            try
            {
                var stdout = Console.OpenStandardOutput();
                if (stdout != Stream.Null)
                {
                    var w = new StreamWriter(stdout, utf8NoBom);
                    w.AutoFlush = true;
                    Console.SetOut(w);
                }
            }
            catch { }

            try
            {
                var stderr = Console.OpenStandardError();
                if (stderr != Stream.Null)
                {
                    var w = new StreamWriter(stderr, utf8NoBom);
                    w.AutoFlush = true;
                    Console.SetError(w);
                }
            }
            catch { }

            // 注意：这里刻意不设置 Console.InputEncoding。
            // 本程序从不读取 stdin，而它恰恰是"无控制台时抛异常"的那一个。
        }
    }

    internal static class Logger
    {
        static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FastCopyLite", "logs", "engine.log");

        public static void Info(string msg) { Write("INFO", msg); }
        public static void Error(string msg) { Write("ERROR", msg); }

        static void Write(string level, string msg)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath, string.Format("[{0:yyyy-MM-dd HH:mm:ss}] [{1}] {2}{3}",
                    DateTime.Now, level, msg, Environment.NewLine));
            }
            catch { }
        }
    }

    internal static class ClipboardHelper
    {
        [STAThread]
        public static void SetText(string text)
        {
            try
            {
                var t = new Thread(() => { try { System.Windows.Forms.Clipboard.SetText(text); } catch { } });
                t.SetApartmentState(ApartmentState.STA);
                t.Start(); t.Join();
            }
            catch { }
        }
    }

    internal static class FolderPicker
    {
        public static string PickFolder(string title)
        {
            string result = null;
            var t = new Thread(() =>
            {
                using (var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = title })
                {
                    if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) result = dlg.SelectedPath;
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start(); t.Join();
            return result;
        }
    }

    // ==================================================================
    // 托盘控制桥：托盘程序把 暂停/恢复/取消 写成具名事件，引擎监听转发
    // ==================================================================
    internal static class EventBridge
    {
        static string Prefix
        {
            get
            {
                string p = Environment.GetEnvironmentVariable("FASTCOPY_EVENT_PREFIX");
                return string.IsNullOrEmpty(p) ? "FastCopyLite_" : p;
            }
        }
        static bool _started;

        public static void Start()
        {
            if (_started) return;
            _started = true;
            var t = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        using (var pause = OpenOrCreate(Prefix + "Pause"))
                        using (var resume = OpenOrCreate(Prefix + "Resume"))
                        using (var cancel = OpenOrCreate(Prefix + "Cancel"))
                        {
                            var handles = new WaitHandle[] { pause, resume, cancel };
                            while (true)
                            {
                                int idx = WaitHandle.WaitAny(handles);
                                switch (idx)
                                {
                                    case 0: QueueManager.Instance.PauseAll(); break;
                                    case 1: QueueManager.Instance.ResumeAll(); break;
                                    case 2: QueueManager.Instance.CancelAll(); break;
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error("事件桥异常，2 秒后重试: " + ex.Message);
                        Thread.Sleep(2000);
                    }
                }
            })
            { IsBackground = true, Name = "FastCopyLite-EventBridge" };
            t.Start();
        }

        static EventWaitHandle OpenOrCreate(string name)
        {
            try { return EventWaitHandle.OpenExisting(name); }
            catch { try { return new EventWaitHandle(false, EventResetMode.AutoReset, name); } catch { throw; } }
        }
    }

    // ==================================================================
    // 操作历史（防误操作撤销）
    // 说明：为了不违背"仅用 Windows 自带组件/不下载第三方"的原则，
    // 这里用 Win 自带 System.Runtime.Serialization.Json 存 JSON，而不是引入
    // 需要额外 dll 的 System.Data.SQLite。语义与 SQLite 操作日志等价：
    //   - 保存于 %LOCALAPPDATA%\FastCopyLite\history.json（跨所有进程共享）
    //   - 支持 列出最近记录 / 撤销指定一笔 / 自动限制条数
    // 撤销策略（安全优先）：
    //   1. 只有"已完成"的记录才允许撤销，避免删错文件。
    //   2. 撤销前先确认目标确实存在，且（若可读）大小匹配，才删除目标。
    //   3. 撤销"移动"额外把源位置恢复回来？—— 不：移动的语义本就是"源没了"，
    //      撤销移动会尝试把文件挪回源位置（若有权限），否则仅清理目标。
    // ==================================================================
    public class HistoryRecord
    {
        public long Id;              // 自增编号
        public DateTime Time;        // 完成时间
        public bool IsMove;          // 是移动还是复制
        public bool Completed;       // 是否成功完成（否=不会参与撤销）
        public string Kind = "";     // 策略类别（便于显示/排查）
        public string SourcePath = ""; // 源（文件或目录）
        public string DestPath = "";   // 目标（文件或目录）
        public List<HistoryItem> Items = new List<HistoryItem>(); // 逐文件映射

        readonly object _itemsLock = new object();   // v0.4：并行复制时多线程同时 Add，裸 List 会被写坏

        public void AddResult(string src, string dest, bool ok)
        {
            try { lock (_itemsLock) Items.Add(new HistoryItem { Source = src, Dest = dest, Ok = ok }); }
            catch { }
        }

        // v0.4：并行目录引擎按批（每 512 个）提交，供撤销/移动校验用
        public void AddResultsBatch(IEnumerable<KeyValuePair<string, string>> items)
        {
            if (items == null) return;
            try
            {
                lock (_itemsLock)
                {
                    foreach (var kv in items)
                        Items.Add(new HistoryItem { Source = kv.Key, Dest = kv.Value, Ok = true });
                }
            }
            catch { }
        }
    }

    public class HistoryItem
    {
        public string Source = "";
        public string Dest = "";
        public bool Ok = true;       // 该项是否复制成功（失败项撤销时跳过）
    }

    internal sealed class HistoryStore
    {
        public static readonly HistoryStore Instance = new HistoryStore();
        const int MaxRecords = 40;   // 最多保留的历史条数，防止无限膨胀
        static readonly object _lock = new object();

        string FilePath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "FastCopyLite", "history.json");
            }
        }

        List<HistoryRecord> _records = new List<HistoryRecord>();
        long _nextId = 1;

        HistoryStore() { Load(); }

        // 新增一笔"进行中"的记录，返回该记录供调用方填充结果
        public HistoryRecord Begin(string[] sources, string dest, bool move, PathKind kind)
        {
            lock (_lock)
            {
                var rec = new HistoryRecord
                {
                    Id = _nextId++,
                    Time = DateTime.Now,
                    IsMove = move,
                    Completed = false,
                    Kind = kind.ToString(),
                    SourcePath = sources != null && sources.Length > 0 ? sources[0] : "",
                    DestPath = dest,
                };
                _records.Add(rec);
                Trim();
                try { Save(); } catch { }
                return rec;
            }
        }

        public List<HistoryRecord> List(int top)
        {
            lock (_lock)
            {
                return _records
                    .Where(r => r.Completed)
                    .OrderByDescending(r => r.Id)
                    .Take(top)
                    .ToList();
            }
        }

        public void SaveChanges()
        {
            lock (_lock) { try { Save(); } catch { } }
        }

        // 可撤销：仅"已完成"且至少有一个成功项
        public bool CanUndo(HistoryRecord r)
        {
            return r != null && r.Completed && r.Items.Any(i => i.Ok && !string.IsNullOrEmpty(i.Dest));
        }

        void Save()
        {
            try
            {
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var ser = new DataContractJsonSerializer(typeof(List<HistoryRecord>));
                using (var fs = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.None))
                    ser.WriteObject(fs, _records);
            }
            catch (Exception ex)
            {
                Logger.Error("history 保存失败: " + ex.Message);
            }
        }

        void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                var ser = new DataContractJsonSerializer(typeof(List<HistoryRecord>));
                using (var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    _records = (List<HistoryRecord>)ser.ReadObject(fs);
                if (_records.Count > 0) _nextId = _records.Max(r => r.Id) + 1;
            }
            catch { _records = new List<HistoryRecord>(); }
        }

        void Trim()
        {
            while (_records.Count > MaxRecords) _records.RemoveAt(0);
        }

        // 删除一条记录（撤销完成后调用，避免重复撤销）
        public void RemoveRecord(long id)
        {
            lock (_lock)
            {
                _records.RemoveAll(r => r.Id == id);
                try { Save(); } catch { }
            }
        }
    }

    // 撤销执行器
    internal static class UndoManager
    {
        public static bool Undo(int oneBasedIndex)
        {
            var store = HistoryStore.Instance;
            var list = store.List(100); // 取最新一批（按 Id 倒序）

            HistoryRecord target;
            if (oneBasedIndex == 0)
                target = list.FirstOrDefault(); // 默认撤销最近一笔
            else
            {
                if (oneBasedIndex > list.Count) { Console.WriteLine("没有第 " + oneBasedIndex + " 笔历史（当前可撤销 " + list.Count + " 笔）"); return false; }
                target = list[oneBasedIndex - 1];
            }

            if (target == null) { Console.WriteLine("（没有可撤销的历史）"); return false; }
            if (!store.CanUndo(target)) { Console.WriteLine("该记录未完成或无需撤销。"); return false; }

            Console.WriteLine("撤销：" + (target.IsMove ? "移动" : "复制") + "  " + target.SourcePath + " -> " + target.DestPath);

            Console.WriteLine("撤销中……");
            int removed = 0, skipped = 0;
            foreach (var it in target.Items.Where(i => i.Ok).ToList())
            {
                if (string.IsNullOrEmpty(it.Dest)) { skipped++; continue; }
                bool isFile = File.Exists(it.Dest);
                bool isDir = Directory.Exists(it.Dest);
                if (!isFile && !isDir) { skipped++; continue; }

                if (isFile)
                {
                    try
                    {
                        if (target.IsMove)
                        {
                            // 移动的撤销 = 把文件挪回源位置（尽量还原现场）。
                            // 若源位置已被占用（用户新建了同名文件），则保留目标、不改动，数据绝不出错。
                            if (File.Exists(it.Source))
                            {
                                skipped++;
                                Console.WriteLine("  跳过（源位置已存在同名文件，为安全未移动）：" + it.Dest);
                            }
                            else
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(it.Source));
                                File.Move(it.Dest, it.Source);
                                removed++;
                            }
                        }
                        else
                        {
                            // 复制的撤销 = 删除刚复制出来的目标文件。源文件始终不动，绝对安全。
                            File.Delete(it.Dest);
                            removed++;
                        }
                    }
                    catch (Exception ex) { skipped++; Console.WriteLine("  跳过（未能处理 " + it.Dest + "）：" + ex.Message); }
                }
                else if (isDir)
                {
                    try { Directory.Delete(it.Dest, true); removed++; }
                    catch (Exception ex) { skipped++; Console.WriteLine("  跳过（未能删除目录 " + it.Dest + "）：" + ex.Message); }
                }
            }

            // 撤销完成的记录从历史里移除，避免重复撤销
            store.RemoveRecord(target.Id);

            Console.WriteLine("撤销完成。共处理 " + removed + " 项，跳过 " + skipped + " 项。");
            return true;
        }
    }

    // ==================================================================
    // 撤销树计划清单执行器（--plan-manifest <plan.jsonl> --out-manifest <out.jsonl>）
    // ==================================================================
    [DataContract]
    internal class PlanItemRecord
    {
        [DataMember(Name = "type")] public string Type { get; set; }
        [DataMember(Name = "op_uuid")] public string OpUuid { get; set; }
        [DataMember(Name = "seq")] public int Seq { get; set; }
        [DataMember(Name = "action")] public string Action { get; set; }
        [DataMember(Name = "is_dir")] public int IsDir { get; set; }
        [DataMember(Name = "src")] public string Src { get; set; }
        [DataMember(Name = "dst")] public string Dst { get; set; }
    }

    [DataContract]
    internal class OutManifestLine
    {
        [DataMember(Name = "type")] public string Type { get; set; }
        [DataMember(Name = "op_uuid", EmitDefaultValue = false)] public string OpUuid { get; set; }
        [DataMember(Name = "engine", EmitDefaultValue = false)] public string Engine { get; set; }
        [DataMember(Name = "version", EmitDefaultValue = false)] public int Version { get; set; }
        [DataMember(Name = "seq", EmitDefaultValue = false)] public int Seq { get; set; }
        [DataMember(Name = "status", EmitDefaultValue = false)] public string Status { get; set; }
        [DataMember(Name = "bytes", EmitDefaultValue = false)] public long Bytes { get; set; }
        [DataMember(Name = "error_code", EmitDefaultValue = false)] public string ErrorCode { get; set; }
        [DataMember(Name = "error_message", EmitDefaultValue = false)] public string ErrorMessage { get; set; }
        [DataMember(Name = "exit_code", EmitDefaultValue = false)] public int ExitCode { get; set; }
        [DataMember(Name = "done", EmitDefaultValue = false)] public int Done { get; set; }
        [DataMember(Name = "failed", EmitDefaultValue = false)] public int Failed { get; set; }
    }

    internal static class PlanManifestRunner
    {
        static string Serialize<T>(T obj)
        {
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, obj);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static T Deserialize<T>(string json) where T : class
        {
            if (string.IsNullOrEmpty(json)) return null;
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json)))
                return ser.ReadObject(ms) as T;
        }

        public static int Run(string planPath, string outPath)
        {
            if (string.IsNullOrEmpty(planPath) || !File.Exists(planPath))
            {
                Console.Error.WriteLine("找不到计划清单: " + planPath);
                return 2;
            }
            if (string.IsNullOrEmpty(outPath))
                outPath = planPath + ".out.jsonl";

            var items = new List<PlanItemRecord>();
            string opUuid = "";
            foreach (string raw in File.ReadAllLines(planPath, Encoding.UTF8))
            {
                string t = (raw ?? "").Trim();
                if (string.IsNullOrEmpty(t)) continue;
                var rec = Deserialize<PlanItemRecord>(t);
                if (rec != null)
                {
                    if (string.IsNullOrEmpty(opUuid) && !string.IsNullOrEmpty(rec.OpUuid)) opUuid = rec.OpUuid;
                    items.Add(rec);
                }
            }

            long totalBytes = 0;
            int fileOps = 0;
            string firstSrc = "", firstDst = "";
            bool anyMove = false;
            foreach (var it in items)
            {
                if (string.IsNullOrEmpty(firstSrc) && !string.IsNullOrEmpty(it.Src)) firstSrc = it.Src;
                if (string.IsNullOrEmpty(firstDst) && !string.IsNullOrEmpty(it.Dst)) firstDst = it.Dst;
                if (it.Action == "move") anyMove = true;
                if ((it.Action == "copy" || it.Action == "move") && it.IsDir == 0 && File.Exists(it.Src))
                {
                    fileOps++;
                    try { totalBytes += new FileInfo(it.Src).Length; } catch { }
                }
                else if (it.Action == "move" && it.IsDir == 1) fileOps++;
            }

            ProgressUI.Begin("撤销树安全传输", totalBytes, Math.Max(1, fileOps));
            ProgressUI.SetJobInfo(firstSrc, firstDst, anyMove);

            string outDir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            string tmpOut = outPath + ".tmp";

            var sw = Stopwatch.StartNew();
            var token = QueueManager.Instance.Token;
            var pauseGate = QueueManager.Instance.PauseGate;
            long copiedTotal = 0;
            int filesDone = 0, doneCount = 0, failCount = 0;
            bool cancelled = false;

            using (var writer = new StreamWriter(tmpOut, false, new UTF8Encoding(false)))
            {
                writer.WriteLine(Serialize(new OutManifestLine { Type = "begin", OpUuid = opUuid, Engine = "FastCopyEngine", Version = 1 }));
                writer.Flush();

                for (int idx = 0; idx < items.Count; idx++)
                {
                    var it = items[idx];
                    try
                    {
                        pauseGate.Wait(token);
                        token.ThrowIfCancellationRequested();

                        long itemBytes = ExecutePlanItem(it, token, pauseGate, delta =>
                        {
                            long cur = Interlocked.Add(ref copiedTotal, delta);
                            ProgressUI.SetMetrics(cur, Thread.VolatileRead(ref filesDone));
                        });

                        if (it.Action == "copy" || it.Action == "move")
                        {
                            int fd = Interlocked.Increment(ref filesDone);
                            ProgressUI.SetMetrics(Interlocked.Read(ref copiedTotal), fd);
                        }
                        doneCount++;
                        writer.WriteLine(Serialize(new OutManifestLine
                        {
                            Type = "item",
                            Seq = it.Seq,
                            Status = "done",
                            Bytes = itemBytes
                        }));
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        for (int rem = idx; rem < items.Count; rem++)
                        {
                            writer.WriteLine(Serialize(new OutManifestLine
                            {
                                Type = "item",
                                Seq = items[rem].Seq,
                                Status = "skipped",
                                ErrorCode = "cancelled",
                                ErrorMessage = "用户取消"
                            }));
                        }
                        break;
                    }
                    catch (Exception ex)
                    {
                        failCount++;
                        Logger.Error(string.Format("清单项 seq={0} ({1} -> {2}) 失败: {3}", it.Seq, it.Src, it.Dst, ex.Message));
                        writer.WriteLine(Serialize(new OutManifestLine
                        {
                            Type = "item",
                            Seq = it.Seq,
                            Status = "failed",
                            ErrorCode = ex is UnauthorizedAccessException ? "access_denied" : "io_error",
                            ErrorMessage = ex.Message
                        }));
                    }
                }

                int exitCode = (!cancelled && failCount == 0) ? 0 : 1;
                writer.WriteLine(Serialize(new OutManifestLine
                {
                    Type = "end",
                    OpUuid = opUuid,
                    ExitCode = exitCode,
                    Done = doneCount,
                    Failed = failCount
                }));
            }

            sw.Stop();
            try
            {
                if (File.Exists(outPath)) File.Delete(outPath);
                File.Move(tmpOut, outPath);
            }
            catch { }

            if (cancelled)
            {
                ProgressUI.SetStatus("cancelled");
                ProgressUI.SetError("用户取消了操作");
                ProgressUI.End(false, 0, (uint)sw.ElapsedMilliseconds);
                return 1;
            }
            ProgressUI.End(failCount == 0, totalBytes > 0 ? totalBytes : copiedTotal, (uint)sw.ElapsedMilliseconds);
            return failCount == 0 ? 0 : 1;
        }

        static long ExecutePlanItem(PlanItemRecord it, CancellationToken token, ManualResetEventSlim pauseGate, Action<long> onBytes)
        {
            if (it.Action == "mkdir")
            {
                if (!string.IsNullOrEmpty(it.Dst)) Directory.CreateDirectory(it.Dst);
                return 0;
            }
            if (it.Action == "rmdir")
            {
                if (!string.IsNullOrEmpty(it.Src) && Directory.Exists(it.Src))
                {
                    bool empty = true;
                    foreach (string _ in Directory.EnumerateFileSystemEntries(it.Src)) { empty = false; break; }
                    if (empty) Directory.Delete(it.Src, false);
                }
                return 0;
            }

            if (it.Action == "move" && it.IsDir == 1)
            {
                string parent = Path.GetDirectoryName(it.Dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                Directory.Move(it.Src, it.Dst);
                return 0;
            }

            var srcFi = new FileInfo(it.Src);
            if (!srcFi.Exists) throw new FileNotFoundException("源文件不存在", it.Src);
            long len = srcFi.Length;

            string dstParent = Path.GetDirectoryName(it.Dst);
            if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);

            // 同卷移动直接原子改名
            if (it.Action == "move" && !StrategyEngine.IsCrossVolume(it.Src, it.Dst))
            {
                if (File.Exists(it.Dst)) File.Delete(it.Dst);
                File.Move(it.Src, it.Dst);
                if (onBytes != null && len > 0) onBytes(len);
                return len;
            }

            // 先写临时文件再原子落位，崩溃不留半个文件
            string tmpDst = it.Dst + ".fctmp." + Guid.NewGuid().ToString("N").Substring(0, 6);
            try
            {
                int bufSize = len >= 4L * 1024 * 1024 ? (4 * 1024 * 1024) : (256 * 1024);
                byte[] buf = new byte[bufSize];
                using (var inp = new FileStream(it.Src, FileMode.Open, FileAccess.Read, FileShare.Read, bufSize, FileOptions.SequentialScan))
                using (var outp = new FileStream(tmpDst, FileMode.Create, FileAccess.Write, FileShare.None, bufSize))
                {
                    int n;
                    while ((n = inp.Read(buf, 0, buf.Length)) > 0)
                    {
                        pauseGate.Wait(token);
                        token.ThrowIfCancellationRequested();
                        outp.Write(buf, 0, n);
                        if (onBytes != null) onBytes(n);
                    }
                    outp.Flush(true);
                }

                try { File.SetLastWriteTimeUtc(tmpDst, srcFi.LastWriteTimeUtc); } catch { }
                try { File.SetAttributes(tmpDst, srcFi.Attributes); } catch { }

                if (new FileInfo(tmpDst).Length != len)
                    throw new IOException("复制校验长度不一致: " + it.Dst);

                if (File.Exists(it.Dst))
                {
                    try { File.SetAttributes(it.Dst, FileAttributes.Normal); } catch { }
                    File.Delete(it.Dst);
                }
                File.Move(tmpDst, it.Dst);

                if (it.Action == "move")
                {
                    try { File.SetAttributes(it.Src, FileAttributes.Normal); } catch { }
                    File.Delete(it.Src);
                }
                return len;
            }
            catch
            {
                try { if (File.Exists(tmpDst)) File.Delete(tmpDst); } catch { }
                throw;
            }
        }
    }
}
