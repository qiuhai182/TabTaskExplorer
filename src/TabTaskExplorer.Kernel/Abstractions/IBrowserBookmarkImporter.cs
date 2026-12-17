using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>Edge/Chrome 书签导入器：只读本机 Bookmarks JSON，不接触密码库与 Cookie。</summary>
public interface IBrowserBookmarkImporter
{
    /// <summary>枚举可导入的 Edge/Chrome 配置文件。</summary>
    IReadOnlyList<BrowserProfileInfo> DiscoverProfiles();

    /// <summary>导入指定配置文件到书签库，并返回统计结果。</summary>
    BrowserImportResult Import(BrowserProfileInfo profile, IBrowserBookmarkStore store);
}
