using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>网页书签存储：本地文件持久化、去重、增删与导入合并。</summary>
public interface IBrowserBookmarkStore
{
    /// <summary>书签库发生变化（增删或导入）时触发。</summary>
    event EventHandler? Changed;

    /// <summary>读取书签库（文件缺失或损坏时返回空库）。</summary>
    BrowserBookmarkLibrary Load();

    /// <summary>保存书签库（临时文件 + 原子替换）。</summary>
    void Save(BrowserBookmarkLibrary library);

    /// <summary>获取全部网页书签快照。</summary>
    IReadOnlyList<BrowserBookmark> GetBookmarks();

    /// <summary>获取全部文件夹快照。</summary>
    IReadOnlyList<BrowserBookmarkFolder> GetFolders();

    /// <summary>判断指定 URL 是否已收藏（按规范化 URL 比较）。</summary>
    bool ContainsUrl(string url);

    /// <summary>添加或更新网页书签；URL 非法时返回 null。</summary>
    BrowserBookmark? AddBookmark(string title, string url, string folderId = "");

    /// <summary>按标识删除书签。</summary>
    bool RemoveBookmark(string id);

    /// <summary>按 URL 删除书签（用于地址栏星标取消收藏）。</summary>
    bool RemoveBookmarkByUrl(string url);

    /// <summary>按标识删除文件夹及其全部子文件夹与书签（用于从书签栏移除导入的目录）。</summary>
    bool RemoveFolder(string folderId);

    /// <summary>
    /// 合并导入的文件夹与书签：在程序书签库中建立来源根文件夹，保留层级并去重；
    /// 重复导入同一文件时跳过已有项，用户已删除的项不会被自动恢复。
    /// </summary>
    BrowserImportResult ImportParsed(string source, string profileName, string profileId,
        IReadOnlyList<BrowserBookmarkFolder> folders, IReadOnlyList<BrowserBookmark> bookmarks, bool usedBackup);
}
