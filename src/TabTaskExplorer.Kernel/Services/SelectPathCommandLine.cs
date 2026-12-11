using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>命令行唤起动作：普通打开目录，或打开父目录并选中目标。</summary>
public enum SelectPathLaunchKind
{
    /// <summary>没有提供路径，仅激活既有窗口。</summary>
    Focus = 0,

    /// <summary>普通文件夹参数，保持原有直接打开行为。</summary>
    Open = 1,

    /// <summary>资源管理器“在文件夹中显示”语义：打开父目录并选中目标。</summary>
    Reveal = 2,

    /// <summary>命令行存在但格式不完整或包含无法识别的选择参数。</summary>
    Invalid = 3,
}

/// <summary>一条解析后的唤起请求。</summary>
public sealed class SelectPathLaunchRequest
{
    /// <summary>请求动作。</summary>
    public SelectPathLaunchKind Kind { get; init; }

    /// <summary>未经文件系统改写的目标路径；聚焦或无效请求为空字符串。</summary>
    public string TargetPath { get; init; } = string.Empty;

    /// <summary>给用户和日志使用的明确错误；成功请求为空字符串。</summary>
    public string Error { get; init; } = string.Empty;
}

/// <summary>命令行解析结果：可能包含多个普通路径，但选择命令最多只有一个目标。</summary>
public sealed class SelectPathParseResult
{
    private readonly List<SelectPathLaunchRequest> requests = new List<SelectPathLaunchRequest>();

    /// <summary>解析出的请求；空参数时包含一个 FOCUS 请求。</summary>
    public IReadOnlyList<SelectPathLaunchRequest> Requests
    {
        get { return this.requests; }
    }

    /// <summary>是否存在格式错误。文件系统是否存在由应用层另行校验。</summary>
    public bool HasError { get; init; }

    /// <summary>第一条明确的参数错误；没有错误时为空字符串。</summary>
    public string Error { get; init; } = string.Empty;

    /// <summary>创建空结果，供解析器逐步填充。</summary>
    public SelectPathParseResult()
    {
    }

    /// <summary>从已有请求集合创建结果，供结构化管道消息还原。</summary>
    public SelectPathParseResult(IEnumerable<SelectPathLaunchRequest> requests, bool hasError = false, string error = "")
    {
        this.requests.AddRange(requests ?? Array.Empty<SelectPathLaunchRequest>());
        this.HasError = hasError;
        this.Error = error ?? string.Empty;
    }

    /// <summary>添加一条请求。</summary>
    public void Add(SelectPathLaunchRequest request)
    {
        if (request != null)
        {
            this.requests.Add(request);
        }
    }
}

/// <summary>本地路径校验与父目录拆解结果。</summary>
public sealed class SelectPathResolution
{
    /// <summary>路径是否有效且存在。</summary>
    public bool Success { get; init; }

    /// <summary>本次需要打开的目录。</summary>
    public string DirectoryPath { get; init; } = string.Empty;

    /// <summary>目录加载后需要选中的完整目标；不需要选中时为空字符串。</summary>
    public string SelectedPath { get; init; } = string.Empty;

    /// <summary>失败原因或根目录无法继续拆解等说明；成功时可能是提示信息。</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 解析“在文件夹中定位”命令行，兼容 <c>/select,path</c>、<c>/select path</c>、
/// <c>/select=path</c>、<c>/select:path</c>、<c>/select, "path"</c>、
/// <c>--select path</c> 以及 Windows 资源管理器常见的 <c>/select,"path"</c> 形式。
/// 参数数组由 .NET 按进程命令行规则拆分，因此含空格且已正确引用的路径是一个独立参数；
/// 同时兼容外部程序未给路径加引号时，将 /select 后续参数合并为一个路径。
/// 普通目录参数继续按 OPEN 处理，本类不访问文件系统；存在性由 <see cref="Resolve"/> 校验。
/// </summary>
public static class SelectPathCommandLine
{
    private const string SelectError = "请提供要定位的文件或文件夹路径，例如 /select,\"C:\\目录\\目标文件.txt\"。";

