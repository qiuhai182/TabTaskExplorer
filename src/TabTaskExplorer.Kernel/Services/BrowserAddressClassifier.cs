using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>地址栏输入的分类结果。</summary>
public enum BrowserAddressKind
{
    /// <summary>本地文件系统路径（交给文件标签）。</summary>
    FilePath = 0,

    /// <summary>HTTP/HTTPS 网页地址。</summary>
    Url = 1,

    /// <summary>搜索关键字（拼接到搜索引擎地址）。</summary>
    Search = 2,

    /// <summary>可执行的系统命令（cmd、powershell、notepad、xxx.exe 等，交由系统外壳启动）。</summary>
    Command = 3,
}

/// <summary>地址栏输入分类结果。</summary>
public sealed class BrowserAddressResult
{
    /// <summary>分类类型。</summary>
    public BrowserAddressKind Kind { get; init; }

    /// <summary>规范化后的目标：目录路径、完整 URL 或搜索 URL。</summary>
    public string Target { get; init; } = string.Empty;

    /// <summary>是否因危险协议（javascript: / data: / vbscript:）被降级为搜索。</summary>
    public bool RejectedDangerousScheme { get; init; }
}

/// <summary>
/// 地址栏输入分类器：统一判断输入是命令、本地路径、网页地址还是搜索词。
/// 规则顺序：显式 http(s) → 危险协议（file: 转本地路径，其余降级搜索）→ 命令
/// → 本地路径（盘符 / UNC / 根相对 / 已存在）→ 主机地址 → 搜索。
/// 危险协议（javascript: / data: / vbscript:）不会被当作网页打开。
/// </summary>
public static class BrowserAddressClassifier
{
    /// <summary>默认搜索引擎模板（Bing），{query} 会被替换为 URL 编码后的关键字。</summary>
    public const string DefaultSearchEngineUrl = "https://www.bing.com/search?q={query}";

