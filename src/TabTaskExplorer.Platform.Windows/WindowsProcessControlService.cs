using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>
/// Windows 进程控制：暂停/恢复使用 NtSuspendProcess/NtResumeProcess，
/// 效率模式使用 ProcessPowerThrottling 的 EcoQoS 执行速度限制，并在开启时保存原优先级、关闭时恢复。
/// 所有实例安全核对由 ProcessControlBase 完成。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsProcessControlService : ProcessControlBase
{
    /// <summary>ProcessPowerThrottling 信息类别。</summary>
    private const int ProcessPowerThrottling = 4;

    /// <summary>控制执行速度（EcoQoS）。</summary>
    private const uint PowerThrottlingExecutionSpeed = 0x1;

    /// <summary>开启效率模式前的优先级，按进程编号与启动时间保存，关闭时恢复，避免 PID 复用后误恢复。</summary>
    private readonly Dictionary<string, ProcessPriorityClass> originalPriorityClasses = new Dictionary<string, ProcessPriorityClass>(StringComparer.Ordinal);

    /// <summary>构造 Windows 进程控制服务。</summary>
    /// <param name="processProvider">进程枚举。</param>
    /// <param name="detailService">优先级与亲和性服务。</param>
    public WindowsProcessControlService(IProcessProvider processProvider, IProcessDetailService detailService)
        : base(processProvider, detailService)
    {
    }

    /// <summary>调用 NT 暂停或恢复。</summary>
    /// <param name="process">已核对进程。</param>
    /// <param name="suspended">是否暂停。</param>
    /// <returns>操作结果。</returns>
    protected override ProcessOperationResult SetSuspendedCore(ProcessInfo process, bool suspended)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation | ProcessSuspendResume, false, process.ProcessId);
            if (handle == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                return ProcessOperationResult.Fail((suspended ? "暂停进程失败：" : "恢复进程失败：")
                    + "进程编号=" + process.ProcessId + " 系统错误码=" + error, error, error == 5);
            }
            int status = suspended ? NtSuspendProcess(handle) : NtResumeProcess(handle);
            if (status != 0)
            {
                return ProcessOperationResult.Fail((suspended ? "暂停进程失败：" : "恢复进程失败：")
                    + "进程编号=" + process.ProcessId + " NT状态=0x" + status.ToString("X8"), status);
            }
            process.IsSuspended = suspended;
            return ProcessOperationResult.Ok((suspended ? "已暂停进程：" : "已恢复进程：") + "进程编号=" + process.ProcessId);
        }
        catch (Exception exception)
        {
            return ProcessOperationResult.Fail((suspended ? "暂停进程发生异常：" : "恢复进程发生异常：")
                + "进程编号=" + process.ProcessId + " 原因=" + exception.Message);
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
            }
        }
    }

    /// <summary>开启或关闭 EcoQoS，并同步降低/恢复优先级。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="enabled">是否开启。</param>
    /// <returns>操作结果。</returns>
    public override ProcessOperationResult SetEfficiencyMode(int processId, DateTime? expectedStartTime, bool enabled)
    {
        ProcessInfo? current = this.FindCurrent(processId);
        string? guardError = ProcessInstanceGuard.Verify(current, processId, expectedStartTime, true);
        if (guardError != null)
        {
            return ProcessOperationResult.Fail(guardError);
        }
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, processId);
            if (handle == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                return ProcessOperationResult.Fail("设置效率模式失败：进程编号=" + processId
                    + " 系统错误码=" + error, error, error == 5);
            }
            ProcessPowerThrottlingState state = new ProcessPowerThrottlingState();
            state.Version = 1;
            state.ControlMask = PowerThrottlingExecutionSpeed;
            state.StateMask = enabled ? PowerThrottlingExecutionSpeed : 0;
            bool setResult = SetProcessInformation(handle, ProcessPowerThrottling, ref state,
                Marshal.SizeOf(typeof(ProcessPowerThrottlingState)));
            if (!setResult)
            {
                int error = Marshal.GetLastWin32Error();
                return ProcessOperationResult.Fail("设置效率模式失败：进程编号=" + processId
                    + " 系统错误码=" + error, error, error == 5);
            }

            string identityKey = processId + "|" + current!.StartTime!.Value.ToUniversalTime().Ticks;
            if (enabled)
            {
                try
                {
                    using Process process = Process.GetProcessById(processId);
                    if (!this.originalPriorityClasses.ContainsKey(identityKey))
                    {
                        this.originalPriorityClasses[identityKey] = process.PriorityClass;
                    }
                    process.PriorityClass = ProcessPriorityClass.Idle;
                }
                catch
                {
                    // EcoQoS 已生效；优先级降低失败只记录为部分成功，不回滚已成功的电源节流。
                    return ProcessOperationResult.Ok("已开启效率模式的 EcoQoS 节能限制，但降低优先级失败：进程编号=" + processId);
                }
            }
            else if (this.originalPriorityClasses.TryGetValue(identityKey, out ProcessPriorityClass original))
            {
                try
                {
                    using Process process = Process.GetProcessById(processId);
                    process.PriorityClass = original;
                }
                catch
                {
                    // 恢复优先级失败不影响 EcoQoS 已关闭的事实，交由用户在进程页手动调整。
                }
                this.originalPriorityClasses.Remove(identityKey);
            }
            current.EfficiencyMode = enabled;
            return ProcessOperationResult.Ok((enabled ? "已开启效率模式：" : "已关闭效率模式：") + "进程编号=" + processId);
        }
        catch (Exception exception)
        {
            return ProcessOperationResult.Fail("设置效率模式发生异常：进程编号=" + processId + " 原因=" + exception.Message);
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
            }
        }
    }

    /// <summary>电源节流状态结构。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    private const int ProcessSetInformation = 0x0200;
    private const int ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessSuspendResume = 0x0800;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr processHandle, int processInformationClass,
        ref ProcessPowerThrottlingState processInformation, int processInformationSize);
}
