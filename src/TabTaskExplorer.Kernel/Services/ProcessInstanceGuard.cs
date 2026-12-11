using System;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 危险进程操作前的实例核对：编号必须存在，且启动时间与界面记录一致。
/// 启动时间未知时默认拒绝结束等不可逆操作；优先级等可恢复操作由调用方选择是否允许仅按编号执行。
/// </summary>
public static class ProcessInstanceGuard
{
    /// <summary>核对当前进程是否仍是用户选中的同一实例。</summary>
    /// <param name="current">当前重新采集的进程；不存在时为 null。</param>
    /// <param name="processId">目标进程编号。</param>
    /// <param name="expectedStartTime">界面记录的启动时间（本地时间）。</param>
    /// <param name="requireStartTime">是否强制要求双方启动时间已知。</param>
    /// <returns>核对通过返回 null；否则返回可直接显示的中文失败原因。</returns>
    public static string? Verify(ProcessInfo? current, int processId, DateTime? expectedStartTime, bool requireStartTime)
    {
        if (current == null)
        {
            return "进程已退出或当前无法读取：进程编号=" + processId;
        }
        if (current.ProcessId != processId)
        {
            return "进程编号已变化，已取消操作：目标编号=" + processId;
        }
        if (!expectedStartTime.HasValue || !current.StartTime.HasValue)
        {
            if (requireStartTime)
            {
                return "无法核对进程启动时间，为避免编号复用误操作，已取消本次操作：进程编号=" + processId;
            }
            return null;
        }
        DateTime expectedUtc = expectedStartTime.Value.Kind == DateTimeKind.Utc
            ? expectedStartTime.Value
            : expectedStartTime.Value.ToUniversalTime();
        DateTime actualUtc = current.StartTime.Value.Kind == DateTimeKind.Utc
            ? current.StartTime.Value
            : current.StartTime.Value.ToUniversalTime();
        if (expectedUtc != actualUtc)
        {
            return "进程编号已被新的实例复用，已取消操作：进程编号=" + processId
                + " 原启动时间=" + expectedStartTime.Value.ToString("yyyy-MM-dd HH:mm:ss")
                + " 当前启动时间=" + current.StartTime.Value.ToString("yyyy-MM-dd HH:mm:ss");
        }
        return null;
    }
}
