using System.Text.Json;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>Chromium 书签解析结果。</summary>
public sealed class ChromiumBookmarkParseResult
{
    /// <summary>解析出的文件夹（根文件夹下的各分组及其子文件夹）。</summary>
    public List<BrowserBookmarkFolder> Folders { get; } = new List<BrowserBookmarkFolder>();

    /// <summary>解析出的网页书签。</summary>
    public List<BrowserBookmark> Bookmarks { get; } = new List<BrowserBookmark>();

    /// <summary>被跳过的无效节点数量（空 URL、非 HTTP(S) 等）。</summary>
    public int Skipped { get; set; }

    /// <summary>解析失败时的错误说明；成功为空。</summary>
    public string ErrorMessage { get; set; } = string.Empty;

    /// <summary>是否解析成功。</summary>
    public bool Success
    {
        get { return string.IsNullOrEmpty(this.ErrorMessage); }
    }
}

/// <summary>
/// Chromium 书签文件（Edge/Chrome 的 Bookmarks JSON）解析器。
/// 读取 roots.bookmark_bar / other / synced 三个根节点，保留多层文件夹结构；
/// 只接受 HTTP(S) 书签，忽略 javascript: 等危险协议与空节点。
/// </summary>
public static class ChromiumBookmarksParser
{
    private const string ChromiumEpochHeader = "书签栏";
    private const string OtherHeader = "其他书签";
    private const string SyncedHeader = "移动设备书签";

    /// <summary>解析 Chromium Bookmarks JSON 文本。</summary>
    /// <param name="json">文件内容。</param>
    /// <param name="source">来源名称（Edge / Chrome）。</param>
    /// <param name="profileName">配置文件标识（用于去重）。</param>
    /// <param name="rootFolderId">导入根文件夹标识（作为各分组文件夹的父级）。</param>
    public static ChromiumBookmarkParseResult Parse(string json, string source, string profileName, string rootFolderId)
    {
        ChromiumBookmarkParseResult result = new ChromiumBookmarkParseResult();
        if (string.IsNullOrWhiteSpace(json))
        {
            result.ErrorMessage = "书签文件内容为空";
            return result;
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (!document.RootElement.TryGetProperty("roots", out JsonElement roots)
                || roots.ValueKind != JsonValueKind.Object)
            {
                result.ErrorMessage = "书签文件缺少 roots 节点";
                return result;
            }

            int order = 0;
            ParseRoot(roots, "bookmark_bar", ChromiumEpochHeader, source, profileName, rootFolderId, result, ref order);
            ParseRoot(roots, "other", OtherHeader, source, profileName, rootFolderId, result, ref order);
            ParseRoot(roots, "synced", SyncedHeader, source, profileName, rootFolderId, result, ref order);
            if (result.Folders.Count == 0 && result.Bookmarks.Count == 0 && result.Skipped == 0)
            {
                // 没有识别到任何根节点：不视为致命错误，返回空结果
                result.ErrorMessage = string.Empty;
            }
        }
        catch (JsonException error)
        {
            result.ErrorMessage = "书签文件解析失败：" + error.Message;
        }
        catch (Exception error)
        {
            result.ErrorMessage = "读取书签文件失败：" + error.Message;
        }
        return result;
    }

    private static void ParseRoot(JsonElement roots, string propertyName, string title, string source, string profileName,
        string rootFolderId, ChromiumBookmarkParseResult result, ref int order)
    {
        if (!roots.TryGetProperty(propertyName, out JsonElement root) || root.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        string folderId = NewId();
        BrowserBookmarkFolder group = new BrowserBookmarkFolder
        {
            Id = folderId,
            Title = title,
            ParentId = rootFolderId,
            Source = source,
            Order = order++,
        };
        result.Folders.Add(group);
        if (root.TryGetProperty("children", out JsonElement children) && children.ValueKind == JsonValueKind.Array)
        {
            ParseChildren(children, folderId, source, profileName, result, ref order);
        }
    }

    private static void ParseChildren(JsonElement children, string parentId, string source, string profileName,
        ChromiumBookmarkParseResult result, ref int order)
    {
        foreach (JsonElement node in children.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                result.Skipped++;
                continue;
            }
            string type = GetString(node, "type");
            string name = GetString(node, "name");
            if (string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase))
            {
                string folderId = NewId();
                result.Folders.Add(new BrowserBookmarkFolder
                {
                    Id = folderId,
                    Title = string.IsNullOrWhiteSpace(name) ? "未命名文件夹" : name.Trim(),
                    ParentId = parentId,
                    Source = source,
                    Order = order++,
                });
                if (node.TryGetProperty("children", out JsonElement nested) && nested.ValueKind == JsonValueKind.Array)
                {
                    ParseChildren(nested, folderId, source, profileName, result, ref order);
                }
                continue;
            }
            if (!string.Equals(type, "url", StringComparison.OrdinalIgnoreCase))
            {
                result.Skipped++;
                continue;
            }
            string url = GetString(node, "url").Trim();
            if (!IsAllowedUrl(url))
            {
                result.Skipped++;
                continue;
            }
            result.Bookmarks.Add(new BrowserBookmark
            {
                Id = NewId(),
                Title = string.IsNullOrWhiteSpace(name) ? url : name.Trim(),
                Url = url,
                FolderId = parentId,
                Source = source,
                SourceProfile = profileName,
                DateAdded = ParseDateAdded(node),
                Order = order++,
            });
        }
    }

    /// <summary>判断 URL 是否属于允许导入的网页协议（仅 http/https）。</summary>
    public static bool IsAllowedUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
    }

    private static string GetString(JsonElement element, string property)
    {
        if (element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }
        return string.Empty;
    }

    private static DateTimeOffset ParseDateAdded(JsonElement node)
    {
        // Chromium date_added 为 1601-01-01 起的微秒数（字符串）
        try
        {
            if (node.TryGetProperty("date_added", out JsonElement value))
            {
                long microseconds;
                if (value.ValueKind == JsonValueKind.String)
                {
                    long.TryParse(value.GetString(), out microseconds);
                }
                else if (value.ValueKind == JsonValueKind.Number)
                {
                    value.TryGetInt64(out microseconds);
                }
                else
                {
                    microseconds = 0;
                }
                if (microseconds > 0)
                {
                    long ticks = microseconds * 10;
                    if (ticks > 0 && ticks <= DateTimeOffset.MaxValue.Ticks)
                    {
                        return new DateTimeOffset(ticks, TimeSpan.Zero);
                    }
                }
            }
        }
        catch
        {
            // 时间解析失败不阻断导入
        }
        return DateTimeOffset.UtcNow;
    }

    private static string NewId()
    {
        return Guid.NewGuid().ToString("N");
    }
}
