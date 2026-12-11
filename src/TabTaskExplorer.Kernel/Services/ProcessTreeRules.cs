using System.Collections.Generic;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>进程树操作规则：收集进程的全部后代，供结束进程树使用。</summary>
public static class ProcessTreeRules
{
    /// <summary>返回目标进程及其全部后代的编号；父进程缺失或成环时不会漏掉已访问节点，也不会无限递归。</summary>
    /// <param name="processes">当前进程快照。</param>
    /// <param name="rootProcessId">根进程编号。</param>
    /// <returns>按“先父后子”顺序排列的编号；目标不存在时为空。</returns>
    public static IReadOnlyList<int> CollectWithDescendants(IReadOnlyList<ProcessInfo> processes, int rootProcessId)
    {
        Dictionary<int, List<int>> children = new Dictionary<int, List<int>>();
        bool rootExists = false;
        foreach (ProcessInfo process in processes)
        {
            if (process.ProcessId == rootProcessId)
            {
                rootExists = true;
            }
            if (process.ParentProcessId <= 0 || process.ParentProcessId == process.ProcessId)
            {
                continue;
            }
            List<int>? list;
            if (!children.TryGetValue(process.ParentProcessId, out list))
            {
                list = new List<int>();
                children[process.ParentProcessId] = list;
            }
            list.Add(process.ProcessId);
        }
        List<int> result = new List<int>();
        if (!rootExists)
        {
            return result;
        }
        HashSet<int> visited = new HashSet<int>();
        Append(rootProcessId, children, visited, result);
        return result;
    }

    /// <summary>深度优先追加节点。</summary>
    /// <param name="processId">当前编号。</param>
    /// <param name="children">父子映射。</param>
    /// <param name="visited">已访问集合。</param>
    /// <param name="result">输出列表。</param>
    private static void Append(int processId, Dictionary<int, List<int>> children, HashSet<int> visited, List<int> result)
    {
        if (!visited.Add(processId))
        {
            return;
        }
        result.Add(processId);
        List<int>? list;
        if (!children.TryGetValue(processId, out list))
        {
            return;
        }
        foreach (int child in list)
        {
            Append(child, children, visited, result);
        }
    }
}
