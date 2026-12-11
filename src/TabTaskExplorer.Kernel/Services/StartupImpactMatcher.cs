// 匹配规则参考 WinRust rtaskmgr-win32/src/startup.rs 的保守启动项关联思路。
// Copyright (c) 2026 Lemxy, MIT OR Apache-2.0；已修改为 C#，并增加路径、任务、参数与歧义规则。

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 将 Windows 启动性能事件保守关联到现有启动项。
/// 完整路径、明确任务路径和唯一服务名可作为高置信依据；只有文件名时仅标记“可能对应”。
/// 本类不读取系统、不访问注册表，也不修改任何启动项。
/// </summary>
public static class StartupImpactMatcher
{
    private static readonly string[] ExecutableExtensions =
    {
        ".exe", ".com", ".bat", ".cmd", ".scr", ".ps1", ".vbs", ".js",
    };

    /// <summary>按事件时间从新到旧排序；缺少时间的记录排在有时间的记录之后。</summary>
    public static IReadOnlyList<StartupImpactInfo> OrderRecentFirst(IEnumerable<StartupImpactInfo>? events)
    {
        List<StartupImpactInfo> validEvents = new List<StartupImpactInfo>();
        if (events != null)
        {
            foreach (StartupImpactInfo? impact in events)
            {
                if (impact != null)
                {
                    validEvents.Add(impact);
                }
            }
        }

        return validEvents
            .OrderByDescending(static e => e.Timestamp ?? DateTimeOffset.MinValue)
            .ThenByDescending(static e => e.EventRecordId ?? long.MinValue)
            .ToList();
    }

    /// <summary>匹配一个启动项；调用方若持有全部启动项，应使用带 allItems 的重载以识别同路径多项。</summary>
    public static StartupImpactMatch Match(StartupItem item, IEnumerable<StartupImpactInfo>? events)
    {
        return MatchCore(item, events, null);
    }

    /// <summary>
    /// 匹配一个启动项，并检查其他启动项是否共享同一可执行路径。
    /// 当事件没有命令行可区分同路径的多个启动项时，结果降级为歧义。
    /// </summary>
    public static StartupImpactMatch Match(
        StartupItem item,
        IEnumerable<StartupImpactInfo>? events,
        IEnumerable<StartupItem>? allItems)
    {
        return MatchCore(item, events, allItems);
    }

    /// <summary>从注册表/任务命令中提取可执行文件路径；无法识别时返回空字符串。</summary>
    public static string GetExecutablePath(string? command, string? arguments = null)
    {
        string text = (command ?? string.Empty).Trim();
        if (text.Length == 0 || LooksLikeTaskPath(text))
        {
            return string.Empty;
        }

        // 现有 StartupItem.Command 与 Arguments 通常已拆分；显式提供 Arguments 时，
        // Command 整体就是目标，即使路径含空格或没有常规扩展名也不能再次按空白截断。
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            return Unquote(text);
        }

        // 若只传入完整命令行，则按引号、可执行扩展名和空白提取目标。
        if (text.StartsWith("\"", StringComparison.Ordinal))
        {
            int quote = text.IndexOf('"', 1);
            return quote > 1 ? text.Substring(1, quote - 1) : text.Trim('"');
        }

        // 现有 Windows 提供器通常已把 Command 与 Arguments 拆开；但调用方也可能传入未拆分命令行。
        // 先定位真实可执行扩展名，可正确处理未加引号且含空格的 “C:\Program Files\App\app.exe /bg”。
        foreach (string extension in ExecutableExtensions)
        {
            int extensionIndex = text.IndexOf(extension, StringComparison.OrdinalIgnoreCase);
            if (extensionIndex < 0)
            {
                continue;
            }

            int end = extensionIndex + extension.Length;
            if (end == text.Length || char.IsWhiteSpace(text[end]) || text[end] == '"')
            {
                return text.Substring(0, end).Trim().Trim('"');
            }
        }

