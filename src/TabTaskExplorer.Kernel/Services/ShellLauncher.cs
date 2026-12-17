using System;
using System.Diagnostics;
using System.IO;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>本机文件与地址栏命令的启动辅助，统一处理环境变量和启动工作目录。</summary>
public static class ShellLauncher
{
    /// <summary>展开地址输入中的环境变量；空值保持空字符串。</summary>
    public static string ExpandPath(string? path)
    {
        return Environment.ExpandEnvironmentVariables((path ?? string.Empty).Trim());
    }

    /// <summary>
    /// 打开本机文件。程序和脚本的工作目录设为文件所在文件夹，与资源管理器双击一致；
    /// .ps1 显式交给 PowerShell，避免某些机器的默认关联是记事本编辑。
    /// </summary>
    public static Process? OpenFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("文件路径不能为空", nameof(filePath));
        }

        string sourcePath = File.Exists(filePath) ? filePath : ExpandPath(filePath);
        string fullPath = Path.GetFullPath(sourcePath);
        string fileDirectory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        string extension = Path.GetExtension(fullPath);
        if (OperatingSystem.IsWindows() && extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            string powerShell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            ProcessStartInfo powerShellInfo = new ProcessStartInfo
            {
                FileName = File.Exists(powerShell) ? powerShell : "powershell.exe",
                WorkingDirectory = fileDirectory,
                UseShellExecute = false,
            };
            powerShellInfo.ArgumentList.Add("-NoProfile");
            powerShellInfo.ArgumentList.Add("-ExecutionPolicy");
            powerShellInfo.ArgumentList.Add("Bypass");
            powerShellInfo.ArgumentList.Add("-File");
            powerShellInfo.ArgumentList.Add(fullPath);
            return Process.Start(powerShellInfo);
        }

        ProcessStartInfo startInfo = new ProcessStartInfo
        {
            FileName = fullPath,
            // 普通文档保持原有默认工作目录；只修正程序和脚本的当前目录语义。
            WorkingDirectory = IsProgramOrScript(extension) ? fileDirectory : string.Empty,
            UseShellExecute = true,
        };
        return Process.Start(startInfo);
    }

    /// <summary>把地址栏命令交给系统外壳；cmd、notepad 等裸命令由 ShellExecute 按系统规则解析。</summary>
    public static Process? StartCommand(string commandLine, string? workingDirectory, out string resolvedFileName)
    {
        CommandRunTarget target = CommandParser.SplitRunTarget((commandLine ?? string.Empty).Trim());
        string fileName = ExpandPath(target.FileName);
        string arguments = target.Arguments;
        if (fileName.Length == 0)
        {
            throw new ArgumentException("命令不能为空", nameof(commandLine));
        }

        string directory = string.IsNullOrWhiteSpace(workingDirectory)
            ? Environment.CurrentDirectory
            : workingDirectory!;
        string localCandidate = Path.Combine(directory, fileName);
        if (File.Exists(localCandidate))
        {
            fileName = Path.GetFullPath(localCandidate);
        }

        resolvedFileName = fileName;
        ProcessStartInfo startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = directory,
            UseShellExecute = true,
        };
        return Process.Start(startInfo);
    }

    /// <summary>判断文件是否属于本次需要修正工作目录的程序或脚本。</summary>
    public static bool IsProgramOrScript(string path)
    {
        string extension = Path.GetExtension(path);
        if (extension.Length == 0)
        {
            return !OperatingSystem.IsWindows();
        }

        string[] extensions =
        {
            ".exe", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".msc", ".py", ".pyw", ".sh",
        };
        foreach (string candidate in extensions)
        {
            if (extension.Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
