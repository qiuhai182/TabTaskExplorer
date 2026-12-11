using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Platform.Windows;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>Windows 进程诊断实测：只操作临时 ping 进程，转储写入 output 目录并清理测试进程。</summary>
public class WindowsProcessDiagnosticTests
{
    [Fact]
    public void 临时进程详情模块与转储可读取且调试器命令保留进程编号()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
        ProcessStartInfo startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(systemDirectory, "ping.exe"),
            Arguments = "-n 600 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using Process process = Process.Start(startInfo)!;
        try
        {
            System.Threading.Thread.Sleep(800);
            WindowsProcessDetailService detailService = new WindowsProcessDetailService();
            ProcessDetail? detail = detailService.GetDetail(process.Id);
            Assert.NotNull(detail);
            Assert.True(detail!.ThreadCount > 0);
            Assert.True(detail.HandleCount > 0);
            Assert.True(detail.SessionId.HasValue);

            IReadOnlyList<string> modules;
            string moduleMessage;
            bool modulesRead = detailService.TryGetModules(process.Id, out modules, out moduleMessage);
            Assert.True(modulesRead, moduleMessage);
            Assert.NotEmpty(modules);

            string outputDirectory = Path.Combine(RepositoryOutputDirectory(), "ProcessDumps");
            WindowsProcessDiagnosticService diagnostic = new WindowsProcessDiagnosticService(outputDirectory);
            ProcessOperationResult dump = diagnostic.CreateDump(process.Id, process.MainModule?.FileName ?? "ping.exe", outputDirectory);
            Assert.True(dump.Success, dump.Message);
            string filePath = ExtractDumpPath(dump.Message);
            Assert.True(File.Exists(filePath), dump.Message);
            Assert.True(new FileInfo(filePath).Length > 0);
            byte[] header = new byte[4];
            using (FileStream stream = File.OpenRead(filePath))
            {
                Assert.Equal(4, stream.Read(header, 0, 4));
            }
            Assert.Equal('M', (char)header[0]);
            Assert.Equal('D', (char)header[1]);
            Assert.Equal('M', (char)header[2]);
            Assert.Equal('P', (char)header[3]);

            string command = WindowsProcessDiagnosticService.BuildDebuggerCommandLine(
                "\"C:\\Tools\\dbg.exe\" -p %ld -e %ld", 1234);
            Assert.Contains("-p 1234", command);
            Assert.Contains("-e 0", command);
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    process.WaitForExit(5000);
                }
            }
            catch
            {
                // 清理失败不掩盖测试结果。
            }
        }
    }

    [Fact]
    public void 凭据进程和系统进程转储被明确拒绝()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        WindowsProcessDiagnosticService service = new WindowsProcessDiagnosticService(Path.GetTempPath());
        ProcessOperationResult system = service.CreateDump(4, "System", Path.GetTempPath());
        Assert.False(system.Success);
        ProcessOperationResult credentials = service.CreateDump(999999, "C:\\Windows\\System32\\lsass.exe", Path.GetTempPath());
        Assert.False(credentials.Success);
        Assert.Contains("凭据", credentials.Message);
    }

    /// <summary>从“已创建内存转储：路径 大小=”中取出完整路径。</summary>
    private static string ExtractDumpPath(string message)
    {
        const string prefix = "已创建内存转储：";
        int start = message.IndexOf(prefix, StringComparison.Ordinal);
        Assert.Equal(0, start);
        int pathStart = start + prefix.Length;
        int sizeIndex = message.LastIndexOf(" 大小=", StringComparison.Ordinal);
        Assert.True(sizeIndex > pathStart);
        return message.Substring(pathStart, sizeIndex - pathStart);
    }

    /// <summary>从测试程序位置向上寻找仓库 output；找不到时使用当前目录 output。</summary>
    private static string RepositoryOutputDirectory()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".trae")))
            {
                return Path.Combine(directory.FullName, "output");
            }
            directory = directory.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "output");
    }
}
