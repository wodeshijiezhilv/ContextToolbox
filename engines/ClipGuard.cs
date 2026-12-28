// ClipGuard.cs —— 剪贴板后台取证守护 + 富文本结构校验 + 网易UU远程双连回环自动断环
// 融合版本：
//   1. 2026-12-26 UU 远程双连回环自动断环（检测 GameViewer + UURemote.InboundClipboard.v1 高频重写，
//      主动附加 ExcludeClipboardContentFromMonitorProcessing 断环 + 保护并恢复用户新复制内容）
//   2. 2026-12-13 富文本通道校验（CF_HTML 偏移越界/空片段检测 + RTF 花括号与 fcharset 校验）
//   3. 编码乱码取证（ASCII-as-UTF16 双门槛检测、Shift-JIS 假名检测、CF_LOCALE 932 检测、CF_TEXT/UNICODE 冲突）
//
// 日志路径：优先 %LOCALAPPDATA%\ContextToolbox\logs\clipguard.log（可通过 --log-dir 指定）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ClipDiag
{
    internal static class Guard
    {
        [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr h);
        [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
        [DllImport("user32.dll")] static extern uint EnumClipboardFormats(uint format);
        [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint uFormat);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClipboardFormatName(uint format, StringBuilder name, int cch);
        [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder b, int m);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder b, int m);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
        [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr h);
        [DllImport("kernel32.dll")] static extern uint GetACP();
        [DllImport("user32.dll")] static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr h);

        [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx([In] ref WNDCLASSEX lpwcx);
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
        [DllImport("user32.dll")] static extern bool TranslateMessage([In] ref MSG lpMsg);
        [DllImport("user32.dll")] static extern IntPtr DispatchMessage([In] ref MSG lpMsg);
        [DllImport("user32.dll")] static extern void PostQuitMessage(int nExitCode);
        [DllImport("user32.dll", SetLastError = true)] static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);
        [DllImport("user32.dll", SetLastError = true)] static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string lpModuleName);

        delegate IntPtr WndProcDelegate(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int pt_x;
            public int pt_y;
        }

        const uint CF_TEXT = 1, CF_UNICODETEXT = 13, CF_LOCALE = 16;
        const uint WM_CLIPBOARDUPDATE = 0x031D;
        const uint WM_TIMER = 0x0113;
        const uint WM_DESTROY = 0x0002;
        static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);
        static readonly UIntPtr TIMER_DEBOUNCE = new UIntPtr(1);
        static readonly UIntPtr TIMER_WATCHDOG = new UIntPtr(2);
        static WndProcDelegate _wndProcRef;
        static int _parentPid;
        static int _heartbeatCounter;

        static StreamWriter _log;
        static bool _logAll;

        // ---- UU 回环断环状态 ----
        const int LoopThreshold = 4;          // 相同 inbound 内容重复写入达到此次数判定回环
        const double LoopGapSec = 4.0;        // 相邻两次回环写入间隔超过此值视为新一轮
        const int MaxBreakAttempts = 3;       // 每轮最多主动重写断环次数
        const int MaxRestores = 30;           // 每轮最多恢复用户内容次数
        static string _userText;              // 用户（非 GameViewer）最近复制的文本
        static DateTime _userTextTime;
        static string _loopHash;
        static string _loopText;
        static int _loopCount;
        static DateTime _lastLoopWrite;
        static bool _loopActive;
        static int _breakAttempts;
        static int _restores;
        static DateTime _lastBreakTime = DateTime.MinValue;
        static DateTime _lastRestoreTime = DateTime.MinValue;

        static void W(string s)
        {
            try { Console.WriteLine(s); } catch { }
            try { if (_log != null) { _log.WriteLine(s); _log.Flush(); } } catch { }
        }

        [STAThread]
        static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            try
            {
                var sw = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
                sw.AutoFlush = true; Console.SetOut(sw);
            }
            catch { }

            bool once = false;
            string customLogDir = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--all") _logAll = true;
                else if (args[i] == "--once") once = true;
                else if (args[i] == "--log-dir" && i + 1 < args.Length) customLogDir = args[++i];
                else if (args[i] == "--parent-pid" && i + 1 < args.Length) int.TryParse(args[++i], out _parentPid);
            }

            string logDir = customLogDir;
            if (string.IsNullOrEmpty(logDir))
                logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ContextToolbox", "logs");
            try { Directory.CreateDirectory(logDir); } catch { logDir = AppDomain.CurrentDomain.BaseDirectory; }

            string logPath = Path.Combine(logDir, "clipguard.log");
            try { _log = new StreamWriter(logPath, true, new UTF8Encoding(false)); }
            catch (Exception ex) { Console.WriteLine("日志打开失败: " + ex.Message); }

            W("");
            W("==========================================================");
            W("  ClipGuard 剪贴板守护 + UU自动断环  启动 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            W("  日志: " + logPath);
            W("==========================================================");
            PrintEnv();

            try
            {
                if (once) { Inspect("手动快照", true); return 0; }

                W("已进入后台守护（事件驱动 WM_CLIPBOARDUPDATE + 富文本校验 + UU 回环自动断环已启用）。");
                if (_logAll) W("（--all 模式：每次变化都会记录）");

                if (!RunMessageLoop())
                {
                    W("事件监听不可用，自动降级为 300ms 轮询模式。");
                    RunPollingLoop();
                }
                return 0;
            }
            finally
            {
                try { if (_log != null) { _log.Flush(); _log.Dispose(); } } catch { }
            }
        }

        static bool IsParentAlive()
        {
            if (_parentPid <= 0) return true;
            try
            {
                using (var p = Process.GetProcessById(_parentPid))
                    return !p.HasExited;
            }
            catch { return false; }
        }

        static bool RunMessageLoop()
        {
            _wndProcRef = MsgWndProc;
            string clsName = "ClipGuardMsgWin_" + Guid.NewGuid().ToString("N");
            IntPtr hInst = GetModuleHandle(null);
            var wcx = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX)),
                lpfnWndProc = _wndProcRef,
                hInstance = hInst,
                lpszClassName = clsName
            };
            if (RegisterClassEx(ref wcx) == 0) return false;
            IntPtr hwnd = CreateWindowEx(0, clsName, "", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return false;

            if (!AddClipboardFormatListener(hwnd))
            {
                DestroyWindow(hwnd);
                return false;
            }

            SetTimer(hwnd, TIMER_WATCHDOG, 3000, IntPtr.Zero);
            try
            {
                MSG msg;
                while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            finally
            {
                try { KillTimer(hwnd, TIMER_DEBOUNCE); } catch { }
                try { KillTimer(hwnd, TIMER_WATCHDOG); } catch { }
                try { RemoveClipboardFormatListener(hwnd); } catch { }
                try { DestroyWindow(hwnd); } catch { }
            }
            return true;
        }

        static IntPtr MsgWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam)
        {
            if (uMsg == WM_CLIPBOARDUPDATE)
            {
                // 120ms 防抖等待写入方把全部剪贴板格式放置完毕
                SetTimer(hWnd, TIMER_DEBOUNCE, 120, IntPtr.Zero);
                return IntPtr.Zero;
            }
            if (uMsg == WM_TIMER)
            {
                ulong tid = unchecked((ulong)wParam.ToInt64());
                if (tid == TIMER_DEBOUNCE.ToUInt64())
                {
                    KillTimer(hWnd, TIMER_DEBOUNCE);
                    uint seq = 0;
                    try { seq = GetClipboardSequenceNumber(); } catch { }
                    Inspect("剪贴板变化 seq=" + seq, false);
                    return IntPtr.Zero;
                }
                if (tid == TIMER_WATCHDOG.ToUInt64())
                {
                    if (!IsParentAlive())
                    {
                        W("[" + DateTime.Now.ToString("HH:mm:ss") + "] 父进程已退出，ClipGuard 随之退出。");
                        PostQuitMessage(0);
                        return IntPtr.Zero;
                    }
                    if (++_heartbeatCounter >= 600)
                    {
                        _heartbeatCounter = 0;
                        W("[" + DateTime.Now.ToString("HH:mm:ss") + "] 守护存活中…");
                    }
                    return IntPtr.Zero;
                }
            }
            if (uMsg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return IntPtr.Zero;
            }
            return DefWindowProc(hWnd, uMsg, wParam, lParam);
        }

        static void RunPollingLoop()
        {
            uint last = 0;
            try { last = GetClipboardSequenceNumber(); } catch { }
            int heartbeat = 0;
            while (IsParentAlive())
            {
                Thread.Sleep(300);
                uint cur;
                try { cur = GetClipboardSequenceNumber(); } catch { continue; }
                if (cur != last)
                {
                    last = cur;
                    Thread.Sleep(150);
                    Inspect("剪贴板变化 seq=" + cur, false);
                }
                if (++heartbeat >= 6000) { heartbeat = 0; W("[" + DateTime.Now.ToString("HH:mm:ss") + "] 守护存活中…"); }
            }
        }

        static void PrintEnv()
        {
            try
            {
                uint acp = GetACP();
                W("系统 ANSI 代码页 = " + acp + (acp == 936 ? "  (简体中文 GBK，正常)"
                    : acp == 65001 ? "  (!! UTF-8 Beta 已开启)" : acp == 932 ? "  (!! 日语)" : ""));
                W("当前区域 = " + CultureInfo.CurrentCulture.Name);
            }
            catch { }
            W("--- 全局热键探测 ---");
            Hk("Alt+C", (uint)'C', 8801); Hk("Alt+X", (uint)'X', 8802); Hk("Alt+V", (uint)'V', 8803); Hk("Alt+U", (uint)'U', 8804);
        }

        static void Hk(string name, uint vk, int id)
        {
            bool got = false;
            try { got = RegisterHotKey(IntPtr.Zero, id, 0x0001, vk); } catch { }
            if (got) { try { UnregisterHotKey(IntPtr.Zero, id); } catch { } }
            W("  " + name + " : " + (got ? "空闲" : "已注册/占用"));
        }

        static double AsciiPairRatio(string s, out string recovered)
        {
            recovered = null;
            if (string.IsNullOrEmpty(s)) return 0;
            int cjk = 0, hit = 0;
            var sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c < 0x2E80) { sb.Append(c); continue; }
                cjk++;
                int lo = c & 0xFF, hi = (c >> 8) & 0xFF;
                if (lo >= 0x20 && lo <= 0x7E && hi >= 0x20 && hi <= 0x7E)
                {
                    hit++; sb.Append((char)lo); sb.Append((char)hi);
                }
                else sb.Append('?');
            }
            if (cjk < 3) return 0;
            recovered = sb.ToString();
            return (double)hit / cjk;
        }

        static double Readability(string t)
        {
            if (string.IsNullOrEmpty(t)) return 0;
            int good = 0, total = 0;
            foreach (char c in t)
            {
                total++;
                if (c == '?') continue;
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) { good++; continue; }
                if (c == '<' || c == '>' || c == '/' || c == '\\' || c == '{' || c == '}' ||
                    c == ':' || c == ';' || c == '=' || c == '"' || c == '\'' ||
                    c == '.' || c == ',' || c == '-' || c == '_' || c == ' ') { good++; continue; }
            }
            return total == 0 ? 0 : (double)good / total;
        }

        static int KanaCount(string s)
        {
            int k = 0;
            foreach (char c in s)
                if ((c >= '\u3040' && c <= '\u30ff') || (c >= '\uff61' && c <= '\uff9f')) k++;
            return k;
        }

        static void Inspect(string title, bool force)
        {
            var problems = new List<string>();
            var detail = new StringBuilder();
            string ownerName = null; int ownerPid = 0; bool hasInboundMarker = false; string uniFull = null;

            bool opened = false;
            int retries = 0;
            for (int i = 0; i < 15; i++)
            {
                if (OpenClipboard(IntPtr.Zero)) { opened = true; retries = i; break; }
                Thread.Sleep(40);
            }
            if (!opened)
            {
                W("");
                W("!! [" + DateTime.Now.ToString("HH:mm:ss") + "] OpenClipboard 持续失败 —— 有进程长时间锁着剪贴板。");
                return;
            }
            if (retries > 3) problems.Add("打开剪贴板重试了 " + retries + " 次（有进程在抢）");

            try
            {
                var formats = new List<uint>();
                uint f = 0;
                while ((f = EnumClipboardFormats(f)) != 0) formats.Add(f);

                var fn = new StringBuilder();
                foreach (uint x in formats)
                {
                    string n0 = FmtName(x);
                    if (n0 == "UURemote.InboundClipboard.v1") hasInboundMarker = true;
                    if (fn.Length > 0) fn.Append(", "); fn.Append(n0);
                }
                detail.AppendLine("  格式(" + formats.Count + "): " + fn);

                try
                {
                    IntPtr o = GetClipboardOwner();
                    if (o != IntPtr.Zero)
                    {
                        int pid; GetWindowThreadProcessId(o, out pid);
                        string pn = "?";
                        try { pn = Process.GetProcessById(pid).ProcessName; } catch { }
                        ownerName = pn; ownerPid = pid;
                        var cls = new StringBuilder(200); GetClassName(o, cls, cls.Capacity);
                        var tt = new StringBuilder(200); GetWindowText(o, tt, tt.Capacity);
                        detail.AppendLine("  owner: " + pn + ".exe (pid " + pid + ") class=\"" + cls + "\" title=\"" + tt + "\"");
                    }
                    else detail.AppendLine("  owner: (无)");
                }
                catch { }

                if (formats.Contains(CF_LOCALE))
                {
                    byte[] b = Read(CF_LOCALE);
                    if (b != null && b.Length >= 4)
                    {
                        int lcid = BitConverter.ToInt32(b, 0);
                        int cp = -1; string nm = "?";
                        try { var ci = new CultureInfo(lcid); nm = ci.Name; cp = ci.TextInfo.ANSICodePage; } catch { }
                        detail.AppendLine("  CF_LOCALE = 0x" + lcid.ToString("X4") + " (" + nm + ") 代码页=" + cp);
                        if (cp == 932) problems.Add("CF_LOCALE 被写成日语(932) —— 会产生半角片假名型乱码");
                    }
                }

                string uni = null;
                if (formats.Contains(CF_UNICODETEXT))
                {
                    byte[] b = Read(CF_UNICODETEXT, 8 * 1024 * 1024);
                    if (b != null)
                    {
                        uni = Encoding.Unicode.GetString(b).TrimEnd('\0');
                        uniFull = uni;
                        detail.AppendLine("  CF_UNICODETEXT(" + uni.Length + "字符): " + Prev(uni));
                        detail.AppendLine("      字节: " + Hex(b, 24));

                        string rec;
                        double r = AsciiPairRatio(uni, out rec);
                        double rd = Readability(rec);
                        if (r >= 0.6 && rd >= 0.75)
                        {
                            problems.Add("★ ASCII 被当成 UTF-16LE 读！比例 " + r.ToString("P0") +
                                         " 可读度 " + rd.ToString("P0") +
                                         "，还原内容 => \"" + Prev(rec) + "\"");
                        }
                        int kana = KanaCount(uni);
                        if (kana > 0 && kana > uni.Length * 0.3)
                            problems.Add("含大量假名(" + kana + "/" + uni.Length + ") —— Shift-JIS 型乱码");
                        if (uni.IndexOf('\uFFFD') >= 0)
                            problems.Add("含替换字符 U+FFFD —— 解码时已丢字节");
                    }
                }

                if (formats.Contains(CF_TEXT))
                {
                    byte[] b = Read(CF_TEXT);
                    if (b != null)
                    {
                        detail.AppendLine("  CF_TEXT 字节: " + Hex(b, 24));
                        string g = Dec(b, 936);
                        if (g != null) detail.AppendLine("      按GBK(936): " + Prev(g.TrimEnd('\0')));
                        if (uni != null && g != null && g.TrimEnd('\0') != uni)
                            problems.Add("CF_TEXT 与 CF_UNICODETEXT 内容不一致（按936比对）");
                    }
                }

                // 富文本 / HTML 结构校验（2026-12-13）
                foreach (uint x in formats)
                {
                    string n = FmtName(x);
                    bool isHtml = n.StartsWith("HTML");
                    bool isRtf = n.StartsWith("Rich Text");
                    if (!isHtml && !isRtf) continue;

                    byte[] b = Read(x, 1048576);
                    if (b == null) { problems.Add("★ " + n + " 读取失败（内存块已失效）"); continue; }
                    string body = Dec(b, 1252);
                    if (body == null) { problems.Add("★ " + n + " 解码失败"); continue; }
                    body = body.TrimEnd('\0');
                    int cut = Math.Min(180, body.Length);
                    detail.AppendLine("  " + n + " (" + b.Length + "字节) 头部: " + Prev(body.Substring(0, cut)));
                    if (isHtml) CheckHtml(body, b.Length, uni, problems, detail);
                    else CheckRtf(body, uni, problems, detail);
                }
            }
            finally { try { CloseClipboard(); } catch { } }

            // UU 双连回环检测与自动断环
            try { LoopGuard(ownerName, ownerPid, hasInboundMarker, uniFull); }
            catch (Exception ex) { W("[断环] 异常: " + ex.Message); }

            if (problems.Count == 0 && !force && !_logAll) return;

            W("");
            W("---------------------------------------------------------");
            W("  " + title + "   " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            if (problems.Count > 0)
            {
                W("  *** 检测到异常 ***");
                foreach (string p in problems) W("    - " + p);
            }
            else W("  （正常）");
            W(detail.ToString().TrimEnd());
        }

        // ---- CF_HTML 结构校验 ----
        static void CheckHtml(string body, int totalBytes, string uni, List<string> problems, StringBuilder detail)
        {
            if (body.IndexOf("Version:", StringComparison.OrdinalIgnoreCase) != 0)
            {
                problems.Add("★ HTML Format 缺少 Version: 头 —— 读取方会当作空片段");
                return;
            }
            int sh = IntField(body, "StartHTML"), eh = IntField(body, "EndHTML");
            int sf = IntField(body, "StartFragment"), ef = IntField(body, "EndFragment");
            detail.AppendLine("      StartHTML=" + sh + " EndHTML=" + eh + " StartFragment=" + sf + " EndFragment=" + ef + " 实际长度=" + totalBytes);
            if (sh < 0 || eh < 0) { problems.Add("★ HTML Format 缺少 StartHTML/EndHTML"); return; }
            if (eh > totalBytes || sh > totalBytes) problems.Add("★ HTML Format 偏移越界");
            if (eh <= sh) problems.Add("★ HTML Format 偏移反向（粘贴将为空）");
            if (sf >= 0 && ef > sf && ef <= body.Length && uni != null && uni.Trim().Length > 0)
            {
                string stripped = Regex.Replace(body.Substring(sf, ef - sf), "<[^>]*>", "").Replace("&nbsp;", " ").Trim();
                if (stripped.Length == 0) problems.Add("★ 文本通道有内容但 HTML 片段区为空");
            }
        }

        static int IntField(string s, string key)
        {
            var m = Regex.Match(s, key + @"\s*:\s*(\d+)", RegexOptions.IgnoreCase);
            int v;
            return (m.Success && int.TryParse(m.Groups[1].Value, out v)) ? v : -1;
        }

        // ---- RTF 结构校验 ----
        static void CheckRtf(string body, string uni, List<string> problems, StringBuilder detail)
        {
            if (!body.StartsWith("{\\rtf")) { problems.Add("★ RTF 头部异常"); return; }
            int open = 0, close = 0;
            for (int i = 0; i < body.Length; i++) { if (body[i] == '{') open++; else if (body[i] == '}') close++; }
            if (open != close) problems.Add("★ RTF 花括号不配对（{=" + open + ", }=" + close + "）");
        }

        // ---- UU 双连回环：检测 / 自动断环 / 保护并恢复用户内容 ----
        static string HashOf(string s)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? "")));
        }

        static void LoopLog(string s) { W("[" + DateTime.Now.ToString("HH:mm:ss") + "] [断环] " + s); }

        static void LoopGuard(string ownerName, int ownerPid, bool hasInboundMarker, string uni)
        {
            DateTime now = DateTime.Now;
            if (ownerPid == Process.GetCurrentProcess().Id) return;

            if (_loopActive && (now - _lastLoopWrite).TotalSeconds > 90)
            {
                LoopLog("回环已停止（90 秒无 GameViewer 重复写入），本轮结束。断环重写 " +
                        _breakAttempts + " 次，恢复用户内容 " + _restores + " 次。");
                _loopActive = false; _loopCount = 0; _loopHash = null; _loopText = null;
            }

            bool isGameViewer = ownerName != null && ownerName.Equals("GameViewer", StringComparison.OrdinalIgnoreCase);
            if (!isGameViewer)
            {
                if (!string.IsNullOrEmpty(uni)) { _userText = uni; _userTextTime = now; }
                return;
            }
            if (!hasInboundMarker || string.IsNullOrEmpty(uni)) return;

            string text = uni;
            string hash = HashOf(text);

            if (hash == _loopHash && (now - _lastLoopWrite).TotalSeconds <= LoopGapSec) _loopCount++;
            else
            {
                _loopHash = hash; _loopText = text; _loopCount = 1;
                _breakAttempts = 0; _restores = 0;
                if (_loopActive) { _loopActive = false; LoopLog("回环内容已更换，重新观察。"); }
            }
            _lastLoopWrite = now;

            if (!_loopActive && _loopCount >= LoopThreshold)
            {
                _loopActive = true;
                LoopLog("检测到 UU 剪贴板回环：相同内容已被 GameViewer 重复写入 " + _loopCount +
                        " 次（" + text.Length + " 字符）。开始自动断环。");
                try { Console.Beep(880, 200); } catch { }
                TryBreak(text, "首次断环重写");
                return;
            }
            if (!_loopActive) return;

            bool userFresh = _userText != null && _userText != text && (now - _userTextTime).TotalSeconds <= 120;
            if (userFresh && _restores < MaxRestores && (now - _lastRestoreTime).TotalSeconds >= 1.2)
            {
                _lastRestoreTime = now;
                if (WriteClipboardText(_userText))
                {
                    _restores++;
                    LoopLog("回环旧内容覆盖了你的新复制，已恢复你的内容（第 " + _restores +
                            " 次，" + _userText.Length + " 字符）。");
                }
                return;
            }

            if (_breakAttempts < MaxBreakAttempts && (now - _lastBreakTime).TotalSeconds >= 3.5)
            {
                TryBreak(text, "重试断环重写");
                if (_breakAttempts >= MaxBreakAttempts)
                    LoopLog("已重试 " + MaxBreakAttempts + " 次回环仍在，转入保护模式（自动恢复你的新复制）。");
            }
        }

        static void TryBreak(string text, string why)
        {
            _lastBreakTime = DateTime.Now;
            _breakAttempts++;
            bool ok = WriteClipboardText(text);
            LoopLog(why + "（第 " + _breakAttempts + " 次）" + (ok ? "成功" : "失败：剪贴板被占用") +
                    "，已附加 ExcludeClipboardContentFromMonitorProcessing + inbound 标记。");
        }

        static bool WriteClipboardText(string text)
        {
            for (int i = 0; i < 15; i++)
            {
                if (OpenClipboard(IntPtr.Zero)) break;
                if (i == 14) return false;
                Thread.Sleep(40);
            }
            try
            {
                if (!EmptyClipboard()) return false;
                SetData(CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0"));
                try { SetData(CF_TEXT, Encoding.GetEncoding(936).GetBytes(text + "\0")); } catch { }
                SetData(CF_LOCALE, BitConverter.GetBytes(0x0804));
                uint excl = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
                if (excl != 0) SetData(excl, BitConverter.GetBytes(0));
                uint hist = RegisterClipboardFormat("CanIncludeInClipboardHistory");
                if (hist != 0) SetData(hist, BitConverter.GetBytes(0));
                uint cloud = RegisterClipboardFormat("CanUploadToCloudClipboard");
                if (cloud != 0) SetData(cloud, BitConverter.GetBytes(0));
                uint inbound = RegisterClipboardFormat("UURemote.InboundClipboard.v1");
                if (inbound != 0) SetData(inbound, BitConverter.GetBytes(1));
                return true;
            }
            finally { try { CloseClipboard(); } catch { } }
        }

        static void SetData(uint fmt, byte[] data)
        {
            IntPtr h = GlobalAlloc(0x0002, (UIntPtr)data.Length);
            if (h == IntPtr.Zero) return;
            IntPtr p = GlobalLock(h);
            if (p == IntPtr.Zero) { GlobalFree(h); return; }
            Marshal.Copy(data, 0, p, data.Length);
            GlobalUnlock(h);
            if (SetClipboardData(fmt, h) == IntPtr.Zero) GlobalFree(h);
        }

        static string Dec(byte[] b, int cp) { try { return Encoding.GetEncoding(cp).GetString(b); } catch { return null; } }
        static byte[] Read(uint fmt) { return Read(fmt, 65536); }
        static byte[] Read(uint fmt, int maxBytes)
        {
            try
            {
                IntPtr h = GetClipboardData(fmt);
                if (h == IntPtr.Zero) return null;
                IntPtr p = GlobalLock(h);
                if (p == IntPtr.Zero) return null;
                try
                {
                    long sz = (long)GlobalSize(h).ToUInt64();
                    if (sz <= 0) return null;
                    if (sz > maxBytes) sz = maxBytes;
                    byte[] buf = new byte[sz];
                    Marshal.Copy(p, buf, 0, (int)sz);
                    return buf;
                }
                finally { GlobalUnlock(h); }
            }
            catch { return null; }
        }

        static string FmtName(uint fmt)
        {
            switch (fmt)
            {
                case 1: return "CF_TEXT"; case 7: return "CF_OEMTEXT";
                case 13: return "CF_UNICODETEXT"; case 15: return "CF_HDROP"; case 16: return "CF_LOCALE";
            }
            var sb = new StringBuilder(256);
            int n = GetClipboardFormatName(fmt, sb, sb.Capacity);
            return n > 0 ? sb.ToString() : ("#" + fmt);
        }

        static string Prev(string s)
        {
            if (s == null) return "<null>";
            s = s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\0", "");
            return s.Length > 90 ? ("\"" + s.Substring(0, 90) + "…\"") : ("\"" + s + "\"");
        }

        static string Hex(byte[] b, int max)
        {
            if (b == null) return "<null>";
            int n = Math.Min(b.Length, max);
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++) { if (i > 0) sb.Append('-'); sb.Append(b[i].ToString("X2")); }
            if (b.Length > n) sb.Append(" … (共" + b.Length + "字节)");
            return sb.ToString();
        }
    }
}
