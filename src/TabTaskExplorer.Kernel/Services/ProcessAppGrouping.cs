using System;
using System.Collections.Generic;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>应用分组：同一可执行文件路径的多个进程合并为一个应用组；路径缺失时退化为进程名。</summary>
public sealed class ProcessAppGroup
{
    /// <summary>稳定分组键（完整路径或进程名）。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>显示名称：文件描述优先，其次进程名。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>组内进程。</summary>
    public List<ProcessInfo> Processes { get; } = new List<ProcessInfo>();

    /// <summary>内存合计（字节）。</summary>
    public long MemoryBytes { get; set; }

    /// <summary>处理器占用合计百分比；缺少采样时为 null。</summary>
    public double? CpuPercent { get; set; }
}

/// <summary>应用分组规则与汇总。</summary>
public static class ProcessAppGrouping
{
    /// <summary>取得进程的稳定应用组键：优先可执行文件完整路径，缺失时退化为进程名。</summary>
    /// <param name="process">进程信息。</param>
    /// <returns>带来源前缀的分组键。</returns>
    public static string GetGroupKey(ProcessInfo process)
    {
        if (!string.IsNullOrWhiteSpace(process.ExecutablePath))
        {
            return "path:" + process.ExecutablePath;
        }
        return "name:" + (process.Name ?? string.Empty);
    }

    /// <summary>按应用合并进程；不同目录的同名程序不会合并。</summary>
    /// <param name="processes">可见进程。</param>
    /// <param name="cpuUsageByProcessId">本轮 CPU 占用；没有可为空。</param>
    /// <returns>按名称自然排序的应用组。</returns>
    public static IReadOnlyList<ProcessAppGroup> Build(
        IReadOnlyList<ProcessInfo> processes,
        IReadOnlyDictionary<int, double>? cpuUsageByProcessId)
    {
        Dictionary<string, ProcessAppGroup> groups = new Dictionary<string, ProcessAppGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (ProcessInfo process in processes)
        {
            string key = GetGroupKey(process);
            ProcessAppGroup? group;
            if (!groups.TryGetValue(key, out group))
            {
                group = new ProcessAppGroup();
                group.Key = key;
                string description = process.Description ?? string.Empty;
                group.Name = string.IsNullOrWhiteSpace(description) ? (process.Name ?? string.Empty) : description;
                groups[key] = group;
            }
            group.Processes.Add(process);
            group.MemoryBytes += process.MemoryBytes;
        }
        List<ProcessAppGroup> result = new List<ProcessAppGroup>(groups.Values);
        foreach (ProcessAppGroup group in result)
        {
            double cpuTotal = 0;
            bool hasCpu = false;
            if (cpuUsageByProcessId != null)
            {
                foreach (ProcessInfo process in group.Processes)
                {
                    double value;
                    if (cpuUsageByProcessId.TryGetValue(process.ProcessId, out value))
                    {
                        cpuTotal += value;
                        hasCpu = true;
                    }
                }
            }
            group.CpuPercent = hasCpu ? Math.Min(100, cpuTotal) : (double?)null;
        }
        result.Sort(delegate(ProcessAppGroup left, ProcessAppGroup right)
        {
            return ListTextPolicy.NaturalCompare(left.Name, right.Name);
        });
        return result;
    }
}
