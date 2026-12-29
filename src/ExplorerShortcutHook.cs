// ExplorerShortcutHook.cs
// 资源管理器原生 Ctrl+C / Ctrl+X / Ctrl+V / Ctrl+Z 安全智能接管引擎（WH_KEYBOARD_LL，零 DLL 注入，免管理员）
// 安全设计铁律：
//   1. 仅当前台是资源管理器/桌面（CabinetWClass / ExploreWClass / Progman / WorkerW）才介入，其他所有软件 <0.1ms 原样放行；
//   2. 通过 GetGUIThreadInfo 检测焦点控件：重命名输入框 / 地址栏 / 搜索框（Edit / RichEdit / Search 等）100% 原样放行；
//   3. Ctrl+C / Ctrl+X 不吞按键，让系统正常写入 CF_HDROP + Preferred DropEffect（保证贴到微信/浏览器完全正常）；
//   4. Ctrl+V 仅当系统剪贴板含 CF_HDROP（真实文件）时才接管并交由 FastCopyEngine 极速复制/移动；
//      若目标目录不是真实磁盘路径（如压缩包内、手机 MTP、回收站），自动补发一次注入 Ctrl+V 交还系统原生处理；
//   5. Ctrl+Z 仅当撤销树存在未撤销的 FastCopy 节点时才接管，否则原样放行给系统（不破坏重命名撤销）。
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ContextToolbox
{
    internal class ExplorerShortcutHook : IDisposable
    {
        const int WH_KEYBOARD_LL = 13;
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;
        const uint CF_HDROP = 15;
        // 仅用于识别本程序自身 ReplayNativeCtrlV() 补发的按键，不再误伤 UU远程/ToDesk/向日葵/RDP 等远程软件注入按键
        const uint SELF_INJECT_MAGIC = 0x43544256; // "CTBV"
        static readonly IntPtr SelfInjectMagicPtr = new IntPtr(unchecked((int)SELF_INJECT_MAGIC));

        const int VK_CONTROL = 0x11;
        const int VK_LCONTROL = 0xA2;
        const int VK_RCONTROL = 0xA3;
        const int VK_MENU = 0x12; // Alt
        const int VK_SHIFT = 0x10;
        const int VK_LWIN = 0x5B;
        const int VK_RWIN = 0x5C;

        const uint KEYEVENTF_KEYUP = 0x0002;

        delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct GUITHREADINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        static extern short GetKeyState(int vKey);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        [DllImport("user32.dll")]
        static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("user32.dll")]
        static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        readonly LowLevelKeyboardProc _proc;
        IntPtr _hookId = IntPtr.Zero;
        volatile bool _enabled;

        public Func<bool> HasPendingFastCopyUndo;
        public Func<bool> HasPendingFastCopyRedo;
        public Action<bool> OnExplorerCopyOrCut; // isCut
        public Action OnExplorerPaste;
        public Action OnExplorerUndo;
        public Action OnExplorerRedo;

        public bool IsInstalled { get { return _hookId != IntPtr.Zero; } }

        public ExplorerShortcutHook()
        {
            _proc = HookCallback;
        }

        public void SetEnabled(bool enable)
        {
            _enabled = enable;
            if (enable && _hookId == IntPtr.Zero)
            {
                try
                {
                    using (var cur = Process.GetCurrentProcess())
                    using (var mod = cur.MainModule)
                    {
                        _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(mod != null ? mod.ModuleName : null), 0);
                    }
                }
                catch { _hookId = IntPtr.Zero; }
            }
            else if (!enable && _hookId != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hookId); } catch { }
                _hookId = IntPtr.Zero;
            }
        }

        static bool IsDown(int vk)
        {
            return ((GetAsyncKeyState(vk) & 0x8000) != 0) || ((GetKeyState(vk) & 0x8000) != 0);
        }

        static bool IsPureCtrlPressed()
        {
            bool ctrl = IsDown(VK_CONTROL) || IsDown(VK_LCONTROL) || IsDown(VK_RCONTROL);
            return ctrl && !IsDown(VK_MENU) && !IsDown(VK_SHIFT) && !IsDown(VK_LWIN) && !IsDown(VK_RWIN);
        }

        static bool IsExplorerFileListFocused()
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            var sb = new StringBuilder(128);
            GetClassName(fg, sb, sb.Capacity);
            string cls = sb.ToString();
            if (cls != "CabinetWClass" && cls != "ExploreWClass" && cls != "Progman" && cls != "WorkerW")
                return false;

            uint pid;
            uint tid = GetWindowThreadProcessId(fg, out pid);
            var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf(typeof(GUITHREADINFO)) };
            if (GetGUIThreadInfo(tid, ref gti) && gti.hwndFocus != IntPtr.Zero)
            {
                var fsb = new StringBuilder(128);
                GetClassName(gti.hwndFocus, fsb, fsb.Capacity);
                string fcls = fsb.ToString();
                // 任何编辑框 / 重命名框 / 搜索框 / 地址栏输入态全部放行，绝不干扰打字
                if (fcls.IndexOf("Edit", StringComparison.OrdinalIgnoreCase) >= 0
                    || fcls.IndexOf("TextBox", StringComparison.OrdinalIgnoreCase) >= 0
                    || fcls.IndexOf("Search", StringComparison.OrdinalIgnoreCase) >= 0
                    || fcls.IndexOf("Combo", StringComparison.OrdinalIgnoreCase) >= 0
                    || fcls.IndexOf("RichEdit", StringComparison.OrdinalIgnoreCase) >= 0
                    || fcls.IndexOf("Scintilla", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }
            return true;
        }

        IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _enabled && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
            {
                try
                {
                    var info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    if (info.dwExtraInfo != SelfInjectMagicPtr)
                    {
                        uint vk = info.vkCode;
                        if ((vk == 'C' || vk == 'X' || vk == 'V' || vk == 'Z' || vk == 'Y') && IsPureCtrlPressed())
                        {
                            if (IsExplorerFileListFocused())
                            {
                                if (vk == 'C' || vk == 'X')
                                {
                                    // 不吞按键！让系统正常写入 CF_HDROP，同时通知后台感知
                                    var cb = OnExplorerCopyOrCut;
                                    if (cb != null) cb(vk == 'X');
                                }
                                else if (vk == 'V')
                                {
                                    // 仅当剪贴板中确实存在文件 (CF_HDROP) 时接管
                                    if (IsClipboardFormatAvailable(CF_HDROP) && OnExplorerPaste != null)
                                    {
                                        OnExplorerPaste();
                                        return (IntPtr)1; // 吞掉原生粘贴，交由 FastCopyEngine
                                    }
                                }
                                else if (vk == 'Z')
                                {
                                    // 仅当工具箱撤销树有可撤销节点时接管，否则放行给系统原生撤销（如撤销重命名）
                                    if (HasPendingFastCopyUndo != null && HasPendingFastCopyUndo() && OnExplorerUndo != null)
                                    {
                                        OnExplorerUndo();
                                        return (IntPtr)1;
                                    }
                                }
                                else if (vk == 'Y')
                                {
                                    // 仅当工具箱撤销树存在活跃可重做子节点时接管，否则放行给系统原生重做
                                    if (HasPendingFastCopyRedo != null && HasPendingFastCopyRedo() && OnExplorerRedo != null)
                                    {
                                        OnExplorerRedo();
                                        return (IntPtr)1;
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
            }
            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        /// <summary>
        /// 当目标不是真实磁盘目录（如压缩包内/MTP手机/回收站）时，将 Ctrl+V 注入归还给资源管理器原生处理。
        /// </summary>
        public static void ReplayNativeCtrlV()
        {
            try
            {
                var magic = new UIntPtr(SELF_INJECT_MAGIC);
                keybd_event((byte)VK_CONTROL, 0, 0, magic);
                keybd_event((byte)'V', 0, 0, magic);
                keybd_event((byte)'V', 0, KEYEVENTF_KEYUP, magic);
                keybd_event((byte)VK_CONTROL, 0, KEYEVENTF_KEYUP, magic);
            }
            catch { }
        }

        /// <summary>
        /// 在 STA 线程安全读取系统剪贴板的 CF_HDROP 文件列表及 Preferred DropEffect（判断是否为剪切/移动）。
        /// </summary>
        public static bool TryReadClipboardFiles(out List<string> files, out bool isMove)
        {
            files = new List<string>();
            isMove = false;
            try
            {
                if (!Clipboard.ContainsFileDropList()) return false;
                StringCollection sc = Clipboard.GetFileDropList();
                if (sc == null || sc.Count == 0) return false;
                foreach (string s in sc)
                {
                    if (!string.IsNullOrEmpty(s) && (File.Exists(s) || Directory.Exists(s)))
                        files.Add(s);
                }
                if (files.Count == 0) return false;

                try
                {
                    var dataObj = Clipboard.GetDataObject();
                    if (dataObj != null && dataObj.GetDataPresent("Preferred DropEffect"))
                    {
                        var ms = dataObj.GetData("Preferred DropEffect") as MemoryStream;
                        if (ms != null && ms.Length >= 4)
                        {
                            byte[] b = ms.ToArray();
                            int effect = BitConverter.ToInt32(b, 0);
                            isMove = ((effect & 2) != 0); // DROPEFFECT_MOVE = 2
                        }
                    }
                }
                catch { }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            SetEnabled(false);
        }
    }
}