    private static readonly string[] SelectNames = new string[] { "/select", "--select", "-select" };

    private static readonly string[] ExplorerSwitches = new string[]
    {
        "/e", "/n", "/open", "/explore", "/root", "/separate", "/new", "/norestore", "/legacy", "/embedded",
    };

    /// <summary>解析完整启动参数。资源管理器常见外壳开关会被忽略或提取其中的目录，不会当成普通路径。</summary>
    public static SelectPathParseResult Parse(IEnumerable<string>? args)
    {
        string[] rawArgs = args == null ? Array.Empty<string>() : ToArray(args);
        SelectPathParseResult result = new SelectPathParseResult();
        if (rawArgs.Length == 0)
        {
            result.Add(new SelectPathLaunchRequest { Kind = SelectPathLaunchKind.Focus });
            return result;
        }

        bool hasError = false;
        string firstError = string.Empty;
        int index = 0;
        while (index < rawArgs.Length)
        {
            string arg = rawArgs[index]?.Trim() ?? string.Empty;
            if (arg.Length == 0)
            {
                index++;
                continue;
            }

            if (TryParseSelectToken(arg, out string? attachedPath, out bool isSelectOption))
            {
                List<string> pathParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(attachedPath))
                {
                    pathParts.Add(attachedPath!);
                }

                index++;
                if (pathParts.Count == 0)
                {
                    // 已加引号的完整路径只占一个参数；未加引号且被拆成多段的路径合并到下一个开关前。
                    while (index < rawArgs.Length && !IsKnownOption(rawArgs[index]))
                    {
                        string nextArgument = rawArgs[index];
                        string part = nextArgument?.Trim() ?? string.Empty;
                        bool quoted = IsQuoted(nextArgument);
                        if (part.Length > 0)
                        {
                            pathParts.Add(part);
                        }

                        index++;
                        if (quoted)
                        {
                            break;
                        }
                    }
                }

                string target = CleanPath(string.Join(" ", pathParts));
                if (target.Length == 0)
                {
                    hasError = true;
                    if (firstError.Length == 0)
                    {
                        firstError = SelectError;
                    }

                    result.Add(new SelectPathLaunchRequest
                    {
                        Kind = SelectPathLaunchKind.Invalid,
                        Error = SelectError,
                    });
                    continue;
                }

                result.Add(new SelectPathLaunchRequest
                {
                    Kind = SelectPathLaunchKind.Reveal,
                    TargetPath = target,
                });
                continue;
            }

            if (IsIgnoredExplorerSwitch(arg, out string? embeddedPath))
            {
                if (!string.IsNullOrWhiteSpace(embeddedPath))
                {
                    result.Add(new SelectPathLaunchRequest
                    {
                        Kind = SelectPathLaunchKind.Open,
                        TargetPath = CleanPath(embeddedPath),
                    });
                }

                index++;
                continue;
            }

            if (IsUnsupportedOption(arg))
            {
                string error = "无法识别的启动参数：" + arg + "。普通文件夹请直接作为参数传入；定位目标请使用 /select,路径。";
                hasError = true;
                if (firstError.Length == 0)
                {
                    firstError = error;
                }

                result.Add(new SelectPathLaunchRequest
                {
                    Kind = SelectPathLaunchKind.Invalid,
                    TargetPath = arg,
                    Error = error,
                });
                index++;
                continue;
            }

            // 普通文件关联/文件夹参数保持原有“每个参数打开一次”的行为。
            result.Add(new SelectPathLaunchRequest
            {
                Kind = SelectPathLaunchKind.Open,
                TargetPath = CleanPath(arg),
            });
            index++;
        }

        if (result.Requests.Count == 0 && !hasError)
        {
            result.Add(new SelectPathLaunchRequest { Kind = SelectPathLaunchKind.Focus });
        }

        SelectPathParseResult filteredResult = new SelectPathParseResult
        {
            HasError = hasError,
            Error = firstError
        };
        foreach (SelectPathLaunchRequest request in result.Requests)
        {
            filteredResult.Add(request);
        }
        return filteredResult;
    }

