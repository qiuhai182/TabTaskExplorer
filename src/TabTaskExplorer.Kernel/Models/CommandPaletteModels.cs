using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.Kernel.Models;

/// <summary>普通运行回调的执行结果；失败原因直接显示在面板并保留输入。</summary>
public sealed class CommandRunResult
{
    private CommandRunResult(bool success, string? errorMessage)
    {
        this.Success = success;
        this.ErrorMessage = errorMessage;
    }

    /// <summary>是否已由主线成功交给系统 Shell 或对应页面。</summary>
    public bool Success { get; }

    /// <summary>失败的真实中文原因；成功时为 null。</summary>
    public string? ErrorMessage { get; }

    /// <summary>创建成功结果。</summary>
    public static CommandRunResult Ok()
    {
        return new CommandRunResult(true, null);
    }

    /// <summary>创建失败结果。</summary>
    public static CommandRunResult Fail(string errorMessage)
    {
        return new CommandRunResult(false,
            string.IsNullOrWhiteSpace(errorMessage) ? "主线程未提供具体失败原因" : errorMessage);
    }

    /// <summary>把旧式布尔回调转换为结果；false 时只显示通用原因。</summary>
    public static CommandRunResult FromBoolean(bool success)
    {
        return success ? Ok() : Fail("启动失败；请检查程序路径、文件关联和权限");
    }

    /// <summary>复用现有进程控制服务的结构化结果，保留权限不足和实例变化等真实原因。</summary>
    public static CommandRunResult FromProcessOperationResult(ProcessOperationResult result)
    {
        if (result == null)
        {
            return Fail("进程控制服务未返回结果");
        }

        return result.Success ? Ok() : Fail(result.Message);
    }
}

/// <summary>命令候选的大类。</summary>
public enum CommandPaletteItemKind
{
    /// <summary>普通程序、文件、文件夹或网址。</summary>
    Run = 0,

    /// <summary>安全算术表达式。</summary>
    Expression = 1,

    /// <summary>本项目页面或动作。</summary>
    Action = 2,

    /// <summary>本地文件系统补全项。</summary>
    Path = 3,

    /// <summary>待用户确认的结束进程候选。</summary>
    Process = 4,

    /// <summary>最近运行历史。</summary>
    History = 5,

    /// <summary>历史记录删除按钮，仅用于界面命令。</summary>
    HistoryDelete = 6,
}

/// <summary>
/// 外部传入的本项目页面或动作。Id 用于去重与日志，Title/Description 用于搜索，
/// Execute 在界面线程执行；危险动作应由主线实现自行确认，面板不会替它绕过权限。
/// </summary>
public sealed class CommandAction
{
    /// <summary>创建页面或动作。</summary>
    public CommandAction(string id, string title, Action execute, string? description = null,
        string? keywords = null, string? group = null)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("命令动作标识不能为空", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("命令动作名称不能为空", nameof(title));
        }

        this.Id = id.Trim();
        this.Title = title.Trim();
        this.Execute = execute ?? throw new ArgumentNullException(nameof(execute));
        this.Description = description ?? string.Empty;
        this.Keywords = keywords ?? string.Empty;
        this.Group = string.IsNullOrWhiteSpace(group) ? "页面与动作" : group.Trim();
    }

    /// <summary>动作唯一标识。</summary>
    public string Id { get; }

    /// <summary>显示名称。</summary>
    public string Title { get; }

    /// <summary>说明文字。</summary>
    public string Description { get; }

    /// <summary>额外搜索词，例如页面英文名或系统工具名。</summary>
    public string Keywords { get; }

    /// <summary>分组名称。</summary>
    public string Group { get; }

    /// <summary>执行回调。</summary>
    public Action Execute { get; }

    /// <summary>从已有对象复制并替换执行回调，主要供测试或主线组合动作。</summary>
    public CommandAction WithExecute(Action execute)
    {
        return new CommandAction(this.Id, this.Title, execute, this.Description, this.Keywords, this.Group);
    }
}

/// <summary>一条运行历史；只保存用户输入的命令文本、类型和时间，不保存进程命令行。</summary>
public sealed class CommandHistoryEntry
{
    /// <summary>历史记录标识；同一规范化命令复用原标识并更新时间。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>用户原始输入。路径可保留，带参数的启动命令应由调用方先脱敏再记录。</summary>
    public string CommandText { get; set; } = string.Empty;

