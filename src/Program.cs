// Program.cs
// 右键菜单工具箱（ContextToolbox）统一路由入口
// 支持命令：
//   --daemon               : 启动单实例统一系统托盘守护（双泳道队列 + Alt+C/X/V 热键）
//   --center               : 打开四页签控制中心（默认双泳道队列）
//   --queue                : 打开控制中心 -> 双泳道传输队列
//   --cloud                : 打开控制中心 -> Altare 云端管理
//   --local-copy <path>    : 弹出目标目录选择 -> 加入本地高速复制泳道
//   --local-move <path>    : 弹出目标目录选择 -> 加入本地高速移动泳道
//   --upload-bg <files...> : 静默加入云端上传泳道（配合 --days / --compress / --preset）
//   --upload-ask <files...>: 打开前台上传与 FFmpeg 压缩窗口（支持一键转后台）
//   --unlock [path]        : 打开文件/文件夹占用检测与解锁面板 (Unlocker)
//   --copypath <path>      : 复制完整路径到剪贴板
//   --hash <file>          : 计算并展示 MD5 & SHA256
//   --undo                 : 安全撤销最近一笔本地复制/移动
//   --settings             : 打开统一设置面板
//   --register-menu        : 立即写入 HKCU 统一右键菜单
//   --unregister-menu      : 立即移除 HKCU 统一右键菜单
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            EnableModernTls();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string mode = "center";
            bool justUpgraded = false;
            int? daysOverride = null;
            bool? compressOverride = null;
            string presetOverride = null;
            string destOverride = null;
            var targets = new List<string>();

            bool endOfFlags = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = (args[i] ?? "").Trim();
                if (string.IsNullOrEmpty(a)) continue;
                if (!endOfFlags && a == "--") { endOfFlags = true; continue; }
                string low = a.ToLowerInvariant();

                if (!endOfFlags && low == "--daemon") mode = "daemon";
                else if (!endOfFlags && low == "--center") mode = "center";
                else if (!endOfFlags && (low == "--queue")) mode = "queue";
                else if (!endOfFlags && (low == "--history" || low == "--undo-tree")) mode = "history";
                else if (!endOfFlags && (low == "--cloud" || low == "--manager")) mode = "cloud";
                else if (!endOfFlags && low == "--local-copy") mode = "local-copy";
                else if (!endOfFlags && low == "--local-move") mode = "local-move";
                else if (!endOfFlags && (low == "--upload-bg" || low == "--enqueue")) mode = "upload-bg";
                else if (!endOfFlags && (low == "--upload-ask" || low == "--ask")) mode = "upload-ask";
                else if (!endOfFlags && low == "--unlock-now") mode = "unlock-now";
                else if (!endOfFlags && low == "--unlock-shred") mode = "unlock-shred";
                else if (!endOfFlags && (low == "--unlock" || low == "--unlocker")) mode = "unlock";
                else if (!endOfFlags && low == "--copypath") mode = "copypath";
                else if (!endOfFlags && (low == "--hash" || low == "--md5")) mode = "hash";
                else if (!endOfFlags && low == "--dissolve") mode = "dissolve";
                else if (!endOfFlags && low == "--classify") mode = "classify";
                else if (!endOfFlags && low == "--latest") mode = "latest";
                else if (!endOfFlags && low == "--dirlist") mode = "dirlist";
                else if (!endOfFlags && low == "--ai-pack") mode = "ai-pack";
                else if (!endOfFlags && low == "--img-obf") mode = "img-obf";
                else if (!endOfFlags && low == "--music-rec") mode = "music-rec";
                else if (!endOfFlags && low == "--music-rec-live") mode = "music-rec-live";
                else if (!endOfFlags && low == "--music-rec-history") mode = "music-rec-history";
                else if (!endOfFlags && low == "--split-send") mode = "split-send";
                else if (!endOfFlags && low == "--receive") mode = "receive";
                else if (!endOfFlags && low == "--proxy-launch") mode = "proxy-launch";
                else if (!endOfFlags && low == "--proxy-hub") mode = "proxy-hub";
                else if (!endOfFlags && low == "--undo") mode = "undo";
                else if (!endOfFlags && low == "--redo") mode = "redo";
                else if (!endOfFlags && low == "--settings-topmenu") mode = "settings-topmenu";
                else if (!endOfFlags && low == "--settings-hotkeys") mode = "settings-hotkeys";
                else if (!endOfFlags && (low == "--settings-sync" || low == "--account")) mode = "settings-sync";
                else if (!endOfFlags && low == "--settings") mode = "settings";
                else if (!endOfFlags && low == "--quit-daemon") mode = "quit-daemon";
                else if (!endOfFlags && low == "--just-upgraded") justUpgraded = true;
                else if (!endOfFlags && low == "--register-menu") mode = "register-menu";
                else if (!endOfFlags && low == "--unregister-menu") mode = "unregister-menu";
                else if (!endOfFlags && low == "--clean-legacy") mode = "clean-legacy";
                else if (!endOfFlags && low == "--compress") compressOverride = true;
                else if (!endOfFlags && low == "--no-compress") compressOverride = false;
                else if (!endOfFlags && low == "--dest" && i + 1 < args.Length)
                {
                    destOverride = CleanPath(args[++i]);
                }
                else if (!endOfFlags && low == "--days" && i + 1 < args.Length)
                {
                    int d; if (int.TryParse(args[++i], out d) && d >= 0) daysOverride = d;
                }
                else if (!endOfFlags && low == "--preset" && i + 1 < args.Length)
                {
                    presetOverride = args[++i];
                }
                else if (endOfFlags || !a.StartsWith("-") || File.Exists(a) || Directory.Exists(a))
                {
                    string clean = CleanPath(a);
                    if (!string.IsNullOrEmpty(clean)) targets.Add(clean);
                }
            }

            if (mode == "quit-daemon")
            {
                if (DaemonClient.IsDaemonRunning())
                    DaemonClient.SendCommand(new DaemonCommand { Action = "quit" }, false);
                return;
            }
            if (mode == "register-menu")
            {
                RegistryMenuManager.ApplyMenus(ToolboxSettings.Load(), Application.ExecutablePath);
                return;
            }
            if (mode == "unregister-menu")
            {
                RegistryMenuManager.RemoveAllMenus();
                return;
            }
            if (mode == "clean-legacy")
            {
                LegacyFastCopyCleaner.UninstallLegacy(true);
                return;
            }

            // 单实例托盘守护模式
            if (mode == "daemon")
            {
                bool created;
                using (var mutex = new Mutex(true, DaemonClient.MutexName, out created))
                {
                    if (!created) return;
                    using (var ctx = new TransferDaemonContext())
                        Application.Run(ctx);
                    GC.KeepAlive(mutex);
                }
                return;
            }

            // 合并 Windows 资源管理器多选文件右键同时拉起的多进程请求
            if (targets.Count == 1 && string.IsNullOrEmpty(destOverride) && IsMultiSelectBatchMode(mode))
            {
                targets = CoalesceExplorerMultiSelect(mode, targets);
                if (targets == null || targets.Count == 0) return;
            }

            // 无需云端密钥的纯本地工具直接响应
            if (mode == "unlock-now")
            {
                if (targets.Count > 0)
                {
                    if (!DaemonClient.SendCommand(new DaemonCommand { Action = "quick_unlock", Files = targets }, true))
                    {
                        // 守护不可达时直接本地执行
                        string needUi = null;
                        var killed = new List<string>();
                        foreach (string t in targets)
                        {
                            var res = UnlockerEngine.QuickUnlock(t);
                            foreach (string k in res.KilledNames) if (!killed.Contains(k)) killed.Add(k);
                            if (res.NeedsInteractive && needUi == null) needUi = t;
                        }
                        if (needUi != null) Application.Run(new UnlockerForm(needUi));
                        else ModernDialog.Show(null, "一键解除占用完成",
                            killed.Count > 0 ? ("已释放进程：" + string.Join(", ", killed.ToArray())) : "未检测到进程占用。",
                            ModernDialogType.Success);
                    }
                }
                return;
            }
            if (mode == "unlock-shred")
            {
                if (targets.Count > 0) RunQuickShredFlow(targets);
                return;
            }
            if (mode == "unlock")
            {
                string target = targets.Count > 0 ? targets[0] : "";
                Application.Run(new UnlockerForm(target));
                return;
            }
            if (mode == "copypath")
            {
                if (targets.Count > 0)
                {
                    string joined = string.Join(Environment.NewLine, targets.ToArray());
                    UiTheme.CopyTextSafe(joined);
                    ModernDialog.Show(null, "路径已复制", "以下路径已复制到系统剪贴板：\n\n" + joined, ModernDialogType.Success, joined);
                }
                return;
            }
            if (mode == "hash")
            {
                if (targets.Count > 0 && File.Exists(targets[0]))
                {
                    try
                    {
                        string md5, sha256;
                        UnlockerEngine.ComputeFileHashes(targets[0], out md5, out sha256);
                        UiTheme.CopyTextSafe(md5);
                        string body = string.Format("文件：{0}\n大小：{1}\n\nMD5（已自动复制）：\n{2}\n\nSHA256：\n{3}",
                            Path.GetFileName(targets[0]), FormatUtil.FormatBytes(new FileInfo(targets[0]).Length), md5, sha256);
                        ModernDialog.Show(null, "文件校验码计算完成", body, ModernDialogType.Success, md5 + Environment.NewLine + sha256);
                    }
                    catch (Exception ex) { ModernDialog.Show(null, "计算失败", ex.Message, ModernDialogType.Error); }
                }
                return;
            }
            if (mode == "dissolve")
            {
                Application.Run(new DissolveFoldersForm(targets));
                return;
            }
            if (mode == "classify")
            {
                Application.Run(new ClassifyFilesForm(targets.Count > 0 ? targets[0] : ""));
                return;
            }
            if (mode == "latest")
            {
                Application.Run(new LatestFilesForm(targets.Count > 0 ? targets[0] : ""));
                return;
            }
            if (mode == "dirlist")
            {
                Application.Run(new DirListToolForm(targets.Count > 0 ? targets[0] : ""));
                return;
            }
            if (mode == "ai-pack")
            {
                Application.Run(new AiPackerToolForm(targets.Count > 0 ? targets[0] : ""));
                return;
            }
            if (mode == "img-obf")
            {
                Application.Run(new ImageObfuscatorForm(targets));
                return;
            }
            if (mode == "music-rec")
            {
                Application.Run(new MusicRecForm(targets.Count > 0 ? targets[0] : null));
                return;
            }
            if (mode == "music-rec-live")
            {
                Application.Run(new MusicRecForm(null));
                return;
            }
            if (mode == "music-rec-history")
            {
                Application.Run(new MusicRecHistoryForm());
                return;
            }
            if (mode == "split-send")
            {
                Application.Run(new LargeFileTransferForm(targets.Count > 0 ? targets[0] : null, 0));
                return;
            }
            if (mode == "receive")
            {
                Application.Run(new LargeFileTransferForm(targets.Count > 0 ? targets[0] : null, 1));
                return;
            }
            if (mode == "proxy-launch")
            {
                if (targets.Count > 0)
                {
                    string msg;
                    bool ok = ProxyLauncherEngine.LaunchWithProxy(targets[0], ProxyHubConfig.Load(), out msg);
                    if (!ok)
                        ModernDialog.Show(null, "代理化启动失败", msg, ModernDialogType.Warning);
                }
                return;
            }
            if (mode == "undo" || mode == "redo")
            {
                bool isRedo = (mode == "redo");
                string ipcAct = isRedo ? "undo_tree_redo" : "undo_tree_undo";
                var resp = DaemonClient.SendRequest(new DaemonCommand { Action = ipcAct, Mode = "abort" }, true);
                if (resp != null && resp.Available)
                {
                    if (resp.HasConflict)
                    {
                        string chosenMode, relocateDir;
                        if (!UndoConflictPrompt.Ask(null, resp.Message, resp.ConflictDetail, out chosenMode, out relocateDir))
                            return;
                        resp = DaemonClient.SendRequest(new DaemonCommand
                        {
                            Action = ipcAct,
                            Mode = chosenMode,
                            RelocateDir = relocateDir
                        }, true);
                    }
                    ModernDialog.Show(null,
                        (resp != null && resp.Ok) ? (isRedo ? "✔ 重做完成" : "✔ 撤销完成") : (isRedo ? "重做提示" : "撤销提示"),
                        (resp != null && !string.IsNullOrEmpty(resp.Message)) ? resp.Message : (isRedo ? "没有可重做的操作节点。" : "没有可撤销的操作节点。"),
                        (resp != null && resp.Ok) ? ModernDialogType.Success : ModernDialogType.Warning);
                    return;
                }

                if (isRedo)
                {
                    ModernDialog.Show(null, "重做未执行", "撤销树守护未就绪，请在控制中心「撤销树与历史」页查看。", ModernDialogType.Warning);
                    return;
                }
                string stdout, stderr;
                int code = FastCopyBridge.RunEngineTool(new[] { "undo" }, out stdout, out stderr);
                ModernDialog.Show(null, code == 0 ? "撤销完成" : "撤销未执行",
                    string.IsNullOrEmpty(stdout) ? (string.IsNullOrEmpty(stderr) ? "没有可撤销的历史记录。" : stderr) : stdout,
                    code == 0 ? ModernDialogType.Success : ModernDialogType.Warning);
                return;
            }
            if (mode == "local-copy" || mode == "local-move")
            {
                if (targets.Count == 0) return;
                bool isMove = (mode == "local-move");
                string dest = !string.IsNullOrEmpty(destOverride)
                    ? destOverride
                    : FolderPicker.PickFolder("请选择" + (isMove ? "极速移动" : "极速复制") + "的目标文件夹");
                if (string.IsNullOrEmpty(dest)) return;

                var localCfg = AppConfig.LoadUnified();
                if (!string.IsNullOrEmpty(destOverride) || localCfg.LocalUseFgWindow)
                {
                    Application.Run(new LocalTransferForm(targets, dest, isMove));
                }
                else
                {
                    DaemonClient.SendCommand(new DaemonCommand
                    {
                        Action = "enqueue_local",
                        Kind = isMove ? "move" : "copy",
                        Files = targets,
                        DestDir = dest
                    }, true);
                }
                return;
            }

            // 加载统一配置（如尚无云端密钥但有 config.enc，只在需要云端时提示解锁）
            var cfg = AppConfig.LoadUnified();
            if (mode == "settings" || mode == "settings-hotkeys" || mode == "settings-topmenu" || mode == "settings-sync")
            {
                int sTab = 0;
                if (mode == "settings-topmenu") sTab = 1;
                else if (mode == "settings-hotkeys") sTab = 2;
                else if (mode == "settings-sync") sTab = 5;
                using (var dlg = new SettingsForm(cfg, sTab)) dlg.ShowDialog();
                return;
            }

            if (mode == "upload-bg" || mode == "upload-ask")
            {
                cfg = EnsureCloudReady(cfg);
                if (cfg == null) return;

                var validFiles = new List<string>();
                foreach (string f in targets) if (File.Exists(f)) validFiles.Add(f);
                if (validFiles.Count == 0) return;

                int days = daysOverride.HasValue ? daysOverride.Value : cfg.DefaultDays;
                bool cmp = compressOverride.HasValue ? compressOverride.Value : cfg.FfmpegDefaultEnabled;
                string preset = !string.IsNullOrEmpty(presetOverride) ? presetOverride : cfg.FfmpegPreset;

                if (mode == "upload-bg")
                {
                    DaemonClient.SendCommand(new DaemonCommand
                    {
                        Action = "enqueue_cloud",
                        Files = validFiles,
                        Days = days,
                        Compress = cmp,
                        Preset = preset
                    }, true);
                    return;
                }
                else
                {
                    Application.Run(new UploadForm(cfg, new UploadLaunchOptions
                    {
                        Files = validFiles,
                        Days = days,
                        CompressEnabled = cmp,
                        PresetId = preset,
                        AutoStart = false
                    }));
                    return;
                }
            }

            // 默认打开控制中心（拖入文件时若已开启云端模块且配置了凭证，支持快捷进入上传弹窗）
            if (mode == "center" && targets.Count > 0 && File.Exists(targets[0]) && cfg.Settings.EnableAltare)
            {
                cfg = EnsureCloudReady(cfg);
                if (cfg == null) return;
                Application.Run(new UploadForm(cfg, new UploadLaunchOptions { Files = targets, Days = cfg.DefaultDays, CompressEnabled = cfg.FfmpegDefaultEnabled, PresetId = cfg.FfmpegPreset, AutoStart = false }));
                return;
            }

            // 控制中心单实例锁：防止启动冷窗期内连按 F10 或重复点击弹出多个控制中心
            bool centerCreated;
            using (var centerMutex = new Mutex(true, @"Local\ContextToolbox_MainCenter_SingleInstance", out centerCreated))
            {
                if (!centerCreated)
                {
                    BringExistingCenterToFront();
                    return;
                }
                Application.Run(new MainCenterForm(cfg, mode, justUpgraded));
                GC.KeepAlive(centerMutex);
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool EnumWindows(EnumCenterProc cb, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        delegate bool EnumCenterProc(IntPtr hWnd, IntPtr lParam);

        static void BringExistingCenterToFront()
        {
            try
            {
                EnumWindows((hWnd, lp) =>
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    var sb = new StringBuilder(128);
                    if (GetWindowText(hWnd, sb, sb.Capacity) > 0)
                    {
                        string title = sb.ToString();
                        if (title.StartsWith("右键菜单工具箱", StringComparison.Ordinal) && title.Contains("统一控制中心"))
                        {
                            if (IsIconic(hWnd)) ShowWindow(hWnd, 9);
                            SetForegroundWindow(hWnd);
                            return false;
                        }
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        static void RunQuickShredFlow(List<string> targets)
        {
            string label = targets.Count == 1
                ? targets[0]
                : string.Format("{0} 等共 {1} 个文件/文件夹", targets[0], targets.Count);

            var choice = MessageBox.Show(
                "即将自动解除占用并删除以下目标：\n\n" + label +
                "\n\n• 点「是」：解锁并移入回收站（安全可还原）\n• 点「否」：解锁并彻底永久粉碎（不可恢复！）\n• 点「取消」：放弃操作",
                "💥 解除占用并粉碎 (Unlocker)",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Warning);

            if (choice == DialogResult.Cancel) return;
            bool permanent = (choice == DialogResult.No);

            var errs = new List<string>();
            string needPanel = null;
            int doneCount = 0;

            foreach (string t in targets)
            {
                var u = UnlockerEngine.QuickUnlock(t);
                if (u.NeedsInteractive && needPanel == null) needPanel = t;
                try
                {
                    if (permanent) UnlockerEngine.DeletePermanently(t);
                    else UnlockerEngine.DeleteToRecycleBin(t);
                    doneCount++;
                }
                catch (Exception ex)
                {
                    errs.Add(Path.GetFileName(t.TrimEnd('\\')) + ": " + ex.Message);
                    if (needPanel == null) needPanel = t;
                }
            }

            if (errs.Count == 0)
            {
                ModernDialog.Show(null, permanent ? "✔ 彻底粉碎完成" : "✔ 已解锁并移入回收站",
                    string.Format("成功处理 {0} 个目标。", doneCount), ModernDialogType.Success);
            }
            else
            {
                ModernDialog.Show(null, "部分目标仍被保护锁定",
                    string.Join("\n", errs.ToArray()) + "\n\n即将打开解锁面板，可尝试点击「🛡 管理员重检」。",
                    ModernDialogType.Warning);
                if (!string.IsNullOrEmpty(needPanel))
                    Application.Run(new UnlockerForm(needPanel));
            }
        }

        static AppConfig EnsureCloudReady(AppConfig cfg)
        {
            if (cfg != null && cfg.HasCloudCredentials()) return cfg;
            string enc = AppPaths.FindExistingEncConfigPath();
            if (!string.IsNullOrEmpty(enc))
            {
                using (var u = new UnlockForm(enc))
                {
                    if (u.ShowDialog() == DialogResult.OK && u.UnlockedConfig != null) return u.UnlockedConfig;
                    if (!u.WantsManualSetup) return null;
                }
            }
            using (var s = new SettingsForm(cfg))
            {
                if (s.ShowDialog() == DialogResult.OK && s.SavedConfig != null && s.SavedConfig.HasCloudCredentials())
                    return s.SavedConfig;
            }
            return null;
        }

        static bool IsMultiSelectBatchMode(string mode)
        {
            return mode == "local-copy" || mode == "local-move"
                || mode == "upload-bg" || mode == "upload-ask"
                || mode == "copypath" || mode == "unlock-now" || mode == "unlock-shred"
                || mode == "dissolve" || mode == "img-obf";
        }

        /// <summary>
        /// Windows 资源管理器多选文件点击右键会为每个文件启动一个进程，通过命名互斥锁 + 短窗聚合将其合并为单批任务。
        /// </summary>
        static List<string> CoalesceExplorerMultiSelect(string mode, List<string> targets)
        {
            string mutexName = @"Local\ContextToolbox_Batch_" + mode;
            string dir = AppPaths.AppDataDir;
            string batchFile = Path.Combine(dir, "batch_" + mode + ".txt");
            string leadFile = Path.Combine(dir, "batch_" + mode + ".lead");

            try
            {
                Directory.CreateDirectory(dir);
                bool isLeader = false;
                using (var mtx = new Mutex(false, mutexName))
                {
                    try { mtx.WaitOne(5000); } catch (AbandonedMutexException) { }
                    try
                    {
                        bool activeLeader = File.Exists(leadFile)
                            && (DateTime.UtcNow - File.GetLastWriteTimeUtc(leadFile)).TotalSeconds < 2.0;
                        if (activeLeader)
                        {
                            File.AppendAllLines(batchFile, targets, Encoding.UTF8);
                            return null;
                        }
                        isLeader = true;
                        File.WriteAllText(leadFile, DateTime.UtcNow.ToString("o"), Encoding.UTF8);
                        File.WriteAllLines(batchFile, targets, Encoding.UTF8);
                    }
                    finally { try { mtx.ReleaseMutex(); } catch { } }
                }

                if (!isLeader) return null;
                Thread.Sleep(220);

                var merged = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var mtx = new Mutex(false, mutexName))
                {
                    try { mtx.WaitOne(5000); } catch (AbandonedMutexException) { }
                    try
                    {
                        if (File.Exists(batchFile))
                        {
                            foreach (string line in File.ReadAllLines(batchFile, Encoding.UTF8))
                            {
                                string clean = CleanPath(line);
                                if (!string.IsNullOrEmpty(clean) && seen.Add(clean)) merged.Add(clean);
                            }
                            try { File.Delete(batchFile); } catch { }
                        }
                        try { File.Delete(leadFile); } catch { }
                    }
                    finally { try { mtx.ReleaseMutex(); } catch { } }
                }
                return merged.Count > 0 ? merged : targets;
            }
            catch
            {
                return targets;
            }
        }

        static string CleanPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            p = p.Replace("\"", "").Trim();
            if (p.Length == 2 && p[1] == ':' && char.IsLetter(p[0])) p += "\\";
            return p;
        }

        static void EnableModernTls()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288; }
            catch { try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { } }
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;
        }
    }
}
