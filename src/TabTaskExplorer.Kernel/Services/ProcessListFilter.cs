using System;
using System.Collections.Generic;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>进程页视图模式：进程树保留父子层级，列表平铺全部可见进程。</summary>
public enum ProcessViewMode
{
    /// <summary>按父子关系显示。</summary>
    Tree = 0,

    /// <summary>平铺显示。</summary>
    List = 1,

    /// <summary>按可执行文件路径汇总应用，组内显示各个进程实例。</summary>
    Applications = 2
}

/// <summary>进程表支持的列标识、默认顺序与宽度；桌面和网页共用同一份标识。</summary>
public static class ProcessTableColumns
{
    /// <summary>全部有效列标识，也是默认显示顺序。</summary>
    public static readonly string[] All = new string[]
    {
        "Cpu", "Name", "User", "Pid", "Threads", "Handles", "Priority",
        "Memory", "Io", "Started", "CommandLine", "Window"
    };

    /// <summary>默认顺序文本，供快照与动作参数使用。</summary>
    public const string DefaultOrderText = "Cpu,Name,User,Pid,Threads,Handles,Priority,Memory,Io,Started,CommandLine,Window";

    /// <summary>各默认列宽，顺序与 <see cref="All"/> 一致；命令行和窗口列使用上限宽度。</summary>
    public static readonly int[] DefaultWidths = new int[] { 70, 170, 130, 64, 54, 58, 72, 96, 110, 132, 320, 220 };

    /// <summary>判断列标识是否有效。</summary>
    /// <param name="column">列标识。</param>
    /// <returns>有效为 true。</returns>
    public static bool IsValid(string column)
    {
        foreach (string candidate in All)
        {
            if (candidate == column)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>取得列的默认像素宽度；未知列返回 100。</summary>
    /// <param name="column">列标识。</param>
    /// <returns>像素宽度。</returns>
    public static int GetDefaultWidth(string column)
    {
        for (int index = 0; index < All.Length; index++)
        {
            if (All[index] == column)
            {
                return DefaultWidths[index];
            }
        }
        return 100;
    }
}

/// <summary>
/// 进程搜索与系统进程过滤：搜索匹配名称、编号、路径、命令行和用户；
/// 树模式下自动保留匹配进程的全部祖先，避免匹配项因父节点被过滤而丢失层级。
/// </summary>
public static class ProcessListFilter
{
    /// <summary>过滤进程并返回按编号稳定排序的列表。</summary>
    /// <param name="processes">当前完整快照。</param>
    /// <param name="query">搜索文本，空白表示不过滤。</param>
    /// <param name="hideSystem">是否隐藏位于 Windows 目录且无窗口的系统进程。</param>
    /// <param name="windowsDirectory">Windows 目录；非 Windows 传空。</param>
    /// <returns>可见进程；树模式所需祖先也包含在结果中。</returns>
    public static IReadOnlyList<ProcessInfo> Apply(
        IReadOnlyList<ProcessInfo> processes,
        string? query,
        bool hideSystem,
        string? windowsDirectory)
    {
        Dictionary<int, ProcessInfo> byId = new Dictionary<int, ProcessInfo>();
        foreach (ProcessInfo process in processes)
        {
            byId[process.ProcessId] = process;
        }
        HashSet<int> visible = new HashSet<int>();
        foreach (ProcessInfo process in processes)
        {
            if (hideSystem && ProcessListGrouping.Classify(process.ExecutablePath, process.WindowTitle, windowsDirectory)
                == ProcessListGroup.Windows)
            {
                continue;
            }
            bool matches = ListTextPolicy.MatchesAll(query,
                process.Name,
                process.ProcessId.ToString(),
                process.ExecutablePath,
                process.CommandLine,
                process.UserName,
                process.Description);
            if (!matches)
            {
                continue;
            }
            visible.Add(process.ProcessId);
            if (!string.IsNullOrWhiteSpace(query))
            {
                AddAncestors(process, byId, visible);
            }
        }
        List<ProcessInfo> result = new List<ProcessInfo>();
        foreach (ProcessInfo process in processes)
        {
            if (visible.Contains(process.ProcessId))
            {
                result.Add(process);
            }
        }
        return result;
    }

    /// <summary>递归加入父进程，使用已访问集合防止脏数据成环。</summary>
    /// <param name="process">匹配进程。</param>
    /// <param name="byId">编号索引。</param>
    /// <param name="visible">可见编号集合。</param>
    private static void AddAncestors(ProcessInfo process, Dictionary<int, ProcessInfo> byId, HashSet<int> visible)
    {
        HashSet<int> visited = new HashSet<int>();
        int parentId = process.ParentProcessId;
        while (parentId > 0 && visited.Add(parentId))
        {
            ProcessInfo? parent;
            if (!byId.TryGetValue(parentId, out parent))
            {
                break;
            }
            visible.Add(parentId);
            parentId = parent.ParentProcessId;
        }
    }
}
