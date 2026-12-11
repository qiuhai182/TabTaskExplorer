using System;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>进程名称排序时的三大分组，顺序与 Windows 任务管理器一致。</summary>
public enum ProcessListGroup
{
    /// <summary>拥有任务栏窗口的应用。</summary>
    Applications = 0,

    /// <summary>普通后台进程。</summary>
    Background = 1,

    /// <summary>位于 Windows 系统目录的进程及系统进程。</summary>
    Windows = 2
}

/// <summary>进程分组规则：只依赖公开字段，桌面与网页得到相同分组。</summary>
public static class ProcessListGrouping
{
    /// <summary>按窗口标题、可执行路径和系统目录判定分组。</summary>
    /// <param name="executablePath">可执行文件完整路径，未知可为空。</param>
    /// <param name="windowTitle">可见主窗口标题；空字符串视为没有任务栏窗口。</param>
    /// <param name="windowsDirectory">Windows 目录；非 Windows 平台传空。</param>
    /// <returns>所属分组。</returns>
    public static ProcessListGroup Classify(string? executablePath, string? windowTitle, string? windowsDirectory)
    {
        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            return ProcessListGroup.Applications;
        }
        if (!string.IsNullOrWhiteSpace(executablePath) && !string.IsNullOrWhiteSpace(windowsDirectory))
        {
            string fullPath = executablePath;
            string fullWindows = windowsDirectory;
            try
            {
                fullPath = System.IO.Path.GetFullPath(executablePath);
                fullWindows = System.IO.Path.GetFullPath(windowsDirectory);
            }
            catch (Exception)
            {
                // 路径含非法字符时退回字符串前缀比较，不影响进程列表展示。
            }
            if (fullPath.StartsWith(fullWindows.TrimEnd(System.IO.Path.DirectorySeparatorChar)
                + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return ProcessListGroup.Windows;
            }
        }
        return ProcessListGroup.Background;
    }

    /// <summary>获取分组的中文标题。</summary>
    /// <param name="group">分组。</param>
    /// <returns>界面显示名称。</returns>
    public static string Title(ProcessListGroup group)
    {
        if (group == ProcessListGroup.Applications)
        {
            return "应用";
        }
        if (group == ProcessListGroup.Windows)
        {
            return "Windows 进程";
        }
        return "后台进程";
    }
}