    /// <summary>不带扩展名也可直接启动的系统终端、系统工具与常用管理命令（小写比较）。</summary>
    private static readonly HashSet<string> KnownCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "wt", "wsl", "bash",
        "explorer", "notepad", "calc", "control",
        "regedit", "taskmgr", "msinfo32", "mstsc", "dxdiag", "snippingtool", "charmap", "osk",
        "cleanmgr", "msconfig", "perfmon", "resmon",
        "services.msc", "eventvwr", "eventvwr.msc", "compmgmt.msc", "devmgmt.msc", "diskmgmt.msc",
        "lusrmgr.msc", "gpedit.msc", "secpol.msc", "appwiz.cpl", "sysdm.cpl", "ncpa.cpl", "firewall.cpl",
    };

    /// <summary>
    /// 可执行扩展名：首词元以这些扩展名结尾即视为命令。
    /// 不包含 .com / .py 等同时是顶级域名的后缀，避免把 example.com 之类的网址误判为命令。
    /// </summary>
    private static readonly string[] CommandExtensions =
    {
        ".exe", ".cmd", ".bat", ".ps1", ".msc", ".vbs", ".vbe", ".wsf", ".lnk",
    };

    private static readonly Regex DrivePathPattern = new Regex(@"^[A-Za-z]:[\\/]", RegexOptions.Compiled);

    private static readonly Regex HostPattern = new Regex(
        @"^(?:localhost|(?:[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,}|(?:\d{1,3}\.){3}\d{1,3})(?::\d{1,5})?(?:[/?#].*)?$",
        RegexOptions.Compiled);

    private static readonly Regex DangerousSchemePattern = new Regex(
        @"^(?:javascript|data|vbscript|blob|about|chrome|edge|file):",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>判断输入是否为本地路径并返回规范化目标。</summary>
    /// <param name="input">原始输入。</param>
    /// <param name="searchEngineUrl">搜索引擎模板，可包含 {query} 占位符。</param>
    /// <param name="pathExists">可选的存在性判断（便于测试注入）。</param>
    public static BrowserAddressResult Classify(string? input, string searchEngineUrl = DefaultSearchEngineUrl,
        Func<string, bool>? pathExists = null)
    {
        string text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return new BrowserAddressResult { Kind = BrowserAddressKind.Search, Target = string.Empty };
        }

        // 1. 显式 http(s)：直接作为网页地址
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(text, UriKind.Absolute, out Uri? explicitUri)
                && (explicitUri.Scheme == Uri.UriSchemeHttp || explicitUri.Scheme == Uri.UriSchemeHttps))
            {
                return new BrowserAddressResult { Kind = BrowserAddressKind.Url, Target = text };
            }
            return BuildSearch(text, searchEngineUrl);
        }

        // 2. 危险协议不当作网页打开（避免 javascript: 等被注入网页会话）
        if (DangerousSchemePattern.IsMatch(text))
        {
            if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                return ClassifyFileUri(text);
            }
            return new BrowserAddressResult
            {
                Kind = BrowserAddressKind.Search,
                Target = BuildSearchUrl(text, searchEngineUrl),
                RejectedDangerousScheme = true,
            };
        }

        // 3. 命令输入（cmd / powershell / notepad / xxx.exe 等）：交由系统外壳启动终端或工具
        if (IsCommandInput(text))
        {
            return new BrowserAddressResult { Kind = BrowserAddressKind.Command, Target = text };
        }

        // 4. 盘符路径、UNC、根相对路径
        if (DrivePathPattern.IsMatch(text) || text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return new BrowserAddressResult { Kind = BrowserAddressKind.FilePath, Target = NormalizePath(text) };
        }

        if ((text.StartsWith("\\", StringComparison.Ordinal) || text.StartsWith("/", StringComparison.Ordinal))
            && !text.StartsWith("//", StringComparison.Ordinal))
        {
            return new BrowserAddressResult { Kind = BrowserAddressKind.FilePath, Target = NormalizePath(text) };
        }

        // 5. 已存在的本地路径（相对路径或已存在文件/目录）
        if (text.IndexOfAny(new[] { '\\', '/' }) >= 0 && !LooksLikeHostWithPath(text))
        {
            bool exists = pathExists != null ? pathExists(text) : SafeExists(text);
            if (exists || !HostPattern.IsMatch(text))
            {
                return new BrowserAddressResult { Kind = BrowserAddressKind.FilePath, Target = NormalizePath(text) };
            }
        }
        if (pathExists != null && pathExists(text) && !HostPattern.IsMatch(text))
        {
            return new BrowserAddressResult { Kind = BrowserAddressKind.FilePath, Target = NormalizePath(text) };
        }

        // 6. 主机地址（localhost、域名、IP、带端口）
        if (text.IndexOf(' ') < 0 && text.IndexOf('\t') < 0 && HostPattern.IsMatch(text))
        {
            string scheme = IsLocalHost(text) ? "http://" : "https://";
            return new BrowserAddressResult { Kind = BrowserAddressKind.Url, Target = scheme + text };
        }

        // 7. 其余文本：搜索
        return BuildSearch(text, searchEngineUrl);
    }

    /// <summary>
    /// 判断输入是否为可直接启动的命令：首词元（不含路径分隔符、盘符）命中系统命令清单，
    /// 或带可执行扩展名（如 script.cmd、tool.exe）；允许在首词元之后携带参数。
    /// </summary>
    public static bool IsCommandInput(string? input)
    {
        string firstToken = ExtractFirstToken((input ?? string.Empty).Trim());
        if (firstToken.Length == 0)
        {
            return false;
        }
        // 含目录分隔符或盘符的输入属于路径，交给本地路径规则处理
        if (firstToken.IndexOf('\\') >= 0 || firstToken.IndexOf('/') >= 0 || firstToken.IndexOf(':') >= 0)
        {
            return false;
        }
        if (KnownCommands.Contains(firstToken))
        {
            return true;
        }
        for (int i = 0; i < CommandExtensions.Length; i++)
        {
            string extension = CommandExtensions[i];
            if (firstToken.Length > extension.Length
                && firstToken.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string ExtractFirstToken(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }
        if (text[0] == '"')
        {
            int closing = text.IndexOf('"', 1);
            return closing > 1 ? text.Substring(1, closing - 1) : text.Trim('"');
        }
        int space = text.IndexOfAny(new[] { ' ', '\t' });
        return space < 0 ? text : text.Substring(0, space);
    }

    /// <summary>规范化本地路径：去除首尾空白与包裹引号，统一反斜杠。</summary>
    public static string NormalizePath(string path)
    {
        string text = (path ?? string.Empty).Trim().Trim('"');
        if (text.Length == 0)
        {
            return string.Empty;
        }
        if (text.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return text.Replace('/', '\\');
        }
        if (text.Length >= 2 && text[1] == ':' && (text[0] == '/' || text[0] == '\\'))
        {
            return text.Replace('/', '\\');
        }
        if (text.StartsWith("/", StringComparison.Ordinal) || text.StartsWith("\\", StringComparison.Ordinal))
        {
            return text.Replace('/', '\\');
        }
        return text;
    }

    private static BrowserAddressResult ClassifyFileUri(string text)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
        {
            string local = Uri.UnescapeDataString(uri.LocalPath);
            if (!string.IsNullOrEmpty(uri.Host) && !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                local = "\\\\" + uri.Host + local.Replace('/', '\\');
            }
            return new BrowserAddressResult { Kind = BrowserAddressKind.FilePath, Target = NormalizePath(local) };
        }
        return new BrowserAddressResult { Kind = BrowserAddressKind.Search, Target = text };
    }

    private static BrowserAddressResult BuildSearch(string text, string searchEngineUrl)
    {
        return new BrowserAddressResult
        {
            Kind = BrowserAddressKind.Search,
            Target = BuildSearchUrl(text, searchEngineUrl),
        };
    }

    /// <summary>按搜索引擎模板拼接搜索地址；模板缺少 {query} 时自动追加查询参数。</summary>
    public static string BuildSearchUrl(string query, string searchEngineUrl)
    {
        string template = string.IsNullOrWhiteSpace(searchEngineUrl) ? DefaultSearchEngineUrl : searchEngineUrl.Trim();
        string encoded = Uri.EscapeDataString(query ?? string.Empty);
        if (template.Contains("{query}", StringComparison.Ordinal))
        {
            return template.Replace("{query}", encoded, StringComparison.Ordinal);
        }
        return template + (template.Contains('?') ? "&q=" : "?q=") + encoded;
    }

    private static bool IsLocalHost(string text)
    {
        string lower = text.ToLowerInvariant();
        return lower.StartsWith("localhost", StringComparison.Ordinal)
            || lower.StartsWith("127.0.0.1", StringComparison.Ordinal)
            || lower.StartsWith("[::1]", StringComparison.Ordinal);
    }

    private static bool LooksLikeHostWithPath(string text)
    {
        int slash = text.IndexOf('/');
        if (slash <= 0)
        {
            return false;
        }
        string hostPart = text.Substring(0, slash);
        return hostPart.IndexOf('\\') < 0 && HostPattern.IsMatch(hostPart);
    }

    private static bool SafeExists(string path)
    {
        try
        {
            return System.IO.Directory.Exists(path) || System.IO.File.Exists(path);
        }
        catch
        {
            return false;
        }
    }
}