    /// <summary>最后一次运行时间（本地时间）。</summary>
    public DateTime LastUsedAt { get; set; } = DateTime.Now;

    /// <summary>累计运行次数。</summary>
    public int UseCount { get; set; } = 1;

    /// <summary>命令类型文本，例如 run、action、expression。</summary>
    public string Kind { get; set; } = "run";
}

/// <summary>命令解析后的稳定意图，供 ViewModel 与测试使用，不直接启动进程。</summary>
public sealed class CommandParseResult
{
    internal CommandParseResult(
        CommandPaletteItemKind kind,
        string query,
        string title,
        string? target = null,
        string? error = null,
        double? numericResult = null,
        IReadOnlyList<ProcessInfo>? processes = null,
        IReadOnlyList<CommandAction>? actions = null)
    {
        this.Kind = kind;
        this.Query = query;
        this.Title = title;
        this.Target = target;
        this.Error = error;
        this.NumericResult = numericResult;
        this.Processes = processes ?? Array.Empty<ProcessInfo>();
        this.Actions = actions ?? Array.Empty<CommandAction>();
    }

    /// <summary>候选类型。</summary>
    public CommandPaletteItemKind Kind { get; }

    /// <summary>规范化前的输入。</summary>
    public string Query { get; }

    /// <summary>主标题。</summary>
    public string Title { get; }

    /// <summary>运行目标、进程名或表达式显示文本。</summary>
    public string? Target { get; }

    /// <summary>表达式或命令解析错误；非空时禁止执行。</summary>
    public string? Error { get; }

    /// <summary>表达式计算结果。</summary>
    public double? NumericResult { get; }

    /// <summary>kill 匹配到的进程快照。</summary>
    public IReadOnlyList<ProcessInfo> Processes { get; }

    /// <summary>匹配到的页面动作。</summary>
    public IReadOnlyList<CommandAction> Actions { get; }

    /// <summary>普通运行时传给主线回调的程序、文件、文件夹或 URL。</summary>
    public string Arguments { get; internal set; } = string.Empty;

    /// <summary>表达式结果的固定区域性格式。</summary>
    public string? ResultText => this.NumericResult.HasValue
        ? CommandExpressionEvaluator.FormatResult(this.NumericResult.Value)
        : null;

    /// <summary>是否为可直接执行的有效意图。</summary>
    public bool IsValid => string.IsNullOrEmpty(this.Error)
        && this.Kind != CommandPaletteItemKind.HistoryDelete;

    /// <summary>创建普通运行意图。</summary>
    public static CommandParseResult Run(string query, string? target = null)
    {
        return new CommandParseResult(CommandPaletteItemKind.Run, query,
            string.IsNullOrWhiteSpace(target) ? query : target, target ?? query);
    }

    /// <summary>创建表达式意图。</summary>
    public static CommandParseResult Expression(string query, double value)
    {
        string result = CommandExpressionEvaluator.FormatResult(value);
        return new CommandParseResult(CommandPaletteItemKind.Expression, query,
            result, query, numericResult: value);
    }

    /// <summary>创建表达式错误意图。错误保留中文说明，输入由界面继续保留。</summary>
    public static CommandParseResult ExpressionError(string query, string error)
    {
        return new CommandParseResult(CommandPaletteItemKind.Expression, query,
            "无法计算", query, error: error);
    }

    /// <summary>创建 kill 查询意图；即使没有匹配进程也不是解析错误。</summary>
    public static CommandParseResult Kill(string query, string processName,
        IReadOnlyList<ProcessInfo> processes)
    {
        string title = processes.Count == 0
            ? "没有找到匹配进程"
            : "结束进程：" + processName + "（" + processes.Count + " 个匹配）";
        return new CommandParseResult(CommandPaletteItemKind.Process, query,
            title, processName, processes: processes);
    }

    /// <summary>创建页面动作搜索意图。</summary>
    public static CommandParseResult ActionSearch(string query, IReadOnlyList<CommandAction> actions)
    {
        return new CommandParseResult(CommandPaletteItemKind.Action, query,
            actions.Count == 0 ? "没有匹配的页面或动作" : "匹配的页面与动作", actions: actions);
    }
}

/// <summary>命令解析器：只判断意图和匹配数据，不启动程序、不结束进程。</summary>
public static class CommandParser
{
    /// <summary>输入长度上限；与表达式长度限制一致，避免异常长文本进入补全与日志。</summary>
    public const int MaxQueryLength = 2048;

