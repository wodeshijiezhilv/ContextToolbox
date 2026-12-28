// FileFingerprint.cs
// Windows 文件/目录指纹采集（128 位 FileId + 卷序列号 + Size + MtimeUtcMs）与原子文件操作
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace ContextToolbox
{
    internal class FileFingerprintInfo
    {
        public bool Exists;
        public bool IsDir;
        public bool IsReparsePoint;
        public string VolumeSerial;
        public string FileId128;
        public long Size;
        public long MtimeUtcMs;
    }

    internal static class FileFingerprint
    {
        const uint FILE_READ_ATTRIBUTES = 0x0080;
        const uint FILE_SHARE_ALL = 0x00000001 | 0x00000002 | 0x00000004;
        const uint OPEN_EXISTING = 3;
        const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        const int FileIdInfoClass = 18;
        const uint MOVEFILE_REPLACE_EXISTING = 0x1;
        const uint MOVEFILE_COPY_ALLOWED = 0x2;
        const uint MOVEFILE_WRITE_THROUGH = 0x8;
        const long UnixEpochTicks = 621355968000000000L;

        [StructLayout(LayoutKind.Sequential)]
        struct FILE_ID_INFO
        {
            public ulong VolumeSerialNumber;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] FileId;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandleEx(
            IntPtr hFile, int FileInformationClass, out FILE_ID_INFO lpFileInformation, uint dwBufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(
            IntPtr hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

        public static long NowUnixMs()
        {
            return (DateTime.UtcNow.Ticks - UnixEpochTicks) / 10000L;
        }

        public static long ToUnixMs(DateTime utc)
        {
            return (utc.ToUniversalTime().Ticks - UnixEpochTicks) / 10000L;
        }

        public static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.Trim().Trim('"');
            if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                p = @"\\" + p.Substring(8);
            else if (p.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                p = p.Substring(4);
            try { p = Path.GetFullPath(p); } catch { }
            if (p.Length > 3 && p.EndsWith(@"\")) p = p.TrimEnd('\\');
            return p;
        }

        public static string PathKey(string path)
        {
            return NormalizePath(path).ToUpperInvariant();
        }

        public static string GetVolumeKey(string path)
        {
            try
            {
                string full = NormalizePath(path);
                if (string.IsNullOrEmpty(full)) return "";
                string root = Path.GetPathRoot(full) ?? "";
                return root.TrimEnd('\\').ToUpperInvariant();
            }
            catch { return ""; }
        }

        public static bool IsSameVolume(string pathA, string pathB)
        {
            string a = GetVolumeKey(pathA);
            string b = GetVolumeKey(pathB);
            return !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        public static string ToWin32Path(string path)
        {
            string norm = NormalizePath(path);
            if (norm.Length < 240 || norm.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                return norm;
            if (norm.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\\?\UNC\" + norm.Substring(2);
            return @"\\?\" + norm;
        }

        public static FileFingerprintInfo Capture(string path)
        {
            var info = new FileFingerprintInfo();
            string norm = NormalizePath(path);
            if (string.IsNullOrEmpty(norm)) return info;

            string winPath = ToWin32Path(norm);
            IntPtr h = CreateFileW(
                winPath,
                FILE_READ_ATTRIBUTES,
                FILE_SHARE_ALL,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (h == IntPtr.Zero || h == new IntPtr(-1))
                return info;

            try
            {
                BY_HANDLE_FILE_INFORMATION bh;
                if (!GetFileInformationByHandle(h, out bh))
                    return info;

                info.Exists = true;
                info.IsDir = (bh.dwFileAttributes & (uint)FileAttributes.Directory) != 0;
                info.IsReparsePoint = (bh.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0;
                info.Size = info.IsDir ? 0L : ((((long)bh.nFileSizeHigh) << 32) | bh.nFileSizeLow);

                long ft = (((long)bh.ftLastWriteTime.dwHighDateTime) << 32) | (uint)bh.ftLastWriteTime.dwLowDateTime;
                info.MtimeUtcMs = ToUnixMs(DateTime.FromFileTimeUtc(ft));

                FILE_ID_INFO fid;
                if (GetFileInformationByHandleEx(h, FileIdInfoClass, out fid, (uint)Marshal.SizeOf(typeof(FILE_ID_INFO))))
                {
                    info.VolumeSerial = fid.VolumeSerialNumber.ToString("x16");
                    info.FileId128 = ToHex(fid.FileId);
                }
                else
                {
                    info.VolumeSerial = bh.dwVolumeSerialNumber.ToString("x8");
                    ulong id64 = (((ulong)bh.nFileIndexHigh) << 32) | bh.nFileIndexLow;
                    info.FileId128 = id64.ToString("x16");
                }
                return info;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        public static bool Matches(
            FileFingerprintInfo cur, bool expectedIsDir,
            string expVolume, string expFileId, long? expSize, long? expMtimeMs)
        {
            if (cur == null || !cur.Exists) return false;
            if (cur.IsDir != expectedIsDir) return false;
            if (!expectedIsDir)
            {
                if (expSize.HasValue && cur.Size != expSize.Value) return false;
                if (expMtimeMs.HasValue && Math.Abs(cur.MtimeUtcMs - expMtimeMs.Value) > 10) return false;
            }
            if (!string.IsNullOrEmpty(expVolume) && !string.IsNullOrEmpty(cur.VolumeSerial)
                && !string.Equals(expVolume, cur.VolumeSerial, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrEmpty(expFileId) && !string.IsNullOrEmpty(cur.FileId128)
                && !string.Equals(expFileId, cur.FileId128, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        public static bool MoveReplace(string src, string dst, bool allowCrossVolume, out int win32Err)
        {
            uint flags = MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH;
            if (allowCrossVolume) flags |= MOVEFILE_COPY_ALLOWED;
            bool ok = MoveFileExW(ToWin32Path(src), ToWin32Path(dst), flags);
            win32Err = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        public static bool MoveNoReplace(string src, string dst, out int win32Err)
        {
            bool ok = MoveFileExW(ToWin32Path(src), ToWin32Path(dst), MOVEFILE_WRITE_THROUGH);
            win32Err = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }

        public static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(ToWin32Path(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 131072))
            {
                byte[] hash = sha.ComputeHash(fs);
                return ToHex(hash);
            }
        }

        static string ToHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }
    }
}
