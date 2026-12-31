// ToolboxConfig.cs
// 右键菜单工具箱（ContextToolbox）统一分层配置与双泳道任务模型
// 设计原则：
//   1. settings.json（无敏感信息）：模块开关、热键、FFmpeg、短链模式、代理、界面偏好
//   2. secrets.local.json（仅存本机，自动兼容已有 D:\altare-video-share\config.json）+ config.enc（口令加密同步）
//   3. 双泳道统一传输队列模型（LocalLane 本地磁盘 + CloudLane 云端上传），各自独立并发互不阻塞
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace ContextToolbox
{
    internal static class DiagnosticLog
    {
        static readonly object LogLock = new object();

        public static void Warn(string category, string message, Exception ex = null)
        {
            Write("WARN", category, message, ex);
        }

        public static void Error(string category, string message, Exception ex = null)
        {
            Write("ERROR", category, message, ex);
        }

        static void Write(string level, string category, string message, Exception ex)
        {
            try
            {
                lock (LogLock)
                {
                    Directory.CreateDirectory(AppPaths.LogDir);
                    string logFile = Path.Combine(AppPaths.LogDir, "diag_" + DateTime.Now.ToString("yyyyMMdd") + ".log");
                    string line = string.Format("[{0}] [{1}] [{2}] {3}{4}{5}",
                        DateTime.Now.ToString("HH:mm:ss"),
                        level,
                        string.IsNullOrEmpty(category) ? "General" : category,
                        message ?? "",
                        ex != null ? (" | " + ex.GetType().Name + ": " + ex.Message) : "",
                        Environment.NewLine);
                    File.AppendAllText(logFile, line, new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }

    internal static class AppPaths
    {
        public const string DefaultEndpoint = "https://u3.altare.global";
        public const string DefaultRegion = "auto";
        public const int DefaultDays = 7;
        public const long FreeQuotaBytes = 10L * 1024 * 1024 * 1024; // 10 GB

        public static bool IsPortableMode
        {
            get
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                return File.Exists(Path.Combine(baseDir, "portable.marker"));
            }
        }

        public static string PortableRoot
        {
            get { return AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'); }
        }

        public static string AppDataDir
        {
            get
            {
                if (IsPortableMode) return Path.Combine(PortableRoot, "data");
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ContextToolbox");
            }
        }

        public static string FastCopyDataDir
        {
            get
            {
                if (IsPortableMode) return Path.Combine(PortableRoot, "data", "fastcopy");
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastCopyLite");
            }
        }

        public static string BinDir { get { return IsPortableMode ? PortableRoot : Path.Combine(AppDataDir, "bin"); } }
        public static string LogDir { get { return IsPortableMode ? Path.Combine(PortableRoot, "logs") : Path.Combine(AppDataDir, "logs"); } }
        public static string ModulesDir { get { return IsPortableMode ? Path.Combine(PortableRoot, "modules") : Path.Combine(AppDataDir, "modules"); } }
        public static string AuditDbPath { get { return Path.Combine(AppDataDir, "toolbox_audit.db"); } }
        public static string SettingsPath { get { return Path.Combine(AppDataDir, "settings.json"); } }
        public static string QueuePath { get { return Path.Combine(AppDataDir, "transfer_queue.json"); } }
        public static string CloudHistoryPath { get { return Path.Combine(AppDataDir, "cloud_history.json"); } }
        public static string SourceDirMarker { get { return Path.Combine(AppDataDir, "source_dir.txt"); } }
        public static string FastCopyEngineExe { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FastCopyEngine.exe"); } }
        public static string ClipGuardExe { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ClipGuard.exe"); } }
        public static string ClipProbeExe { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ClipProbe.exe"); } }
        public static string ClipGuardLogPath { get { return Path.Combine(LogDir, "clipguard.log"); } }
        public static string FastCopyEngineLogPath { get { return Path.Combine(FastCopyDataDir, "logs", "engine.log"); } }
        public static string FastCopyProgressPath { get { return Path.Combine(FastCopyDataDir, "progress.json"); } }

        public static string GetSourceDir()
        {
            try
            {
                if (File.Exists(SourceDirMarker))
                {
                    string p = File.ReadAllText(SourceDirMarker, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) return p;
                }
            }
            catch { }
            return AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        }

        public static List<string> GetSecretConfigCandidates()
        {
            var list = new List<string>();
            if (IsPortableMode)
                list.Add(Path.Combine(PortableRoot, "config", "secrets.local.json"));
            if (Directory.Exists(@"D:\"))
            {
                list.Add(@"D:\altare-video-share\config.json");
                list.Add(@"D:\context-toolbox\secrets.local.json");
            }
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            list.Add(Path.Combine(AppDataDir, "secrets.local.json"));
            list.Add(Path.Combine(local, "altare-video-share", "config.json"));
            return list;
        }

        public static string GetPreferredSecretPath()
        {
            if (IsPortableMode)
            {
                string portableSec = Path.Combine(PortableRoot, "config", "secrets.local.json");
                if (File.Exists(portableSec)) return portableSec;
            }
            foreach (string p in GetSecretConfigCandidates())
            {
                if (File.Exists(p)) return p;
            }
            if (IsPortableMode) return Path.Combine(PortableRoot, "config", "secrets.local.json");
            return Path.Combine(AppDataDir, "secrets.local.json");
        }

        public static string FindExistingEncConfigPath()
        {
            var candidates = new List<string>();
            string srcDir = GetSourceDir();
            if (!string.IsNullOrEmpty(srcDir))
            {
                candidates.Add(Path.Combine(srcDir, "config.enc"));
                candidates.Add(Path.Combine(srcDir, "secrets.enc"));
            }
            string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            candidates.Add(Path.Combine(baseDir, "config.enc"));
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return null;
        }

        public static string GetTargetEncConfigPath()
        {
            string srcDir = GetSourceDir();
            if (!string.IsNullOrEmpty(srcDir) && Directory.Exists(srcDir))
                return Path.Combine(srcDir, "config.enc");
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.enc");
        }
    }

    [DataContract]
    internal class HotkeyBinding
    {
        [DataMember(Name = "mod")] public uint Mod { get; set; } // 1=Alt, 2=Ctrl, 4=Shift (0 允许用于 F1~F12 单键)
        [DataMember(Name = "vk")] public uint Vk { get; set; }

        public static bool IsSingleAllowedVk(uint vk)
        {
            // 允许单键使用 F1..F12 (112..123)、Pause(19)、ScrollLock(145)、PrintScreen(44)
            return (vk >= 112 && vk <= 123) || vk == 19 || vk == 145 || vk == 44;
        }

        public bool Assigned { get { return Vk != 0 && (Mod != 0 || IsSingleAllowedVk(Vk)); } }

        public HotkeyBinding Clone() { return new HotkeyBinding { Mod = Mod, Vk = Vk }; }

        public static HotkeyBinding Make(uint mod, uint vk) { return new HotkeyBinding { Mod = mod, Vk = vk }; }

        public string Display()
        {
            if (!Assigned) return "（未设置）";
            var parts = new List<string>();
            if ((Mod & 2) != 0) parts.Add("Ctrl");
            if ((Mod & 1) != 0) parts.Add("Alt");
            if ((Mod & 4) != 0) parts.Add("Shift");
            parts.Add(VkName(Vk));
            return string.Join(" + ", parts.ToArray());
        }

        static string VkName(uint vk)
        {
            if (vk >= 'A' && vk <= 'Z') return ((char)vk).ToString();
            if (vk >= '0' && vk <= '9') return ((char)vk).ToString();
            if (vk >= 112 && vk <= 123) return "F" + (vk - 111);
            if (vk == 46) return "Delete";
            if (vk == 8) return "Backspace";
            if (vk == 45) return "Insert";
            if (vk == 36) return "Home";
            if (vk == 35) return "End";
            if (vk == 19) return "Pause";
            if (vk == 44) return "PrintScreen";
            if (vk == 145) return "ScrollLock";
            return "VK" + vk;
        }
    }

    [DataContract]
    internal class TopMenuEntry
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "enabled")] public bool Enabled { get; set; }
        [DataMember(Name = "label", EmitDefaultValue = false)] public string CustomLabel { get; set; }

        public TopMenuEntry Clone()
        {
            return new TopMenuEntry { Id = Id, Enabled = Enabled, CustomLabel = CustomLabel };
        }
    }

    internal class TopMenuActionDef
    {
        public string Id;
        public string DefaultLabel;
        public string Module; // "fastcopy" | "cloud" | "unlocker" | "quick" | "core"
        public string Args;
        public string BgArgs;
        public bool OnFiles;
        public bool OnDirs;
        public bool OnDirBg;
        public bool OnDesktopBg;

        public string ScopeText()
        {
            var list = new List<string>();
            if (OnFiles) list.Add("文件");
            if (OnDirs) list.Add("文件夹");
            if (OnDirBg) list.Add("目录空白");
            if (OnDesktopBg) list.Add("桌面");
            return string.Join(" / ", list.ToArray());
        }
    }

    internal static class TopMenuCatalog
    {
        public static readonly TopMenuActionDef[] All = new[]
        {
            new TopMenuActionDef { Id = "copypath",     DefaultLabel = "复制路径",              Module = "quick",    Args = "--copypath \"%1\"",              OnFiles = true, OnDirs = true },
            new TopMenuActionDef { Id = "upload_ask",   DefaultLabel = "☁ 云端上传面板",        Module = "cloud",    Args = "--upload-ask \"%1\"",            OnFiles = true },
            new TopMenuActionDef { Id = "upload_bg",    DefaultLabel = "☁ 云端后台分享",        Module = "cloud",    Args = "--upload-bg --days 7 \"%1\"",    OnFiles = true },
            new TopMenuActionDef { Id = "history_undo", DefaultLabel = "↩ 历史与撤销面板",      Module = "fastcopy", Args = "--history",                      OnFiles = true, OnDirs = true, OnDirBg = true, OnDesktopBg = true },
            new TopMenuActionDef { Id = "local_copy",   DefaultLabel = "⚡ 极速复制到…",        Module = "fastcopy", Args = "--local-copy \"%1\"",            OnFiles = true, OnDirs = true },
            new TopMenuActionDef { Id = "local_move",   DefaultLabel = "⚡ 极速移动到…",        Module = "fastcopy", Args = "--local-move \"%1\"",            OnFiles = true, OnDirs = true },
            new TopMenuActionDef { Id = "unlock_now",   DefaultLabel = "🔓 一键解除占用",       Module = "unlocker", Args = "--unlock-now \"%1\"", BgArgs = "--unlock-now \"%V\"", OnFiles = true, OnDirs = true, OnDirBg = true },
            new TopMenuActionDef { Id = "unlock_ui",    DefaultLabel = "🔓 占用解锁面板",       Module = "unlocker", Args = "--unlock \"%1\"",     BgArgs = "--unlock \"%V\"",     OnFiles = true, OnDirs = true, OnDirBg = true },
            new TopMenuActionDef { Id = "unlock_shred", DefaultLabel = "💥 解除占用并粉碎",     Module = "unlocker", Args = "--unlock-shred \"%1\"",          OnFiles = true, OnDirs = true },
            new TopMenuActionDef { Id = "hash",         DefaultLabel = "🔑 计算 MD5 / SHA256",  Module = "quick",    Args = "--hash \"%1\"",                  OnFiles = true },
            new TopMenuActionDef { Id = "dissolve",     DefaultLabel = "📂 批量解散文件夹",      Module = "quick",    Args = "--dissolve \"%1\"",              BgArgs = "--dissolve \"%V\"", OnDirs = true, OnDirBg = true },
            new TopMenuActionDef { Id = "classify",     DefaultLabel = "🗂 文件夹归档整理",      Module = "quick",    Args = "--classify \"%1\"",              BgArgs = "--classify \"%V\"", OnDirs = true, OnDirBg = true },
            new TopMenuActionDef { Id = "latest",       DefaultLabel = "🕒 筛选最新文件",        Module = "quick",    Args = "--latest \"%1\"",                BgArgs = "--latest \"%V\"",   OnDirs = true, OnDirBg = true },
            new TopMenuActionDef { Id = "dirlist",      DefaultLabel = "📊 生成目录清单",        Module = "quick",    Args = "--dirlist \"%1\"",               BgArgs = "--dirlist \"%V\"",  OnDirs = true, OnDirBg = true },
            new TopMenuActionDef { Id = "aipack",       DefaultLabel = "📦 项目 AI 打包",        Module = "quick",    Args = "--ai-pack \"%1\"",               BgArgs = "--ai-pack \"%V\"",  OnDirs = true, OnDirBg = true },
            new TopMenuActionDef { Id = "imgobf",       DefaultLabel = "🖼 图片混淆 / 解混淆",   Module = "quick",    Args = "--img-obf \"%1\"",               BgArgs = "--img-obf \"%V\"",  OnFiles = true, OnDirs = true, OnDirBg = true },
            new TopMenuActionDef { Id = "music_rec",    DefaultLabel = "🎵 听歌识曲 / 识别 BGM", Module = "music_rec", Args = "--music-rec \"%1\"",            BgArgs = "--music-rec-live",  OnFiles = true, OnDirBg = true, OnDesktopBg = true },
            new TopMenuActionDef { Id = "dev_transfer", DefaultLabel = "📦 大文件切片与设备直传", Module = "quick",   Args = "--split-send \"%1\"",            BgArgs = "--receive",         OnFiles = true, OnDirBg = true, OnDesktopBg = true },
            new TopMenuActionDef { Id = "proxy_launch", DefaultLabel = "🌐 走当前代理启动",      Module = "quick",    Args = "--proxy-launch \"%1\"",          OnFiles = true },
            new TopMenuActionDef { Id = "proxy_hub",    DefaultLabel = "🌐 代理与资源中心",      Module = "core",     Args = "--proxy-hub",                    OnDirBg = true, OnDesktopBg = true },
            new TopMenuActionDef { Id = "undo_last",    DefaultLabel = "↩ 一键撤销上次传输",    Module = "fastcopy", Args = "--undo",                         OnDirBg = true, OnDesktopBg = true },
            new TopMenuActionDef { Id = "queue",        DefaultLabel = "📥 双泳道传输队列",     Module = "core",     Args = "--queue",                        OnDirBg = true, OnDesktopBg = true }
        };

        public static TopMenuActionDef Find(string id)
        {
            foreach (var a in All)
            {
                if (string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) return a;
            }
            return null;
        }

        public static bool IsModuleEnabled(ToolboxSettings s, string module)
        {
            if (s == null) return true;
            switch (module)
            {
                case "fastcopy": return s.EnableFastCopy;
                case "cloud":    return s.EnableAltare;
                case "unlocker": return s.EnableUnlocker;
                case "quick":    return s.EnableQuickTools;
                case "music_rec": return s.EnableMusicRec;
                default:         return true;
            }
        }

        public static string ModuleDisplayName(string module)
        {
            switch (module)
            {
                case "fastcopy": return "FastCopy 本地";
                case "cloud":    return "云端分享";
                case "unlocker": return "Unlocker 解锁";
                case "quick":    return "快捷工具";
                case "music_rec": return "听歌识曲";
                default:         return "核心入口";
            }
        }
    }

    // ---------------------------------------------------------------- 普通偏好设置（无敏感密钥）
    [DataContract]
    internal class ToolboxSettings
    {
        // 模块与右键菜单开关
        [DataMember(Name = "enable_fastcopy")] public bool EnableFastCopy { get; set; }
        [DataMember(Name = "enable_altare")] public bool EnableAltare { get; set; }
        [DataMember(Name = "enable_unlocker")] public bool EnableUnlocker { get; set; }
        [DataMember(Name = "enable_quick_tools")] public bool EnableQuickTools { get; set; }
        [DataMember(Name = "enable_top_copypath", EmitDefaultValue = false)] public bool? EnableTopCopyPath { get; set; }
        [DataMember(Name = "top_menu_init", EmitDefaultValue = false)] public bool TopMenuInit { get; set; }
        [DataMember(Name = "top_menu_items", EmitDefaultValue = false)] public List<TopMenuEntry> TopMenuItems { get; set; }
        [DataMember(Name = "initialized")] public bool Initialized { get; set; }

        // 全局快捷键与剪贴板守护（ClipGuard + UU 自动断环）
        [DataMember(Name = "enable_fastcopy_hotkeys")] public bool EnableFastCopyHotkeys { get; set; }
        [DataMember(Name = "enable_explorer_ctrl_takeover", EmitDefaultValue = false)] public bool EnableExplorerCtrlTakeover { get; set; }
        [DataMember(Name = "enable_clip_guard", EmitDefaultValue = false)] public bool EnableClipGuard { get; set; }
        [DataMember(Name = "clip_guard_init", EmitDefaultValue = false)] public bool ClipGuardInit { get; set; }
        [DataMember(Name = "hotkeys_v2_init", EmitDefaultValue = false)] public bool HotkeysV2Init { get; set; }
        [DataMember(Name = "hk_copy", EmitDefaultValue = false)] public HotkeyBinding HkCopy { get; set; }
        [DataMember(Name = "hk_cut", EmitDefaultValue = false)] public HotkeyBinding HkCut { get; set; }
        [DataMember(Name = "hk_paste", EmitDefaultValue = false)] public HotkeyBinding HkPaste { get; set; }
        [DataMember(Name = "hk_undo", EmitDefaultValue = false)] public HotkeyBinding HkUndo { get; set; }
        [DataMember(Name = "hk_unlock", EmitDefaultValue = false)] public HotkeyBinding HkUnlock { get; set; }
        [DataMember(Name = "hk_shred", EmitDefaultValue = false)] public HotkeyBinding HkShred { get; set; }
        [DataMember(Name = "hk_open_center", EmitDefaultValue = false)] public HotkeyBinding HkOpenCenter { get; set; }
        [DataMember(Name = "hk_open_center_init", EmitDefaultValue = false)] public bool HkOpenCenterInit { get; set; }

        // 云端对象存储偏好（兼容 Altare U3 / 甲骨文云 Oracle Cloud / R2 / AWS S3 / MinIO）
        [DataMember(Name = "cloud_provider", EmitDefaultValue = false)] public string CloudProvider { get; set; }
        [DataMember(Name = "cloud_path_style", EmitDefaultValue = false)] public bool? CloudPathStyle { get; set; }
        [DataMember(Name = "cloud_quota_gb", EmitDefaultValue = false)] public double? CloudQuotaGb { get; set; }
        [DataMember(Name = "cloud_days_init", EmitDefaultValue = false)] public bool CloudDaysInit { get; set; }
        [DataMember(Name = "default_days")] public int DefaultDays { get; set; }
        [DataMember(Name = "short_link_mode")] public string ShortLinkMode { get; set; }
        [DataMember(Name = "worker_base_url")] public string WorkerBaseUrl { get; set; }
        [DataMember(Name = "worker_raw_mode")] public bool WorkerRawMode { get; set; }
        [DataMember(Name = "bypass_proxy")] public bool BypassSystemProxy { get; set; }
        [DataMember(Name = "parallel_parts")] public int ParallelParts { get; set; }
        [DataMember(Name = "daemon_auto_copy")] public bool DaemonAutoCopy { get; set; }

        // 本地 FastCopy 传输窗口偏好
        [DataMember(Name = "local_use_fg_window", EmitDefaultValue = false)] public bool? LocalUseFgWindow { get; set; }

        // FFmpeg 压缩设置
        [DataMember(Name = "ffmpeg_path")] public string FfmpegPath { get; set; }
        [DataMember(Name = "ffmpeg_default_enabled")] public bool FfmpegDefaultEnabled { get; set; }
        [DataMember(Name = "ffmpeg_preset")] public string FfmpegPreset { get; set; }

        // 前台窗口关闭策略
        [DataMember(Name = "auto_close")] public bool AutoClose { get; set; }
        [DataMember(Name = "auto_close_sec")] public int AutoCloseSec { get; set; }

        // GitHub 自动更新偏好
        [DataMember(Name = "auto_check_updates", EmitDefaultValue = false)] public bool? AutoCheckUpdates { get; set; }
        [DataMember(Name = "last_update_check_unix", EmitDefaultValue = false)] public long LastUpdateCheckUnix { get; set; }
        [DataMember(Name = "skipped_update_version", EmitDefaultValue = false)] public string SkippedUpdateVersion { get; set; }

        // 听歌识曲（网易云 + Shazam，默认系统声卡内录，其次麦克风）
        [DataMember(Name = "enable_music_rec", EmitDefaultValue = false)] public bool EnableMusicRec { get; set; }
        [DataMember(Name = "music_rec_init", EmitDefaultValue = false)] public bool MusicRecInit { get; set; }
        [DataMember(Name = "music_rec_source_v2_init", EmitDefaultValue = false)] public bool MusicRecSourceV2Init { get; set; }
        [DataMember(Name = "music_rec_engines", EmitDefaultValue = false)] public string MusicRecEngines { get; set; } // both_parallel | ncm_first | ncm_only | shazam_only
        [DataMember(Name = "music_rec_source_mode", EmitDefaultValue = false)] public string MusicRecSourceMode { get; set; } // loopback_only | auto | mic_only
        [DataMember(Name = "music_rec_loopback_device_id", EmitDefaultValue = false)] public string MusicRecLoopbackDeviceId { get; set; }
        [DataMember(Name = "music_rec_mic_device_id", EmitDefaultValue = false)] public string MusicRecMicDeviceId { get; set; }
        [DataMember(Name = "music_rec_auto_fallback_mic", EmitDefaultValue = false)] public bool MusicRecAutoFallbackMic { get; set; }
        [DataMember(Name = "music_rec_silence_fallback_sec", EmitDefaultValue = false)] public double MusicRecSilenceFallbackSec { get; set; }
        [DataMember(Name = "music_rec_max_sec", EmitDefaultValue = false)] public int MusicRecMaxSec { get; set; }
        [DataMember(Name = "music_rec_shazam_use_proxy", EmitDefaultValue = false)] public bool MusicRecShazamUseProxy { get; set; }
        [DataMember(Name = "music_rec_ncm_use_proxy", EmitDefaultValue = false)] public bool MusicRecNcmUseProxy { get; set; }
        [DataMember(Name = "music_rec_save_history", EmitDefaultValue = false)] public bool MusicRecSaveHistory { get; set; }
        [DataMember(Name = "hk_music_rec", EmitDefaultValue = false)] public HotkeyBinding HkMusicRec { get; set; }
        [DataMember(Name = "hk_music_rec_init", EmitDefaultValue = false)] public bool HkMusicRecInit { get; set; }

        public void Normalize()
        {
            if (!Initialized)
            {
                EnableFastCopy = true;
                EnableAltare = true;
                EnableUnlocker = true;
                EnableQuickTools = true;
                EnableFastCopyHotkeys = true;
                DaemonAutoCopy = true;
                Initialized = true;
            }
            if (!ClipGuardInit)
            {
                EnableClipGuard = true;
                ClipGuardInit = true;
            }
            if (!HotkeysV2Init)
            {
                if (HkCopy == null) HkCopy = HotkeyBinding.Make(1, (uint)'C');          // Alt+C
                if (HkCut == null) HkCut = HotkeyBinding.Make(1, (uint)'X');            // Alt+X
                if (HkPaste == null) HkPaste = HotkeyBinding.Make(1, (uint)'V');        // Alt+V
                if (HkUndo == null) HkUndo = HotkeyBinding.Make(0, 0);                  // 可选
                if (HkUnlock == null) HkUnlock = HotkeyBinding.Make(1, (uint)'U');      // Alt+U 一键解除占用
                if (HkShred == null) HkShred = HotkeyBinding.Make(5, (uint)'D');        // Alt+Shift+D 一键解锁粉碎
                HotkeysV2Init = true;
            }
            if (HkCopy == null) HkCopy = HotkeyBinding.Make(0, 0);
            if (HkCut == null) HkCut = HotkeyBinding.Make(0, 0);
            if (HkPaste == null) HkPaste = HotkeyBinding.Make(0, 0);
            if (HkUndo == null) HkUndo = HotkeyBinding.Make(0, 0);
            if (HkUnlock == null) HkUnlock = HotkeyBinding.Make(0, 0);
            if (HkShred == null) HkShred = HotkeyBinding.Make(0, 0);
            if (!HkOpenCenterInit)
            {
                if (HkOpenCenter == null) HkOpenCenter = HotkeyBinding.Make(0, 121); // 默认 F10 一键呼出控制中心
                HkOpenCenterInit = true;
            }
            if (HkOpenCenter == null) HkOpenCenter = HotkeyBinding.Make(0, 0);
            if (!CloudDaysInit)
            {
                if (DefaultDays <= 0) DefaultDays = AppPaths.DefaultDays;
                CloudDaysInit = true;
            }
            if (DefaultDays < 0) DefaultDays = 0;
            if (string.IsNullOrEmpty(CloudProvider)) CloudProvider = "altare";
            if (!CloudPathStyle.HasValue)
                CloudPathStyle = !string.Equals(CloudProvider, "s3", StringComparison.OrdinalIgnoreCase);
            if (!CloudQuotaGb.HasValue)
            {
                if (string.Equals(CloudProvider, "altare", StringComparison.OrdinalIgnoreCase)) CloudQuotaGb = 10;
                else if (string.Equals(CloudProvider, "oracle", StringComparison.OrdinalIgnoreCase)) CloudQuotaGb = 20;
                else CloudQuotaGb = 0;
            }
            if (!LocalUseFgWindow.HasValue) LocalUseFgWindow = true;
            if (!EnableTopCopyPath.HasValue) EnableTopCopyPath = true;
            if (!TopMenuInit || TopMenuItems == null)
            {
                bool cpOn = EnableTopCopyPath.Value;
                TopMenuItems = new List<TopMenuEntry>();
                foreach (var def in TopMenuCatalog.All)
                    TopMenuItems.Add(new TopMenuEntry { Id = def.Id, Enabled = (def.Id == "copypath" && cpOn) });
                TopMenuInit = true;
            }
            else
            {
                var cleaned = new List<TopMenuEntry>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in TopMenuItems)
                {
                    if (e == null || string.IsNullOrEmpty(e.Id)) continue;
                    var def = TopMenuCatalog.Find(e.Id);
                    if (def == null || !seen.Add(def.Id)) continue;
                    cleaned.Add(new TopMenuEntry { Id = def.Id, Enabled = e.Enabled, CustomLabel = e.CustomLabel });
                }
                foreach (var def in TopMenuCatalog.All)
                {
                    if (seen.Add(def.Id))
                        cleaned.Add(new TopMenuEntry { Id = def.Id, Enabled = false });
                }
                TopMenuItems = cleaned;
            }
            var cpEntry = FindTopMenu("copypath");
            if (cpEntry != null) EnableTopCopyPath = cpEntry.Enabled;
            if (string.IsNullOrEmpty(ShortLinkMode)) ShortLinkMode = "presigned";
            if (!string.IsNullOrEmpty(WorkerBaseUrl))
            {
                WorkerBaseUrl = WorkerBaseUrl.Trim().TrimEnd('/');
                if (!WorkerBaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    && !WorkerBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    WorkerBaseUrl = "https://" + WorkerBaseUrl;
            }
            if (ParallelParts < 2 || ParallelParts > 8) ParallelParts = 4;
            if (string.IsNullOrEmpty(FfmpegPreset)) FfmpegPreset = "balanced";
            if (AutoCloseSec <= 0 || AutoCloseSec > 60) AutoCloseSec = 3;
            if (!AutoCheckUpdates.HasValue) AutoCheckUpdates = true;
            if (FfmpegPath != null) FfmpegPath = FfmpegPath.Trim();

            if (!MusicRecInit)
            {
                EnableMusicRec = true;
                MusicRecAutoFallbackMic = true;
                MusicRecShazamUseProxy = true;
                MusicRecNcmUseProxy = false;
                MusicRecSaveHistory = true;
                MusicRecInit = true;
            }
            if (!MusicRecSourceV2Init)
            {
                if (string.IsNullOrEmpty(MusicRecSourceMode) || string.Equals(MusicRecSourceMode, "auto", StringComparison.OrdinalIgnoreCase))
                    MusicRecSourceMode = "loopback_only";
                MusicRecSourceV2Init = true;
            }
            if (string.IsNullOrEmpty(MusicRecEngines)) MusicRecEngines = "both_parallel";
            if (string.IsNullOrEmpty(MusicRecSourceMode)) MusicRecSourceMode = "loopback_only";
            if (MusicRecSilenceFallbackSec < 0.8 || MusicRecSilenceFallbackSec > 8.0) MusicRecSilenceFallbackSec = 2.0;
            if (MusicRecMaxSec < 6 || MusicRecMaxSec > 15) MusicRecMaxSec = 15;
            if (!HkMusicRecInit)
            {
                if (HkMusicRec == null) HkMusicRec = HotkeyBinding.Make(1, (uint)'M'); // 默认 Alt+M 听歌识曲
                HkMusicRecInit = true;
            }
            if (HkMusicRec == null) HkMusicRec = HotkeyBinding.Make(0, 0);
        }

        public TopMenuEntry FindTopMenu(string id)
        {
            if (TopMenuItems == null) return null;
            foreach (var e in TopMenuItems)
            {
                if (e != null && string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)) return e;
            }
            return null;
        }

        public void SetTopMenuEnabled(string id, bool enabled)
        {
            var e = FindTopMenu(id);
            if (e != null) e.Enabled = enabled;
            if (string.Equals(id, "copypath", StringComparison.OrdinalIgnoreCase))
                EnableTopCopyPath = enabled;
        }

        public static ToolboxSettings Load()
        {
            var s = AtomicFileStore.ReadJsonWithBak<ToolboxSettings>(AppPaths.SettingsPath);
            if (s != null) { s.Normalize(); return s; }
            var def = new ToolboxSettings();
            def.Normalize();
            return def;
        }

        public void Save()
        {
            Normalize();
            AtomicFileStore.WriteJson(AppPaths.SettingsPath, this);
        }
    }

    internal static class AtomicFileStore
    {
        public static T ReadJsonWithBak<T>(string path) where T : class
        {
            foreach (string candidate in new[] { path, path + ".bak" })
            {
                try
                {
                    if (!File.Exists(candidate)) continue;
                    var ser = new DataContractJsonSerializer(typeof(T));
                    using (var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        var obj = ser.ReadObject(fs) as T;
                        if (obj != null) return obj;
                    }
                }
                catch { }
            }
            return null;
        }

        public static void WriteJson<T>(string path, T obj)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".tmp";
            var ser = new DataContractJsonSerializer(typeof(T));
            using (var fs = File.Create(tmp)) ser.WriteObject(fs, obj);

            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tmp, path, path + ".bak", true);
                    return;
                }
                catch
                {
                    try { File.Delete(path); } catch { }
                }
            }
            File.Move(tmp, path);
        }
    }

    // ---------------------------------------------------------------- 云端密钥与合并运行视图（兼容 S3Client / ShortLinkService / config.enc，支持按云服务商独立保存多套凭证）
    [DataContract]
    internal class CloudProviderProfile
    {
        [DataMember(Name = "provider_id")] public string ProviderId { get; set; }
        [DataMember(Name = "bucket")] public string Bucket { get; set; }
        [DataMember(Name = "access_key")] public string AccessKey { get; set; }
        [DataMember(Name = "secret_key")] public string SecretKey { get; set; }
        [DataMember(Name = "endpoint", EmitDefaultValue = false)] public string Endpoint { get; set; }
        [DataMember(Name = "region", EmitDefaultValue = false)] public string Region { get; set; }
        [DataMember(Name = "path_style", EmitDefaultValue = false)] public bool? PathStyle { get; set; }
        [DataMember(Name = "quota_gb", EmitDefaultValue = false)] public double? QuotaGb { get; set; }
        [DataMember(Name = "default_days", EmitDefaultValue = false)] public int? DefaultDays { get; set; }
        [DataMember(Name = "short_link_mode", EmitDefaultValue = false)] public string ShortLinkMode { get; set; }
        [DataMember(Name = "worker_base_url", EmitDefaultValue = false)] public string WorkerBaseUrl { get; set; }
        [DataMember(Name = "worker_raw_mode", EmitDefaultValue = false)] public bool WorkerRawMode { get; set; }

        public CloudProviderProfile Clone()
        {
            return (CloudProviderProfile)MemberwiseClone();
        }
    }

    [DataContract]
    internal class SecretConfigFile
    {
        [DataMember(Name = "bucket")] public string Bucket { get; set; }
        [DataMember(Name = "access_key")] public string AccessKey { get; set; }
        [DataMember(Name = "secret_key")] public string SecretKey { get; set; }
        [DataMember(Name = "endpoint", EmitDefaultValue = false)] public string Endpoint { get; set; }
        [DataMember(Name = "region", EmitDefaultValue = false)] public string Region { get; set; }
        [DataMember(Name = "default_days", EmitDefaultValue = false)] public int DefaultDays { get; set; }
        [DataMember(Name = "profiles", EmitDefaultValue = false)] public List<CloudProviderProfile> Profiles { get; set; }
    }

    internal class CloudProviderPreset
    {
        public string Id;
        public string DisplayName;
        public string EndpointHint;
        public string DefaultRegion;
        public bool DefaultPathStyle;
        public double DefaultQuotaGb;
        public int DefaultDays;
        public string Tip;
    }

    internal static class CloudProviders
    {
        public static readonly CloudProviderPreset[] Presets = new[]
        {
            new CloudProviderPreset
            {
                Id = "altare",
                DisplayName = "Altare U3（10GB 免费 · d{N}/ 自动到期）",
                EndpointHint = "https://u3.altare.global",
                DefaultRegion = "auto",
                DefaultPathStyle = true,
                DefaultQuotaGb = 10,
                DefaultDays = 7,
                Tip = "Altare U3 原生支持按 d1/ d3/ d7/ d30/ 前缀自动清理，国内 5G/微信建议用原生预签名链接。"
            },
            new CloudProviderPreset
            {
                Id = "oracle",
                DisplayName = "Oracle Cloud 甲骨文云（S3 兼容 · 20GB 免费）",
                EndpointHint = "https://<命名空间>.compat.objectstorage.<区域>.oraclecloud.com",
                DefaultRegion = "ap-tokyo-1",
                DefaultPathStyle = true,
                DefaultQuotaGb = 20,
                DefaultDays = 0,
                Tip = "甲骨文云 S3 兼容地址可在控制台「对象存储 -> S3 兼容 API」查看命名空间与区域，凭据在个人资料「客户密钥」生成。如选 1/3/7/30 天前缀，请在桶内配置生命周期规则或选「永久保留 (keep/)」。"
            },
            new CloudProviderPreset
            {
                Id = "r2",
                DisplayName = "Cloudflare R2（S3 兼容 · 10GB 免费 · 零流量费）",
                EndpointHint = "https://<AccountID>.r2.cloudflarestorage.com",
                DefaultRegion = "auto",
                DefaultPathStyle = true,
                DefaultQuotaGb = 10,
                DefaultDays = 0,
                Tip = "Cloudflare R2 使用 Path-Style 接入，Region 填 auto 即可。"
            },
            new CloudProviderPreset
            {
                Id = "s3",
                DisplayName = "AWS S3 / 阿里云 OSS / 腾讯云 COS（Virtual-Hosted）",
                EndpointHint = "https://s3.us-east-1.amazonaws.com",
                DefaultRegion = "us-east-1",
                DefaultPathStyle = false,
                DefaultQuotaGb = 0,
                DefaultDays = 0,
                Tip = "主流公有云默认采用 Virtual-Hosted-Style（bucket.endpoint），按实际区域填写 Endpoint 与 Region。"
            },
            new CloudProviderPreset
            {
                Id = "minio",
                DisplayName = "MinIO / 自建 S3 兼容存储",
                EndpointHint = "https://s3.yourdomain.com",
                DefaultRegion = "us-east-1",
                DefaultPathStyle = true,
                DefaultQuotaGb = 0,
                DefaultDays = 0,
                Tip = "自建 MinIO / Ceph / RustFS 通常启用 Path-Style，配额上限可设为 0 表示不限制。"
            }
        };

        public static CloudProviderPreset Get(string id)
        {
            foreach (var p in Presets)
            {
                if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            }
            return Presets[0];
        }
    }

    internal class AppConfig
    {
        // 来自本机密钥层
        public string Bucket { get; set; }
        public string AccessKey { get; set; }
        public string SecretKey { get; set; }
        public string Endpoint { get; set; }
        public string Region { get; set; }

        // 按云服务商 ID 独立保存的多套凭证（altare / oracle / r2 / s3 / minio）
        public Dictionary<string, CloudProviderProfile> ProviderProfiles { get; set; }

        // 来自统一偏好层（settings.json）
        public ToolboxSettings Settings { get; set; }

        public string CloudProvider { get { return Settings.CloudProvider; } set { Settings.CloudProvider = value; } }
        public bool CloudPathStyle { get { return !Settings.CloudPathStyle.HasValue || Settings.CloudPathStyle.Value; } set { Settings.CloudPathStyle = value; } }
        public double CloudQuotaGb { get { return Settings.CloudQuotaGb ?? 10; } set { Settings.CloudQuotaGb = value; } }
        public long CloudQuotaBytes { get { double gb = CloudQuotaGb; return gb > 0 ? (long)(gb * 1024L * 1024 * 1024) : 0; } }
        public bool LocalUseFgWindow { get { return !Settings.LocalUseFgWindow.HasValue || Settings.LocalUseFgWindow.Value; } set { Settings.LocalUseFgWindow = value; } }
        public bool EnableTopCopyPath
        {
            get { return !Settings.EnableTopCopyPath.HasValue || Settings.EnableTopCopyPath.Value; }
            set { Settings.SetTopMenuEnabled("copypath", value); }
        }
        public int DefaultDays { get { return Settings.DefaultDays; } set { Settings.DefaultDays = value; } }
        public string FfmpegPath { get { return Settings.FfmpegPath; } set { Settings.FfmpegPath = value; } }
        public bool FfmpegDefaultEnabled { get { return Settings.FfmpegDefaultEnabled; } set { Settings.FfmpegDefaultEnabled = value; } }
        public string FfmpegPreset { get { return Settings.FfmpegPreset; } set { Settings.FfmpegPreset = value; } }
        public bool AutoClose { get { return Settings.AutoClose; } set { Settings.AutoClose = value; } }
        public int AutoCloseSec { get { return Settings.AutoCloseSec; } set { Settings.AutoCloseSec = value; } }
        public string ShortLinkMode { get { return Settings.ShortLinkMode; } set { Settings.ShortLinkMode = value; } }
        public string WorkerBaseUrl { get { return Settings.WorkerBaseUrl; } set { Settings.WorkerBaseUrl = value; } }
        public bool WorkerRawMode { get { return Settings.WorkerRawMode; } set { Settings.WorkerRawMode = value; } }
        public bool BypassSystemProxy { get { return Settings.BypassSystemProxy; } set { Settings.BypassSystemProxy = value; } }
        public int ParallelParts { get { return Settings.ParallelParts; } set { Settings.ParallelParts = value; } }
        public bool DaemonAutoCopy { get { return Settings.DaemonAutoCopy; } set { Settings.DaemonAutoCopy = value; } }

        public string ProviderShortName
        {
            get
            {
                string p = (CloudProvider ?? "altare").ToLowerInvariant();
                if (p == "oracle") return "甲骨文云";
                if (p == "r2") return "Cloudflare R2";
                if (p == "s3") return "S3 对象存储";
                if (p == "minio") return "自建 S3";
                return "Altare U3";
            }
        }

        public AppConfig()
        {
            Settings = new ToolboxSettings();
            Settings.Normalize();
            ProviderProfiles = new Dictionary<string, CloudProviderProfile>(StringComparer.OrdinalIgnoreCase);
            Endpoint = AppPaths.DefaultEndpoint;
            Region = AppPaths.DefaultRegion;
        }

        public void Normalize()
        {
            if (Settings == null) Settings = new ToolboxSettings();
            Settings.Normalize();
            if (ProviderProfiles == null) ProviderProfiles = new Dictionary<string, CloudProviderProfile>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(Endpoint)) Endpoint = AppPaths.DefaultEndpoint;
            Endpoint = Endpoint.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(Region)) Region = AppPaths.DefaultRegion;
            Region = Region.Trim();
            if (Bucket != null) Bucket = Bucket.Trim();
            if (AccessKey != null) AccessKey = AccessKey.Trim();
            if (SecretKey != null) SecretKey = SecretKey.Trim();
        }

        public CloudProviderProfile SnapshotCurrentProfile()
        {
            string pid = (CloudProvider ?? "altare").ToLowerInvariant();
            return new CloudProviderProfile
            {
                ProviderId = pid,
                Bucket = (Bucket ?? "").Trim(),
                AccessKey = (AccessKey ?? "").Trim(),
                SecretKey = (SecretKey ?? "").Trim(),
                Endpoint = (Endpoint ?? "").Trim(),
                Region = (Region ?? "").Trim(),
                PathStyle = CloudPathStyle,
                QuotaGb = CloudQuotaGb,
                DefaultDays = DefaultDays,
                ShortLinkMode = ShortLinkMode,
                WorkerBaseUrl = WorkerBaseUrl,
                WorkerRawMode = WorkerRawMode
            };
        }

        public bool HasCloudCredentials()
        {
            return !string.IsNullOrEmpty(Bucket)
                && !string.IsNullOrEmpty(AccessKey)
                && !string.IsNullOrEmpty(SecretKey);
        }

        public bool HasAnyCloudProfile()
        {
            if (HasCloudCredentials()) return true;
            if (ProviderProfiles != null)
            {
                foreach (var p in ProviderProfiles.Values)
                {
                    if (p != null && !string.IsNullOrEmpty(p.Bucket)
                        && !string.IsNullOrEmpty(p.AccessKey) && !string.IsNullOrEmpty(p.SecretKey))
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 从解密后的 UTF-8 SecretConfigFile JSON 导入全部云商档案与顶层凭据。
        /// </summary>
        public bool ImportSecretFromBytes(byte[] utf8Bytes)
        {
            var sec = DeserializeSecret(utf8Bytes);
            if (sec == null) return false;

            var importedProfiles = new Dictionary<string, CloudProviderProfile>(StringComparer.OrdinalIgnoreCase);
            if (sec.Profiles != null)
            {
                foreach (var prof in sec.Profiles)
                {
                    if (prof != null && !string.IsNullOrEmpty(prof.ProviderId)
                        && !string.IsNullOrEmpty(prof.Bucket) && !string.IsNullOrEmpty(prof.AccessKey))
                        importedProfiles[prof.ProviderId.ToLowerInvariant()] = prof.Clone();
                }
            }

            bool hasTop = !string.IsNullOrEmpty(sec.Bucket) && !string.IsNullOrEmpty(sec.AccessKey);
            if (!hasTop && importedProfiles.Count == 0) return false;

            if (ProviderProfiles == null) ProviderProfiles = new Dictionary<string, CloudProviderProfile>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in importedProfiles)
                ProviderProfiles[kv.Key] = kv.Value.Clone();

            string activeId = (CloudProvider ?? "altare").ToLowerInvariant();
            if (hasTop)
            {
                Bucket = sec.Bucket;
                AccessKey = sec.AccessKey;
                SecretKey = sec.SecretKey;
                if (!string.IsNullOrEmpty(sec.Endpoint)) Endpoint = sec.Endpoint;
                if (!string.IsNullOrEmpty(sec.Region)) Region = sec.Region;
                if (sec.DefaultDays >= 0) DefaultDays = sec.DefaultDays;

                // 若顶级凭据匹配多云商档案中的某一家，则同步对齐活跃云商与参数
                string matchedId = null;
                foreach (var kv in importedProfiles)
                {
                    if (string.Equals(kv.Value.Bucket, sec.Bucket, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(kv.Value.AccessKey, sec.AccessKey, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedId = kv.Key;
                        break;
                    }
                }
                if (!string.IsNullOrEmpty(matchedId))
                {
                    CloudProvider = matchedId;
                    ApplyProfile(importedProfiles[matchedId], CloudProviders.Get(matchedId));
                }
                else
                {
                    ProviderProfiles[activeId] = SnapshotCurrentProfile();
                }
            }
            else
            {
                CloudProviderProfile pick = null;
                if (importedProfiles.TryGetValue(activeId, out pick) && pick != null)
                    ApplyProfile(pick, CloudProviders.Get(activeId));
                else
                {
                    foreach (var kv in importedProfiles)
                    {
                        CloudProvider = kv.Key;
                        ApplyProfile(kv.Value, CloudProviders.Get(kv.Key));
                        break;
                    }
                }
            }
            Normalize();
            return true;
        }

        public AppConfig Clone()
        {
            var copy = new AppConfig
            {
                Bucket = Bucket,
                AccessKey = AccessKey,
                SecretKey = SecretKey,
                Endpoint = Endpoint,
                Region = Region,
                Settings = new ToolboxSettings
                {
                    EnableFastCopy = Settings.EnableFastCopy,
                    EnableAltare = Settings.EnableAltare,
                    EnableUnlocker = Settings.EnableUnlocker,
                    EnableQuickTools = Settings.EnableQuickTools,
                    EnableTopCopyPath = Settings.EnableTopCopyPath,
                    TopMenuInit = Settings.TopMenuInit,
                    TopMenuItems = CloneTopMenuList(Settings.TopMenuItems),
                    Initialized = Settings.Initialized,
                    EnableFastCopyHotkeys = Settings.EnableFastCopyHotkeys,
                    EnableExplorerCtrlTakeover = Settings.EnableExplorerCtrlTakeover,
                    EnableClipGuard = Settings.EnableClipGuard,
                    ClipGuardInit = Settings.ClipGuardInit,
                    HotkeysV2Init = Settings.HotkeysV2Init,
                    HkCopy = Settings.HkCopy != null ? Settings.HkCopy.Clone() : HotkeyBinding.Make(0, 0),
                    HkCut = Settings.HkCut != null ? Settings.HkCut.Clone() : HotkeyBinding.Make(0, 0),
                    HkPaste = Settings.HkPaste != null ? Settings.HkPaste.Clone() : HotkeyBinding.Make(0, 0),
                    HkUndo = Settings.HkUndo != null ? Settings.HkUndo.Clone() : HotkeyBinding.Make(0, 0),
                    HkUnlock = Settings.HkUnlock != null ? Settings.HkUnlock.Clone() : HotkeyBinding.Make(0, 0),
                    HkShred = Settings.HkShred != null ? Settings.HkShred.Clone() : HotkeyBinding.Make(0, 0),
                    HkOpenCenter = Settings.HkOpenCenter != null ? Settings.HkOpenCenter.Clone() : HotkeyBinding.Make(0, 0),
                    HkOpenCenterInit = Settings.HkOpenCenterInit,
                    DefaultDays = Settings.DefaultDays,
                    CloudProvider = Settings.CloudProvider,
                    CloudPathStyle = Settings.CloudPathStyle,
                    CloudQuotaGb = Settings.CloudQuotaGb,
                    CloudDaysInit = Settings.CloudDaysInit,
                    LocalUseFgWindow = Settings.LocalUseFgWindow,
                    ShortLinkMode = Settings.ShortLinkMode,
                    WorkerBaseUrl = Settings.WorkerBaseUrl,
                    WorkerRawMode = Settings.WorkerRawMode,
                    BypassSystemProxy = Settings.BypassSystemProxy,
                    ParallelParts = Settings.ParallelParts,
                    DaemonAutoCopy = Settings.DaemonAutoCopy,
                    FfmpegPath = Settings.FfmpegPath,
                    FfmpegDefaultEnabled = Settings.FfmpegDefaultEnabled,
                    FfmpegPreset = Settings.FfmpegPreset,
                    AutoClose = Settings.AutoClose,
                    AutoCloseSec = Settings.AutoCloseSec,
                    AutoCheckUpdates = Settings.AutoCheckUpdates,
                    LastUpdateCheckUnix = Settings.LastUpdateCheckUnix,
                    SkippedUpdateVersion = Settings.SkippedUpdateVersion,
                    EnableMusicRec = Settings.EnableMusicRec,
                    MusicRecInit = Settings.MusicRecInit,
                    MusicRecSourceV2Init = Settings.MusicRecSourceV2Init,
                    MusicRecEngines = Settings.MusicRecEngines,
                    MusicRecSourceMode = Settings.MusicRecSourceMode,
                    MusicRecLoopbackDeviceId = Settings.MusicRecLoopbackDeviceId,
                    MusicRecMicDeviceId = Settings.MusicRecMicDeviceId,
                    MusicRecAutoFallbackMic = Settings.MusicRecAutoFallbackMic,
                    MusicRecSilenceFallbackSec = Settings.MusicRecSilenceFallbackSec,
                    MusicRecMaxSec = Settings.MusicRecMaxSec,
                    MusicRecShazamUseProxy = Settings.MusicRecShazamUseProxy,
                    MusicRecNcmUseProxy = Settings.MusicRecNcmUseProxy,
                    MusicRecSaveHistory = Settings.MusicRecSaveHistory,
                    HkMusicRec = Settings.HkMusicRec != null ? Settings.HkMusicRec.Clone() : HotkeyBinding.Make(0, 0),
                    HkMusicRecInit = Settings.HkMusicRecInit
                }
            };
            if (ProviderProfiles != null)
            {
                foreach (var kv in ProviderProfiles)
                    if (kv.Value != null) copy.ProviderProfiles[kv.Key] = kv.Value.Clone();
            }
            copy.Normalize();
            return copy;
        }

        static List<TopMenuEntry> CloneTopMenuList(List<TopMenuEntry> src)
        {
            if (src == null) return null;
            var list = new List<TopMenuEntry>(src.Count);
            foreach (var e in src) if (e != null) list.Add(e.Clone());
            return list;
        }

        public bool SwitchToProvider(string providerId)
        {
            if (string.IsNullOrEmpty(providerId)) return false;
            string pid = providerId.Trim().ToLowerInvariant();
            Normalize();

            // 先保存当前活跃档案，避免切换时丢失改动
            string curId = (CloudProvider ?? "altare").ToLowerInvariant();
            if (HasCloudCredentials())
                ProviderProfiles[curId] = SnapshotCurrentProfile();

            CloudProvider = pid;
            var preset = CloudProviders.Get(pid);
            CloudProviderProfile prof;
            if (ProviderProfiles.TryGetValue(pid, out prof) && prof != null)
            {
                ApplyProfile(prof, preset);
                Normalize();
                return true;
            }

            // 切换到尚未配置过的云商：清空旧凭据并套用预设默认值
            Bucket = "";
            AccessKey = "";
            SecretKey = "";
            Endpoint = pid == "altare" ? preset.EndpointHint : "";
            Region = preset.DefaultRegion;
            CloudPathStyle = preset.DefaultPathStyle;
            CloudQuotaGb = preset.DefaultQuotaGb;
            DefaultDays = preset.DefaultDays;
            ShortLinkMode = "presigned";
            WorkerBaseUrl = "";
            WorkerRawMode = false;
            Normalize();
            return false;
        }

        public void ApplyProfile(CloudProviderProfile prof, CloudProviderPreset preset)
        {
            if (prof == null) return;
            Bucket = prof.Bucket ?? "";
            AccessKey = prof.AccessKey ?? "";
            SecretKey = prof.SecretKey ?? "";
            Endpoint = !string.IsNullOrEmpty(prof.Endpoint) ? prof.Endpoint : (preset != null ? preset.EndpointHint : AppPaths.DefaultEndpoint);
            Region = !string.IsNullOrEmpty(prof.Region) ? prof.Region : (preset != null ? preset.DefaultRegion : AppPaths.DefaultRegion);
            if (prof.PathStyle.HasValue) CloudPathStyle = prof.PathStyle.Value;
            else if (preset != null) CloudPathStyle = preset.DefaultPathStyle;
            if (prof.QuotaGb.HasValue) CloudQuotaGb = prof.QuotaGb.Value;
            else if (preset != null) CloudQuotaGb = preset.DefaultQuotaGb;
            if (prof.DefaultDays.HasValue) DefaultDays = prof.DefaultDays.Value;
            if (!string.IsNullOrEmpty(prof.ShortLinkMode)) ShortLinkMode = prof.ShortLinkMode;
            WorkerBaseUrl = prof.WorkerBaseUrl ?? "";
            WorkerRawMode = prof.WorkerRawMode;
        }

        public static string GetProviderDisplayShort(string id)
        {
            string p = (id ?? "altare").ToLowerInvariant();
            if (p == "oracle") return "甲骨文云";
            if (p == "r2") return "Cloudflare R2";
            if (p == "s3") return "S3 对象存储";
            if (p == "minio") return "自建 S3";
            return "Altare U3";
        }

        public static AppConfig LoadUnified()
        {
            var cfg = new AppConfig { Settings = ToolboxSettings.Load() };
            foreach (string path in AppPaths.GetSecretConfigCandidates())
            {
                if (!File.Exists(path)) continue;
                var sec = ReadSecretFile(path);
                if (sec == null) continue;
                if (sec.Profiles != null)
                {
                    foreach (var prof in sec.Profiles)
                    {
                        if (prof != null && !string.IsNullOrEmpty(prof.ProviderId))
                            cfg.ProviderProfiles[prof.ProviderId.ToLowerInvariant()] = prof.Clone();
                    }
                }
                string activeId = (cfg.CloudProvider ?? "altare").ToLowerInvariant();
                CloudProviderProfile activeProf;
                if (cfg.ProviderProfiles.TryGetValue(activeId, out activeProf) && activeProf != null)
                {
                    cfg.ApplyProfile(activeProf, CloudProviders.Get(activeId));
                    break;
                }
                if (!string.IsNullOrEmpty(sec.Bucket) && !string.IsNullOrEmpty(sec.AccessKey) && !string.IsNullOrEmpty(sec.SecretKey))
                {
                    cfg.Bucket = sec.Bucket;
                    cfg.AccessKey = sec.AccessKey;
                    cfg.SecretKey = sec.SecretKey;
                    if (!string.IsNullOrEmpty(sec.Endpoint)) cfg.Endpoint = sec.Endpoint;
                    if (!string.IsNullOrEmpty(sec.Region)) cfg.Region = sec.Region;
                    // 自动把旧版单配置迁移进当前服务商档案，避免切换平台时串用
                    cfg.ProviderProfiles[activeId] = cfg.SnapshotCurrentProfile();
                    break;
                }
            }
            cfg.Normalize();
            return cfg;
        }

        public static SecretConfigFile ReadSecretFile(string path)
        {
            try { return DeserializeSecret(File.ReadAllBytes(path)); }
            catch { return null; }
        }

        public static SecretConfigFile DeserializeSecret(byte[] utf8Bytes)
        {
            if (utf8Bytes == null || utf8Bytes.Length == 0) return null;
            int offset = (utf8Bytes.Length >= 3 && utf8Bytes[0] == 0xEF && utf8Bytes[1] == 0xBB && utf8Bytes[2] == 0xBF) ? 3 : 0;
            var ser = new DataContractJsonSerializer(typeof(SecretConfigFile));
            using (var ms = new MemoryStream(utf8Bytes, offset, utf8Bytes.Length - offset))
                return (SecretConfigFile)ser.ReadObject(ms);
        }

        public byte[] SerializeSecretToUtf8()
        {
            Normalize();
            string activeId = (CloudProvider ?? "altare").ToLowerInvariant();
            ProviderProfiles[activeId] = SnapshotCurrentProfile();
            var sec = new SecretConfigFile
            {
                Bucket = Bucket,
                AccessKey = AccessKey,
                SecretKey = SecretKey,
                Endpoint = Endpoint,
                Region = Region,
                DefaultDays = DefaultDays,
                Profiles = new List<CloudProviderProfile>(ProviderProfiles.Values)
            };
            var ser = new DataContractJsonSerializer(typeof(SecretConfigFile));
            using (var ms = new MemoryStream())
            {
                ser.WriteObject(ms, sec);
                return ms.ToArray();
            }
        }

        public void SaveAll()
        {
            Normalize();
            Settings.Save();
            bool hasAnyProfile = HasCloudCredentials();
            if (!hasAnyProfile && ProviderProfiles != null)
            {
                foreach (var p in ProviderProfiles.Values)
                    if (p != null && !string.IsNullOrEmpty(p.Bucket) && !string.IsNullOrEmpty(p.AccessKey)) { hasAnyProfile = true; break; }
            }
            if (hasAnyProfile)
            {
                string target = AppPaths.GetPreferredSecretPath();
                string dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(target, SerializeSecretToUtf8());
            }
        }
    }

    // ---------------------------------------------------------------- 云端历史台账
    [DataContract]
    internal class HistoryEntry
    {
        [DataMember(Name = "key")] public string Key { get; set; }
        [DataMember(Name = "orig_name")] public string OrigName { get; set; }
        [DataMember(Name = "size")] public long Size { get; set; }
        [DataMember(Name = "orig_size")] public long OrigSize { get; set; }
        [DataMember(Name = "days")] public int Days { get; set; }
        [DataMember(Name = "compressed")] public bool Compressed { get; set; }
        [DataMember(Name = "uploaded_utc")] public string UploadedUtc { get; set; }
        [DataMember(Name = "last_url")] public string LastUrl { get; set; }
        [DataMember(Name = "short_url", EmitDefaultValue = false)] public string ShortUrl { get; set; }
    }

    [DataContract]
    internal class HistoryFile
    {
        [DataMember(Name = "items")] public List<HistoryEntry> Items { get; set; }
    }

    internal static class HistoryStore
    {
        static readonly object SyncLock = new object();

        public static Dictionary<string, HistoryEntry> LoadMap()
        {
            lock (SyncLock)
            {
                var map = new Dictionary<string, HistoryEntry>(StringComparer.Ordinal);
                // 优先合并旧 AltareVideoShare 的历史台账，确保无缝继承文件名
                string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AltareVideoShare", "history.json");
                LoadInto(legacy, map);
                LoadInto(AppPaths.CloudHistoryPath, map);
                return map;
            }
        }

        static void LoadInto(string path, Dictionary<string, HistoryEntry> map)
        {
            var hf = AtomicFileStore.ReadJsonWithBak<HistoryFile>(path);
            if (hf != null && hf.Items != null)
            {
                foreach (var it in hf.Items)
                {
                    if (it != null && !string.IsNullOrEmpty(it.Key)) map[it.Key] = it;
                }
            }
        }

        public static void Upsert(HistoryEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Key)) return;
            lock (SyncLock)
            {
                var map = LoadMap();
                map[entry.Key] = entry;
                SaveMapInternal(map);
            }
        }

        public static void RemoveKeys(IEnumerable<string> keys)
        {
            lock (SyncLock)
            {
                var map = LoadMap();
                bool changed = false;
                foreach (string k in keys) if (map.Remove(k)) changed = true;
                if (changed) SaveMapInternal(map);
            }
        }

        static void SaveMapInternal(Dictionary<string, HistoryEntry> map)
        {
            try
            {
                var hf = new HistoryFile { Items = new List<HistoryEntry>(map.Values) };
                AtomicFileStore.WriteJson(AppPaths.CloudHistoryPath, hf);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- 双泳道统一传输任务模型（LocalLane + CloudLane）
    [DataContract]
    internal class TransferTaskItem
    {
        [DataMember(Name = "id")] public string Id { get; set; }
        [DataMember(Name = "lane")] public string Lane { get; set; } // "local" | "cloud"
        [DataMember(Name = "kind")] public string Kind { get; set; } // "copy" | "move" | "upload"
        [DataMember(Name = "sources")] public List<string> Sources { get; set; }
        [DataMember(Name = "dest_dir")] public string DestDir { get; set; } // local 泳道目标目录
        [DataMember(Name = "display_name")] public string DisplayName { get; set; }
        [DataMember(Name = "total_size")] public long TotalSize { get; set; }
        [DataMember(Name = "done_size")] public long DoneSize { get; set; }

        // cloud 泳道参数
        [DataMember(Name = "days")] public int Days { get; set; }
        [DataMember(Name = "compress")] public bool Compress { get; set; }
        [DataMember(Name = "preset")] public string Preset { get; set; }

        // 运行状态
        [DataMember(Name = "status")] public string Status { get; set; } // pending | running | compressing | uploading | completed | failed | cancelled
        [DataMember(Name = "progress")] public double Progress { get; set; }
        [DataMember(Name = "speed_text")] public string SpeedText { get; set; }
        [DataMember(Name = "eta_text")] public string EtaText { get; set; }
        [DataMember(Name = "detail_text")] public string DetailText { get; set; }

        // 结果
        [DataMember(Name = "cloud_key")] public string CloudKey { get; set; }
        [DataMember(Name = "share_url")] public string ShareUrl { get; set; }
        [DataMember(Name = "raw_url")] public string RawUrl { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; }
        [DataMember(Name = "added_utc")] public string AddedUtc { get; set; }
        [DataMember(Name = "finished_utc")] public string FinishedUtc { get; set; }

        public TransferTaskItem Clone()
        {
            var c = (TransferTaskItem)MemberwiseClone();
            if (Sources != null) c.Sources = new List<string>(Sources);
            return c;
        }
    }

    [DataContract]
    internal class TransferQueueFile
    {
        [DataMember(Name = "local_paused")] public bool LocalPaused { get; set; }
        [DataMember(Name = "cloud_paused")] public bool CloudPaused { get; set; }
        [DataMember(Name = "items")] public List<TransferTaskItem> Items { get; set; }
    }

    internal static class TransferQueueStore
    {
        static readonly object SyncLock = new object();

        public static TransferQueueFile Load()
        {
            lock (SyncLock)
            {
                var qf = AtomicFileStore.ReadJsonWithBak<TransferQueueFile>(AppPaths.QueuePath);
                if (qf == null) qf = new TransferQueueFile();
                if (qf.Items == null) qf.Items = new List<TransferTaskItem>();
                return qf;
            }
        }

        public static void Save(TransferQueueFile qf)
        {
            if (qf == null) return;
            lock (SyncLock)
            {
                try
                {
                    if (qf.Items == null) qf.Items = new List<TransferTaskItem>();
                    AtomicFileStore.WriteJson(AppPaths.QueuePath, qf);
                }
                catch { }
            }
        }
    }

    // ---------------------------------------------------------------- S3 与通用格式化助手
    internal class S3ObjectItem
    {
        public string Key;
        public long Size;
        public DateTime LastModifiedUtc;
        public string ETag;
        public string OrigName;
        public bool MetaResolved;

        public int ParseRetentionDays()
        {
            if (string.IsNullOrEmpty(Key)) return 0;
            int slash = Key.IndexOf('/');
            if (slash > 1 && (Key[0] == 'd' || Key[0] == 'D'))
            {
                int d;
                if (int.TryParse(Key.Substring(1, slash - 1), out d) && d > 0) return d;
            }
            return 0;
        }

        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(OrigName)) return OrigName;
                if (string.IsNullOrEmpty(Key)) return "";
                int slash = Key.LastIndexOf('/');
                return slash >= 0 ? Key.Substring(slash + 1) : Key;
            }
        }
    }

    internal class MultipartUploadItem
    {
        public string Key;
        public string UploadId;
        public DateTime InitiatedUtc;
    }

    internal class UploadResultItem
    {
        public string LocalPath;
        public string OrigName;
        public long OrigSize;
        public long UploadedSize;
        public bool Compressed;
        public string Key;
        public string Url;
        public int Days;
        public int LinkValidDays;
        public DateTime ExpireLocal;
        public bool Success;
        public string Error = "";
    }

    internal static class FormatUtil
    {
        public static string FormatBytes(long b)
        {
            if (b < 0) return "--";
            if (b >= 1024L * 1024 * 1024) return (b / (1024.0 * 1024 * 1024)).ToString("F2") + " GB";
            if (b >= 1024L * 1024) return (b / (1024.0 * 1024)).ToString("F1") + " MB";
            if (b >= 1024L) return (b / 1024.0).ToString("F0") + " KB";
            return b + " B";
        }

        public static string FormatDuration(double sec)
        {
            if (sec < 0 || double.IsNaN(sec) || double.IsInfinity(sec)) return "--";
            int s = (int)Math.Round(sec);
            if (s < 60) return s + " 秒";
            int m = s / 60;
            int rs = s % 60;
            if (m < 60) return string.Format("{0} 分 {1:D2} 秒", m, rs);
            int h = m / 60;
            int rm = m % 60;
            return string.Format("{0} 时 {1:D2} 分", h, rm);
        }

        public static string FormatRemainingTime(DateTime uploadedUtc, int days)
        {
            if (days <= 0) return "长期保留";
            DateTime expireUtc = uploadedUtc.AddDays(days);
            TimeSpan left = expireUtc - DateTime.UtcNow;
            if (left.TotalMinutes <= 0) return "已到期（待清理）";
            if (left.TotalHours < 1) return string.Format("约 {0} 分钟", Math.Max(1, (int)left.TotalMinutes));
            if (left.TotalDays < 1) return string.Format("约 {0} 小时", (int)Math.Ceiling(left.TotalHours));
            return string.Format("{0} 天 {1} 小时", (int)left.TotalDays, left.Hours);
        }

        public static string Ellipsis(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s ?? "";
            int half = Math.Max(4, (maxLen - 3) / 2);
            return s.Substring(0, half) + "..." + s.Substring(s.Length - half);
        }

        public static bool IsBrowserFriendlyVideo(string path)
        {
            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            return ext == ".mp4" || ext == ".webm" || ext == ".m4v";
        }

        public static bool IsVideoExtension(string path)
        {
            string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
            switch (ext)
            {
                case ".mp4": case ".mkv": case ".mov": case ".avi":
                case ".wmv": case ".flv": case ".webm": case ".m4v":
                case ".ts": case ".m2ts": case ".3gp": case ".mpg": case ".mpeg":
                    return true;
                default:
                    return false;
            }
        }
    }
}