    /// <summary>解析单个 <c>/select</c> 参数，供协议或其他入口复用。</summary>
    public static bool TryParseSelectArgument(string? argument, out string targetPath)
    {
        targetPath = string.Empty;
        if (!TryParseSelectToken(argument?.Trim() ?? string.Empty, out string? attachedPath, out bool isSelectOption)
            || !isSelectOption)
        {
            return false;
        }

        targetPath = CleanPath(attachedPath ?? string.Empty);
        return targetPath.Length > 0;
    }

    /// <summary>去掉命令行包装引号；路径内部的引号不做猜测性删除。</summary>
    public static string CleanPath(string? path)
    {
        string text = path?.Trim() ?? string.Empty;
        while (text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"')
        {
            text = text.Substring(1, text.Length - 2).Trim();
        }

        return text;
    }

    /// <summary>
    /// 校验本地目标并计算打开目录。普通文件夹在 <paramref name="revealTarget"/> 为 false 时仍直接打开；
    /// revealTarget 为 true 时文件和文件夹都打开父目录并选中自身。普通文件始终打开父目录并选中。
    /// </summary>
    public static SelectPathResolution Resolve(string? path, bool revealTarget)
    {
        string raw = CleanPath(path);
        if (raw.Length == 0)
        {
            return Failure("目标路径为空，请提供要打开或定位的文件、文件夹路径。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(raw);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Failure("目标路径格式无效：" + raw + "。原因：" + ex.Message);
        }

        bool isDirectory = Directory.Exists(fullPath);
        bool isFile = !isDirectory && File.Exists(fullPath);
        if (!isDirectory && !isFile)
        {
            return Failure("目标路径不存在或当前无权访问：" + fullPath + "。请检查路径后重试。");
        }

        if (isFile)
        {
            string? parent = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                return Failure("目标文件所在目录不存在或当前无权访问：" + fullPath);
            }

            return new SelectPathResolution
            {
                Success = true,
                DirectoryPath = parent,
                SelectedPath = fullPath,
                Message = "已打开文件所在目录并选中目标文件：" + fullPath,
            };
        }

        if (revealTarget)
        {
            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent) && !string.Equals(parent, fullPath, StringComparison.Ordinal)
                && Directory.Exists(parent))
            {
                return new SelectPathResolution
                {
                    Success = true,
                    DirectoryPath = parent,
                    SelectedPath = fullPath,
                    Message = "已打开目标文件夹的父目录并选中该文件夹：" + fullPath,
                };
            }

            return new SelectPathResolution
            {
                Success = true,
                DirectoryPath = fullPath,
                Message = "目标是驱动器、目录根或父目录不可访问，无法继续向上定位；已直接打开：" + fullPath,
            };
        }

