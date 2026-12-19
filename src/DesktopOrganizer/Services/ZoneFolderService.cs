using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DesktopOrganizer.Services;

/// <summary>分区文件夹的创建与文件搬运。</summary>
public static class ZoneFolderService
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>把分区名下可能出现的非法字符替换掉。</summary>
    public static string SanitizeFolderName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "新分区";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var cleaned = new string(chars).Trim(' ', '.');

        if (string.IsNullOrEmpty(cleaned))
        {
            return "新分区";
        }

        if (ReservedNames.Contains(cleaned))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned;
    }

    /// <summary>确保目录存在。</summary>
    public static bool EnsureFolder(string folder)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                return false;
            }

            Directory.CreateDirectory(folder);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>在指定目录下为分区名分配一个不冲突的文件夹路径。</summary>
    public static string BuildZoneFolder(string rootFolder, string zoneName)
    {
        var baseName = SanitizeFolderName(zoneName);
        var candidate = Path.Combine(rootFolder, baseName);

        var index = 2;
        while (Directory.Exists(candidate) || File.Exists(candidate))
        {
            // 目录已存在时，如果它是空的就直接复用，避免用户看到一堆「工作 (2)」
            if (Directory.Exists(candidate) && !Directory.EnumerateFileSystemEntries(candidate).Any())
            {
                return candidate;
            }

            candidate = Path.Combine(rootFolder, $"{baseName} ({index})");
            index++;
        }

        return candidate;
    }

    /// <summary>判断两个路径是否指向同一个目录（忽略大小写与结尾分隔符差异）。</summary>
    public static bool IsSameFolder(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>判断某个路径是否就位于指定目录的第一层。</summary>
    public static bool IsDirectChildOf(string path, string folder)
    {
        try
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(path));
            return parent != null && IsSameFolder(parent, folder);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>在目标目录里生成一个不冲突的完整路径（同名时追加 " (2)"）。</summary>
    public static string GetUniqueTargetPath(string targetFolder, string sourcePath)
    {
        var isDirectory = Directory.Exists(sourcePath);
        var rawName = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(rawName))
        {
            rawName = "未命名";
        }

        var name = Path.GetFileNameWithoutExtension(rawName);
        var extension = isDirectory ? string.Empty : Path.GetExtension(rawName);

        var candidate = Path.Combine(targetFolder, name + extension);
        var index = 2;

        while (Directory.Exists(candidate) || File.Exists(candidate))
        {
            candidate = Path.Combine(targetFolder, $"{name} ({index}){extension}");
            index++;
        }

        return candidate;
    }

    /// <summary>搬运结果。</summary>
    public readonly record struct MoveResult(int Moved, int Skipped, int Failed, string FirstError)
    {
        public bool HasError => Failed > 0;
    }

    /// <summary>
    /// 移动单个文件或目录到目标路径，自动处理跨卷（不同盘符 / 网络盘）的情况。
    /// 同卷用 File.Move / Directory.Move（原子、快速）；跨卷则先递归复制再删除源，
    /// 且只有在复制全部成功之后才删源——中途失败也不会丢失源数据。
    /// </summary>
    public static void MoveFileOrDirectory(string source, string target)
    {
        if (Directory.Exists(source))
        {
            if (SameVolume(source, target))
            {
                Directory.Move(source, target);
            }
            else
            {
                CopyDirectory(source, target);
                Directory.Delete(source, recursive: true);
            }
        }
        else
        {
            if (SameVolume(source, target))
            {
                File.Move(source, target);
            }
            else
            {
                File.Copy(source, target);
                File.Delete(source);
            }
        }
    }

    /// <summary>判断两个路径是否位于同一个卷（盘符 / 网络共享根）。取不到根时保守返回 false，走更安全的复制+删除。</summary>
    private static bool SameVolume(string a, string b)
    {
        try
        {
            var rootA = Path.GetPathRoot(Path.GetFullPath(a));
            var rootB = Path.GetPathRoot(Path.GetFullPath(b));
            return string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>递归复制目录（含子目录与文件），不覆盖已存在的目标项。</summary>
    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);

        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }

    /// <summary>搬运进度（每处理完一项上报一次）。</summary>
    public readonly record struct MoveProgress(int Processed, int Total, int Moved, int Skipped, int Failed, string LastItem);

    /// <summary>
    /// 把一批路径移动进目标目录。已经在目标目录里的会被跳过（而不是报错）。
    /// 不做任何删除操作，移动失败时原文件保持不动。
    /// progress 可选：传入时每处理完一项上报一次（含「第 x/y 项」与文件名），
    /// 供界面显示逐项进度；Progress&lt;T&gt; 在创建线程捕获同步上下文，Report 会自动封送回 UI 线程。
    /// </summary>
    public static MoveResult MoveInto(
        IEnumerable<string> sources,
        string targetFolder,
        IProgress<MoveProgress>? progress = null)
    {
        if (!EnsureFolder(targetFolder))
        {
            return new MoveResult(0, 0, 0, "分区文件夹不可用");
        }

        var moved = 0;
        var skipped = 0;
        var failed = 0;
        var firstError = string.Empty;

        // 先物化源列表：既保证枚举期间磁盘变化的安全，也拿到总数用于进度显示
        var sourceList = sources as IList<string> ?? new List<string>(sources);
        var total = sourceList.Count;
        var processed = 0;

        foreach (var source in sourceList)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(source))
                {
                    // 与原实现保持一致：空白路径不计入统计，直接跳过
                    continue;
                }

                var isDirectory = Directory.Exists(source);
                var isFile = File.Exists(source);

                if (!isDirectory && !isFile)
                {
                    skipped++;
                    continue;
                }

                var sourceParent = Path.GetDirectoryName(source.TrimEnd(Path.DirectorySeparatorChar));
                if (sourceParent != null && IsSameFolder(sourceParent, targetFolder))
                {
                    // 已经在目标分区里了，什么都不用做
                    skipped++;
                    continue;
                }

                // 不允许把分区文件夹本身拖进自己
                if (isDirectory && IsSameFolder(source, targetFolder))
                {
                    skipped++;
                    continue;
                }

                var target = GetUniqueTargetPath(targetFolder, source);

                // 同卷用 Move（原子、快）；跨卷（不同盘符 / 网络盘）Directory.Move 会抛
                // "Source and destination path must have identical roots" 异常，必须退化为
                // 先递归复制、再删除源。复制全部成功后才删源，避免半途失败丢数据。
                MoveFileOrDirectory(source, target);

                moved++;
            }
            catch (Exception ex)
            {
                failed++;
                if (string.IsNullOrEmpty(firstError))
                {
                    firstError = ex.Message;
                }
            }
            finally
            {
                // continue / 异常路径都会经过这里：每处理完一项就上报一次进度
                processed++;
                progress?.Report(new MoveProgress(
                    processed, total, moved, skipped, failed,
                    string.IsNullOrWhiteSpace(source) ? string.Empty : Path.GetFileName(source)));
            }
        }

        return new MoveResult(moved, skipped, failed, firstError);
    }

    /// <summary>
    /// 把文件移到回收站。失败时返回 false，绝不直接永久删除。
    /// 优先走 IFileOperation（Vista+ 的现代 Shell 接口，回收站语义与进度体验更完整）；
    /// 非 STA 线程或 COM 不可用时退回传统 SHFileOperation 兜底。
    /// </summary>
    public static bool MoveToRecycleBin(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
            {
                return false;
            }

            if (TryMoveToRecycleBinViaFileOperation(path))
            {
                return true;
            }

            return MoveToRecycleBinLegacy(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>用 IFileOperation 把单个路径删除进回收站。任何一步失败都返回 false 交给兜底路径。</summary>
    private static bool TryMoveToRecycleBinViaFileOperation(string path)
    {
        // IFileOperation 官方要求在 STA 线程使用。删除动作来自 UI 菜单（STA），
        // 后台线程调用时退回老接口，不在非 STA 线程冒险。
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            return false;
        }

        IntPtr shellItem = IntPtr.Zero;

        try
        {
            if (Activator.CreateInstance(typeof(NativeMethods.CFileOperation))
                is not NativeMethods.IFileOperation operation)
            {
                return false;
            }

            var iidShellItem = NativeMethods.IID_IShellItem;
            if (NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, ref iidShellItem, out shellItem) != 0 ||
                shellItem == IntPtr.Zero)
            {
                return false;
            }

            // 与老接口一致的静默、免确认、可撤销（回收站）语义
            operation.SetOperationFlags(
                NativeMethods.FOF_ALLOWUNDO
                | NativeMethods.FOF_NOCONFIRMATION
                | NativeMethods.FOF_NOERRORUI
                | NativeMethods.FOF_SILENT);

            operation.DeleteItem(shellItem, IntPtr.Zero);

            if (operation.PerformOperations() != 0)
            {
                return false;
            }

            operation.GetAnyOperationsAborted(out var aborted);
            if (aborted)
            {
                // 用户在系统进度里点了取消：视为未删除，与老接口行为一致
                return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            // SHCreateItemFromParsingName 返回的接口指针带引用计数，用完必须释放
            if (shellItem != IntPtr.Zero)
            {
                try
                {
                    Marshal.Release(shellItem);
                }
                catch
                {
                    // ignore
                }
            }
        }
    }

    /// <summary>传统 SHFileOperation 回收站删除：非 STA 线程 / IFileOperation 不可用时的兜底。</summary>
    private static bool MoveToRecycleBinLegacy(string path)
    {
        try
        {
            var op = new NativeMethods.SHFILEOPSTRUCT
            {
                hwnd = IntPtr.Zero,
                wFunc = NativeMethods.FO_DELETE,

                // SHFileOperation 要求以双 null 结尾的多字符串
                pFrom = path + "\0\0",
                pTo = null!,
                fFlags = (ushort)(NativeMethods.FOF_ALLOWUNDO
                                  | NativeMethods.FOF_NOCONFIRMATION
                                  | NativeMethods.FOF_NOERRORUI
                                  | NativeMethods.FOF_SILENT),
                lpszProgressTitle = null!,
            };

            var result = NativeMethods.SHFileOperation(ref op);

            // 返回 0 表示成功；操作被用户取消时也算未删除
            return result == 0 && !op.fAnyOperationsAborted;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>打开资源管理器并选中指定文件。</summary>
    public static void RevealInExplorer(string path)
    {
        try
        {
            var args = File.Exists(path) || Directory.Exists(path)
                ? $"/select,\"{path}\""
                : $"\"{Path.GetDirectoryName(path)}\"";

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = args,
                UseShellExecute = true,
            });
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>用系统默认程序打开。</summary>
    public static bool ShellOpen(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
