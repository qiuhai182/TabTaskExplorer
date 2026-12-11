using System;
using System.Collections.Generic;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>泄漏提示忽略规则：优先按完整可执行文件路径，路径未知时按进程名。</summary>
public static class ProcessLeakIgnorePolicy
{
    /// <summary>取得进程的稳定忽略键；路径可用时不同目录的同名程序互不影响。</summary>
    /// <param name="process">进程信息。</param>
    /// <returns>忽略键。</returns>
    public static string GetKey(ProcessInfo process)
    {
        if (!string.IsNullOrWhiteSpace(process.ExecutablePath))
        {
            return "path:" + process.ExecutablePath.Trim();
        }
        return "name:" + (process.Name ?? string.Empty).Trim();
    }

    /// <summary>判断提示是否已被忽略；路径和名称规则任一命中即忽略。</summary>
    /// <param name="finding">泄漏提示。</param>
    /// <param name="ignoredKeys">已忽略键集合。</param>
    /// <returns>应隐藏提示为 true。</returns>
    public static bool IsIgnored(ProcessLeakFinding finding, ISet<string> ignoredKeys)
    {
        if (ignoredKeys == null || ignoredKeys.Count == 0)
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(finding.ExecutablePath)
            && ignoredKeys.Contains("path:" + finding.ExecutablePath.Trim()))
        {
            return true;
        }
        return ignoredKeys.Contains("name:" + (finding.Name ?? string.Empty).Trim());
    }

    /// <summary>从持久化字符串恢复忽略集合，忽略空行并去除首尾空白。</summary>
    /// <param name="saved">已保存的忽略键。</param>
    /// <returns>不区分大小写的键集合。</returns>
    public static HashSet<string> Parse(IEnumerable<string>? saved)
    {
        HashSet<string> result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (saved == null)
        {
            return result;
        }
        foreach (string key in saved)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                result.Add(key.Trim());
            }
        }
        return result;
    }
}