    /// <summary>解析普通运行、表达式、kill 和页面动作搜索。</summary>
    /// <param name="input">用户输入。</param>
    /// <param name="actions">外部页面动作清单。</param>
    /// <param name="processMatcher">进程匹配回调；仅 kill 时在调用方提供的后台上下文执行。</param>
    public static CommandParseResult Parse(
        string? input,
        IReadOnlyList<CommandAction>? actions = null,
        Func<string, IReadOnlyList<ProcessInfo>>? processMatcher = null)
    {
        string query = (input ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            return CommandParseResult.Run(query, string.Empty);
        }

        if (query.Length > MaxQueryLength)
        {
            return CommandParseResult.ExpressionError(query,
                "命令过长：最多允许 " + MaxQueryLength + " 个字符");
        }

        if (TryParseKill(query, out string? processName))
        {
            IReadOnlyList<ProcessInfo> processes = processMatcher == null
                ? Array.Empty<ProcessInfo>()
                : processMatcher(processName);
            return CommandParseResult.Kill(query, processName!, processes);
        }

        if (query.StartsWith(">", StringComparison.Ordinal))
        {
            string actionQuery = query.Substring(1).Trim();
            return CommandParseResult.ActionSearch(query, MatchActions(actionQuery, actions));
        }

        if (LooksLikeExpression(query) || LooksLikeMalformedExpression(query))
        {
            string? error = CommandExpressionEvaluator.TryEvaluate(query, out double value);
            return error == null
                ? CommandParseResult.Expression(query, value)
                : CommandParseResult.ExpressionError(query, error);
        }

        List<CommandAction> matches = MatchActions(query, actions);

        // 普通文本同时给页面动作候选；没有动作命中时由界面提供“作为命令运行”。
        CommandRunTarget runTarget = SplitRunTarget(query);
        return new CommandParseResult(CommandPaletteItemKind.Run, query, query,
            runTarget.FileName, actions: matches)
        {
            Arguments = runTarget.Arguments,
        };
    }

    /// <summary>仅搜索页面动作；空关键字返回全部，最多由调用方限制显示数量。</summary>
    public static List<CommandAction> MatchActions(string? query,
        IReadOnlyList<CommandAction>? actions)
    {
        List<CommandAction> result = new List<CommandAction>();
        if (actions == null || actions.Count == 0)
        {
            return result;
        }

        string keyword = (query ?? string.Empty).Trim().TrimStart('>').Trim();
        string[] tokens = keyword.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (CommandAction action in actions)
        {
            string searchText = (action.Title + " " + action.Description + " "
                + action.Keywords + " " + action.Group).ToLowerInvariant();
            bool allMatched = true;
            foreach (string token in tokens)
            {
                if (searchText.IndexOf(token.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase) < 0)
                {
                    allMatched = false;
                    break;
                }
            }

            if (allMatched)
            {
                result.Add(action);
            }
        }

        return result
            .OrderByDescending(a => a.Title.Equals(keyword, StringComparison.OrdinalIgnoreCase))
            .ThenBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>识别 kill/结束进程前缀；必须有非空名称，避免误列全部进程。</summary>
    public static bool TryParseKill(string query, out string processName)
    {
        processName = string.Empty;
        string trimmed = (query ?? string.Empty).Trim();
        string prefix = string.Empty;
        int prefixLength = 0;
        if (trimmed.StartsWith("kill ", StringComparison.OrdinalIgnoreCase))
        {
            prefix = "kill";
            prefixLength = 4;
        }
        else if (trimmed.StartsWith("结束进程 ", StringComparison.Ordinal))
        {
            prefix = "结束进程";
            prefixLength = 4;
        }
        else
        {
            return false;
        }

        processName = trimmed.Substring(prefixLength).Trim().Trim('"');
        return processName.Length > 0 && prefix.Length > 0;
    }

    /// <summary>把普通命令拆成目标程序与参数字符串；不拼接 shell，不进行启动。</summary>
    public static CommandRunTarget SplitRunTarget(string query)
    {
        string text = (query ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return new CommandRunTarget(string.Empty, string.Empty);
        }

        if (LooksLikeUrl(text))
        {
            return new CommandRunTarget(text, string.Empty);
        }

        if (text[0] == '"')
        {
            int closing = text.IndexOf('"', 1);
            if (closing > 1)
            {
                string quotedFile = text.Substring(1, closing - 1);
                string quotedArguments = closing + 1 < text.Length
                    ? text.Substring(closing + 1).Trim()
                    : string.Empty;
                return new CommandRunTarget(quotedFile, quotedArguments);
            }
        }

        int firstSpace = IndexOfSpace(text);
        if (firstSpace <= 0)
        {
            return new CommandRunTarget(text, string.Empty);
        }

        // 带空格且真实存在的完整路径优先，例如 C:\Program Files\app.exe --name value。
        // 从长到短寻找已存在前缀，避免把 Program Files 错拆成程序名。
        for (int i = text.Length - 1; i > firstSpace; i--)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                continue;
            }

            string candidate = text.Substring(0, i).Trim();
            if (candidate.Length > 0 && (File.Exists(candidate) || Directory.Exists(candidate)
                || HasExecutableExtension(candidate)))
            {
                return new CommandRunTarget(candidate, text.Substring(i + 1).Trim());
            }
        }

