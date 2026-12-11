using System;
using System.Collections.Generic;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 进程控制的跨平台公共流程：重新采样、实例核对、结束树编号收集、优先级与亲和性委托。
/// 平台只需实现真正的暂停/恢复和可选效率模式，避免三平台各自复制安全校验。
/// </summary>
public abstract class ProcessControlBase : IProcessControlService
{
    /// <summary>进程枚举提供者。</summary>
    protected readonly IProcessProvider ProcessProvider;

    /// <summary>优先级与亲和性服务。</summary>
    protected readonly IProcessDetailService DetailService;

    /// <summary>初始化公共控制流程。</summary>
    /// <param name="processProvider">进程枚举。</param>
    /// <param name="detailService">详情与调节。</param>
    protected ProcessControlBase(IProcessProvider processProvider, IProcessDetailService detailService)
    {
        this.ProcessProvider = processProvider;
        this.DetailService = detailService;
    }

    /// <summary>结束进程或进程树。</summary>
    /// <param name="processId">目标编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="tree">是否包含后代。</param>
    /// <returns>成功或部分成功的详细结果。</returns>
    public virtual ProcessOperationResult Terminate(int processId, DateTime? expectedStartTime, bool tree)
    {
        IReadOnlyList<ProcessInfo> snapshot = tree
            ? this.ProcessProvider.ListProcesses()
            : new ProcessInfo[0];
        ProcessInfo? target = tree ? Find(snapshot, processId) : this.ProcessProvider.FindProcess(processId);
        string? guardError = ProcessInstanceGuard.Verify(target, processId, expectedStartTime, true);
        if (guardError != null)
        {
            return ProcessOperationResult.Fail(guardError);
        }
        IReadOnlyList<int> ids = tree
            ? ProcessTreeRules.CollectWithDescendants(snapshot, processId)
            : new int[] { processId };
        int successCount = 0;
        List<int> failedIds = new List<int>();
        foreach (int id in ids)
        {
            if (this.ProcessProvider.Terminate(id))
            {
                successCount++;
            }
            else
            {
                failedIds.Add(id);
            }
        }
        if (failedIds.Count == 0)
        {
            return ProcessOperationResult.Ok("已结束 " + successCount + " 个进程");
        }
        return ProcessOperationResult.Fail("结束进程完成：成功=" + successCount + " 失败=" + failedIds.Count
            + " 失败编号=" + string.Join(",", failedIds));
    }

    /// <summary>暂停或恢复进程。</summary>
    /// <param name="processId">编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="suspended">是否暂停。</param>
    /// <returns>操作结果。</returns>
    public ProcessOperationResult SetSuspended(int processId, DateTime? expectedStartTime, bool suspended)
    {
        ProcessInfo? current = this.FindCurrent(processId);
        string? guardError = ProcessInstanceGuard.Verify(current, processId, expectedStartTime, true);
        if (guardError != null)
        {
            return ProcessOperationResult.Fail(guardError);
        }
        return this.SetSuspendedCore(current!, suspended);
    }

    /// <summary>设置效率模式；默认平台不支持。</summary>
    /// <param name="processId">编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="enabled">是否开启。</param>
    /// <returns>不支持或平台实现的结果。</returns>
    public virtual ProcessOperationResult SetEfficiencyMode(int processId, DateTime? expectedStartTime, bool enabled)
    {
        return ProcessOperationResult.Unsupported("当前平台不支持效率模式：进程编号=" + processId);
    }

    /// <summary>设置优先级并核对实例。</summary>
    /// <param name="processId">编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="level">优先级。</param>
    /// <returns>操作结果。</returns>
    public ProcessOperationResult SetPriority(int processId, DateTime? expectedStartTime, ProcessPriorityLevel level)
    {
        ProcessInfo? current = this.FindCurrent(processId);
        string? guardError = ProcessInstanceGuard.Verify(current, processId, expectedStartTime, true);
        if (guardError != null)
        {
            return ProcessOperationResult.Fail(guardError);
        }
        if (!this.DetailService.SetPriorityLevel(processId, level))
        {
            return ProcessOperationResult.Fail("设置优先级失败：进程编号=" + processId + " 目标级别=" + level, 0, true);
        }
        return ProcessOperationResult.Ok("已设置优先级：进程编号=" + processId + " 级别=" + level);
    }

    /// <summary>设置亲和性并核对实例。</summary>
    /// <param name="processId">编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="affinityMask">CPU 掩码。</param>
    /// <returns>操作结果。</returns>
    public ProcessOperationResult SetAffinity(int processId, DateTime? expectedStartTime, long affinityMask)
    {
        ProcessInfo? current = this.FindCurrent(processId);
        string? guardError = ProcessInstanceGuard.Verify(current, processId, expectedStartTime, true);
        if (guardError != null)
        {
            return ProcessOperationResult.Fail(guardError);
        }
        if (!this.DetailService.SetProcessorAffinity(processId, affinityMask))
        {
            return ProcessOperationResult.Fail("设置 CPU 亲和性失败：进程编号=" + processId + " 掩码=" + affinityMask, 0, true);
        }
        return ProcessOperationResult.Ok("已设置 CPU 亲和性：进程编号=" + processId + " 掩码=" + affinityMask);
    }

    /// <summary>平台实现暂停/恢复。</summary>
    /// <param name="process">已核对的当前进程。</param>
    /// <param name="suspended">是否暂停。</param>
    /// <returns>操作结果。</returns>
    protected abstract ProcessOperationResult SetSuspendedCore(ProcessInfo process, bool suspended);

    /// <summary>重新枚举并查找指定进程。</summary>
    /// <param name="processId">编号。</param>
    /// <returns>当前进程；不存在为 null。</returns>
    protected ProcessInfo? FindCurrent(int processId)
    {
        return this.ProcessProvider.FindProcess(processId);
    }

    /// <summary>在快照中查找编号。</summary>
    /// <param name="processes">快照。</param>
    /// <param name="processId">编号。</param>
    /// <returns>进程或 null。</returns>
    private static ProcessInfo? Find(IReadOnlyList<ProcessInfo> processes, int processId)
    {
        foreach (ProcessInfo process in processes)
        {
            if (process.ProcessId == processId)
            {
                return process;
            }
        }
        return null;
    }
}
