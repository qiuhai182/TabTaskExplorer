using System;
using System.Collections.Generic;
using System.Text;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>进程复制字段：与 Argus 右键复制菜单对应。</summary>
public enum ProcessCopyField
{
    /// <summary>显示名称。</summary>
    Name,

    /// <summary>映像名称。</summary>
    ImageName,

    /// <summary>进程编号。</summary>
    ProcessId,

    /// <summary>可执行文件路径。</summary>
    ExecutablePath,

    /// <summary>命令行。</summary>
    CommandLine,

    /// <summary>多行详情。</summary>
    Details
}

/// <summary>生成可直接写入剪贴板的进程文本，每行一个进程。</summary>
public static class ProcessCopyPolicy
{
    /// <summary>复制指定字段。</summary>
    /// <param name="processes">进程列表。</param>
    /// <param name="field">字段。</param>
    /// <returns>多行文本；详情字段包含名称、PID、路径、启动时间与用户。</returns>
    public static string Build(IEnumerable<ProcessInfo> processes, ProcessCopyField field)
    {
        if (processes == null)
        {
            return string.Empty;
        }
        StringBuilder builder = new StringBuilder();
        foreach (ProcessInfo process in processes)
        {
            string value;
            if (field == ProcessCopyField.Name)
            {
                value = process.Description.Length > 0 ? process.Description : process.Name;
            }
            else if (field == ProcessCopyField.ImageName)
            {
                value = process.Name;
            }
            else if (field == ProcessCopyField.ProcessId)
            {
                value = process.ProcessId.ToString();
            }
            else if (field == ProcessCopyField.ExecutablePath)
            {
                value = process.ExecutablePath;
            }
            else if (field == ProcessCopyField.CommandLine)
            {
                value = process.CommandLine;
            }
            else
            {
                value = "名称=" + process.Name + " 进程编号=" + process.ProcessId
                    + " 路径=" + process.ExecutablePath
                    + " 启动时间=" + (process.StartTime.HasValue ? process.StartTime.Value.ToString("yyyy-MM-dd HH:mm:ss") : "未知")
                    + " 用户=" + process.UserName;
            }
            builder.AppendLine(value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' '));
        }
        return builder.ToString().TrimEnd('\r', '\n');
    }
}
