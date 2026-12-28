// UnlockerEngine.cs
// Windows 文件/文件夹占用检测与解锁引擎（零驱动，基于 Windows 官方 Restart Manager API rstrtmgr.dll）
// 特性：
//   - 支持单个文件与文件夹（递归抽样检测内部文件锁）
//   - 枚举所有占用进程（PID、名称、应用描述、类型、可执行路径、是否关键系统进程警告）
//   - 支持安全结束占用进程、移入回收站（SHFileOperation）、彻底删除、解锁后重命名
//   - 支持一键以管理员权限重新拉起自身重检（针对提权进程占用的文件）
//   - 附带快速文件 MD5 + SHA256 计算
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace ContextToolbox
{
    internal class LockingProcessInfo
    {
        public int Pid;
        public string ProcessName;
        public string AppDescription;
        public string AppType;
        public string ExePath;
        public bool IsCritical;
        public string LockedSampleFile;
    }

    internal static class UnlockerEngine
    {
        const int RmRebootReasonNone = 0;
        const int CCH_RM_MAX_APP_NAME = 255;
        const int CCH_RM_MAX_SVC_NAME = 63;
        const int ERROR_MORE_DATA = 234;

        [StructLayout(LayoutKind.Sequential)]
        struct RM_UNIQUE_PROCESS
        {
            public int dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        enum RM_APP_TYPE
        {
            RmUnknownApp = 0,
            RmMainWindow = 1,
            RmOtherWindow = 2,
            RmService = 3,
            RmExplorer = 4,
            RmConsole = 5,
            RmCritical = 1000
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)]
            public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)]
            public string strServiceShortName;
            public RM_APP_TYPE ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

        [DllImport("rstrtmgr.dll")]
        static extern int RmEndSession(uint pSessionHandle);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        static extern int RmRegisterResources(
            uint pSessionHandle,
            uint nFiles, string[] rgsFilenames,
            uint nApplications, [In] RM_UNIQUE_PROCESS[] rgApplications,
            uint nServices, string[] rgsServiceNames);

        [DllImport("rstrtmgr.dll")]
        static extern int RmGetList(
            uint dwSessionHandle,
            out uint pnProcInfoNeeded,
            ref uint pnProcInfo,
            [In, Out] RM_PROCESS_INFO[] rgAffectedApps,
            ref uint lpdwRebootReasons);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        const uint FO_DELETE = 3;
        const ushort FOF_ALLOWUNDO = 0x0040;
        const ushort FOF_NOCONFIRMATION = 0x0010;
        const ushort FOF_SILENT = 0x0004;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

        public static bool IsElevated()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        public static List<LockingProcessInfo> FindLockingProcesses(string targetPath, out int scannedFileCount)
        {
            bool truncated;
            string warning;
            return FindLockingProcesses(targetPath, out scannedFileCount, out truncated, out warning);
        }

        public static List<LockingProcessInfo> FindLockingProcesses(
            string targetPath, out int scannedFileCount, out bool scanTruncated, out string warning)
        {
            scannedFileCount = 0;
            scanTruncated = false;
            warning = null;
            var byPid = new Dictionary<int, LockingProcessInfo>();
            if (string.IsNullOrEmpty(targetPath)) return new List<LockingProcessInfo>();

            const int MaxScanFiles = 2000;
            var filesToCheck = new List<string>();
            if (File.Exists(targetPath))
            {
                filesToCheck.Add(targetPath);
            }
            else if (Directory.Exists(targetPath))
            {
                CollectFilesSafe(targetPath, filesToCheck, MaxScanFiles, ref scanTruncated);
            }
            scannedFileCount = filesToCheck.Count;
            if (filesToCheck.Count == 0) return new List<LockingProcessInfo>();

            // 分批向 Restart Manager 注册（每批最多 80 个文件，兼顾速度与内存）
            int batchSize = 80;
            for (int off = 0; off < filesToCheck.Count; off += batchSize)
            {
                int take = Math.Min(batchSize, filesToCheck.Count - off);
                string[] batch = filesToCheck.GetRange(off, take).ToArray();
                string batchErr = QueryRestartManagerBatch(batch, byPid);
                if (!string.IsNullOrEmpty(batchErr) && string.IsNullOrEmpty(warning))
                    warning = batchErr;
            }

            var result = new List<LockingProcessInfo>(byPid.Values);
            result.Sort((a, b) => a.Pid.CompareTo(b.Pid));
            return result;
        }

        static void CollectFilesSafe(string dir, List<string> acc, int maxFiles, ref bool truncated)
        {
            if (acc.Count >= maxFiles) { truncated = true; return; }
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    if (acc.Count >= maxFiles) { truncated = true; return; }
                    acc.Add(f);
                }
            }
            catch { }
            try
            {
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    CollectFilesSafe(sub, acc, maxFiles, ref truncated);
                    if (acc.Count >= maxFiles) { truncated = true; return; }
                }
            }
            catch { }
        }

        static string QueryRestartManagerBatch(string[] files, Dictionary<int, LockingProcessInfo> byPid)
        {
            uint handle;
            string key = Guid.NewGuid().ToString("N");
            int res = RmStartSession(out handle, 0, key);
            if (res != 0) return "RmStartSession 返回错误码 " + res;

            try
            {
                res = RmRegisterResources(handle, (uint)files.Length, files, 0, null, 0, null);
                if (res != 0) return "RmRegisterResources 返回错误码 " + res;

                uint pnNeeded = 0;
                uint pnInfo = 0;
                uint lpdwReboot = RmRebootReasonNone;

                res = RmGetList(handle, out pnNeeded, ref pnInfo, null, ref lpdwReboot);
                if (res != 0 && res != ERROR_MORE_DATA)
                    return "RmGetList 返回错误码 " + res;
                if (res == ERROR_MORE_DATA && pnNeeded > 0)
                {
                    var infos = new RM_PROCESS_INFO[pnNeeded];
                    pnInfo = pnNeeded;
                    res = RmGetList(handle, out pnNeeded, ref pnInfo, infos, ref lpdwReboot);
                    if (res == 0)
                    {
                        for (int i = 0; i < pnInfo; i++)
                        {
                            var pi = infos[i];
                            int pid = pi.Process.dwProcessId;
                            if (pid <= 4 || byPid.ContainsKey(pid)) continue;

                            string procName = pi.strAppName ?? "";
                            string exePath = "";
                            try
                            {
                                using (var p = Process.GetProcessById(pid))
                                {
                                    procName = p.ProcessName;
                                    try { exePath = p.MainModule.FileName; } catch { }
                                }
                            }
                            catch { }

                            bool critical = (pi.ApplicationType == RM_APP_TYPE.RmCritical)
                                || string.Equals(procName, "explorer", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(procName, "csrss", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(procName, "winlogon", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(procName, "lsass", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(procName, "svchost", StringComparison.OrdinalIgnoreCase);

                            byPid[pid] = new LockingProcessInfo
                            {
                                Pid = pid,
                                ProcessName = string.IsNullOrEmpty(procName) ? ("PID " + pid) : procName,
                                AppDescription = !string.IsNullOrEmpty(pi.strAppName) ? pi.strAppName : procName,
                                AppType = MapAppType(pi.ApplicationType),
                                ExePath = exePath,
                                IsCritical = critical,
                                LockedSampleFile = files.Length == 1 ? Path.GetFileName(files[0]) : "(目录内文件)"
                            };
                        }
                    }
                    else if (res != 0)
                    {
                        return "RmGetList 返回错误码 " + res;
                    }
                }
                return null;
            }
            finally
            {
                try { RmEndSession(handle); } catch { }
            }
        }

        static string MapAppType(RM_APP_TYPE t)
        {
            switch (t)
            {
                case RM_APP_TYPE.RmMainWindow:  return "桌面窗口";
                case RM_APP_TYPE.RmOtherWindow: return "后台窗口";
                case RM_APP_TYPE.RmService:     return "系统服务";
                case RM_APP_TYPE.RmExplorer:    return "资源管理器";
                case RM_APP_TYPE.RmConsole:     return "命令行进程";
                case RM_APP_TYPE.RmCritical:    return "系统关键进程";
                default:                        return "普通进程";
            }
        }

        public static bool TryKillProcess(int pid, out string error)
        {
            error = null;
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    if (p.HasExited) return true;
                    p.Kill();
                    p.WaitForExit(3000);
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true; // 进程已退出
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static void DeleteToRecycleBin(string path)
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = path + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT
            };
            int rc = SHFileOperation(ref op);
            if (rc != 0 || op.fAnyOperationsAborted)
                throw new IOException("移入回收站失败（错误码 " + rc + "），文件可能仍被占用或权限不足。");
        }

        public static void DeletePermanently(string path)
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                ClearReadOnlyAttributes(path);
                Directory.Delete(path, true);
            }
        }

        static void ClearReadOnlyAttributes(string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                foreach (string sub in Directory.GetDirectories(dir))
                    ClearReadOnlyAttributes(sub);
            }
            catch { }
        }

        public static void ComputeFileHashes(string filePath, out string md5Hex, out string sha256Hex)
        {
            using (var md5 = MD5.Create())
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 131072))
            {
                byte[] buf = new byte[131072];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    md5.TransformBlock(buf, 0, n, buf, 0);
                    sha.TransformBlock(buf, 0, n, buf, 0);
                }
                md5.TransformFinalBlock(new byte[0], 0, 0);
                sha.TransformFinalBlock(new byte[0], 0, 0);
                md5Hex = ToHexLower(md5.Hash);
                sha256Hex = ToHexLower(sha.Hash);
            }
        }

        public static string ToHexLower(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        /// <summary>
        /// 极速静默解锁：自动扫描并结束所有【非系统关键】占用进程。
        /// 若发现系统关键进程或权限不足无法结束，返回 NeedsInteractive=true 交由面板二次确认，绝不盲杀系统进程。
        /// </summary>
        public static QuickUnlockResult QuickUnlock(string targetPath)
        {
            var r = new QuickUnlockResult { TargetPath = targetPath };
            int scanned;
            var locks = FindLockingProcesses(targetPath, out scanned);
            r.ScannedFiles = scanned;
            r.TotalLocks = locks.Count;

            foreach (var p in locks)
            {
                if (p.IsCritical)
                {
                    r.SkippedCritical.Add(p.ProcessName + " (PID " + p.Pid + ")");
                    continue;
                }
                string err;
                if (TryKillProcess(p.Pid, out err))
                    r.KilledNames.Add(p.ProcessName);
                else
                    r.FailedNames.Add(p.ProcessName + ": " + err);
            }
            if (r.KilledNames.Count > 0) System.Threading.Thread.Sleep(220);
            r.NeedsInteractive = (r.SkippedCritical.Count > 0 || r.FailedNames.Count > 0);
            return r;
        }
    }

    internal class QuickUnlockResult
    {
        public string TargetPath;
        public int ScannedFiles;
        public int TotalLocks;
        public List<string> KilledNames = new List<string>();
        public List<string> SkippedCritical = new List<string>();
        public List<string> FailedNames = new List<string>();
        public bool NeedsInteractive;
    }
}
