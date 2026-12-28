// VaultManager.cs
// 撤销树 Vault 备份仓管理：
//   - 优先按卷存放于 <VolumeRoot>\.ContextToolboxVault\（同卷改名零拷贝）
//   - 卷根不可写时平滑退回 %LOCALAPPDATA%\ContextToolbox\vault\
using System;
using System.Collections.Generic;
using System.IO;

namespace ContextToolbox
{
    internal static class VaultManager
    {
        static readonly object ProbeLock = new object();
        static readonly Dictionary<string, string> VolumeVaultRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static string CentralVaultRoot
        {
            get { return Path.Combine(AppPaths.AppDataDir, "vault"); }
        }

        public static string GetVaultRootForPath(string path)
        {
            string volKey = FileFingerprint.GetVolumeKey(path);
            if (string.IsNullOrEmpty(volKey) || volKey.StartsWith(@"\\", StringComparison.Ordinal))
                return EnsureCentralVault();

            lock (ProbeLock)
            {
                string cached;
                if (VolumeVaultRoots.TryGetValue(volKey, out cached))
                    return cached;

                string rootDir = volKey + @"\";
                if (rootDir.Length == 3 && char.IsLetter(rootDir[0]) && rootDir[1] == ':')
                {
                    string candidate = Path.Combine(rootDir, ".ContextToolboxVault");
                    if (TryEnsureHiddenVaultDir(candidate))
                    {
                        VolumeVaultRoots[volKey] = candidate;
                        return candidate;
                    }
                }

                string central = EnsureCentralVault();
                VolumeVaultRoots[volKey] = central;
                return central;
            }
        }

        static string EnsureCentralVault()
        {
            Directory.CreateDirectory(CentralVaultRoot);
            return CentralVaultRoot;
        }

