using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 清理路径安全策略：白名单根内、拒绝 <c>..</c>、拒绝根自身、拒绝重解析点，
/// 并保护文档/桌面/下载、系统关键目录和带源码标记的项目目录。
/// 所有清理与恢复动作在执行前都会再次经过本策略。
/// </summary>
public sealed class CleanupPathPolicy
{
    private static readonly string[] SourceMarkerNames =
    {
        ".git", ".hg", ".svn", "Cargo.toml", "go.mod", "package.json", "pyproject.toml",
    };

    private static readonly string[] SourceProjectPatterns =
    {
        "*.sln", "*.slnx", "*.csproj", "*.fsproj", "*.vbproj",
    };

    private static readonly string[] ForbiddenPathSegments =
    {
        "Windows.old", "Program Files", "Program Files (x86)", "$Recycle.Bin",
        "System Volume Information",
    };

    private readonly List<string> protectedRoots = new List<string>();
    private readonly StringComparison pathComparison;

    /// <summary>创建策略。额外保护根可用于测试或调用方明确增加的目录。</summary>
    /// <param name="additionalProtectedRoots">额外禁止清理/恢复覆盖的目录。</param>
    /// <param name="isWindows">测试可指定路径比较习惯；默认按当前操作系统。</param>
    public CleanupPathPolicy(IEnumerable<string>? additionalProtectedRoots = null, bool? isWindows = null)
    {
        this.IsWindows = isWindows ?? OperatingSystem.IsWindows();
        this.pathComparison = this.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        this.AddDefaultProtectedRoots();
        if (additionalProtectedRoots != null)
        {
            foreach (string root in additionalProtectedRoots)
            {
                this.AddProtectedRoot(root);
            }
        }
    }

    /// <summary>是否按 Windows 路径规则比较。</summary>
    public bool IsWindows { get; }

    /// <summary>受保护目录的规范化副本，仅用于诊断和测试。</summary>
    public IReadOnlyList<string> ProtectedRoots => this.protectedRoots;