        string firstToken = text.Substring(0, firstSpace);
        bool firstTokenLooksLikePath = firstToken.Contains(Path.DirectorySeparatorChar)
            || firstToken.Contains(Path.AltDirectorySeparatorChar)
            || (firstToken.Length >= 2 && char.IsLetter(firstToken[0]) && firstToken[1] == ':');

        // notepad.exe readme.txt、code C:\repo 等 PATH 命令按首 token 拆分。
        // 不存在的长路径保持整串交给系统 Shell，由主线显示真实失败原因。
        if (!firstTokenLooksLikePath || HasExecutableExtension(firstToken))
        {
            return new CommandRunTarget(firstToken, text.Substring(firstSpace + 1).Trim());
        }

        return new CommandRunTarget(text, string.Empty);
    }

    /// <summary>判断是否为交给系统 Shell 打开的 URL；不自行解析或请求网络。</summary>
    public static bool LooksLikeUrl(string text)
    {
        int schemeSeparator = text.IndexOf("://", StringComparison.OrdinalIgnoreCase);
        if (schemeSeparator > 0)
        {
            string scheme = text.Substring(0, schemeSeparator);
            bool valid = true;
            foreach (char c in scheme)
            {
                if (!(char.IsLetterOrDigit(c) || c == '+' || c == '-' || c == '.'))
                {
                    valid = false;
                    break;
                }
            }

            return valid && char.IsLetter(scheme[0]);
        }

        return text.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasExecutableExtension(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".com", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase);
    }

    private static int IndexOfSpace(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// 保守判断表达式：必须由数字、小数点、空白、括号和运算符组成，并且至少含一个运算符。
    /// 纯数字、普通程序名和带参数命令不会被误判为表达式。
    /// </summary>
    public static bool LooksLikeExpression(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > CommandExpressionEvaluator.MaxLength)
        {
            return false;
        }

        bool hasDigit = false;
        bool hasOperator = false;
        bool previousCanBeUnary = true;
        foreach (char c in query)
        {
            if (char.IsDigit(c))
            {
                hasDigit = true;
                previousCanBeUnary = false;
                continue;
            }

            if (c == '.')
            {
                previousCanBeUnary = false;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if ("+-*/%()".IndexOf(c) >= 0)
            {
                if (c == '+' || c == '-')
                {
                    if (!previousCanBeUnary)
                    {
                        hasOperator = true;
                    }
                }
                else if (c == '*' || c == '/' || c == '%')
                {
                    hasOperator = true;
                }

                previousCanBeUnary = c != ')';
                continue;
            }

            return false;
        }

        string trimmed = query.Trim();
        bool startsWithUnarySign = trimmed.Length > 0 && (trimmed[0] == '-' || trimmed[0] == '+');
        return hasDigit && (hasOperator || startsWithUnarySign);
    }

    /// <summary>识别纯数学字符组成的残缺表达式，例如 “1+” 或 “(2+3”，避免误当程序名。</summary>
    public static bool LooksLikeMalformedExpression(string query)
    {
        string text = (query ?? string.Empty).Trim();
        if (text.Length < 2 || text.Length > CommandExpressionEvaluator.MaxLength
            || !text.Any(char.IsDigit))
        {
            return false;
        }

        bool hasOperatorOrParenthesis = false;
        int dotCount = 0;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsDigit(c))
            {
                continue;
            }

            if (".+-*/%()".IndexOf(c) < 0)
            {
                return false;
            }

            if (c == '.')
            {
                dotCount++;
            }
            else
            {
                hasOperatorOrParenthesis = true;
            }
        }

        // 单个合法小数（例如文件名 1.5）仍按普通命令处理；多个小数点或残缺运算符才报错。
        return hasOperatorOrParenthesis || dotCount > 1;
    }
}

