// LocalHotkeyBridge.cs
// 复用 FastCopyEngine.exe 的本地高速传输通道 + 全局热键（Alt+C / Alt+X / Alt+V）+ Explorer COM 桥接
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ContextToolbox
{
    [DataContract]
    internal class FastCopyProgressSnap
    {
        [DataMember] public string Status = "running";
        [DataMember] public string Source = "";
        [DataMember] public string Dest = "";
        [DataMember] public bool Move = false;
        [DataMember] public long TotalBytes = -1;
        [DataMember] public int TotalFiles = -1;
        [DataMember] public long CopiedBytes = 0;
        [DataMember] public int FilesDone = 0;
        [DataMember] public long SpeedBps = 0;
        [DataMember] public long EtaMs = -1;
        [DataMember] public long ElapsedMs = 0;
        [DataMember] public string Error = "";
    }

    internal static class FastCopyBridge
    {
        public static string QuoteArg(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            var sb = new StringBuilder();
            sb.Append('"');
            int n = arg.Length;
            for (int i = 0; i < n; i++)
            {
                int sc = 0;
                while (i < n && arg[i] == '\\') { i++; sc++; }
                if (i == n) { sb.Append('\\', sc * 2); break; }
                else if (arg[i] == '"') { sb.Append('\\', sc * 2 + 1); sb.Append('"'); }
                else { sb.Append('\\', sc); sb.Append(arg[i]); }
            }
            sb.Append('"');
            return sb.ToString();
        }

        public static string JoinArgs(IEnumerable<string> args)
        {
            var list = new List<string>();
            foreach (string a in args) list.Add(QuoteArg(a));
            return string.Join(" ", list.ToArray());
        }

        public static void SendSignal(string name)
        {
            try
            {
                using (var ev = new EventWaitHandle(false, EventResetMode.AutoReset, name))
                    ev.Set();
            }
            catch { }
        }

        public static void PauseEngine() { SendSignal("FastCopyLite_Pause"); }
        public static void ResumeEngine() { SendSignal("FastCopyLite_Resume"); }
        public static void CancelEngine() { SendSignal("FastCopyLite_Cancel"); }

        public static void PauseEngine(string prefix) { SendSignal((prefix ?? "FastCopyLite_") + "Pause"); }
        public static void ResumeEngine(string prefix) { SendSignal((prefix ?? "FastCopyLite_") + "Resume"); }
        public static void CancelEngine(string prefix) { SendSignal((prefix ?? "FastCopyLite_") + "Cancel"); }

        public static FastCopyProgressSnap ReadProgress()
        {
            return ReadProgress(AppPaths.FastCopyProgressPath);
        }

        public static FastCopyProgressSnap ReadProgress(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                var ser = new DataContractJsonSerializer(typeof(FastCopyProgressSnap));
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    return (FastCopyProgressSnap)ser.ReadObject(fs);
            }
            catch { return null; }
        }

        public static string CleanText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\uFEFF' || c == '\u200B' || c == '\uFFFE' || c == '\uFFFF') continue;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        public static int RunEngineTool(string[] args, out string stdout, out string stderr)
        {
            stdout = "";
            stderr = "";
            string exe = AppPaths.FastCopyEngineExe;
            if (!File.Exists(exe))
            {
                stderr = "未找到核心引擎 FastCopyEngine.exe（请先运行安装脚本编译）。";
                return -1;
            }
            var psi = new ProcessStartInfo(exe, JoinArgs(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using (var p = Process.Start(psi))
            {
                stdout = CleanText(p.StandardOutput.ReadToEnd());
                stderr = CleanText(p.StandardError.ReadToEnd());
                p.WaitForExit();
                return p.ExitCode;
            }
        }
    }

    // ---------------------------------------------------------------- 资源管理器选中项/目录 COM 桥接
    internal static class ExplorerBridge
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern int GetClassName(IntPtr hWnd, StringBuilder buf, int max);

        public static bool IsExplorerForeground()
        {
            var sb = new StringBuilder(256);
            GetClassName(GetForegroundWindow(), sb, sb.Capacity);
            string cls = sb.ToString();
            return cls == "CabinetWClass" || cls == "ExploreWClass" || cls == "Progman" || cls == "WorkerW";
        }

        public static List<string> GetSelectedPaths()
        {
            var result = new List<string>();
            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return result;
                object shell = Activator.CreateInstance(shellType);
                object windows = shellType.InvokeMember("Windows", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
                IntPtr fg = GetForegroundWindow();
                foreach (object win in (System.Collections.IEnumerable)windows)
                {
                    try
                    {
                        long hwndVal = Convert.ToInt64(win.GetType().InvokeMember("HWND", System.Reflection.BindingFlags.GetProperty, null, win, null));
                        if (new IntPtr(hwndVal) == fg)
                        {
                            object doc = win.GetType().InvokeMember("Document", System.Reflection.BindingFlags.GetProperty, null, win, null);
                            object items = doc.GetType().InvokeMember("SelectedItems", System.Reflection.BindingFlags.InvokeMethod, null, doc, null);
                            foreach (object item in (System.Collections.IEnumerable)items)
                            {
                                string p = Convert.ToString(item.GetType().InvokeMember("Path", System.Reflection.BindingFlags.GetProperty, null, item, null));
                                if (!string.IsNullOrEmpty(p)) result.Add(p);
                            }
                            break;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return result;
        }

        public static string GetCurrentFolder()
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return null;
                object shell = Activator.CreateInstance(shellType);
                object windows = shellType.InvokeMember("Windows", System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
                IntPtr fg = GetForegroundWindow();
                foreach (object win in (System.Collections.IEnumerable)windows)
                {
                    try
                    {
                        long hwndVal = Convert.ToInt64(win.GetType().InvokeMember("HWND", System.Reflection.BindingFlags.GetProperty, null, win, null));
                        if (new IntPtr(hwndVal) == fg)
                        {
                            object doc = win.GetType().InvokeMember("Document", System.Reflection.BindingFlags.GetProperty, null, win, null);
                            object folder = doc.GetType().InvokeMember("Folder", System.Reflection.BindingFlags.GetProperty, null, doc, null);
                            object self = folder.GetType().InvokeMember("Self", System.Reflection.BindingFlags.GetProperty, null, folder, null);
                            return Convert.ToString(self.GetType().InvokeMember("Path", System.Reflection.BindingFlags.GetProperty, null, self, null));
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }
    }

    // ---------------------------------------------------------------- 可自定义全局热键（6 组动作）
    internal class LocalGlobalHotkeys : NativeWindow, IDisposable
    {
        const int WM_HOTKEY = 0x0312;
        const uint MOD_NOREPEAT = 0x4000;
        const int ID_COPY = 101;
        const int ID_CUT = 102;
        const int ID_PASTE = 103;
        const int ID_UNDO = 104;
        const int ID_UNLOCK = 105;
        const int ID_SHRED = 106;
        const int ID_OPEN_CENTER = 107;
        const int ID_MUSIC_REC = 108;

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public event Action OnCopy;
        public event Action OnCut;
        public event Action OnPaste;
        public event Action OnUndo;
        public event Action OnUnlock;
        public event Action OnShred;
        public event Action OnOpenCenter;
        public event Action OnMusicRec;

        public string SummaryStatus { get; private set; }
        public bool RegisteredOk { get; private set; }

        public LocalGlobalHotkeys()
        {
            CreateHandle(new CreateParams());
            SummaryStatus = "未启用";
        }

        public void Apply(ToolboxSettings s)
        {
            UnregisterAll();
            if (s == null || !s.EnableFastCopyHotkeys)
            {
                RegisteredOk = false;
                SummaryStatus = "已关闭";
                return;
            }

            var okList = new List<string>();
            var failList = new List<string>();

            if (s.EnableFastCopy)
            {
                TryReg(ID_COPY, "复制", s.HkCopy, okList, failList);
                TryReg(ID_CUT, "剪切", s.HkCut, okList, failList);
                TryReg(ID_PASTE, "粘贴", s.HkPaste, okList, failList);
                TryReg(ID_UNDO, "撤销", s.HkUndo, okList, failList);
            }
            if (s.EnableUnlocker)
            {
                TryReg(ID_UNLOCK, "一键解锁", s.HkUnlock, okList, failList);
                TryReg(ID_SHRED, "解锁粉碎", s.HkShred, okList, failList);
            }
            if (s.EnableMusicRec)
            {
                TryReg(ID_MUSIC_REC, "听歌识曲", s.HkMusicRec, okList, failList);
            }
            TryReg(ID_OPEN_CENTER, "呼出中心", s.HkOpenCenter, okList, failList);

            RegisteredOk = (failList.Count == 0 && okList.Count > 0);
            SummaryStatus = okList.Count > 0
                ? string.Join(" / ", okList.ToArray()) + (failList.Count > 0 ? ("（冲突：" + string.Join(", ", failList.ToArray()) + "）") : "")
                : (failList.Count > 0 ? ("全部冲突：" + string.Join(", ", failList.ToArray())) : "未绑定热键");
        }

        void TryReg(int id, string name, HotkeyBinding b, List<string> okList, List<string> failList)
        {
            if (b == null || !b.Assigned) return;
            bool ok = false;
            try { ok = RegisterHotKey(Handle, id, b.Mod | MOD_NOREPEAT, b.Vk); } catch { }
            if (ok) okList.Add(name + " " + b.Display());
            else failList.Add(name + " " + b.Display());
        }

        void UnregisterAll()
        {
            if (Handle == IntPtr.Zero) return;
            foreach (int id in new[] { ID_COPY, ID_CUT, ID_PASTE, ID_UNDO, ID_UNLOCK, ID_SHRED, ID_OPEN_CENTER, ID_MUSIC_REC })
            {
                try { UnregisterHotKey(Handle, id); } catch { }
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == ID_COPY && OnCopy != null) OnCopy();
                else if (id == ID_CUT && OnCut != null) OnCut();
                else if (id == ID_PASTE && OnPaste != null) OnPaste();
                else if (id == ID_UNDO && OnUndo != null) OnUndo();
                else if (id == ID_UNLOCK && OnUnlock != null) OnUnlock();
                else if (id == ID_SHRED && OnShred != null) OnShred();
                else if (id == ID_OPEN_CENTER && OnOpenCenter != null) OnOpenCenter();
                else if (id == ID_MUSIC_REC && OnMusicRec != null) OnMusicRec();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            UnregisterAll();
            DestroyHandle();
        }
    }
}
