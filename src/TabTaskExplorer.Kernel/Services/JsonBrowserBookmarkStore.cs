using System.Text.Json;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 网页书签 JSON 存储：写入 %AppData%\TabTaskExplorer\browser-bookmarks.json。
/// 保存采用临时文件 + 原子替换；导入按来源、配置文件和规范化 URL 去重。
/// </summary>
public sealed class JsonBrowserBookmarkStore : IBrowserBookmarkStore
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object syncRoot = new object();
    private readonly string filePath;

    /// <summary>使用默认路径（%AppData%\TabTaskExplorer\browser-bookmarks.json）构造。</summary>
    public JsonBrowserBookmarkStore()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "TabTaskExplorer", "browser-bookmarks.json"))
    {
    }

    /// <summary>使用指定文件路径构造（测试可注入临时目录）。</summary>
    public JsonBrowserBookmarkStore(string filePath)
    {
        this.filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>书签库文件完整路径。</summary>
    public string FilePath
    {
        get { return this.filePath; }
    }

    /// <inheritdoc />
    public BrowserBookmarkLibrary Load()
    {
        lock (this.syncRoot)
        {
            return this.LoadCore();
        }
    }

    /// <inheritdoc />
    public void Save(BrowserBookmarkLibrary library)
    {
        if (library == null)
        {
            return;
        }
        lock (this.syncRoot)
        {
            this.SaveCore(library);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<BrowserBookmark> GetBookmarks()
    {
        lock (this.syncRoot)
        {
            return this.LoadCore().Bookmarks.ToList();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<BrowserBookmarkFolder> GetFolders()
    {
        lock (this.syncRoot)
        {
            return this.LoadCore().Folders.ToList();
        }
    }

    /// <inheritdoc />
    public bool ContainsUrl(string url)
    {
        string normalized = NormalizeUrl(url);
        if (normalized.Length == 0)
        {
            return false;
        }
        lock (this.syncRoot)
        {
            return this.LoadCore().Bookmarks.Any(item => NormalizeUrl(item.Url) == normalized);
        }
    }

    /// <inheritdoc />
    public BrowserBookmark? AddBookmark(string title, string url, string folderId = "")
    {
        string trimmed = (url ?? string.Empty).Trim();
        if (!ChromiumBookmarksParser.IsAllowedUrl(trimmed))
        {
            return null;
        }
        string normalized = NormalizeUrl(trimmed);
        lock (this.syncRoot)
        {
            BrowserBookmarkLibrary library = this.LoadCore();
            BrowserBookmark? existing = library.Bookmarks.FirstOrDefault(item => NormalizeUrl(item.Url) == normalized);
            if (existing != null)
            {
                if (!string.IsNullOrWhiteSpace(title) && !string.Equals(existing.Title, title, StringComparison.Ordinal))
                {
                    existing.Title = title.Trim();
                    this.SaveCore(library);
                    this.RaiseChanged();
                }
                return existing;
            }
            BrowserBookmark bookmark = new BrowserBookmark
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = string.IsNullOrWhiteSpace(title) ? trimmed : title.Trim(),
                Url = trimmed,
                FolderId = folderId ?? string.Empty,
                Source = "local",
                DateAdded = DateTimeOffset.UtcNow,
            };
            library.Bookmarks.Add(bookmark);
            this.SaveCore(library);
            this.RaiseChanged();
            return bookmark;
        }
    }

    /// <inheritdoc />
    public bool RemoveBookmark(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }
        lock (this.syncRoot)
        {
            BrowserBookmarkLibrary library = this.LoadCore();
            int removed = library.Bookmarks.RemoveAll(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (removed == 0)
            {
                return false;
            }
            this.SaveCore(library);
            this.RaiseChanged();
            return true;
        }
    }

    /// <inheritdoc />
    public bool RemoveBookmarkByUrl(string url)
    {
        string normalized = NormalizeUrl(url);
        if (normalized.Length == 0)
        {
            return false;
        }
        lock (this.syncRoot)
        {
            BrowserBookmarkLibrary library = this.LoadCore();
            int removed = library.Bookmarks.RemoveAll(item => NormalizeUrl(item.Url) == normalized);
            if (removed == 0)
            {
                return false;
            }
            this.SaveCore(library);
            this.RaiseChanged();
            return true;
        }
    }

    /// <inheritdoc />
    public bool RemoveFolder(string folderId)
    {
        if (string.IsNullOrEmpty(folderId))
        {
            return false;
        }
        lock (this.syncRoot)
        {
            BrowserBookmarkLibrary library = this.LoadCore();
            if (!library.Folders.Any(item => string.Equals(item.Id, folderId, StringComparison.Ordinal)))
            {
                return false;
            }
            HashSet<string> removedIds = new HashSet<string>(StringComparer.Ordinal) { folderId };
            bool expanded = true;
            while (expanded)
            {
                expanded = false;
                foreach (BrowserBookmarkFolder folder in library.Folders)
                {
                    if (!string.IsNullOrEmpty(folder.ParentId) && removedIds.Contains(folder.ParentId) && removedIds.Add(folder.Id))
                    {
                        expanded = true;
                    }
                }
            }
            library.Folders.RemoveAll(item => removedIds.Contains(item.Id));
            library.Bookmarks.RemoveAll(item => removedIds.Contains(item.FolderId));
            library.ImportBatches.RemoveAll(item => removedIds.Contains(item.FolderId));
            // ImportedKeys 保留去重历史：已删除的导入书签再次导入时不会自动恢复
            this.SaveCore(library);
            this.RaiseChanged();
            return true;
        }
    }

    /// <inheritdoc />
    public BrowserImportResult ImportParsed(string source, string profileName, string profileId,
        IReadOnlyList<BrowserBookmarkFolder> folders, IReadOnlyList<BrowserBookmark> bookmarks, bool usedBackup)
    {
        string browserName = string.IsNullOrWhiteSpace(source) ? "浏览器" : source.Trim();
        string profile = string.IsNullOrWhiteSpace(profileName) ? "Default" : profileName.Trim();
        BrowserImportResult result = new BrowserImportResult
        {
            Source = browserName,
            ProfileName = profile,
            UsedBackup = usedBackup,
            Success = true,
        };
        lock (this.syncRoot)
        {
            BrowserBookmarkLibrary library = this.LoadCore();
            string rootTitle = browserName + " 导入（" + DateTime.Now.ToString("yyyy-MM-dd") + "）";
            BrowserImportBatch? batch = library.ImportBatches.FirstOrDefault(item =>
                string.Equals(item.Source, browserName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Profile, profile, StringComparison.OrdinalIgnoreCase)
                && item.ImportedAt.LocalDateTime.Date == DateTime.Now.Date);
            BrowserBookmarkFolder? root = batch == null
                ? null
                : library.Folders.FirstOrDefault(item => string.Equals(item.Id, batch.FolderId, StringComparison.Ordinal));
            if (root == null)
            {
                root = library.Folders.FirstOrDefault(item =>
                    string.IsNullOrEmpty(item.ParentId)
                    && string.Equals(item.Title, rootTitle, StringComparison.Ordinal)
                    && string.Equals(item.Source, browserName, StringComparison.OrdinalIgnoreCase));
            }
            if (root == null)
            {
                root = new BrowserBookmarkFolder
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Title = rootTitle,
                    ParentId = string.Empty,
                    Source = browserName,
                    Order = library.Folders.Count == 0 ? 0 : library.Folders.Max(item => item.Order) + 1,
                };
                library.Folders.Add(root);
            }
            if (batch == null)
            {
                batch = new BrowserImportBatch
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Source = browserName,
                    Profile = profile,
                    FolderId = root.Id,
                    ImportedAt = DateTimeOffset.UtcNow,
                };
                library.ImportBatches.Add(batch);
            }
            result.FolderId = root.Id;

            // 建立旧文件夹标识到库内标识的映射；顶层分组（ParentId 为空）挂到导入根文件夹下
            Dictionary<string, string> folderMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (BrowserBookmarkFolder sourceFolder in folders)
            {
                string mappedParent = string.IsNullOrEmpty(sourceFolder.ParentId)
                    ? root.Id
                    : (folderMap.TryGetValue(sourceFolder.ParentId, out string? mapped) ? mapped : root.Id);
                BrowserBookmarkFolder? existing = library.Folders.FirstOrDefault(item =>
                    string.Equals(item.ParentId, mappedParent, StringComparison.Ordinal)
                    && string.Equals(item.Title, sourceFolder.Title, StringComparison.Ordinal)
                    && string.Equals(item.Source, browserName, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    existing = new BrowserBookmarkFolder
                    {
                        Id = string.IsNullOrEmpty(sourceFolder.Id) ? Guid.NewGuid().ToString("N") : sourceFolder.Id,
                        Title = sourceFolder.Title,
                        ParentId = mappedParent,
                        Source = browserName,
                        Order = sourceFolder.Order,
                    };
                    // 防止与库内已有标识冲突
                    if (library.Folders.Any(item => string.Equals(item.Id, existing.Id, StringComparison.Ordinal)))
                    {
                        existing.Id = Guid.NewGuid().ToString("N");
                    }
                    library.Folders.Add(existing);
                }
                folderMap[sourceFolder.Id] = existing.Id;
            }

            // 去重键同时来自历史导入记录与当前书签：已删除的导入书签再次导入时不会自动恢复
            HashSet<string> existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string importedKey in library.ImportedKeys)
            {
                if (!string.IsNullOrEmpty(importedKey))
                {
                    existingKeys.Add(importedKey);
                }
            }
            foreach (BrowserBookmark item in library.Bookmarks)
            {
                existingKeys.Add(BuildDedupeKey(item.Source, item.SourceProfile, NormalizeUrl(item.Url), item.FolderId));
            }

            foreach (BrowserBookmark sourceBookmark in bookmarks)
            {
                string trimmedUrl = (sourceBookmark.Url ?? string.Empty).Trim();
                if (!ChromiumBookmarksParser.IsAllowedUrl(trimmedUrl))
                {
                    result.Skipped++;
                    continue;
                }
                string folderId = folderMap.TryGetValue(sourceBookmark.FolderId ?? string.Empty, out string? mappedFolder)
                    ? mappedFolder
                    : root.Id;
                string key = BuildDedupeKey(browserName, profile, NormalizeUrl(trimmedUrl), folderId);
                if (!existingKeys.Add(key))
                {
                    result.Skipped++;
                    continue;
                }
                library.Bookmarks.Add(new BrowserBookmark
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Title = string.IsNullOrWhiteSpace(sourceBookmark.Title) ? trimmedUrl : sourceBookmark.Title.Trim(),
                    Url = trimmedUrl,
                    FolderId = folderId,
                    Source = browserName,
                    SourceProfile = profile,
                    DateAdded = sourceBookmark.DateAdded == default ? DateTimeOffset.UtcNow : sourceBookmark.DateAdded,
                    Order = sourceBookmark.Order,
                });
                library.ImportedKeys.Add(key);
                result.Added++;
            }

            batch.Added += result.Added;
            batch.Skipped += result.Skipped;
            this.SaveCore(library);
            this.RaiseChanged();
        }
        return result;
    }

    /// <summary>规范化 URL：小写 scheme 与主机名，去除首尾空白；无法解析时返回去空白的小写文本。</summary>
    public static string NormalizeUrl(string? url)
    {
        string trimmed = (url ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            string builder = uri.Scheme.ToLowerInvariant() + "://" + uri.Host.ToLowerInvariant()
                + (uri.IsDefaultPort ? string.Empty : ":" + uri.Port)
                + uri.PathAndQuery
                + uri.Fragment;
            return builder;
        }
        return trimmed.ToLowerInvariant();
    }

    private static string BuildDedupeKey(string source, string profile, string normalizedUrl, string folderId)
    {
        return (source ?? string.Empty) + "|" + (profile ?? string.Empty) + "|" + normalizedUrl + "|" + (folderId ?? string.Empty);
    }

    private BrowserBookmarkLibrary LoadCore()
    {
        try
        {
            if (File.Exists(this.filePath))
            {
                string json = File.ReadAllText(this.filePath);
                BrowserBookmarkLibrary? library = JsonSerializer.Deserialize<BrowserBookmarkLibrary>(json, JsonOptions);
                if (library != null)
                {
                    library.Folders ??= new List<BrowserBookmarkFolder>();
                    library.Bookmarks ??= new List<BrowserBookmark>();
                    library.ImportBatches ??= new List<BrowserImportBatch>();
                    library.ImportedKeys ??= new List<string>();
                    return library;
                }
            }
        }
        catch
        {
            // 文件损坏时返回空库，不阻断程序启动
        }
        return new BrowserBookmarkLibrary();
    }

    private void SaveCore(BrowserBookmarkLibrary library)
    {
        string? temporaryPath = null;
        try
        {
            string? directory = Path.GetDirectoryName(this.filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            string json = JsonSerializer.Serialize(library, JsonOptions);
            temporaryPath = this.filePath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, this.filePath, true);
            temporaryPath = null;
        }
        catch
        {
            // 磁盘不可写等异常不阻断界面操作
        }
        finally
        {
            if (temporaryPath != null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                    // 临时文件清理失败不影响主流程
                }
            }
        }
    }

    private void RaiseChanged()
    {
        EventHandler? handler = this.Changed;
        if (handler != null)
        {
            handler(this, EventArgs.Empty);
        }
    }
}
