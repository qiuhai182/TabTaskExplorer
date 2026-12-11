using System;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>
/// 进程变更操作的统一入口。所有方法都带界面记录的启动时间，
/// 实现必须先核对 PID 实例，避免编号复用后误结束或误调节其他进程。
/// </summary>
public interface IProcessControlService
{
    /// <summary>结束进程；tree 为 true 时同时结束其全部后代。</summary>
    /// <param name="processId">目标进程编号。</param>
    /// <param name="expectedStartTime">界面记录的启动时间。</param>
    /// <param name="tree">是否结束进程树。</param>
    /// <returns>结构化操作结果。</returns>
    ProcessOperationResult Terminate(int processId, DateTime? expectedStartTime, bool tree);

    /// <summary>暂停或恢复进程。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="suspended">true 暂停，false 恢复。</param>
    /// <returns>操作结果。</returns>
    ProcessOperationResult SetSuspended(int processId, DateTime? expectedStartTime, bool suspended);

    /// <summary>开启或关闭效率模式；平台不支持时返回明确的不支持结果。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="enabled">是否开启。</param>
    /// <returns>操作结果。</returns>
    ProcessOperationResult SetEfficiencyMode(int processId, DateTime? expectedStartTime, bool enabled);

    /// <summary>设置优先级。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="level">目标优先级。</param>
    /// <returns>操作结果。</returns>
    ProcessOperationResult SetPriority(int processId, DateTime? expectedStartTime, ProcessPriorityLevel level);

    /// <summary>设置 CPU 亲和性。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="expectedStartTime">预期启动时间。</param>
    /// <param name="affinityMask">CPU 位掩码。</param>
    /// <returns>操作结果。</returns>
    ProcessOperationResult SetAffinity(int processId, DateTime? expectedStartTime, long affinityMask);
}
