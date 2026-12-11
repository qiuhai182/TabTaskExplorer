using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Platform.Windows;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>Windows 进程控制实测：只操作系统创建的临时 ping 进程，结束后保证清理。</summary>
public class WindowsProcessControlTests
{
    [Fact]
    public void 临时进程的实例核对优先级亲和性暂停恢复与结束均安全生效()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        ProcessStartInfo startInfo = new ProcessStartInfo
        {
            FileName = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ping.exe"),
            Arguments = "-n 600 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using Process process = Process.Start(startInfo)!;
        DateTime startTime = process.StartTime;
        WindowsProcessProvider provider = new WindowsProcessProvider();
        WindowsProcessDetailService detail = new WindowsProcessDetailService();
        WindowsProcessControlService control = new WindowsProcessControlService(provider, detail);
        try
        {
            ProcessInfo? current = WaitForProcess(provider, process.Id);
            Assert.NotNull(current);
            Assert.True(current!.StartTime.HasValue);

            ProcessOperationResult mismatch = control.Terminate(process.Id, startTime.AddSeconds(1), false);
            Assert.False(mismatch.Success);
            Assert.False(process.HasExited, "启动时间不匹配时必须拒绝结束进程");

            ProcessOperationResult priority = control.SetPriority(process.Id, startTime, ProcessPriorityLevel.BelowNormal);
            Assert.True(priority.Success, priority.Message);

            ProcessOperationResult efficiencyOn = control.SetEfficiencyMode(process.Id, startTime, true);
            Assert.True(efficiencyOn.Success, efficiencyOn.Message);
            ProcessOperationResult efficiencyOff = control.SetEfficiencyMode(process.Id, startTime, false);
            Assert.True(efficiencyOff.Success, efficiencyOff.Message);

            ProcessDetail? detailInfo = detail.GetDetail(process.Id);
            if (detailInfo != null && detailInfo.AffinityMask > 0)
            {
                long originalMask = detailInfo.AffinityMask;
                long singleCoreMask = originalMask & -originalMask;
                ProcessOperationResult affinity = control.SetAffinity(process.Id, startTime, singleCoreMask);
                Assert.True(affinity.Success, affinity.Message);
                Assert.True(detail.SetProcessorAffinity(process.Id, originalMask));
            }

            ProcessOperationResult suspended = control.SetSuspended(process.Id, startTime, true);
            Assert.True(suspended.Success, suspended.Message);
            ProcessOperationResult resumed = control.SetSuspended(process.Id, startTime, false);
            Assert.True(resumed.Success, resumed.Message);

            ProcessOperationResult terminated = control.Terminate(process.Id, startTime, false);
            Assert.True(terminated.Success, terminated.Message);
            process.WaitForExit(5000);
            Assert.True(process.HasExited);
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
                // 清理失败时不掩盖测试主体结果
            }
        }
    }

    /// <summary>等待进程出现在工具帮助快照中，最多约三秒。</summary>
    /// <param name="provider">进程提供者。</param>
    /// <param name="processId">进程编号。</param>
    /// <returns>进程信息；超时为 null。</returns>
    private static ProcessInfo? WaitForProcess(IProcessProvider provider, int processId)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            IReadOnlyList<ProcessInfo> processes = provider.ListProcesses();
            ProcessInfo? found = processes.FirstOrDefault(delegate(ProcessInfo item) { return item.ProcessId == processId; });
            if (found != null && found.StartTime.HasValue)
            {
                return found;
            }
            System.Threading.Thread.Sleep(150);
        }
        return null;
    }
}
