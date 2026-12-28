// ClipProbe.cs —— 剪贴板取证探针（只读，绝不修改剪贴板内容）
//
// 目的：抓住"跨机粘贴变成日文假名"那一瞬间，把剪贴板的真实内部状态 dump 出来。
//
// 它回答三个问题：
//   1. 剪贴板里到底存了哪几种格式？CF_UNICODETEXT 和 CF_TEXT 的内容是否一致？
//   2. CF_LOCALE 是多少？（这决定系统用哪个代码页去生成 CF_TEXT）
//      0x0804=中文简体(936)   0x0411=日语(932)  ← 如果看到 932/0411 就抓到真凶了
//   3. 剪贴板当前的 owner 是哪个进程？（谁最后一次写了剪贴板）
//
// 编译（只用系统自带 csc.exe，不下载任何东西）：
//   %WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /codepage:65001 ^
//       /platform:x64 /target:exe /out:ClipProbe.exe ClipProbe.cs
//
// 用法：
//   ClipProbe.exe            打印当前剪贴板一次快照
//   ClipProbe.exe --watch    持续监视，剪贴板一变就自动 dump（抓间歇性问题用这个）
//
// 输出同时写到 clipprobe-log.txt，方便直接贴出来。
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ClipDiag
{
    internal static class Probe
    {
        // ---- user32 ----
        [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr hWndNewOwner);
        [DllImport("user32.dll", SetLastError = true)] static extern bool CloseClipboard();
        [DllImport("user32.dll")] static extern uint EnumClipboardFormats(uint format);
        [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint uFormat);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClipboardFormatName(uint format, StringBuilder name, int cch);
        [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr hWnd, out int pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder buf, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder buf, int max);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mod, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        // ---- kernel32 ----
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr hMem);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr hMem);
        [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr hMem);
        [DllImport("kernel32.dll")] static extern uint GetACP();
        [DllImport("kernel32.dll")] static extern uint GetOEMCP();

        const uint CF_TEXT = 1, CF_OEMTEXT = 7, CF_UNICODETEXT = 13, CF_LOCALE = 16, CF_HDROP = 15;

        static StreamWriter _log;

        static void W(string s)
        {
            Console.WriteLine(s);
            try { if (_log != null) { _log.WriteLine(s); _log.Flush(); } } catch { }
        }

        [STAThread]
        static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
            try
            {
                var so = Console.OpenStandardOutput();
                var sw = new StreamWriter(so, new UTF8Encoding(false)); sw.AutoFlush = true; Console.SetOut(sw);
            }
            catch { }

            try
            {
                string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "clipprobe-log.txt");
                _log = new StreamWriter(logPath, true, new UTF8Encoding(false));
                Console.WriteLine("（日志同时写入: " + logPath + "）");
            }
            catch { }

            bool watch = false;
            for (int i = 0; i < args.Length; i++)
                if (args[i] == "--watch" || args[i] == "-w") watch = true;

            PrintEnvironment();

            if (!watch)
            {
                DumpOnce("手动快照");
                W("");
                W("提示：抓间歇性问题请用  ClipProbe.exe --watch");
                return 0;
            }

            W("");
            W("=== 监视模式已启动 ===");
            W("现在去电脑B复制中文 -> 到这台机器上粘贴。剪贴板每变一次这里就 dump 一次。");
            W("按 Ctrl+C 结束。");
            W("");

            uint last = 0;
            try { last = GetClipboardSequenceNumber(); } catch { }
            while (true)
            {
                Thread.Sleep(250);
                uint cur;
                try { cur = GetClipboardSequenceNumber(); } catch { continue; }
                if (cur != last)
                {
                    last = cur;
                    Thread.Sleep(120); // 等写入方把所有格式放完
                    DumpOnce("剪贴板变化 #" + cur);
                }
            }
        }

        static void PrintEnvironment()
        {
            W("==================================================");
            W("  ClipProbe 剪贴板取证探针   " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            W("==================================================");
            try
            {
                uint acp = GetACP(), oem = GetOEMCP();
                W(string.Format("系统 ANSI 代码页 GetACP()  = {0}   {1}", acp,
                    acp == 936 ? "(简体中文 GBK，正常)" : acp == 65001 ? "(UTF-8 Beta 已开启!)" : acp == 932 ? "(日语 Shift-JIS !!)" : ""));
                W(string.Format("系统 OEM  代码页 GetOEMCP()= {0}", oem));
            }
            catch { }
            try
            {
                W("当前区域 CurrentCulture     = " + CultureInfo.CurrentCulture.Name +
                  "  ANSICodePage=" + CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
                W("安装的界面语言 InstalledUI   = " + CultureInfo.InstalledUICulture.Name);
            }
            catch { }

            // 关键：Alt+C / Alt+X / Alt+V 现在是不是被别人占着？
            W("");
            W("--- 全局热键占用探测（Alt+C / Alt+X / Alt+V）---");
            CheckHotkey("Alt+C", 0x0001, (uint)'C', 9001);
            CheckHotkey("Alt+X", 0x0001, (uint)'X', 9002);
            CheckHotkey("Alt+V", 0x0001, (uint)'V', 9003);
            W("  注：显示『已被占用』通常就是 ContextToolbox.exe 等工具注册走了。");
        }

        static void CheckHotkey(string name, uint mod, uint vk, int id)
        {
            bool got = false;
            try { got = RegisterHotKey(IntPtr.Zero, id, mod, vk); } catch { }
            if (got) { try { UnregisterHotKey(IntPtr.Zero, id); } catch { } }
            W(string.Format("  {0} : {1}", name, got ? "空闲（没人占）" : "已被占用 ←"));
        }

        static void DumpOnce(string title)
        {
            W("");
            W("-------------------------------------------------------");
            W("  " + title + "   " + DateTime.Now.ToString("HH:mm:ss.fff"));
            W("-------------------------------------------------------");

            // 剪贴板 owner = 最后一个写剪贴板的窗口
            try
            {
                IntPtr owner = GetClipboardOwner();
                if (owner == IntPtr.Zero) W("剪贴板 owner : (无/已被系统接管)");
                else
                {
                    int pid;
                    GetWindowThreadProcessId(owner, out pid);
                    string pname = "?";
                    try { pname = Process.GetProcessById(pid).ProcessName; } catch { }
                    var cls = new StringBuilder(256); GetClassName(owner, cls, cls.Capacity);
                    var txt = new StringBuilder(256); GetWindowText(owner, txt, txt.Capacity);
                    W(string.Format("剪贴板 owner : {0}.exe (pid {1})  class=\"{2}\"  title=\"{3}\"",
                        pname, pid, cls, txt));
                }
            }
            catch (Exception ex) { W("取 owner 失败: " + ex.Message); }

            // 打开剪贴板（可能被别的进程锁住 —— 这本身就是重要线索）
            bool opened = false;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero)) { opened = true; if (attempt > 0) W("（注意：重试 " + attempt + " 次才打开成功，说明有进程在抢占剪贴板）"); break; }
                Thread.Sleep(40);
            }
            if (!opened)
            {
                W("!! OpenClipboard 一直失败（错误码 " + Marshal.GetLastWin32Error() + "）");
                W("!! 说明有进程长时间锁着剪贴板不放 —— 这本身就是故障现场。");
                return;
            }

            try
            {
                // 1) 列出全部格式
                var formats = new System.Collections.Generic.List<uint>();
                uint f = 0;
                while ((f = EnumClipboardFormats(f)) != 0) formats.Add(f);
                var names = new StringBuilder();
                foreach (uint fmt in formats)
                {
                    if (names.Length > 0) names.Append(", ");
                    names.Append(FormatName(fmt));
                }
                W("可用格式(" + formats.Count + ") : " + names);

                // 2) CF_LOCALE —— 本次排查的核心嫌疑
                int lcid = -1;
                if (formats.Contains(CF_LOCALE))
                {
                    byte[] b = ReadBytes(CF_LOCALE);
                    if (b != null && b.Length >= 4)
                    {
                        lcid = BitConverter.ToInt32(b, 0);
                        string cname = "?"; int cp = -1;
                        try { var ci = new CultureInfo(lcid); cname = ci.Name + " / " + ci.EnglishName; cp = ci.TextInfo.ANSICodePage; }
                        catch { }
                        W("");
                        W(string.Format(">>> CF_LOCALE = 0x{0:X4} ({1})  ->  {2}  代码页={3}", lcid, lcid, cname, cp));
                        if (cp == 932) W(">>> ★★★ 抓到了：剪贴板声称自己是日语(932/Shift-JIS)，CF_TEXT 会被按日文生成 → 半角片假名乱码 ★★★");
                        else if (cp == 936) W(">>> CF_LOCALE 正常（简体中文 936）");
                    }
                }
                else W("");
                if (lcid == -1) W(">>> 剪贴板里没有 CF_LOCALE 格式（系统会用当前线程默认区域）");

                // 3) Unicode 正本
                string uni = null;
                if (formats.Contains(CF_UNICODETEXT))
                {
                    byte[] b = ReadBytes(CF_UNICODETEXT);
                    if (b != null)
                    {
                        uni = Encoding.Unicode.GetString(b).TrimEnd('\0');
                        W("");
                        W("CF_UNICODETEXT (UTF-16，本地粘贴用的就是它):");
                        W("    内容 : " + Preview(uni));
                        W("    字节 : " + Hex(b, 32));
                    }
                }

                // 4) ANSI 副本 —— 乱码就出在这里
                if (formats.Contains(CF_TEXT))
                {
                    byte[] b = ReadBytes(CF_TEXT);
                    if (b != null)
                    {
                        W("");
                        W("CF_TEXT (ANSI 字节，老程序/部分同步通道读的是它):");
                        W("    字节 : " + Hex(b, 32));
                        TryDecode(b, 936, "按 GBK(936) 解");
                        TryDecode(b, 932, "按 Shift-JIS(932) 解");
                        TryDecode(b, 65001, "按 UTF-8 解");

                        if (uni != null)
                        {
                            string asGbk = SafeDecode(b, 936);
                            bool match = asGbk != null && asGbk.TrimEnd('\0') == uni;
                            W("");
                            W("    与 CF_UNICODETEXT 是否一致(按936) : " + (match ? "一致 ✔" : "★ 不一致 —— 这就是乱码源头 ★"));
                        }
                    }
                }
                else W("\n（剪贴板里没有 CF_TEXT，只有 Unicode —— 这种情况不会出现字符集乱码）");
            }
            finally { try { CloseClipboard(); } catch { } }
        }

        static void TryDecode(byte[] b, int cp, string label)
        {
            string s = SafeDecode(b, cp);
            if (s == null) { W("    " + label.PadRight(22) + ": <该代码页不可用>"); return; }
            s = s.TrimEnd('\0');
            int kana = 0;
            foreach (char c in s)
                if ((c >= '\u3040' && c <= '\u30ff') || (c >= '\uff61' && c <= '\uff9f')) kana++;
            string tag = (kana > 0 && kana > s.Length * 0.3) ? "   ← 大量假名，像日文！" : "";
            W("    " + label.PadRight(22) + ": " + Preview(s) + tag);
        }

        static string SafeDecode(byte[] b, int cp)
        {
            try { return Encoding.GetEncoding(cp).GetString(b); } catch { return null; }
        }

        static byte[] ReadBytes(uint fmt)
        {
            try
            {
                IntPtr h = GetClipboardData(fmt);
                if (h == IntPtr.Zero) return null;
                IntPtr p = GlobalLock(h);
                if (p == IntPtr.Zero) return null;
                try
                {
                    int size = (int)GlobalSize(h).ToUInt64();
                    if (size <= 0 || size > 4 * 1024 * 1024) size = Math.Min(size, 4096);
                    byte[] buf = new byte[size];
                    Marshal.Copy(p, buf, 0, size);
                    return buf;
                }
                finally { GlobalUnlock(h); }
            }
            catch { return null; }
        }

        static string FormatName(uint fmt)
        {
            switch (fmt)
            {
                case 1: return "CF_TEXT";
                case 2: return "CF_BITMAP";
                case 7: return "CF_OEMTEXT";
                case 8: return "CF_DIB";
                case 13: return "CF_UNICODETEXT";
                case 15: return "CF_HDROP";
                case 16: return "CF_LOCALE";
                case 17: return "CF_DIBV5";
            }
            var sb = new StringBuilder(256);
            int n = GetClipboardFormatName(fmt, sb, sb.Capacity);
            return n > 0 ? (sb.ToString() + "(" + fmt + ")") : ("#" + fmt);
        }

        static string Preview(string s)
        {
            if (s == null) return "<null>";
            s = s.Replace("\r", "\\r").Replace("\n", "\\n");
            if (s.Length > 80) s = s.Substring(0, 80) + "…";
            return "\"" + s + "\"";
        }

        static string Hex(byte[] b, int max)
        {
            if (b == null) return "<null>";
            int n = Math.Min(b.Length, max);
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++) { if (i > 0) sb.Append('-'); sb.Append(b[i].ToString("X2")); }
            if (b.Length > n) sb.Append(" … (共 " + b.Length + " 字节)");
            return sb.ToString();
        }
    }
}
