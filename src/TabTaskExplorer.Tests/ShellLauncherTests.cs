using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>本机文件与地址栏命令的启动目录测试。</summary>
public class ShellLauncherTests
{
    [Theory]
    [InlineData("cmd")]
    [InlineData("%COMSPEC%")]
    public void StartCommand_UsesCurrentFolderAsWorkingDirectory(string command)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string directory = CreateTemporaryDirectory();
        string output = Path.Combine(directory, "cwd.txt");
        try
        {
            Process? process = ShellLauncher.StartCommand(
                command + " /d /c cd > \"" + output + "\"", directory, out string resolved);
            Assert.NotNull(process);
            Assert.False(string.IsNullOrWhiteSpace(resolved));
            process!.WaitForExit(10000);
            string actual = WaitForFileContent(output);
            Assert.Equal(Path.GetFullPath(directory).TrimEnd('\\'), actual.Trim().TrimEnd('\r', '\n'));
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public void OpenFile_SetsBatchFolderAsWorkingDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string directory = CreateTemporaryDirectory();
        string output = Path.Combine(directory, "script-cwd.txt");
        string script = Path.Combine(directory, "probe.cmd");
        try
        {
            File.WriteAllText(script, "@echo off\r\ncd > \"" + output + "\"\r\n", System.Text.Encoding.Default);
            using Process? process = ShellLauncher.OpenFile(script);
            process?.WaitForExit(10000);
            string actual = WaitForFileContent(output);
            Assert.Equal(Path.GetFullPath(directory).TrimEnd('\\'), actual.Trim().TrimEnd('\r', '\n'));
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    [Fact]
    public void OpenFile_RunsPowerShellScriptFromItsOwnFolder()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string directory = CreateTemporaryDirectory();
        string output = Path.Combine(directory, "ps-cwd.txt");
        string script = Path.Combine(directory, "probe.ps1");
        try
        {
            string quotedOutput = output.Replace("'", "''");
            File.WriteAllText(script,
                "Set-Content -LiteralPath '" + quotedOutput + "' -Value (Get-Location).Path -Encoding UTF8\r\n",
                new System.Text.UTF8Encoding(true));
            using Process? process = ShellLauncher.OpenFile(script);
            process?.WaitForExit(15000);
            string actual = WaitForFileContent(output);
            Assert.Equal(Path.GetFullPath(directory).TrimEnd('\\'), actual.Trim().TrimEnd('\r', '\n'));
        }
        finally
        {
            TryDeleteDirectory(directory);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "tte-shell-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WaitForFileContent(string path)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (File.Exists(path))
            {
                try
                {
                    string text = File.ReadAllText(path);
                    if (text.Trim().Length > 0)
                    {
                        return text;
                    }
                }
                catch (IOException)
                {
                    // 子进程可能仍在写入，稍后重试。
                }
            }
            Thread.Sleep(100);
        }
        Assert.Fail("等待进程写出的工作目录超时：" + path);
        return string.Empty;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, true);
        }
        catch (IOException)
        {
            // 测试进程刚退出时句柄可能尚未完全释放，临时目录留给系统清理。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }
}