        return new SelectPathResolution
        {
            Success = true,
            DirectoryPath = fullPath,
            Message = "已打开文件夹：" + fullPath,
        };
    }

    /// <summary>
    /// 生成单实例管道消息：无参数保持 FOCUS；单个普通路径保持旧 OPEN 换行协议；
    /// 单个定位请求使用 SELECT；多路径、外壳开关或参数错误使用 LAUNCH。
    /// </summary>
    public static string BuildSingleInstanceMessage(string[] args)
    {
        SelectPathParseResult parsed = Parse(args);
        if (parsed.Requests.Count == 1 && !parsed.HasError
            && parsed.Requests[0].Kind == SelectPathLaunchKind.Focus)
        {
            return "FOCUS";
        }

        if (!parsed.HasError && parsed.Requests.Count == 1
            && parsed.Requests[0].Kind == SelectPathLaunchKind.Reveal)
        {
            return BuildSelectMessage(parsed.Requests[0].TargetPath);
        }

        if (!parsed.HasError && parsed.Requests.Count > 0
            && parsed.Requests.All(request => request.Kind == SelectPathLaunchKind.Open)
            && parsed.Requests.Count == CountNonEmptyArgs(args))
        {
            StringBuilder builder = new StringBuilder("OPEN");
            foreach (SelectPathLaunchRequest request in parsed.Requests)
            {
                builder.Append('\n');
                builder.Append(request.TargetPath);
            }

            return builder.ToString();
        }

        return BuildLaunchMessage(parsed);
    }

    private static int CountNonEmptyArgs(string[] args)
    {
        int count = 0;
        foreach (string arg in args)
        {
            if (!string.IsNullOrWhiteSpace(arg))
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>生成不依赖换行或路径分隔符转义的 SELECT 消息：SELECT: + UTF-8 JSON 的 Base64。</summary>
    public static string BuildSelectMessage(string targetPath)
    {
        return BuildProtocolMessage("SELECT", new ProtocolPayload { Path = targetPath ?? string.Empty });
    }

    /// <summary>生成批量启动命令：LAUNCH: + UTF-8 JSON 的 Base64，用于混合普通路径、定位与参数错误。</summary>
    public static string BuildLaunchMessage(SelectPathParseResult result)
    {
        return BuildProtocolMessage("LAUNCH", new ProtocolPayload
        {
            Error = result.Error,
            Requests = new List<SelectPathLaunchRequest>(result.Requests),
        });
    }

    /// <summary>解析 SELECT 协议消息；旧 FOCUS / OPEN 消息由调用方继续按原格式处理。</summary>
    public static bool TryParseSelectMessage(string message, out string targetPath, out string error)
    {
        targetPath = string.Empty;
        error = string.Empty;
        if (!TryParseProtocolMessage(message, "SELECT", out ProtocolPayload? payload, out error))
        {
            return false;
        }

        targetPath = CleanPath(payload?.Path);
        if (targetPath.Length == 0)
        {
            error = "SELECT 消息缺少目标路径";
            return false;
        }

        return true;
    }

    /// <summary>解析 LAUNCH 批量启动消息。</summary>
    public static bool TryParseLaunchMessage(string message, out IReadOnlyList<SelectPathLaunchRequest> requests,
        out string error)
    {
        requests = Array.Empty<SelectPathLaunchRequest>();
        error = string.Empty;
        if (!TryParseProtocolMessage(message, "LAUNCH", out ProtocolPayload? payload, out error))
        {
            return false;
        }

        error = payload?.Error ?? string.Empty;
        requests = payload?.Requests ?? new List<SelectPathLaunchRequest>();
        return true;
    }

    private static SelectPathResolution Failure(string message)
    {
        return new SelectPathResolution
        {
            Success = false,
            Message = message,
        };
    }

    private static string[] ToArray(IEnumerable<string> args)
    {
        return args is string[] array ? array : new List<string>(args).ToArray();
    }

    private static bool TryParseSelectToken(string arg, out string? attachedPath, out bool isSelectOption)
    {
        attachedPath = null;
        isSelectOption = false;
        if (arg.Length == 0)
        {
            return false;
        }

        string lower = arg.ToLowerInvariant();
        foreach (string name in SelectNames)
        {
            if (lower == name)
            {
                isSelectOption = true;
                return true;
            }

            if (lower.StartsWith(name + ",", StringComparison.Ordinal)
                || lower.StartsWith(name + "=", StringComparison.Ordinal)
                || lower.StartsWith(name + ":", StringComparison.Ordinal))
            {
                isSelectOption = true;
                attachedPath = arg.Substring(name.Length + 1).Trim();
                return true;
            }
        }

        // 兼容 "/e,/select,C:\path"、"/root,/select,C:\path" 等资源管理器组合开关。
        foreach (string switchName in ExplorerSwitches)
        {
            if (lower.StartsWith(switchName + ",", StringComparison.Ordinal))
            {
                string remainder = arg.Substring(switchName.Length + 1).Trim();
                if (TryParseSelectToken(remainder, out attachedPath, out _))
                {
                    isSelectOption = true;
                    return true;
                }
            }
        }

        // 兼容 "/select C:\path" 被少数启动器拼成单参数的情况。
        foreach (string name in SelectNames)
        {
            if (lower.StartsWith(name + " ", StringComparison.Ordinal))
            {
                int separator = arg.IndexOf(' ');
                isSelectOption = true;
                attachedPath = separator >= 0 ? arg.Substring(separator + 1).Trim() : null;
                return true;
            }
        }

        return false;
    }

    private static bool IsKnownOption(string? argument)
    {
        string text = argument?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return false;
        }

        if (TryParseSelectToken(text, out _, out _))
        {
            return true;
        }

        if (IsIgnoredExplorerSwitch(text, out _))
        {
            return true;
        }

        return IsUnsupportedOption(text);
    }

    private static bool IsIgnoredExplorerSwitch(string arg, out string? embeddedPath)
    {
        embeddedPath = null;
        foreach (string name in ExplorerSwitches)
        {
            if (arg.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (arg.StartsWith(name + ",", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            {
                string remainder = arg.Substring(name.Length + 1).Trim();
                if (LooksLikeFileSystemPath(remainder))
                {
                    embeddedPath = remainder;
                }

                return true;
            }
        }

        // /idlist 后面是 shell PIDL，不是可用文件路径；忽略它而不是误报为路径不存在。
        if (arg.StartsWith("/idlist", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool LooksLikeFileSystemPath(string text)
    {
        if (text.Length >= 3 && char.IsLetter(text[0]) && text[1] == ':')
        {
            return true;
        }

        if (text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        // Windows 上以单个 '/' 开头的通常是 /e、/root 等外壳开关；
        // Unix 的 '/home/user' 则是普通绝对路径，必须保留。
        return !OperatingSystem.IsWindows() && text.StartsWith("/", StringComparison.Ordinal);
    }

    private static bool IsUnsupportedOption(string arg)
    {
        if (arg.StartsWith("/", StringComparison.Ordinal)
            && !arg.StartsWith(@"\\", StringComparison.Ordinal)
            && !LooksLikeFileSystemPath(arg))
        {
            return true;
        }

        return arg.StartsWith("--", StringComparison.Ordinal)
            || (arg.StartsWith("-", StringComparison.Ordinal) && !IsProbablePathWithLeadingDash(arg));
    }

    private static bool IsProbablePathWithLeadingDash(string text)
    {
        if (text.Length <= 1)
        {
            return false;
        }

        // 命令行选项通常是 -v、--verbose；带目录分隔符、扩展名或盘符特征的更可能是文件名。
        return text.Contains(Path.DirectorySeparatorChar)
            || text.Contains(Path.AltDirectorySeparatorChar)
            || text.EndsWith('\\') || text.EndsWith('/')
            || text.Contains('.')
            || (text.Length >= 3 && char.IsLetter(text[1]) && text[2] == ':');
    }

    private static bool IsQuoted(string? argument)
    {
        string text = argument?.Trim() ?? string.Empty;
        return text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"';
    }

    private static string BuildProtocolMessage(string command, ProtocolPayload payload)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(payload);
        return command + ":" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static bool TryParseProtocolMessage(string message, string expectedCommand,
        out ProtocolPayload? payload, out string error)
    {
        payload = null;
        error = string.Empty;
        string prefix = expectedCommand + ":";
        if (string.IsNullOrWhiteSpace(message) || !message.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            string base64 = message.Substring(prefix.Length).Trim();
            string json = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            payload = System.Text.Json.JsonSerializer.Deserialize<ProtocolPayload>(json);
            if (payload == null)
            {
                error = expectedCommand + " 消息内容为空";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or DecoderFallbackException)
        {
            error = expectedCommand + " 消息不是有效的 Base64 JSON：" + ex.Message;
            return false;
        }
    }

    private sealed class ProtocolPayload
    {
        public string Path { get; set; } = string.Empty;

        public string Error { get; set; } = string.Empty;

        public List<SelectPathLaunchRequest> Requests { get; set; } = new List<SelectPathLaunchRequest>();
    }
}
