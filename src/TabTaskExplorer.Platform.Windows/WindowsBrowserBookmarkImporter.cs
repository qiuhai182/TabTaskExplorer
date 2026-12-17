using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>
/// Windows Edge/Chrome 书签导入器：只读 Bookmarks / Bookmarks.bak JSON，
/// 以 FileShare.ReadWrite | FileShare.Delete 打开，不写回源文件，不读取密码库与 Cookie。
/// </summary>
public sealed class WindowsBrowserBookmarkImporter : IBrowserBookmarkImporter
{
    private readonly WindowsBrowserPlatformService platformService;

    public WindowsBrowserBookmarkImporter(WindowsBrowserPlatformService platformService)
    {
        this.platformService = platformService;
    }

    /// <inheritdoc />
    public IReadOnlyList<BrowserProfileInfo> DiscoverProfiles()
    {
        return this.platformService.DiscoverProfiles();
    }

    /// <inheritdoc />
    public BrowserImportResult Import(BrowserProfileInfo profile, IBrowserBookmarkStore store)
    {
        BrowserImportResult result = new BrowserImportResult
        {
            Source = profile?.Browser ?? string.Empty,
            ProfileName = profile?.ProfileName ?? string.Empty,
            Success = false,
        };
        if (profile == null || store == null)
        {
            result.Message = "未选择浏览器配置文件";
            return result;
        }

        string? json = null;
        bool usedBackup = false;
        string lastError = string.Empty;
        if (!string.IsNullOrEmpty(profile.BookmarksPath) && File.Exists(profile.BookmarksPath))
        {
            if (TryReadShared(profile.BookmarksPath, out json, out lastError))
            {
                ChromiumBookmarkParseResult probe = ChromiumBookmarksParser.Parse(json!, profile.Browser, profile.ProfileId, string.Empty);
                if (!probe.Success)
                {
                    lastError = probe.ErrorMessage;
                    json = null;
                }
            }
        }
        if (json == null && !string.IsNullOrEmpty(profile.BackupPath) && File.Exists(profile.BackupPath))
        {
            if (TryReadShared(profile.BackupPath, out json, out lastError))
            {
                usedBackup = true;
            }
        }
        if (json == null)
        {
            result.Message = string.IsNullOrEmpty(lastError) ? "未找到书签文件" : lastError;
            result.Failed = 1;
            return result;
        }

        ChromiumBookmarkParseResult parsed = ChromiumBookmarksParser.Parse(json, profile.Browser, profile.ProfileId, string.Empty);
        if (!parsed.Success)
        {
            // 主文件损坏时尝试备份文件
            if (!usedBackup && !string.IsNullOrEmpty(profile.BackupPath) && File.Exists(profile.BackupPath)
                && TryReadShared(profile.BackupPath, out string? backupJson, out _))
            {
                ChromiumBookmarkParseResult backupParsed = ChromiumBookmarksParser.Parse(backupJson!, profile.Browser, profile.ProfileId, string.Empty);
                if (backupParsed.Success)
                {
                    parsed = backupParsed;
                    usedBackup = true;
                }
            }
            if (!parsed.Success)
            {
                result.Message = parsed.ErrorMessage;
                result.Failed = 1;
                return result;
            }
        }

        BrowserImportResult merged = store.ImportParsed(profile.Browser, profile.ProfileId, profile.ProfileId,
            parsed.Folders, parsed.Bookmarks, usedBackup);
        merged.Skipped += parsed.Skipped;
        merged.Source = profile.Browser;
        merged.ProfileName = profile.ProfileName;
        if (usedBackup)
        {
            merged.Message = "主书签文件不可用，已使用 Bookmarks.bak 备份导入";
        }
        return merged;
    }

    /// <summary>以共享只读方式读取文本；浏览器运行中也能读取。</summary>
    private static bool TryReadShared(string path, out string? content, out string error)
    {
        content = null;
        error = string.Empty;
        try
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new StreamReader(stream, System.Text.Encoding.UTF8, true);
            content = reader.ReadToEnd();
            return true;
        }
        catch (Exception exception)
        {
            error = "读取书签文件失败：" + exception.Message;
            return false;
        }
    }
}
