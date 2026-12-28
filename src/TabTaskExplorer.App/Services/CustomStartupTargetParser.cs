using System;
using System.IO;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.App.Services;

/// <summary>从用户手动输入的启动目标解析出的可填字段。</summary>
public sealed class CustomStartupTargetInfo
{
    /// <summary>规范化后的启动目标（程序路径、快捷方式、脚本或网页地址）。</summary>
    public string Target { get; init; } = string.Empty;

    /// <summary>从命令行中拆出的启动参数。</summary>
    public string Arguments { get; init; } = string.Empty;

    /// <summary>按目标文件名或网址主机名推导的显示名称。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>按扩展名或协议推导的启动项类型标识。</summary>
    public string ItemType { get; init; } = StartupItemType.Program;

    /// <summary>推导出的工作目录（供界面说明；拉起时也会按目标所在目录设置）。</summary>
    public string WorkingDirectory { get; init; } = string.Empty;

    /// <summary>按类型推导的列表图标标识。</summary>
    public string IconKind { get; init; } = "monitor";
}

/// <summary>
/// 自定义启动项目标解析器：把用户粘贴的「启动目标」自动拆成目标、参数、名称、类型，
/// 并推导工作目录与列表图标，使填写目标后只需点「保存」即可。
/// 不做网络请求，也不写入用户已手工修改的名称与参数。
/// </summary>
public static class CustomStartupTargetParser
{
    private static readonly string[] ScriptExtensions =
        new string[] { ".bat", ".cmd", ".ps1", ".sh", ".py", ".js", ".vbs" };

    /// <summary>解析目标文本；空白或无法识别时返回 null。</summary>
    public static CustomStartupTargetInfo? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        string input = raw.Trim();
        if (IsWebAddress(input))
        {
            return ParseWeb(input.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? "https://" + input
                : input);
        }
        if (!TrySplitCommandLine(input, out string target, out string arguments)
            || string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        // Windows 互联网快捷方式 .url：读取其中的 URL= 行，直接按网页链接处理
        if (string.Equals(Path.GetExtension(target), ".url", StringComparison.OrdinalIgnoreCase)
            && TryReadInternetShortcutUrl(target, out string shortcutUrl))
        {
            return ParseWeb(shortcutUrl);
        }

        string itemType = DescribeType(target);
        return new CustomStartupTargetInfo
        {
            Target = target,
            Arguments = arguments,
            Name = DeriveName(target),
            ItemType = itemType,
            WorkingDirectory = SafeGetDirectory(target),
            IconKind = DescribeIcon(itemType),
        };
    }

    private static bool IsWebAddress(string input)
    {
        return input.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || input.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || input.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase)
            || input.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || input.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
    }

    private static CustomStartupTargetInfo ParseWeb(string url)
    {
        string host = string.Empty;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            host = uri.Host;
            if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                host = host.Substring(4);
            }
        }
        return new CustomStartupTargetInfo
        {
            Target = url,
            Arguments = string.Empty,
            Name = string.IsNullOrWhiteSpace(host) ? url : host,
            ItemType = StartupItemType.WebLink,
            WorkingDirectory = string.Empty,
            IconKind = "globe",
        };
    }

    /// <summary>
    /// 拆分「程序路径 + 参数」：优先识别带引号的可执行文件，
    /// 其次按最长真实存在的文件路径前缀切分（兼容未加引号的 C:\Program Files\...），
    /// 最后退回首个空白分词。
    /// </summary>
    private static bool TrySplitCommandLine(string input, out string target, out string arguments)
    {
        target = string.Empty;
        arguments = string.Empty;
        if (input.StartsWith("\"", StringComparison.Ordinal))
        {
            int closing = input.IndexOf('"', 1);
            if (closing > 1)
            {
                target = input.Substring(1, closing - 1).Trim();
                arguments = input.Substring(closing + 1).Trim();
                return target.Length > 0;
            }
            target = input.Trim('"').Trim();
            return target.Length > 0;
        }

        int longestExisting = -1;
        for (int index = 1; index < input.Length; index++)
        {
            if (!char.IsWhiteSpace(input[index]))
            {
                continue;
            }
            string candidate = input.Substring(0, index);
            if (File.Exists(candidate))
            {
                longestExisting = index;
            }
        }
        if (longestExisting > 0)
        {
            target = input.Substring(0, longestExisting).Trim();
            arguments = input.Substring(longestExisting).Trim();
            return true;
        }

        int firstSpace = -1;
        for (int index = 0; index < input.Length; index++)
        {
            if (char.IsWhiteSpace(input[index]))
            {
                firstSpace = index;
                break;
            }
        }
        if (firstSpace < 0)
        {
            target = input;
            return true;
        }
        target = input.Substring(0, firstSpace).Trim();
        arguments = input.Substring(firstSpace).Trim();
        return target.Length > 0;
    }

    private static string DescribeType(string target)
    {
        string extension = SafeGetExtension(target);
        if (extension == ".lnk" || extension == ".app")
        {
            return StartupItemType.Shortcut;
        }
        if (IsWebAddress(target))
        {
            return StartupItemType.WebLink;
        }
        foreach (string scriptExtension in ScriptExtensions)
        {
            if (extension == scriptExtension)
            {
                return StartupItemType.Script;
            }
        }
        return StartupItemType.Program;
    }

    private static string DescribeIcon(string itemType)
    {
        if (itemType == StartupItemType.WebLink)
        {
            return "globe";
        }
        if (itemType == StartupItemType.Script)
        {
            return "code";
        }
        if (itemType == StartupItemType.Shortcut)
        {
            return "file";
        }
        return "monitor";
    }

    private static string DeriveName(string target)
    {
        string fileName = string.Empty;
        try
        {
            fileName = Path.GetFileNameWithoutExtension(target);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = Path.GetFileName(target.TrimEnd('\\', '/'));
            }
        }
        catch
        {
            // 路径含非法字符时退回到原始文本
        }
        return string.IsNullOrWhiteSpace(fileName) ? target : fileName.Trim();
    }

    private static string SafeGetExtension(string target)
    {
        try
        {
            return Path.GetExtension(target).ToLowerInvariant();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string SafeGetDirectory(string target)
    {
        try
        {
            return Path.GetDirectoryName(target) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool TryReadInternetShortcutUrl(string path, out string url)
    {
        url = string.Empty;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            using StreamReader reader = new StreamReader(path);
            for (int line = 0; line < 64 && !reader.EndOfStream; line++)
            {
                string text = reader.ReadLine();
                if (text != null && text.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = text.Substring(4).Trim();
                    if (IsWebAddress(candidate))
                    {
                        url = candidate.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                            ? "https://" + candidate
                            : candidate;
                        return true;
                    }
                }
            }
        }
        catch
        {
            // 快捷方式文件无法读取时按普通文件处理
        }
        return false;
    }
}
