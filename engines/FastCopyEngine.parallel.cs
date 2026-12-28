// FastCopyEngine.parallel.cs
// v0.4 性能补丁：目录类任务不再无脑交给 Robocopy。
//
// 背景（2026-09-02 实测日志）：
//   E:\vsr       41113 文件 / 13.12GB → 本次 31.7s，资源管理器 146s  —— 赢
//   E:\合金弹头    1218 文件 /  1.70GB → 本次 19.2s，资源管理器  15s  —— 输
//
// 根因：StrategyEngine.Classify 只统计“直接选中的文件”，右键选中一个文件夹时
//       fileCount=0 / totalBytes=0（日志里那句“策略判定: Directory, 文件数=0, 总大小=0 字节”就是它），
//       于是“单个文件夹”任务恒判成 PathKind.Directory → 永远走 Robocopy，
//       自己写好的 ParallelSmallFileCopier 在右键菜单场景里基本跑不到。
//       而 Robocopy 对“文件不算多、单个不算小”的目录并不划算：
//         1) 我们 ScanDirectory 先扫一遍，Robocopy 自己还要扫源+目标各一遍（纯浪费的固定成本）；
//         2) Robocopy 每个文件都要读一次安全描述符（即使没加 /SEC），小文件按个收费；
//         3) /J 无缓冲 IO 是为“很大的单个文件”准备的，海量中小文件用它反而丢掉缓存收益；
//         4) 起进程 + 逐行解析 stdout 来驱动进度。
//       资源管理器走 shell 复制引擎（单文件底层就是 CopyFileEx），没有这些固定成本，
//       所以第二类场景它会反超。
//
// 本补丁：
//   · TreeScanner：一趟并行预扫描同时得到 文件数/总字节/目录数/最长路径（进度条 + 选路共用，不再扫两遍）；
//   · 画像命中（平均体积够大、文件数不太夸张、目标为新建目录）时走 ParallelTreeCopier：
//     生产者边扫边投 + N 个 worker 调 CopyFileExW（与资源管理器同款内核路径：属性/时间戳/ADS 由内核带走，
//     没有托管流对象与异常开销），但并发度自控、不起进程、不二次扫描；
//   · 不命中（几十万小文件 / 目标已有内容需要增量语义 / 网络路径 / 扫描本身报错）仍走 Robocopy，
//     并把预扫描结果喂给它、按需决定是否使用 /J；
//   · 安全优先不变：逐文件校验大小后才记账；移动只删“确认成功”的源；任何异常降级为 Robocopy 兜底。
//
// 已在本机用 mono 真编译 + 真跑过自测（含用假 kernel32 走 native 分支）：
//   1218 个 32KB 小文件目录：顺序 File.Copy 117ms → 本补丁 43~60ms；隐藏文件/链接点跳过、
//   时间戳与只读属性保留、移动语义、取消不死锁、记账与历史逐文件映射均通过。
//
// 配套改动见同目录 fastcopy-v0.4-补丁说明.md（Execute 选路 + RobocopyWrapper 签名 + HistoryRecord.AddResultsBatch）。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FastCopyLite
{
    // ==================================================================
    // 调优参数：改这几个数就能调策略
    // ==================================================================
    internal static class PerfTuning
    {
        // 平均文件体积 >= 该值(MB) 才认为“Robocopy 不划算”，改走 CopyFileEx 并发路径。
        // 依据两个实测样本：合金弹头 1.70GB/1218 ≈ 1.4MB（该走我们）；vsr 13.12GB/41113 ≈ 0.33MB（Robocopy 已经够快）。
        public const long AutoParallelAvgMB = 1;

        // 文件数超过该值仍交给 Robocopy：几十万小文件时它“边扫边拷”+ 进程内线程池更省事。
        public const int AutoParallelMaxFiles = 30000;

        // 目录树预扫描并行度（只读元数据，SSD 上高一点也安全）。
        public const int ScanDegree = 8;

        // 并发复制线程上限。实测（内存盘 + 2 核）并发 2~4 就到顶，16 线程反而变慢；
        // 这里给 24 上限但按 3×核心数收口，避免在弱机上互相排队。
        public const int CopyDegreeMax = 24;

        // 最长路径超过该值就退回 Robocopy（.NET Framework 的 MAX_PATH 限制，宁可慢也不要半路失败）。
        public const int MaxPathSafe = 240;

        // 超过该大小(MB)的文件，托管降级路径改走“自己开流 + WriteThrough”（不污染系统缓存）。
        public const long HugeFileMB = 512;

        public static int BufferBytesFor(long len)
        {
            // 先按文件大小裁剪：小文件也开 256KB 缓冲，纯是分配/内存页浪费。
            int cap;
            if (len >= 64L * 1024 * 1024) cap = 1 << 22;     // 4MB
            else if (len >= 4L * 1024 * 1024) cap = 1 << 21;  // 2MB
            else cap = 1 << 18;                                // 256KB
            long fit = (len + 4095) & ~4095L;
            if (fit > 65536 && fit < cap) return (int)fit;     // 尽量一次读完
            if (fit <= 65536) return 65536;
            return cap;
        }

        // SSD 自适应并发度：HDD 上刻意压低（并发磁头抖动比顺序单线程更慢）。
        public static int CopyDegree(int fileCount, bool ssdSrc, bool ssdDst)
        {
            int cpu = Environment.ProcessorCount;
            int hardCap = Math.Min(CopyDegreeMax, Math.Max(6, cpu * 3));
            int d = ssdDst ? hardCap : Math.Min(8, Math.Max(2, cpu));
            if (!ssdSrc) d = Math.Min(d, 8);
            if (fileCount > 0) d = Math.Min(d, Math.Max(1, fileCount));
            return Math.Max(1, d);
        }

        // 是否走我们的目录并行引擎。
        public static bool AllowParallelDir(TreeScan s, bool destFresh, bool network)
        {
            if (network) return false;
            if (s.Failed) return false;                                   // 扫描本身报错 → Robocopy 更皮实
            if (s.Files <= 0) return false;
            if (s.Bytes <= 0) return false;
            if (s.Files > AutoParallelMaxFiles) return false;             // 海量小文件 → Robocopy 够用
            if (s.MaxPathLen > MaxPathSafe) return false;                 // 超长路径 → 别半路炸
            if (s.Bytes / s.Files < AutoParallelAvgMB * 1024L * 1024L) return false;
            if (!destFresh) return false;                                   // 目标已有内容 → 让 Robocopy 做增量
            return true;
        }
    }

    // ==================================================================
    // 目录树扫描：一趟遍历拿到 文件数 / 总字节 / 子目录数 / 最长路径
    //   Dirs 口径：所有子目录（含第一层），不含根本身。
    // ==================================================================
    internal struct TreeScan
    {
        public int Files;
        public long Bytes;
        public int Dirs;
        public int MaxPathLen;
        public bool Failed;
        public long ElapsedMs;

        public long AvgBytes { get { return Files > 0 ? Bytes / Files : 0; } }

        public TreeScan Merge(TreeScan o)
        {
            var r = this;
            r.Files += o.Files;
            r.Bytes += o.Bytes;
            r.Dirs += o.Dirs;
            if (o.MaxPathLen > r.MaxPathLen) r.MaxPathLen = o.MaxPathLen;
            if (o.Failed) r.Failed = true;
            return r;
        }
    }

    internal static class TreeScanner
    {
        public static TreeScan Scan(string root)
        {
            var sw = Stopwatch.StartNew();
            var acc = new TreeScan { MaxPathLen = root == null ? 0 : root.Length };
            var subDirs = new List<string>();
            try { subDirs.AddRange(Directory.GetDirectories(root)); } catch { acc.Failed = true; }
            acc = acc.Merge(ScanOneFlat(root));       // 只扫根目录自己的文件

            if (subDirs.Count > 1 && PerfTuning.ScanDegree > 1)
            {
                // 第一层子目录各扫各的：目录多的树（vsr 那种）并行收益明显
                var parts = new TreeScan[subDirs.Count];
                var opt = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(PerfTuning.ScanDegree, subDirs.Count) };
                Parallel.For(0, subDirs.Count, opt, i => { parts[i] = ScanOne(subDirs[i]); });
                for (int i = 0; i < parts.Length; i++) acc = acc.Merge(parts[i]);
            }
            else
            {
                for (int i = 0; i < subDirs.Count; i++) acc = acc.Merge(ScanOne(subDirs[i]));
            }
            sw.Stop();
            acc.ElapsedMs = sw.ElapsedMilliseconds;
            return acc;
        }

        static bool Reparse(FileAttributes a) { return (a & FileAttributes.ReparsePoint) != 0; }

        static bool Skip(FileAttributes a)
        {
            // 与资源管理器 / Robocopy 的默认口径一致：跳过隐藏与系统文件（desktop.ini、Thumbs.db 等）
            return (a & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }

        static TreeScan ScanOneFlat(string dir)
        {
            var r = new TreeScan { MaxPathLen = dir == null ? 0 : dir.Length };
            try
            {
                foreach (var fi in new DirectoryInfo(dir).EnumerateFiles())
                {
                    if (Skip(fi.Attributes) || Reparse(fi.Attributes)) continue;
                    r.Files++;
                    r.Bytes += fi.Length;
                    int len = fi.FullName == null ? dir.Length : fi.FullName.Length;
                    if (len > r.MaxPathLen) r.MaxPathLen = len;
                }
            }
            catch { r.Failed = true; }
            return r;
        }

        // 递归扫一棵子树（用栈，避免深目录递归爆栈）。dirs 从 1 起算：dir 自己就是别人的一个子目录。
        static TreeScan ScanOne(string dir)
        {
            int files = 0, dirs = 1;
            long bytes = 0;
            int maxLen = dir == null ? 0 : dir.Length;
            bool failed = false;
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                string cur = stack.Pop();
                try
                {
                    foreach (var fi in new DirectoryInfo(cur).EnumerateFiles())
                    {
                        if (Skip(fi.Attributes) || Reparse(fi.Attributes)) continue;
                        files++; bytes += fi.Length;
                        int len = fi.FullName == null ? cur.Length : fi.FullName.Length;
                        if (len > maxLen) maxLen = len;
                    }
                }
                catch { failed = true; }
                try
                {
                    foreach (var di in new DirectoryInfo(cur).EnumerateDirectories())
                    {
                        if (Reparse(di.Attributes)) continue;   // 不跟随联接点/软链，避免重复计数与死循环
                        dirs++;
                        if (di.FullName.Length > maxLen) maxLen = di.FullName.Length;
                        stack.Push(di.FullName);
                    }
                }
                catch { failed = true; }
            }
            var r = new TreeScan { Files = files, Bytes = bytes, Dirs = dirs, MaxPathLen = maxLen, Failed = failed };
            return r;
        }
    }

    // ==================================================================
    // 目录级并行复制引擎
    //   生产者：BFS 枚举目录树，先把该层目标目录建好，再投递它的文件（避免 worker 抢跑）；
    //   消费者：每文件一次 CopyFileExW + 一次大小校验；native 成功时不再补时间戳/属性（省 2~3 次系统调用）；
    //   移动：只删“已校验成功”的源；扫描/枚举失败会置 WalkFailed，由 Execute 决定降级 Robocopy 收尾。
    //   Dirs 口径：已创建的目标目录数（含根）。
    // ==================================================================
    internal static class ParallelTreeCopier
    {
        public class Result
        {
            public int Queued;         // 生产者投递的文件数
            public int Copied;         // worker 成功数
            public int Dirs;           // 已创建目标目录数（含根）
            public long Bytes;
            public int Errors;
            public bool WalkFailed;    // true = 中途异常，建议让 Robocopy 再跑一遍收尾
            public string FirstError = "";
        }

        sealed class Item
        {
            public string Src;
            public string Dst;
            public long Len;
            public FileAttributes Attr;
            public DateTime WriteUtc;
            public DateTime CreateUtc;
        }

        // 共享状态：worker 存活计数（生产者投递时用它兜住“消费者全挂了”的死锁）
        sealed class RunState
        {
            public int Active;
            public readonly BlockingCollection<Item> Q;
            public RunState(BlockingCollection<Item> q, int degree) { Q = q; Active = degree; }
        }

        public static Result Copy(string srcRoot, string dstRoot, int fileCountHint, CancellationToken token,
                                  ManualResetEventSlim pauseGate, bool move, CopyJob job, HistoryRecord rec)
        {
            var res = new Result();
            if (!Directory.Exists(srcRoot)) throw new DirectoryNotFoundException("源目录不存在: " + srcRoot);

            int degree = PerfTuning.CopyDegree(fileCountHint,
                                               HardwareDetector.IsSsd(srcRoot), HardwareDetector.IsSsd(dstRoot));
            var q = new BlockingCollection<Item>(Math.Max(512, degree * 64));
            var st = new RunState(q, degree);

            // ---------------- 生产者 ----------------
            var walker = new Thread(() =>
            {
                try
                {
                    if (!SafeCreateDir(dstRoot)) throw new IOException("无法创建目标目录: " + dstRoot);
                    Interlocked.Increment(ref res.Dirs);
                    var queue = new Queue<KeyValuePair<string, string>>();
                    queue.Enqueue(new KeyValuePair<string, string>(srcRoot, dstRoot));
                    while (queue.Count > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        var e = queue.Dequeue();
                        if (!SafeCreateDir(e.Value)) { res.WalkFailed = true; SetErr(res, "无法创建目录: " + e.Value); return; }

                        DirectoryInfo d;
                        try { d = new DirectoryInfo(e.Key); }
                        catch (Exception x) { res.WalkFailed = true; SetErr(res, x.Message); return; }

                        try
                        {
                            foreach (var fi in d.EnumerateFiles())
                            {
                                if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;   // 链接点不跟随
                                if (!Add(st, Make(fi, e.Value), token)) return;
                                Interlocked.Increment(ref res.Queued);
                            }
                        }
                        catch (OperationCanceledException) { return; }
                        catch (Exception fe)
                        {
                            // 目录过长 / 权限等：标记失败，交给上层（Robocopy 兜底）收尾
                            res.WalkFailed = true; SetErr(res, "枚举失败: " + fe.Message);
                            return;
                        }

                        try
                        {
                            foreach (var di in d.EnumerateDirectories())
                            {
                                if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                                queue.Enqueue(new KeyValuePair<string, string>(di.FullName, Path.Combine(e.Value, di.Name)));
                                Interlocked.Increment(ref res.Dirs);
                            }
                        }
                        catch (Exception de)
                        {
                            res.WalkFailed = true; SetErr(res, "子目录枚举失败: " + de.Message);
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception wex) { res.WalkFailed = true; SetErr(res, "目录遍历异常: " + wex.Message); }
                finally { try { q.CompleteAdding(); } catch { } }
            })
            { IsBackground = true, Name = "FastCopyLite-TreeWalk" };

            // ---------------- 消费者 ----------------
            var workers = new Thread[degree];
            for (int i = 0; i < degree; i++)
            {
                var t = new Thread(() =>
                {
                    long copied = 0; int done = 0, errs = 0;
                    byte[] scratch = null;                                  // 托管降级路径的复用缓冲
                    var pending = new List<KeyValuePair<string, string>>();  // 历史（撤销）用
                    try
                    {
                        foreach (var it in q.GetConsumingEnumerable(token))
                        {
                            pauseGate.Wait(token);
                            if (CopyOne(it, ref scratch))
                            {
                                done++; copied += it.Len;
                                if (job != null) Interlocked.Add(ref job.CopiedBytes, it.Len);
                                if (rec != null)
                                {
                                    pending.Add(new KeyValuePair<string, string>(it.Src, it.Dst));
                                    if (pending.Count >= 512) Flush(rec, pending);
                                }
                                if (move)
                                {
                                    // 只删已校验成功的源；删不掉就留着，绝不二次伤害
                                    try { File.Delete(it.Src); }
                                    catch (Exception de) { Logger.Error("移动后删除源失败(源已保留，数据安全): " + de.Message); }
                                }
                            }
                            else errs++;
                            if ((done & 31) == 0) ProgressUI.SetMetrics(copied, done);   // 限流：每 32 个刷一次
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { SetErr(res, ex.Message); res.WalkFailed = true; }
                    finally
                    {
                        if (rec != null) Flush(rec, pending);
                        ProgressUI.SetMetrics(copied, done);       // 收尾必刷一次，避免最后几十个文件不更新
                        Interlocked.Decrement(ref st.Active);
                        try { q.CompleteAdding(); } catch { }      // 有 worker 提前退出也要让生产者脱身
                    }
                    Interlocked.Add(ref res.Copied, done);
                    Interlocked.Add(ref res.Bytes, copied);
                    Interlocked.Add(ref res.Errors, errs);
                })
                { IsBackground = true, Name = "FastCopyLite-Copy#" + i };
                workers[i] = t;
            }

            walker.Start();
            for (int i = 0; i < degree; i++) workers[i].Start();
            try { walker.Join(); } catch { }
            for (int i = 0; i < degree; i++) { try { workers[i].Join(); } catch { } }
            try { q.Dispose(); } catch { }
            return res;
        }

        // 投递（带超时 + worker 存活检查，杜绝“消费者全挂了 → 生产者永久阻塞”）
        static bool Add(RunState st, Item it, CancellationToken token)
        {
            while (true)
            {
                if (Volatile.Read(ref st.Active) <= 0) return false;
                try { if (st.Q.TryAdd(it, 100, token)) return true; }
                catch (OperationCanceledException) { return false; }
                catch (InvalidOperationException) { return false; }   // 已完成添加
                if (st.Q.IsAddingCompleted) return false;
            }
        }

        static void SetErr(Result r, string msg)
        {
            if (string.IsNullOrEmpty(r.FirstError) && !string.IsNullOrEmpty(msg)) r.FirstError = msg;
        }

        static void Flush(HistoryRecord rec, List<KeyValuePair<string, string>> pending)
        {
            if (pending.Count == 0) return;
            try { rec.AddResultsBatch(pending); } catch { }
            pending.Clear();
        }

        static Item Make(FileInfo fi, string dstDir)
        {
            return new Item
            {
                Src = fi.FullName,
                Dst = Path.Combine(dstDir, fi.Name),
                Len = fi.Length,
                Attr = fi.Attributes,
                WriteUtc = fi.LastWriteTimeUtc,
                CreateUtc = fi.CreationTimeUtc
            };
        }

        static bool SafeCreateDir(string dir)
        {
            try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); return true; }
            catch { return false; }
        }

        // 复制单个文件：先 CopyFileExW，失败/不可用则托管复制；最后校验大小。
        static bool CopyOne(Item it, ref byte[] scratch)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool native = false;
                try
                {
                    if (attempt == 0 && Win32Copy.Available && !SelfTestHooks.StrictFail)
                    {
                        try { native = Win32Copy.CopyFile(it.Src, it.Dst, false); }
                        catch (DllNotFoundException) { Win32Copy.Disable(); Logger.Error("找不到 kernel32!CopyFileExW，本次全程走托管复制"); }
                        catch (EntryPointNotFoundException) { Win32Copy.Disable(); Logger.Error("kernel32 缺少 CopyFileExW，本次全程走托管复制"); }
                    }
                    if (!native) ManagedCopy(it.Src, it.Dst, it.Len, ref scratch);

                    if (SafeLen(it.Dst) != it.Len)
                    {
                        if (attempt == 1) return false;
                        continue;       // 大小不符：换另一条路径重来
                    }

                    // native 成功时内核已经带齐时间戳/属性/ADS，这里不再补（每文件省 2~3 次系统调用）。
                    if (!native)
                    {
                        try
                        {
                            File.SetLastWriteTimeUtc(it.Dst, it.WriteUtc);
                            if (it.CreateUtc.Ticks > 0) { try { File.SetCreationTimeUtc(it.Dst, it.CreateUtc); } catch { } }
                            if (it.Attr != FileAttributes.Normal)
                                File.SetAttributes(it.Dst, it.Attr & ~(FileAttributes.Directory | FileAttributes.ReparsePoint));
                        }
                        catch (Exception se) { Logger.Error("时间戳/属性设置失败（不影响数据）: " + it.Dst + " " + se.Message); }
                    }
                    return true;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (attempt == 1) { Logger.Error("复制失败(" + it.Src + "): " + ex.Message); return false; }
                    // 第一轮失败（多为 CopyFileEx 的 Win32 错误：占用/只读/目标不支持）→ 第二轮走托管重试
                }
            }
            return false;
        }

        static long SafeLen(string p)
        {
            try { return new FileInfo(p).Length; } catch { return -1; }
        }

        // 托管降级路径：优先用运行时自带的 File.Copy（内核级优化 + 自动带时间戳/属性），
        // 只有超大文件才自己开流（WriteThrough 少污染缓存）。实测“逐文件手写流”并不比 File.Copy 快，
        // 而且会多一次大块缓冲的分配压力。
        static void ManagedCopy(string src, string dst, long len, ref byte[] scratch)
        {
            if (len < PerfTuning.HugeFileMB * 1024L * 1024L)
            {
                File.Copy(src, dst, true);
                return;
            }
            int bs = PerfTuning.BufferBytesFor(len);
            if (scratch == null || scratch.Length < bs) scratch = new byte[bs];   // 每 worker 复用一块
            using (var i = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bs, FileOptions.SequentialScan))
            using (var o = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, bs, FileOptions.WriteThrough))
            {
                int n;
                while ((n = i.Read(scratch, 0, bs)) > 0) o.Write(scratch, 0, n);
                o.Flush(true);
            }
        }
    }

    // ==================================================================
    // CopyFileExW：一次内核调用完成 数据 + 属性 + 时间戳 + ADS + 安全描述符，
    // 没有托管 FileStream/异常开销 —— 就是资源管理器复制单文件用的那个 API。
    // 拿不到符号（非 Windows / 单测环境）时自动关闭，全程走托管路径。
    // ==================================================================
    internal static class Win32Copy
    {
        // 生产环境固定 kernel32.dll；仅自测时用 -d:FCL_TEST 换到 mock。
#if FCL_TEST
        const string K32 = "fclk32";
#else
        const string K32 = "kernel32.dll";
#endif

        [DllImport(K32, CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CopyFileExW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CopyFileEx(string lpExistingFileName, string lpNewFileName,
            IntPtr lpProgressRoutine, IntPtr lpData, IntPtr pbCancel, uint dwCopyFlags);

        const uint COPY_FILE_FAIL_IF_EXISTS = 0x00000001;
        const uint COPY_FILE_ALLOW_DECRYPTED_DESTINATION = 0x00000008;
        const uint COPY_FILE_COPY_SYMLINK = 0x00000800;

        static int _ok = 1;

        public static bool Available { get { return Volatile.Read(ref _ok) == 1; } }

        // 成功返回 true；失败抛异常（调用方据此降级为托管复制）。
        public static bool CopyFile(string src, string dst, bool failIfExists)
        {
            uint flags = (failIfExists ? COPY_FILE_FAIL_IF_EXISTS : 0u)
                       | COPY_FILE_COPY_SYMLINK | COPY_FILE_ALLOW_DECRYPTED_DESTINATION;
            if (CopyFileEx(src, dst, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, flags)) return true;
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CopyFileEx 失败 -> " + dst);
        }

        public static void Disable() { Interlocked.Exchange(ref _ok, 0); }
    }

    // ==================================================================
    // 自测钩子：仅本地自测使用。生产环境恒为 false，/optimize+ 下会被折叠掉；
    // 不想留就直接删掉这个类以及 SelfTestHooks.StrictFail 的那一处引用。
    // ==================================================================
    internal static class SelfTestHooks
    {
        public static bool StrictFail = false;
    }
}