/// <summary>普通命令拆分结果；Arguments 原样保留参数文本，由主线以正确的进程参数方式启动。</summary>
public sealed class CommandRunTarget
{
    /// <summary>创建拆分结果。</summary>
    public CommandRunTarget(string fileName, string arguments)
    {
        this.FileName = fileName;
        this.Arguments = arguments;
    }

    /// <summary>程序、文件、文件夹或 URL。</summary>
    public string FileName { get; }

    /// <summary>命令行参数；URL、纯路径通常为空。</summary>
    public string Arguments { get; }
}

/// <summary>路径补全候选；FullPath 可直接回填输入框。</summary>
public sealed class CommandPathSuggestion
{
    /// <summary>创建路径候选。</summary>
    public CommandPathSuggestion(string fullPath, string name, bool isDirectory)
    {
        this.FullPath = fullPath;
        this.Name = name;
        this.IsDirectory = isDirectory;
    }

    /// <summary>完整路径。</summary>
    public string FullPath { get; }

    /// <summary>文件或目录名称。</summary>
    public string Name { get; }

    /// <summary>是否为目录。</summary>
    public bool IsDirectory { get; }

    /// <summary>显示类型。</summary>
    public string KindText => this.IsDirectory ? "文件夹" : "文件";

    /// <summary>
    /// 在后台枚举本地路径补全，最多 20 项。只读取目标目录的直接子项，不递归、不扫描整盘；
    /// 输入必须看起来像绝对路径、盘符路径、UNC 路径或以 ~ 开头的主目录路径。
    /// </summary>
    public static IReadOnlyList<CommandPathSuggestion> Search(string? input, int maxCount = 20)
    {
        List<CommandPathSuggestion> result = new List<CommandPathSuggestion>();
        string? directory;
        string prefix;
        try
        {
            directory = GetCompletionDirectory(input, out prefix);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return result;
        }

        if (directory == null || maxCount <= 0 || !Directory.Exists(directory))
        {
            return result;
        }

        try
        {
            EnumerationOptions options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            };
            foreach (string path in Directory.EnumerateFileSystemEntries(directory, "*", options))
            {
                string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
                if (name.Length == 0 || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isDirectory = false;
                try
                {
                    isDirectory = Directory.Exists(path);
                }
                catch (IOException)
                {
                    // 单个条目无法判定时按文件展示，不中断整个目录的补全。
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上。
                }

                result.Add(new CommandPathSuggestion(path, name, isDirectory));
                if (result.Count >= maxCount)
                {
                    break;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return result;
        }

        return result
            .OrderByDescending(item => item.IsDirectory)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(maxCount)
            .ToList();
    }

    /// <summary>把选中的路径候选回填到原命令，保留前面的程序 token 与参数前缀。</summary>
    public static string BuildCompletionText(string? commandText, string fullPath, bool isDirectory)
    {
        string original = commandText ?? string.Empty;
        string completedPath = fullPath;
        if (isDirectory)
        {
            char separator = fullPath.Contains('/') && !fullPath.Contains('\\')
                ? Path.AltDirectorySeparatorChar
                : Path.DirectorySeparatorChar;
            if (!completedPath.EndsWith(Path.DirectorySeparatorChar)
                && !completedPath.EndsWith(Path.AltDirectorySeparatorChar))
            {
                completedPath += separator;
            }
        }

        int tokenStart = 0;
        if (original.TrimStart().StartsWith("\"", StringComparison.Ordinal))
        {
            int quoteStart = IndexOfNonWhiteSpace(original);
            int closingQuote = original.IndexOf('"', quoteStart + 1);
            if (closingQuote >= 0)
            {
                int lastSpace = LastIndexOfWhiteSpace(original);
                tokenStart = lastSpace > closingQuote ? lastSpace + 1 : original.Length;
            }
        }
        else
        {
            int firstSpace = IndexOfWhiteSpace(original);
            if (firstSpace >= 0 && HasExecutablePrefix(original, firstSpace))
            {
                int lastSpace = LastIndexOfWhiteSpace(original);
                tokenStart = lastSpace >= 0 ? lastSpace + 1 : firstSpace + 1;
            }
        }

        string prefix = tokenStart > 0 && tokenStart <= original.Length
            ? original.Substring(0, tokenStart)
            : string.Empty;
        bool tokenWasQuoted = tokenStart < original.Length && original[tokenStart] == '"';
        bool needsQuotes = tokenWasQuoted || completedPath.Any(char.IsWhiteSpace);
        string replacement = needsQuotes ? "\"" + completedPath : completedPath;

        // 目录保持引号未闭合，方便继续选择下一级；文件立即闭合引号。
        if (needsQuotes && !isDirectory)
        {
            replacement += "\"";
        }

        return prefix + replacement;
    }

    private static int IndexOfNonWhiteSpace(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return 0;
    }

    /// <summary>计算补全目录与名称前缀；目录本身存在且输入以分隔符结尾时列出其子项。</summary>
    public static string? GetCompletionDirectory(string? input, out string prefix)
    {
        prefix = string.Empty;
        string text = (input ?? string.Empty).Trim();
        if (text.Length == 0 || text.Length > CommandParser.MaxQueryLength || CommandParser.LooksLikeUrl(text)
            || text.Contains('\n') || text.Contains('\r'))
        {
            return null;
        }

        // 只处理最后一个参数 token，避免 "notepad.exe readme" 把程序名误当成目录。
        if (text.StartsWith("\"", StringComparison.Ordinal))
        {
            int closingQuote = text.IndexOf('"', 1);
            if (closingQuote < 0)
            {
                // 仍在输入带引号的程序路径：补全该程序本身。
                text = text.Substring(1);
            }
            else
            {
                string executable = text.Substring(1, closingQuote - 1);
                if (!LooksLikePath(executable) || closingQuote + 1 >= text.Length)
                {
                    return null;
                }

                text = text.Substring(closingQuote + 1).TrimStart();
                int argumentSpace = LastIndexOfWhiteSpace(text);
                if (argumentSpace >= 0)
                {
                    text = text.Substring(argumentSpace + 1);
                }

                text = text.TrimStart('"');
            }
        }
        else
        {
            int firstSpace = IndexOfWhiteSpace(text);
            if (firstSpace >= 0 && HasExecutablePrefix(text, firstSpace))
            {
                int lastSpace = LastIndexOfWhiteSpace(text);
                if (lastSpace < firstSpace)
                {
                    return null;
                }

                text = text.Substring(lastSpace + 1).Trim('"');
            }
        }

        text = ExpandHome(text);
        if (!LooksLikePath(text))
        {
            return null;
        }

        bool endsWithSeparator = text.EndsWith(Path.DirectorySeparatorChar)
            || text.EndsWith(Path.AltDirectorySeparatorChar);
        if (endsWithSeparator)
        {
            prefix = string.Empty;
            return text;
        }

        string? directory = Path.GetDirectoryName(text);
        if (string.IsNullOrEmpty(directory))
        {
            // C:foo 是驱动器相对路径，语义复杂且可能触及非当前目录，不提供补全。
            return null;
        }

        prefix = Path.GetFileName(text);
        return directory;
    }

    private static bool LooksLikeAbsolutePath(string text)
    {
        if (Path.IsPathRooted(text))
        {
            return true;
        }

        return text.StartsWith("~", StringComparison.Ordinal);
    }

    private static bool HasExecutablePrefix(string text, int firstSpace)
    {
        string firstToken = text.Substring(0, firstSpace);
        if (CommandParser.HasExecutableExtension(firstToken))
        {
            return true;
        }

        for (int i = firstSpace + 1; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                continue;
            }

            string candidate = text.Substring(0, i).Trim();
            if (candidate.Length > firstToken.Length
                && (File.Exists(candidate) || CommandParser.HasExecutableExtension(candidate)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikePath(string text)
    {
        if (LooksLikeAbsolutePath(text)
            || text.StartsWith(".", StringComparison.Ordinal)
            || text.Contains(Path.DirectorySeparatorChar)
            || text.Contains(Path.AltDirectorySeparatorChar))
        {
            return true;
        }

        return text.Length >= 2 && char.IsLetter(text[0]) && text[1] == ':';
    }

    private static string ExpandHome(string text)
    {
        if (text == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (text.StartsWith("~/", StringComparison.Ordinal)
            || text.StartsWith("~\\", StringComparison.Ordinal))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, text.Substring(2));
        }

        return text;
    }

    private static int IndexOfWhiteSpace(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static int LastIndexOfWhiteSpace(string text)
    {
        for (int i = text.Length - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
