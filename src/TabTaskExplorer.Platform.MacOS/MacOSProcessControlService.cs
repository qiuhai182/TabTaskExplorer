using System;
using System.Runtime.InteropServices;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.Platform.MacOS;

/// <summary>macOS 进程控制：SIGSTOP/SIGCONT 暂停恢复；效率模式没有通用等价物，明确返回不支持。</summary>
public sealed class MacOSProcessControlService : ProcessControlBase
{
    private const int SigStop = 19;
    private const int SigCont = 18;

    /// <summary>构造 macOS 进程控制服务。</summary>
    /// <param name="processProvider">进程枚举。</param>
    /// <param name="detailService">优先级与亲和性服务。</param>
    public MacOSProcessControlService(IProcessProvider processProvider, IProcessDetailService detailService)
        : base(processProvider, detailService)
    {
    }

    /// <summary>向目标进程发送停止或继续信号。</summary>
    /// <param name="process">已核对进程。</param>
    /// <param name="suspended">是否暂停。</param>
    /// <returns>操作结果。</returns>
    protected override ProcessOperationResult SetSuspendedCore(ProcessInfo process, bool suspended)
    {
        int signal = suspended ? SigStop : SigCont;
        if (kill(process.ProcessId, signal) != 0)
        {
            int error = Marshal.GetLastWin32Error();
            return ProcessOperationResult.Fail((suspended ? "暂停进程失败：" : "恢复进程失败：")
                + "进程编号=" + process.ProcessId + " 系统错误码=" + error, error, error == 1 || error == 13);
        }
        process.IsSuspended = suspended;
        return ProcessOperationResult.Ok((suspended ? "已暂停进程：" : "已恢复进程：") + "进程编号=" + process.ProcessId);
    }

    [DllImport("libSystem", SetLastError = true)]
    private static extern int kill(int processId, int signal);
}