        static bool TryEnsureHiddenVaultDir(string dir)
        {
            try
            {
                bool existed = Directory.Exists(dir);
                Directory.CreateDirectory(dir);
                if (!existed)
                {
                    try { File.SetAttributes(dir, FileAttributes.Hidden | FileAttributes.System | FileAttributes.Directory); }
                    catch { }
                }
                string probe = Path.Combine(dir, ".write_probe_" + Guid.NewGuid().ToString("N").Substring(0, 6));
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static string BuildVaultPath(string opUuid, long itemSeq, string role, string originalPath)
        {
            string root = GetVaultRootForPath(originalPath);
            string opDir = Path.Combine(root, opUuid);
            string name = Path.GetFileName(FileFingerprint.NormalizePath(originalPath).TrimEnd('\\'));
            if (string.IsNullOrEmpty(name)) name = "item";
            if (name.Length > 80) name = name.Substring(0, 40) + Path.GetExtension(name);
            string safeName = string.Format("{0:D5}_{1}_{2}", itemSeq, role, SanitizeFileName(name));
            return Path.Combine(opDir, safeName);
        }

        static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }

        public static void MoveToVault(string origPath, string vaultPath)
        {
            string normOrig = FileFingerprint.NormalizePath(origPath);
            string normVault = FileFingerprint.NormalizePath(vaultPath);
            string parent = Path.GetDirectoryName(normVault);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            if (File.Exists(normVault) || Directory.Exists(normVault))
                DeleteTargetSafe(normVault);

            int err;
            if (FileFingerprint.IsSameVolume(normOrig, normVault))
            {
                if (!FileFingerprint.MoveNoReplace(normOrig, normVault, out err))
                    throw new IOException(string.Format("同卷移入 Vault 失败（错误码 {0}）：{1}", err, normOrig));
                return;
            }

            // 跨卷退回：先复制到 Vault 临时文件并核对大小，再删除原文件
            if (Directory.Exists(normOrig))
            {
                CopyDirectoryRecursive(normOrig, normVault);
                Directory.Delete(normOrig, true);
            }
            else if (File.Exists(normOrig))
            {
                string tmp = normVault + ".tmp";
                File.Copy(FileFingerprint.ToWin32Path(normOrig), FileFingerprint.ToWin32Path(tmp), true);
                if (new FileInfo(tmp).Length != new FileInfo(normOrig).Length)
                {
                    try { File.Delete(tmp); } catch { }
                    throw new IOException("跨卷备份到 Vault 校验长度不一致：" + normOrig);
                }
                if (!FileFingerprint.MoveReplace(tmp, normVault, false, out err))
                    throw new IOException("Vault 落位改名失败：" + err);
                File.SetAttributes(normOrig, FileAttributes.Normal);
                File.Delete(normOrig);
            }
            else
            {
                throw new FileNotFoundException("待移入 Vault 的源目标不存在", normOrig);
            }
        }

        public static void RestoreFromVault(string vaultPath, string targetPath, bool allowOverwrite)
        {
            string normVault = FileFingerprint.NormalizePath(vaultPath);
            string normTarget = FileFingerprint.NormalizePath(targetPath);
            string parent = Path.GetDirectoryName(normTarget);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            int err;
            if (FileFingerprint.IsSameVolume(normVault, normTarget))
            {
                bool ok = allowOverwrite
                    ? FileFingerprint.MoveReplace(normVault, normTarget, false, out err)
                    : FileFingerprint.MoveNoReplace(normVault, normTarget, out err);
                if (!ok)
                    throw new IOException(string.Format("同卷从 Vault 恢复失败（错误码 {0}）：{1}", err, normTarget));
                TryCleanupEmptyParent(Path.GetDirectoryName(normVault));
                return;
            }

            if (Directory.Exists(normVault))
            {
                CopyDirectoryRecursive(normVault, normTarget);
                Directory.Delete(normVault, true);
            }
            else if (File.Exists(normVault))
            {
                string tmp = normTarget + ".restore.tmp";
                File.Copy(FileFingerprint.ToWin32Path(normVault), FileFingerprint.ToWin32Path(tmp), true);
                if (new FileInfo(tmp).Length != new FileInfo(normVault).Length)
                {
                    try { File.Delete(tmp); } catch { }
                    throw new IOException("跨卷从 Vault 恢复校验长度不一致：" + normTarget);
                }
                bool ok = allowOverwrite
                    ? FileFingerprint.MoveReplace(tmp, normTarget, false, out err)
                    : FileFingerprint.MoveNoReplace(tmp, normTarget, out err);
                if (!ok)
                {
                    try { File.Delete(tmp); } catch { }
                    throw new IOException(string.Format("恢复落位失败（错误码 {0}）：{1}", err, normTarget));
                }
                File.SetAttributes(normVault, FileAttributes.Normal);
                File.Delete(normVault);
            }
            else
            {
                throw new FileNotFoundException("Vault 备份本体缺失", normVault);
            }
            TryCleanupEmptyParent(Path.GetDirectoryName(normVault));
        }

        public static void DeleteVaultFile(string vaultPath)
        {
            string norm = FileFingerprint.NormalizePath(vaultPath);
            DeleteTargetSafe(norm);
            TryCleanupEmptyParent(Path.GetDirectoryName(norm));
        }

        public static void DeleteTargetSafe(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
                else if (Directory.Exists(path))
                {
                    ClearReadOnly(path);
                    Directory.Delete(path, true);
                }
            }
            catch { }
        }

        public static bool IsDirectoryEmpty(string dir)
        {
            if (!Directory.Exists(dir)) return false;
            foreach (string _ in Directory.EnumerateFileSystemEntries(dir)) return false;
            return true;
        }

        static void ClearReadOnly(string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                foreach (string d in Directory.GetDirectories(dir))
                    ClearReadOnly(d);
            }
            catch { }
        }

        static void CopyDirectoryRecursive(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            foreach (string f in Directory.GetFiles(srcDir))
            {
                string dest = Path.Combine(dstDir, Path.GetFileName(f));
                File.Copy(f, dest, true);
            }
            foreach (string d in Directory.GetDirectories(srcDir))
            {
                string dest = Path.Combine(dstDir, Path.GetFileName(d));
                CopyDirectoryRecursive(d, dest);
            }
        }

        static void TryCleanupEmptyParent(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && IsDirectoryEmpty(dir))
                    Directory.Delete(dir, false);
            }
            catch { }
        }
    }
}