        int space = text.IndexOfAny(new[] { ' ', '\t' });
        return space > 0 ? text.Substring(0, space) : text;
    }

    /// <summary>提取命令行参数；没有参数时返回空字符串。</summary>
    public static string GetCommandArguments(string? command, string? arguments = null)
    {
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            return arguments.Trim();
        }

        string text = (command ?? string.Empty).Trim();
        if (text.Length == 0 || LooksLikeTaskPath(text))
        {
            return string.Empty;
        }

        if (text.StartsWith("\"", StringComparison.Ordinal))
        {
            int quote = text.IndexOf('"', 1);
            return quote > 1 && quote + 1 < text.Length
                ? text.Substring(quote + 1).Trim()
                : string.Empty;
        }

        foreach (string extension in ExecutableExtensions)
        {
            int extensionIndex = text.IndexOf(extension, StringComparison.OrdinalIgnoreCase);
            if (extensionIndex < 0)
            {
                continue;
            }

            int end = extensionIndex + extension.Length;
            if (end < text.Length && char.IsWhiteSpace(text[end]))
            {
                return text.Substring(end + 1).Trim();
            }
        }

        int space = text.IndexOfAny(new[] { ' ', '\t' });
        return space > 0 && space + 1 < text.Length ? text.Substring(space + 1).Trim() : string.Empty;
    }

    /// <summary>取得不区分大小写的文件名（同时兼容 Windows 反斜杠与正斜杠）。</summary>
    public static string GetFileName(string? path)
    {
        string text = Unquote(path).Trim();
        int separator = Math.Max(text.LastIndexOf('\\'), text.LastIndexOf('/'));
        return separator >= 0 ? text.Substring(separator + 1) : text;
    }

    /// <summary>规范化计划任务路径；仅用于比较，不访问任务计划程序。</summary>
    public static string NormalizeTaskPath(string? path)
    {
        string text = Unquote(path).Trim().Replace('/', '\\');
        while (text.Contains("\\\\", StringComparison.Ordinal))
        {
            text = text.Replace("\\\\", "\\", StringComparison.Ordinal);
        }

        if (text.Length > 1)
        {
            text = text.TrimEnd('\\');
        }

        if (text.Length > 0 && !text.StartsWith("\\", StringComparison.Ordinal))
        {
            text = "\\" + text;
        }

        return text.ToLowerInvariant();
    }

    /// <summary>规范化 Windows 路径用于保守比较；相对路径不会被拼到当前目录，以免误配。</summary>
    public static string NormalizePath(string? path)
    {
        string text = Unquote(path).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        text = text.Replace('/', '\\');
        text = Environment.ExpandEnvironmentVariables(text);

        string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windowsDirectory.Length > 0 &&
            text.StartsWith("\\SystemRoot\\", StringComparison.OrdinalIgnoreCase))
        {
            text = Path.Combine(windowsDirectory, text.Substring("\\SystemRoot\\".Length));
        }
        else if (text.StartsWith("\\??\\", StringComparison.OrdinalIgnoreCase))
        {
            text = text.Substring(4);
        }
        else if (text.StartsWith("\\\\?\\", StringComparison.OrdinalIgnoreCase))
        {
            text = text.Substring(4);
        }

        if (OperatingSystem.IsWindows() && IsFullyQualifiedWindowsPath(text))
        {
            try
            {
                text = Path.GetFullPath(text);
            }
            catch (ArgumentException)
            {
                // 事件中的设备路径或畸形路径不能交给 Path.GetFullPath 时，继续使用字符串规范化结果。
            }
            catch (NotSupportedException)
            {
            }
            catch (PathTooLongException)
            {
            }
        }

        return text.TrimEnd('\\').ToLowerInvariant();
    }

    private static StartupImpactMatch MatchCore(
        StartupItem item,
        IEnumerable<StartupImpactInfo>? events,
        IEnumerable<StartupItem>? allItems)
    {
        if (item == null)
        {
            return None("启动项为空，无法匹配。");
        }

        List<StartupImpactInfo> ordered = OrderRecentFirst(events).ToList();
        if (ordered.Count == 0)
        {
            return None("最近启动事件中没有可匹配记录。");
        }

        string itemExecutable = GetItemExecutable(item);
        string itemArguments = GetItemArguments(item);
        string itemFullPath = NormalizePath(itemExecutable);
        string itemFileName = GetFileName(itemExecutable);
        string itemServiceName = GetServiceName(item);
        string itemTaskPath = GetItemTaskPath(item);

        List<Assessment> assessments = new List<Assessment>();
        foreach (StartupImpactInfo? impact in ordered)
        {
            Assessment? assessment = Assess(
                item,
                impact,
                itemExecutable,
                itemArguments,
                itemFullPath,
                itemFileName,
                itemServiceName,
                itemTaskPath);
            if (assessment != null)
            {
                assessments.Add(assessment);
            }
        }

        if (assessments.Count == 0)
        {
            return None("未找到可保守关联的完整路径、任务路径、服务名或同名程序事件。");
        }

        StartupImpactMatch result = SelectCandidates(assessments);
        if (allItems != null && result.Kind == StartupImpactMatchKind.Exact &&
            item.Source != StartupItemSource.Service &&
            !(item.Source == StartupItemSource.ScheduledTask && itemTaskPath.Length > 0) &&
            IsFullyQualifiedWindowsPath(itemExecutable))
        {
            StartupImpactInfo? selectedImpact = result.Impact;
            bool eventHasArguments = selectedImpact != null &&
                                     HasExplicitCommandLine(selectedImpact) &&
                                     GetEventArguments(selectedImpact).Length > 0;
            bool indistinguishableOtherItem = false;

            foreach (StartupItem other in allItems)
            {
                if (other == null || SameIdentity(item, other))
                {
                    continue;
                }

                string otherPath = NormalizePath(GetItemExecutable(other));
                if (!string.Equals(otherPath, itemFullPath, StringComparison.Ordinal) ||
                    otherPath.Length == 0)
                {
                    continue;
                }

                if (!eventHasArguments ||
                    !ArgumentsEqual(itemArguments, GetItemArguments(other)))
                {
                    continue;
                }

                indistinguishableOtherItem = true;
                break;
            }

            if (indistinguishableOtherItem)
            {
                result.Kind = StartupImpactMatchKind.Ambiguous;
                result.Impact = null;
                result.Reason = "存在多个使用同一可执行路径和相同命令行的启动项，无法唯一区分；只能标记为可能对应。";
            }
            else if (!eventHasArguments)
            {
                int samePathCount = allItems.Count(other =>
                    other != null && !SameIdentity(item, other) &&
                    string.Equals(NormalizePath(GetItemExecutable(other)), itemFullPath, StringComparison.Ordinal));
                if (samePathCount > 0)
                {
                    result.Kind = StartupImpactMatchKind.Ambiguous;
                    result.Impact = null;
                    result.Reason = "存在多个使用同一可执行路径的启动项，且事件未提供可区分的命令行；只能标记为可能对应。";
                }
            }
        }

        return result;
    }

    private static Assessment? Assess(
        StartupItem item,
        StartupImpactInfo impact,
        string itemExecutable,
        string itemArguments,
        string itemFullPath,
        string itemFileName,
        string itemServiceName,
        string itemTaskPath)
    {
        // 100 是整次启动的汇总；102/109 是驱动/设备，106 是后台预取，均不能作为普通启动项耗时。
        if (impact.EventId == 100 || impact.EventId == 102 ||
            impact.EventId == 106 || impact.EventId == 109)
        {
            return null;
        }

        string eventExecutable = GetEventExecutable(impact);
        string eventFullPath = NormalizePath(eventExecutable);
        string eventFileName = GetFileName(eventExecutable);
        string eventServiceName = GetEventServiceName(impact);
        string eventTaskPath = NormalizeTaskPath(impact.TaskPath);
        string eventArguments = GetEventArguments(impact);

        if (HasConflictingArguments(impact, itemArguments, eventArguments))
        {
            return null;
        }

        bool bothFullPaths = IsFullyQualifiedWindowsPath(itemExecutable) &&
                             IsFullyQualifiedWindowsPath(eventExecutable);
        bool pathConflict = bothFullPaths &&
                            !string.Equals(itemFullPath, eventFullPath, StringComparison.Ordinal);

        if (item.Source == StartupItemSource.ScheduledTask && itemTaskPath.Length > 0 &&
            eventTaskPath.Length > 0)
        {
            if (!string.Equals(itemTaskPath, eventTaskPath, StringComparison.Ordinal))
            {
                // 同一个程序可由多个计划任务触发；事件明确指向另一任务时不得再按映像路径关联。
                return null;
            }

            return CreateAssessment(impact, StartupImpactMatchKind.Exact, 0.99,
                "计划任务完整路径唯一匹配", "task:" + eventTaskPath);
        }

        if (item.Source == StartupItemSource.Service && itemServiceName.Length > 0 &&
            impact.EventId == 103 &&
            string.Equals(itemServiceName, eventServiceName, StringComparison.OrdinalIgnoreCase))
        {
            // 服务事件的 Path 可能指向 svchost 或服务 DLL，不能与启动项映像路径直接比较。
            return CreateAssessment(impact, StartupImpactMatchKind.Exact, 0.96,
                "Windows 服务名唯一匹配", "service:" + itemServiceName.ToLowerInvariant());
        }

        // 除明确服务名外，完整路径不同的同名程序不能仅凭文件名关联；任务路径明确一致的情况已在上面处理。
        if (pathConflict)
        {
            return null;
        }

        if (item.Source == StartupItemSource.ScheduledTask && itemTaskPath.Length > 0 &&
            eventTaskPath.Length == 0 && IsTaskLeafName(impact.Name, item))
        {
            string leafIdentity = "task-name:" + (impact.Name ?? string.Empty).Trim().ToLowerInvariant();
            return CreateAssessment(impact, StartupImpactMatchKind.Probable, 0.45,
                "事件只给出计划任务名称而没有完整任务路径，可能对应", leafIdentity);
        }

        if (itemFileName.Length == 0 || eventFileName.Length == 0 ||
            !string.Equals(itemFileName, eventFileName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool hasCommandLineConfirmation =
            HasExplicitCommandLine(impact) && eventArguments.Length > 0 &&
            ArgumentsEqual(itemArguments, eventArguments);

        bool taskIdentityUnconfirmed = item.Source == StartupItemSource.ScheduledTask &&
                                      itemTaskPath.Length > 0 && eventTaskPath.Length == 0;

        if (!taskIdentityUnconfirmed && !pathConflict && bothFullPaths &&
            string.Equals(itemFullPath, eventFullPath, StringComparison.Ordinal))
        {
            string method = hasCommandLineConfirmation
                ? "完整可执行路径与命令行匹配"
                : "完整可执行路径唯一匹配";
            double confidence = hasCommandLineConfirmation ? 1.0 : 0.98;
            string identity = "path:" + itemFullPath;
            return CreateAssessment(impact, StartupImpactMatchKind.Exact, confidence, method, identity);
        }

        if (hasCommandLineConfirmation)
        {
            string commandLineIdentity = eventFullPath.Length > 0
                ? "path:" + eventFullPath
                : "file:" + itemFileName.ToLowerInvariant();
            commandLineIdentity += "|args:" + NormalizeArgumentsIdentity(eventArguments);
            return CreateAssessment(impact, StartupImpactMatchKind.Probable, 0.7,
                "文件名与命令行匹配，但至少一方缺少可核对的完整路径，可能对应", commandLineIdentity);
        }

        // 至少一方只有文件名或相对路径：无法排除其他目录下的同名程序。
        string possibleIdentity = eventFullPath.Length > 0
            ? "path:" + eventFullPath
            : "file:" + itemFileName.ToLowerInvariant();
        if (eventArguments.Length > 0)
        {
            possibleIdentity += "|args:" + NormalizeArgumentsIdentity(eventArguments);
        }

        return CreateAssessment(impact, StartupImpactMatchKind.Probable, 0.55,
            "仅文件名匹配，缺少双方完整路径或命令行确认，可能对应", possibleIdentity);
    }

    private static StartupImpactMatch SelectCandidates(List<Assessment> assessments)
    {
        StartupImpactMatchKind bestKind = assessments.Any(static a => a.Kind == StartupImpactMatchKind.Exact)
            ? StartupImpactMatchKind.Exact
            : StartupImpactMatchKind.Probable;

        List<Assessment> strongest = assessments
            .Where(a => a.Kind == bestKind)
            .ToList();

        // 同一完整路径/任务/服务的多次历史事件只保留最新一条，不把它们误报成多个启动项候选。
        List<Assessment> distinct = strongest
            .GroupBy(static a => a.Identity, StringComparer.Ordinal)
            .Select(static group => group.First())
            .ToList();

        List<StartupImpactInfo> candidates = distinct
            .Select(static a => Annotate(a.Impact, a.Method, a.Confidence))
            .ToList();

        if (distinct.Count == 1)
        {
            Assessment selected = distinct[0];
            return new StartupImpactMatch
            {
                Kind = bestKind,
                Impact = candidates[0],
                Candidates = candidates,
                Reason = selected.Method + (strongest.Count > distinct.Count ? "；同一身份的较早事件已折叠。" : "。"),
            };
        }

        return new StartupImpactMatch
        {
            Kind = StartupImpactMatchKind.Ambiguous,
            Impact = null,
            Candidates = candidates,
            Reason = "找到 " + distinct.Count + " 个不同的高置信候选，无法唯一确定对应关系；只能标记为可能对应。",
        };
    }

    private static Assessment CreateAssessment(
        StartupImpactInfo impact,
        StartupImpactMatchKind kind,
        double confidence,
        string method,
        string identity)
    {
        return new Assessment
        {
            Impact = impact,
            Kind = kind,
            Confidence = confidence,
            Method = method,
            Identity = identity,
        };
    }

    private static StartupImpactMatch None(string reason)
    {
        return new StartupImpactMatch
        {
            Kind = StartupImpactMatchKind.None,
            Impact = null,
            Candidates = Array.Empty<StartupImpactInfo>(),
            Reason = reason,
        };
    }

    private static string GetItemExecutable(StartupItem item)
    {
        if (item.Source == StartupItemSource.ScheduledTask && LooksLikeTaskPath(item.Command))
        {
            return string.Empty;
        }

        return GetExecutablePath(item.Command, item.Arguments);
    }

    private static string GetItemArguments(StartupItem item)
    {
        return GetCommandArguments(item.Command, item.Arguments);
    }

    private static string GetItemTaskPath(StartupItem item)
    {
        string location = item.Location ?? string.Empty;
        if (location.StartsWith("task|", StringComparison.OrdinalIgnoreCase))
        {
            location = location.Substring(5);
        }

        if (string.IsNullOrWhiteSpace(location) &&
            item.Id.StartsWith("task|", StringComparison.OrdinalIgnoreCase))
        {
            location = item.Id.Substring(5);
        }

        return LooksLikeTaskPath(location) ? NormalizeTaskPath(location) : string.Empty;
    }

    private static string GetServiceName(StartupItem item)
    {
        const string prefix = "service|";
        if (item.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && item.Id.Length > prefix.Length)
        {
            return item.Id.Substring(prefix.Length).Trim();
        }

        return item.Location?.Trim() ?? string.Empty;
    }

    private static string GetEventExecutable(StartupImpactInfo impact)
    {
        if (!string.IsNullOrWhiteSpace(impact.ExecutablePath))
        {
            return impact.ExecutablePath;
        }

        if (!string.IsNullOrWhiteSpace(impact.CommandLine))
        {
            string fromCommandLine = GetExecutablePath(impact.CommandLine);
            if (!string.IsNullOrWhiteSpace(fromCommandLine))
            {
                return fromCommandLine;
            }
        }

        return !string.IsNullOrEmpty(impact.Name) && LooksLikeExecutableFileName(impact.Name)
            ? impact.Name
            : string.Empty;
    }

    private static string GetEventServiceName(StartupImpactInfo impact)
    {
        return impact.Name?.Trim() ?? string.Empty;
    }

    private static string GetEventArguments(StartupImpactInfo impact)
    {
        return string.IsNullOrWhiteSpace(impact.CommandLine)
            ? string.Empty
            : GetCommandArguments(impact.CommandLine);
    }

    private static bool HasExplicitCommandLine(StartupImpactInfo? impact)
    {
        return impact != null && !string.IsNullOrWhiteSpace(impact.CommandLine);
    }

    private static bool HasConflictingArguments(
        StartupImpactInfo impact,
        string itemArguments,
        string eventArguments)
    {
        if (!HasExplicitCommandLine(impact) || eventArguments.Length == 0)
        {
            return false;
        }

        // 事件明确带有参数时，无参数启动项也不能共享这条证据；
        // 事件没有命令行（仅有 Name/Path）时则不能据此推断参数冲突。
        return !ArgumentsEqual(itemArguments, eventArguments);
    }

    private static bool ArgumentsEqual(string left, string right)
    {
        return string.Equals(NormalizeArguments(left), NormalizeArguments(right), StringComparison.Ordinal);
    }

    private static string NormalizeArguments(string arguments)
    {
        string text = arguments.Trim();
        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        }

        return text;
    }

    private static string NormalizeArgumentsIdentity(string arguments)
    {
        return NormalizeArguments(arguments).ToLowerInvariant();
    }

    private static bool IsTaskLeafName(string? eventName, StartupItem item)
    {
        string name = (eventName ?? string.Empty).Trim();
        if (name.Length == 0 || LooksLikeTaskPath(name) || LooksLikeExecutableFileName(name))
        {
            return false;
        }

        return string.Equals(name, item.Name?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeExecutableFileName(string? text)
    {
        string fileName = GetFileName(text);
        return ExecutableExtensions.Any(extension =>
            fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeTaskPath(string? text)
    {
        string value = (text ?? string.Empty).Trim();
        return value.StartsWith("\\", StringComparison.Ordinal) &&
               !IsFullyQualifiedWindowsPath(value);
    }

    private static bool IsFullyQualifiedWindowsPath(string? text)
    {
        string value = Unquote(text).Trim();
        return value.Length >= 3 && char.IsLetter(value[0]) && value[1] == ':' &&
               (value[2] == '\\' || value[2] == '/') ||
               value.StartsWith("\\\\", StringComparison.Ordinal) ||
               value.StartsWith("\\SystemRoot\\", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith("\\??\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string Unquote(string? text)
    {
        string value = (text ?? string.Empty).Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value.Substring(1, value.Length - 2);
        }

        return value.Trim('"');
    }

    private static bool SameIdentity(StartupItem left, StartupItem right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        return !string.IsNullOrEmpty(left.Id) &&
               string.Equals(left.Id, right.Id, StringComparison.Ordinal);
    }

    private static StartupImpactInfo Annotate(
        StartupImpactInfo source,
        string method,
        double confidence)
    {
        return new StartupImpactInfo
        {
            EventRecordId = source.EventRecordId,
            EventId = source.EventId,
            Timestamp = source.Timestamp,
            Name = source.Name,
            FriendlyName = source.FriendlyName,
            Publisher = source.Publisher,
            ProductName = source.ProductName,
            ExecutablePath = source.ExecutablePath,
            CommandLine = source.CommandLine,
            TotalMilliseconds = source.TotalMilliseconds,
            DegradationMilliseconds = source.DegradationMilliseconds,
            BootPostMilliseconds = source.BootPostMilliseconds,
            DiskMilliseconds = source.DiskMilliseconds,
            CpuMilliseconds = source.CpuMilliseconds,
            TaskPath = source.TaskPath,
            MatchMethod = method,
            MatchConfidence = confidence,
            RawEventSummary = source.RawEventSummary,
        };
    }

    private sealed class Assessment
    {
        public required StartupImpactInfo Impact { get; init; }
        public required StartupImpactMatchKind Kind { get; init; }
        public required double Confidence { get; init; }
        public required string Method { get; init; }
        public required string Identity { get; init; }
    }
}