    /// <summary>把任意路径转为完整路径，并拒绝空路径、设备命名空间和 <c>..</c> 段。</summary>
    public bool TryNormalizePath(string? path, out string fullPath, out string reason)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "路径为空";
            return false;
        }

        string raw = path.Trim();
        if (raw.StartsWith(@"\\?\", StringComparison.Ordinal)
            || raw.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            reason = "拒绝设备命名空间路径";
            return false;
        }

        string[] rawSegments = raw.Replace('\\', '/').Split('/');
        if (rawSegments.Any(segment => segment == ".."))
        {
            reason = "路径包含 ..，已拒绝";
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(raw);
            if (string.IsNullOrEmpty(fullPath) || !Path.IsPathRooted(fullPath))
            {
                reason = "路径不是完整本地路径";
                fullPath = string.Empty;
                return false;
            }

            if (this.IsWindows && fullPath.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase))
            {
                reason = "拒绝 UNC/网络路径";
                fullPath = string.Empty;
                return false;
            }

            fullPath = Path.TrimEndingDirectorySeparator(fullPath);
            reason = string.Empty;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = "路径格式无效：" + error.Message;
            fullPath = string.Empty;
            return false;
        }
    }

    /// <summary>验证一个白名单根本身：必须存在、是普通目录、非盘根、非重解析点且不在保护区。</summary>
    public bool TryValidateRoot(string? rootPath, out string normalizedRoot, out string reason)
    {
        if (!this.TryNormalizePath(rootPath, out normalizedRoot, out reason))
        {
            return false;
        }

        string? pathRoot = Path.GetPathRoot(normalizedRoot);
        if (string.IsNullOrEmpty(pathRoot)
            || string.Equals(normalizedRoot, Path.TrimEndingDirectorySeparator(pathRoot), this.pathComparison))
        {
            reason = "拒绝把驱动器根目录作为清理根";
            return false;
        }

        if (this.IsProtectedPath(normalizedRoot))
        {
            reason = "根目录位于文档、桌面、下载或系统关键位置";
            return false;
        }

        try
        {
            if (!Directory.Exists(normalizedRoot))
            {
                reason = "根目录不存在";
                return false;
            }

            FileAttributes attributes = File.GetAttributes(normalizedRoot);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                reason = "根目录是 junction/symlink/重解析点，已拒绝";
                return false;
            }

            // 实际开始枚举一次，尽早发现无权限目录；不会枚举或修改文件内容。
            using IEnumerator<string> enumerator = Directory.EnumerateFileSystemEntries(normalizedRoot).GetEnumerator();
            enumerator.MoveNext();
            reason = string.Empty;
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            reason = "根目录无访问权限";
            return false;
        }
        catch (Exception error) when (error is IOException or DirectoryNotFoundException or FileNotFoundException)
        {
            reason = "根目录无法访问：" + error.Message;
            return false;
        }
    }

    /// <summary>判断 candidate 是否严格位于 root 内；allowRoot 为 false 时拒绝根本身。</summary>
    public bool IsWithinRoot(string root, string candidate, bool allowRoot = false)
    {
        if (!this.TryNormalizePath(root, out string? rootFull, out _)
            || !this.TryNormalizePath(candidate, out string? candidateFull, out _))
        {
            return false;
        }

        return this.IsWithinNormalizedRoot(rootFull, candidateFull, allowRoot);
    }

    private bool IsWithinNormalizedRoot(string rootFull, string candidateFull, bool allowRoot)
    {
        if (string.Equals(rootFull, candidateFull, this.pathComparison))
        {
            return allowRoot;
        }

        try
        {
            string relative = Path.GetRelativePath(rootFull, candidateFull);
            if (relative == "." || Path.IsPathRooted(relative))
            {
                return false;
            }

            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            {
                return false;
            }

            return !string.IsNullOrEmpty(relative);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>仅检查已知受保护位置与危险目录段，不访问磁盘。</summary>
    public bool IsProtectedPath(string fullPath)
    {
        if (!this.TryNormalizePath(fullPath, out string? normalized, out _))
        {
            return true;
        }

        foreach (string protectedRoot in this.protectedRoots)
        {
            if (this.IsWithinNormalizedRoot(protectedRoot, normalized, true))
            {
                return true;
            }
        }

        string[] segments = normalized.Replace('\\', '/').Split('/');
        foreach (string segment in segments)
        {
            if (ForbiddenPathSegments.Any(name => string.Equals(segment, name, this.pathComparison)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>检查文件及其从白名单根开始的所有父目录，任何一级为重解析点都拒绝。</summary>
    public bool ValidateExistingFile(string ruleRoot, string? candidatePath, out string fullPath, out string reason)
    {
        fullPath = string.Empty;
        if (!this.TryValidateRoot(ruleRoot, out string? rootFull, out reason))
        {
            return false;
        }

        return this.ValidateExistingFileAfterRootCheck(rootFull, candidatePath, true, out fullPath, out reason);
    }

    /// <summary>
    /// 在白名单根已由调用方验证后检查单个文件，避免扫描时对每个文件重复枚举根目录。
    /// </summary>
    /// <param name="normalizedRoot">已验证的规范化根。</param>
    /// <param name="candidatePath">候选文件。</param>
    /// <param name="checkSourceProject">是否重新检查祖先源码标记；扫描器已按目录检查时可传 false。</param>
    public bool ValidateExistingFileAfterRootCheck(string normalizedRoot, string? candidatePath,
        bool checkSourceProject, out string fullPath, out string reason)
    {
        fullPath = string.Empty;
        if (!this.TryNormalizePath(normalizedRoot, out string? rootFull, out reason)
            || !this.TryNormalizePath(candidatePath, out fullPath, out reason))
        {
            return false;
        }

        if (!this.IsWithinNormalizedRoot(rootFull, fullPath, false))
        {
            reason = "文件不在白名单根内，或试图清理根目录自身";
            fullPath = string.Empty;
            return false;
        }

        if (this.IsProtectedPath(fullPath))
        {
            reason = "文件位于受保护的文档、桌面、下载或系统关键位置";
            return false;
        }

        if (checkSourceProject && this.IsInSourceProject(fullPath))
        {
            reason = "文件位于源码项目目录，已排除";
            return false;
        }

        try
        {
            FileAttributes attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                reason = "文件是 symlink/重解析点，已拒绝";
                return false;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                reason = "目标是目录；本期限量只处理普通文件";
                return false;
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            reason = "文件不存在";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            reason = "文件无访问权限或不存在";
            return false;
        }
        catch (IOException error)
        {
            reason = "文件属性无法读取：" + error.Message;
            return false;
        }

        if (!this.EnsureNoReparseInRelativePath(rootFull, fullPath, true, out reason))
        {
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// 校验恢复目标：必须仍在原规则根内、不在保护区、不存在同名冲突，且现有父目录无重解析点。
    /// 缺失的父目录可随后由 <see cref="CreateSafeParentDirectories"/> 创建。
    /// </summary>
    public bool ValidateRestoreDestination(string ruleRoot, string? originalPath, out string fullPath, out string reason)
    {
        fullPath = string.Empty;
        if (!this.TryValidateRoot(ruleRoot, out string? rootFull, out reason))
        {
            return false;
        }

        if (!this.TryNormalizePath(originalPath, out fullPath, out reason))
        {
            return false;
        }

        if (!this.IsWithinNormalizedRoot(rootFull, fullPath, false))
        {
            reason = "原路径已不在原白名单根内，拒绝恢复";
            fullPath = string.Empty;
            return false;
        }

        if (this.IsProtectedPath(fullPath) || this.IsInSourceProject(fullPath))
        {
            reason = "原路径现在位于受保护或源码项目位置，拒绝恢复";
            return false;
        }

        if (this.PathExistsWithoutFollowing(fullPath, out bool exists, out reason))
        {
            if (exists)
            {
                reason = "原位置已存在同名文件或目录，冲突不覆盖";
                return false;
            }
        }
        else
        {
            return false;
        }

        if (!this.EnsureNoReparseInRelativePath(rootFull, fullPath, false, out reason))
        {
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>在白名单根内逐级创建缺失父目录；每一步都拒绝重解析点。</summary>
    public bool CreateSafeParentDirectories(string ruleRoot, string fullPath, out string parentDirectory, out string reason)
    {
        parentDirectory = string.Empty;
        if (!this.TryValidateRoot(ruleRoot, out string? rootFull, out reason)
            || !this.IsWithinRoot(rootFull, fullPath, false))
        {
            reason = "恢复路径越界或白名单根无效";
            return false;
        }

        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent))
        {
            reason = "无法确定恢复父目录";
            return false;
        }

        string relative = Path.GetRelativePath(rootFull, parent);
        if (relative == "." || relative == ".." || Path.IsPathRooted(relative))
        {
            reason = "恢复父目录无效";
            return false;
        }

        string current = rootFull;
        string[] parts = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            current = Path.Combine(current, part);
            if (this.PathExistsWithoutFollowing(current, out bool exists, out reason))
            {
                if (exists)
                {
                    try
                    {
                        FileAttributes attributes = File.GetAttributes(current);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            reason = "恢复父目录包含重解析点，已拒绝";
                            return false;
                        }

                        if ((attributes & FileAttributes.Directory) == 0)
                        {
                            reason = "恢复父路径中存在同名普通文件";
                            return false;
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        reason = "恢复父目录无法访问：" + error.Message;
                        return false;
                    }
                }
                else
                {
                    try
                    {
                        Directory.CreateDirectory(current);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                    {
                        reason = "创建恢复父目录失败：" + error.Message;
                        return false;
                    }
                }
            }
            else
            {
                return false;
            }
        }

        parentDirectory = current;
        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// 检查文件父目录链是否位于源码项目中。从文件父目录一直检查到盘根，
    /// 因此即使白名单根只是源码项目的子目录，也不会越过源码保护。
    /// </summary>
    public bool IsInSourceProject(string fullPath)
    {
        try
        {
            string? directory = Path.GetDirectoryName(fullPath);
            string? root = Path.GetPathRoot(fullPath);
            while (!string.IsNullOrEmpty(directory))
            {
                if (this.DirectoryLooksLikeSourceRoot(directory))
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(root)
                    && string.Equals(directory, Path.TrimEndingDirectorySeparator(root), this.pathComparison))
                {
                    break;
                }

                DirectoryInfo? parent = Directory.GetParent(directory);
                if (parent == null)
                {
                    break;
                }

                directory = parent.FullName;
            }
        }
        catch
        {
            // 无法判断祖先时按“可能是源码项目”处理，宁可跳过也不删除。
            return true;
        }

        return false;
    }

    /// <summary>判断目录本身是否有强源码项目标记；无法枚举时按受保护处理。</summary>
    public bool DirectoryLooksLikeSourceRoot(string directory)
    {
        try
        {
            foreach (string marker in SourceMarkerNames)
            {
                if (File.Exists(Path.Combine(directory, marker))
                    || Directory.Exists(Path.Combine(directory, marker)))
                {
                    return true;
                }
            }

            foreach (string pattern in SourceProjectPatterns)
            {
                if (Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly).Any())
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>不跟随符号链接地判断路径是否存在；损坏链接也会被视为“已存在”，以防覆盖。</summary>
    public bool PathExistsWithoutFollowing(string path, out bool exists, out string reason)
    {
        exists = false;
        try
        {
            File.GetAttributes(path);
            exists = true;
            reason = string.Empty;
            return true;
        }
        catch (FileNotFoundException)
        {
            reason = string.Empty;
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            reason = string.Empty;
            return true;
        }
        catch (UnauthorizedAccessException error)
        {
            reason = "路径无访问权限：" + error.Message;
            return false;
        }
        catch (IOException error)
        {
            reason = "路径状态无法安全确认：" + error.Message;
            return false;
        }
    }

    private bool EnsureNoReparseInRelativePath(string rootFull, string fullPath, bool includeFile, out string reason)
    {
        try
        {
            string relative = Path.GetRelativePath(rootFull, fullPath);
            string current = rootFull;
            string[] parts = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);
            int limit = includeFile ? parts.Length : parts.Length - 1;
            for (int index = 0; index < limit; index++)
            {
                current = Path.Combine(current, parts[index]);
                FileAttributes attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    reason = "路径包含 junction/symlink/重解析点：" + current;
                    return false;
                }
            }

            reason = string.Empty;
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            reason = "路径中的目录或文件不存在";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            reason = "路径中的目录无访问权限";
            return false;
        }
        catch (IOException error)
        {
            reason = "路径边界无法确认：" + error.Message;
            return false;
        }
    }

    private void AddDefaultProtectedRoots()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        this.AddSpecialFolder(Environment.SpecialFolder.MyDocuments, userProfile);
        this.AddSpecialFolder(Environment.SpecialFolder.Desktop, userProfile);
        this.AddSpecialFolder(Environment.SpecialFolder.Windows, userProfile);
        this.AddSpecialFolder(Environment.SpecialFolder.ProgramFiles, userProfile);
        this.AddSpecialFolder(Environment.SpecialFolder.ProgramFilesX86, userProfile);

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            foreach (string folder in new[]
                     {
                         "Downloads", "Documents", "Desktop", "文档", "桌面", "下载",
                         Path.Combine("OneDrive", "Downloads"),
                         Path.Combine("OneDrive", "Documents"),
                         Path.Combine("OneDrive", "Desktop"),
                     })
            {
                this.AddProtectedRoot(Path.Combine(userProfile, folder));
            }
        }

        string? windowsDirectory = Environment.GetEnvironmentVariable("WINDIR");
        if (!string.IsNullOrWhiteSpace(windowsDirectory))
        {
            this.AddProtectedRoot(windowsDirectory);
            string? systemDrive = Path.GetPathRoot(Path.GetFullPath(windowsDirectory));
            if (!string.IsNullOrWhiteSpace(systemDrive))
            {
                this.AddProtectedRoot(Path.Combine(systemDrive, "Windows.old"));
                this.AddProtectedRoot(Path.Combine(systemDrive, "Program Files"));
                this.AddProtectedRoot(Path.Combine(systemDrive, "Program Files (x86)"));
            }
        }
    }

    private void AddSpecialFolder(Environment.SpecialFolder folder, string userProfile)
    {
        try
        {
            string path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path)
                && !string.Equals(path, userProfile, this.pathComparison))
            {
                this.AddProtectedRoot(path);
            }
        }
        catch
        {
            // 某个特殊目录在当前平台不可用时忽略，其余保护仍然生效。
        }
    }

    private void AddProtectedRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)
            || !this.TryNormalizePath(root, out string? normalized, out _)
            || string.IsNullOrEmpty(normalized))
        {
            return;
        }

        if (!this.protectedRoots.Any(existing =>
                string.Equals(existing, normalized, this.pathComparison)))
        {
            this.protectedRoots.Add(normalized);
        }
    }
}
