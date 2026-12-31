namespace TabTaskExplorer.Kernel.Models;

/// <summary>会话位置类型常量：本地目录或网页 URL。</summary>
public static class BrowserSessionKinds
{
    /// <summary>本地目录。</summary>
    public const string Path = "path";

    /// <summary>网页地址。</summary>
    public const string Url = "url";
}

/// <summary>网页书签：只保存标题、URL 与来源，不保存 Cookie、密码或页面内容。</summary>
public sealed class BrowserBookmark
{
    /// <summary>书签唯一标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>书签显示标题。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>网页地址（仅允许 HTTP/HTTPS）。</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>所属文件夹标识；空字符串表示根级。</summary>
    public string FolderId { get; set; } = string.Empty;

    /// <summary>来源：local（程序内收藏）、edge、chrome。</summary>
    public string Source { get; set; } = "local";

    /// <summary>来源浏览器配置文件标识（导入时记录，用于去重）。</summary>
    public string SourceProfile { get; set; } = string.Empty;

    /// <summary>添加时间。</summary>
    public DateTimeOffset DateAdded { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>来源原始顺序（导入时保留排序）。</summary>
    public int Order { get; set; }
}

/// <summary>网页书签文件夹：支持多级层级。</summary>
public sealed class BrowserBookmarkFolder
{
    /// <summary>文件夹唯一标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>文件夹名称。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>父文件夹标识；空字符串表示根级。</summary>
    public string ParentId { get; set; } = string.Empty;

    /// <summary>来源：local / edge / chrome。</summary>
    public string Source { get; set; } = "local";

    /// <summary>同层级排序序号。</summary>
    public int Order { get; set; }
}

/// <summary>一次书签导入批次记录。</summary>
public sealed class BrowserImportBatch
{
    /// <summary>批次标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>来源浏览器名称（Edge / Chrome）。</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>来源配置文件目录名。</summary>
    public string Profile { get; set; } = string.Empty;

    /// <summary>导入到的根文件夹标识。</summary>
    public string FolderId { get; set; } = string.Empty;

    /// <summary>导入时间。</summary>
    public DateTimeOffset ImportedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>本次新增数量。</summary>
    public int Added { get; set; }

    /// <summary>本次跳过数量。</summary>
    public int Skipped { get; set; }
}

/// <summary>网页书签库文件结构（browser-bookmarks.json）。</summary>
public sealed class BrowserBookmarkLibrary
{
    /// <summary>结构版本号。</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>文件夹列表。</summary>
    public List<BrowserBookmarkFolder> Folders { get; set; } = new List<BrowserBookmarkFolder>();

    /// <summary>书签列表。</summary>
    public List<BrowserBookmark> Bookmarks { get; set; } = new List<BrowserBookmark>();

    /// <summary>导入批次列表。</summary>
    public List<BrowserImportBatch> ImportBatches { get; set; } = new List<BrowserImportBatch>();

    /// <summary>已导入过的书签去重键（用户删除已导入书签后再次导入时用于跳过，避免自动复活）。</summary>
    public List<string> ImportedKeys { get; set; } = new List<string>();
}

/// <summary>会话恢复使用的结构化标签位置：本地目录或网页 URL。</summary>
public sealed class BrowserSessionLocation
{
    /// <summary>位置类型：path / url。</summary>
    public string Kind { get; set; } = BrowserSessionKinds.Path;

    /// <summary>目录路径或网页地址。</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>可选的标题提示。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>该标签上次切换后的 IDE 模式状态（全部标签均按此恢复，不修改默认模式设置）。</summary>
    public bool IdeMode { get; set; } = false;

    /// <summary>标签类型（空表示按 Kind 判定为普通文件夹/网页标签；其它写 ITabView.Kind 或 media/terminal/editor/transfer）。</summary>
    public string TabType { get; set; } = string.Empty;

    /// <summary>次要状态（如比对右侧路径、媒体类型、远程连接配置编号等）。</summary>
    public string Value2 { get; set; } = string.Empty;

    /// <summary>是否为固定标签页。</summary>
    public bool IsPinned { get; set; } = false;

    /// <summary>空白网页标签标记：地址为空但处于网页模式。</summary>
    public bool IsWebTab { get; set; } = false;

    /// <summary>是否为网页位置。</summary>
    public bool IsUrl
    {
        get { return string.Equals(this.Kind, BrowserSessionKinds.Url, StringComparison.OrdinalIgnoreCase); }
    }

    /// <summary>是否为目录位置。</summary>
    public bool IsPath
    {
        get { return !this.IsUrl; }
    }
}

/// <summary>可导入书签的浏览器配置文件信息。</summary>
public sealed class BrowserProfileInfo
{
    /// <summary>浏览器名称：Edge / Chrome。</summary>
    public string Browser { get; set; } = string.Empty;

    /// <summary>配置文件目录名（Default / Profile 1 ...）。</summary>
    public string ProfileId { get; set; } = string.Empty;

    /// <summary>配置文件显示名称。</summary>
    public string ProfileName { get; set; } = string.Empty;

    /// <summary>Bookmarks 文件完整路径。</summary>
    public string BookmarksPath { get; set; } = string.Empty;

    /// <summary>Bookmarks.bak 备份文件完整路径。</summary>
    public string BackupPath { get; set; } = string.Empty;

    /// <summary>下拉列表显示文字。</summary>
    public string DisplayText
    {
        get
        {
            string name = string.IsNullOrWhiteSpace(this.ProfileName) ? this.ProfileId : this.ProfileName;
            return this.Browser + " · " + name + "（" + this.ProfileId + "）";
        }
    }
}

/// <summary>一次书签导入的结果统计。</summary>
public sealed class BrowserImportResult
{
    /// <summary>来源浏览器名称。</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>来源配置文件。</summary>
    public string ProfileName { get; set; } = string.Empty;

    /// <summary>导入到的根文件夹标识。</summary>
    public string FolderId { get; set; } = string.Empty;

    /// <summary>新增数量。</summary>
    public int Added { get; set; }

    /// <summary>跳过（重复或无效）数量。</summary>
    public int Skipped { get; set; }

    /// <summary>失败数量。</summary>
    public int Failed { get; set; }

    /// <summary>是否使用了 Bookmarks.bak 备份文件。</summary>
    public bool UsedBackup { get; set; }

    /// <summary>错误或补充说明。</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>是否成功读取并完成导入（即使新增为 0）。</summary>
    public bool Success { get; set; } = true;
}

/// <summary>WebView2 运行时检测结果。</summary>
public sealed class BrowserRuntimeInfo
{
    /// <summary>当前平台是否支持内置浏览器。</summary>
    public bool IsSupported { get; set; }

    /// <summary>运行时是否可用。</summary>
    public bool IsAvailable { get; set; }

    /// <summary>运行时版本号（可用时非空）。</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>不可用原因（面向用户的中文说明）。</summary>
    public string UnavailableReason { get; set; } = string.Empty;

    /// <summary>运行时官方下载地址。</summary>
    public string DownloadUrl { get; set; } = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
}
