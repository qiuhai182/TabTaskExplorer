using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>Windows 进程诊断：资源管理器定位、完整内存转储和 AeDebug 注册调试器。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessDiagnosticService : IProcessDiagnosticService
{
    private readonly string defaultDumpDirectory;

    /// <summary>创建诊断服务；转储目录由组合根指定，统一放入项目 output 目录。</summary>
    /// <param name="defaultDumpDirectory">未显式传入目录时使用的转储目录。</param>
    public WindowsProcessDiagnosticService(string defaultDumpDirectory)
    {
        this.defaultDumpDirectory = defaultDumpDirectory;
    }

    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmOperation = 0x0008;

    /// <summary>完整内存、内存信息、线程信息、卸载模块和不可访问内存忽略标志。</summary>
    private const int MiniDumpWithFullMemory = 0x00000002;
    private const int MiniDumpWithHandleData = 0x00000004;
    private const int MiniDumpWithFullMemoryInfo = 0x00000800;
    private const int MiniDumpWithThreadInfo = 0x00001000;
    private const int MiniDumpWithUnloadedModules = 0x00000020;
    private const int MiniDumpIgnoreInaccessibleMemory = 0x00020000;

    private const int DumpType = MiniDumpWithFullMemory | MiniDumpWithHandleData
        | MiniDumpWithFullMemoryInfo | MiniDumpWithThreadInfo
        | MiniDumpWithUnloadedModules | MiniDumpIgnoreInaccessibleMemory;

    /// <inheritdoc />
    public bool CanOpenFileLocation
    {
        get { return true; }
    }

    /// <inheritdoc />
    public bool CanCreateDump
    {
        get { return true; }
    }

    /// <inheritdoc />
    public bool CanAttachDebugger
    {
        get { return true; }
    }

    /// <inheritdoc />
    public ProcessOperationResult OpenFileLocation(int processId, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return ProcessOperationResult.Fail("无法定位文件：进程可执行文件路径未知或已不存在 进程编号=" + processId);
        }
        try
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + executablePath + "\"",
                UseShellExecute = true
            };
            Process.Start(startInfo);
            return ProcessOperationResult.Ok("已在资源管理器中定位：" + executablePath);
        }
        catch (Exception exception)
        {
            return ProcessOperationResult.Fail("打开文件位置失败：" + exception.Message);
        }
    }

    /// <inheritdoc />
    public ProcessOperationResult CreateDump(int processId, string executablePath, string destinationDirectory)
    {
        if (processId == 0 || processId == 4)
        {
            return ProcessOperationResult.Fail("系统空闲进程和 System 没有可转储的用户态内存，已拒绝");
        }
        string imageName = GetImageName(executablePath);
        if (string.Equals(imageName, "lsass.exe", StringComparison.OrdinalIgnoreCase))
        {
            return ProcessOperationResult.Fail("lsass 保存系统登录凭据，为避免安全软件拦截和凭据暴露，已拒绝转储");
        }
        if (string.IsNullOrWhiteSpace(destinationDirectory))
        {
            destinationDirectory = this.defaultDumpDirectory;
        }
        try
        {
            Directory.CreateDirectory(destinationDirectory);
            string filePath = ReserveDumpPath(destinationDirectory, imageName);
            using FileStream stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            IntPtr processHandle = OpenProcess(ProcessQueryInformation | ProcessVmRead | ProcessVmOperation, false, processId);
            if (processHandle == IntPtr.Zero)
            {
                int errorCode = Marshal.GetLastWin32Error();
                TryDeleteFile(filePath);
                return DumpFailure(errorCode, processId);
            }
            try
            {
                bool written = MiniDumpWriteDump(processHandle, (uint)processId, stream.SafeFileHandle.DangerousGetHandle(),
                    (MINIDUMP_TYPE)DumpType, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (!written)
                {
                    int errorCode = Marshal.GetLastWin32Error();
                    stream.Close();
                    TryDeleteFile(filePath);
                    return DumpFailure(errorCode, processId);
                }
            }
            finally
            {
                CloseHandle(processHandle);
            }
            FileInfo info = new FileInfo(filePath);
            return ProcessOperationResult.Ok("已创建内存转储：" + filePath + " 大小=" + FormatBytes(info.Length));
        }
        catch (Exception exception)
        {
            return ProcessOperationResult.Fail("创建内存转储失败：" + exception.Message);
        }
    }

    /// <inheritdoc />
    public ProcessOperationResult AttachDebugger(int processId, string executablePath)
    {
        if (processId == 0 || processId == 4)
        {
            return ProcessOperationResult.Fail("系统空闲进程和 System 不能附加调试器，已拒绝");
        }
        string imageName = GetImageName(executablePath);
        if (IsEssentialImage(imageName))
        {
            return ProcessOperationResult.Fail("为避免调试暂停导致屏幕或本程序停止响应，已阻止调试 " + imageName);
        }
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AeDebug");
            string? template = key?.GetValue("Debugger") as string;
            if (string.IsNullOrWhiteSpace(template) || !template.Contains("%"))
            {
                return ProcessOperationResult.Fail("系统未注册可用的实时调试器；请先安装并注册 Visual Studio 或 WinDbg");
            }
            string commandLine = BuildDebuggerCommandLine(template, processId);
            string debuggerPath;
            string debuggerArguments;
            SplitDebuggerCommandLine(commandLine, out debuggerPath, out debuggerArguments);
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = debuggerPath,
                Arguments = debuggerArguments,
                UseShellExecute = false,
                CreateNoWindow = false
            };
            Process? debugger = Process.Start(startInfo);
            if (debugger == null)
            {
                return ProcessOperationResult.Fail("启动已注册调试器失败：系统未返回进程");
            }
            return ProcessOperationResult.Ok("已启动系统注册调试器，目标进程编号=" + processId
                + "；调试期间进程可能暂停，结束调试可能导致进程退出");
        }
        catch (Exception exception)
        {
            return ProcessOperationResult.Fail("启动调试器失败：" + exception.Message);
        }
    }

    /// <summary>把调试器命令行拆为可执行文件与参数；支持带引号的完整路径，不经过命令解释器。</summary>
    internal static void SplitDebuggerCommandLine(string commandLine, out string filePath, out string arguments)
    {
        string text = commandLine.Trim();
        if (text.StartsWith("\"", StringComparison.Ordinal))
        {
            int closingQuote = text.IndexOf('"', 1);
            if (closingQuote <= 1)
            {
                throw new ArgumentException("调试器命令行的引号路径不完整");
            }
            filePath = text.Substring(1, closingQuote - 1);
            arguments = text.Substring(closingQuote + 1).TrimStart();
            return;
        }
        int extension = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (extension > 0)
        {
            int end = extension + 4;
            filePath = text.Substring(0, end);
            arguments = text.Substring(end).TrimStart();
            return;
        }
        int space = text.IndexOf(' ');
        filePath = space < 0 ? text : text.Substring(0, space);
        arguments = space < 0 ? string.Empty : text.Substring(space + 1).TrimStart();
    }

    /// <summary>把 AeDebug 命令中的第一个进程编号占位替换为目标 PID，其余占位填 0。</summary>
    public static string BuildDebuggerCommandLine(string template, int processId)
    {
        StringBuilder result = new StringBuilder(template.Length + 16);
        bool replacedProcessId = false;
        for (int index = 0; index < template.Length; index++)
        {
            char current = template[index];
            if (current != '%' || index + 1 >= template.Length)
            {
                result.Append(current);
                continue;
            }
            int cursor = index + 1;
            if (template[cursor] == '%')
            {
                result.Append('%');
                index = cursor;
                continue;
            }
            while (cursor < template.Length && "-+ #0".IndexOf(template[cursor]) >= 0)
            {
                cursor++;
            }
            while (cursor < template.Length && char.IsDigit(template[cursor]))
            {
                cursor++;
            }
            while (cursor < template.Length && "lhI".IndexOf(template[cursor]) >= 0)
            {
                cursor++;
                while (cursor < template.Length && char.IsDigit(template[cursor]))
                {
                    cursor++;
                }
            }
            if (cursor >= template.Length)
            {
                result.Append(current);
                continue;
            }
            char conversion = template[cursor];
            if (conversion == 'd' || conversion == 'i' || conversion == 'u'
                || conversion == 'x' || conversion == 'X' || conversion == 'p')
            {
                result.Append(replacedProcessId ? "0" : processId.ToString());
                replacedProcessId = true;
                index = cursor;
                continue;
            }
            result.Append(template.Substring(index, cursor - index + 1));
            index = cursor;
        }
        if (!replacedProcessId)
        {
            throw new InvalidOperationException("AeDebug 调试器命令行没有进程编号参数");
        }
        return result.ToString();
    }

    /// <summary>生成不覆盖已有文件的转储路径。</summary>
    private static string ReserveDumpPath(string directory, string imageName)
    {
        string stem = Path.GetFileNameWithoutExtension(imageName);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "process";
        }
        for (int index = 1; index <= 1000; index++)
        {
            string fileName = index == 1 ? stem + ".DMP" : stem + " (" + index + ").DMP";
            string candidate = Path.Combine(directory, fileName);
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new IOException("转储文件编号已用完，请清理旧转储后重试");
    }

    /// <summary>把转储失败转换为包含错误码和权限建议的结果。</summary>
    private static ProcessOperationResult DumpFailure(int errorCode, int processId)
    {
        bool accessDenied = errorCode == 5;
        string message = "创建内存转储失败：进程编号=" + processId + " Win32错误码=" + errorCode
            + (accessDenied ? "；权限不足，请以管理员身份运行；受保护进程仍无法转储" : "；请确认进程仍在运行且磁盘空间充足");
        return ProcessOperationResult.Fail(message, errorCode, accessDenied);
    }

    /// <summary>从路径或默认值取得映像文件名。</summary>
    private static string GetImageName(string executablePath)
    {
        try
        {
            string name = Path.GetFileName(executablePath);
            return string.IsNullOrWhiteSpace(name) ? "process.exe" : name;
        }
        catch
        {
            return "process.exe";
        }
    }

    /// <summary>阻止调试会导致桌面、输入或本程序失效的关键映像。</summary>
    private static bool IsEssentialImage(string imageName)
    {
        return string.Equals(imageName, "explorer.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(imageName, "dwm.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(imageName, "csrss.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(imageName, "wininit.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(imageName, "services.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(imageName, "TabTaskExplorer.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatBytes(long bytes)
    {
        return (bytes / 1024.0 / 1024.0).ToString("F1") + " MB";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 保留失败现场由用户诊断；主错误仍返回给调用方。
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(
        IntPtr processHandle,
        uint processId,
        IntPtr fileHandle,
        MINIDUMP_TYPE dumpType,
        IntPtr exceptionParam,
        IntPtr userStreamParam,
        IntPtr callbackParam);

    private enum MINIDUMP_TYPE
    {
        MiniDumpWithFullMemory = 0x00000002
    }
}
