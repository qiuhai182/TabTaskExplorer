using System;

namespace TabTaskExplorer.Kernel.Models;

/// <summary>
/// 进程实例身份：进程编号加启动时间。
/// 结束进程、转到进程和历史跳转前必须核对，避免原进程退出后编号被新进程复用而误操作。
/// </summary>
public sealed class ProcessInstanceIdentity : IEquatable<ProcessInstanceIdentity>
{
    /// <summary>进程编号。</summary>
    public int ProcessId { get; set; }

    /// <summary>进程启动时间（协调世界时）；读取失败为 null，此时只允许用于展示，不允许用于危险操作核对。</summary>
    public DateTime? StartTimeUtc { get; set; }

    /// <summary>进程名称，用于辅助核对；不参与编号之外的强制匹配。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>与当前进程信息比对：编号必须相同；双方启动时间都已知时必须一致。</summary>
    /// <param name="current">当前采集到的进程。</param>
    /// <returns>编号一致且启动时间不冲突时为 true。</returns>
    public bool Matches(ProcessInfo? current)
    {
        if (current == null || current.ProcessId != this.ProcessId)
        {
            return false;
        }
        if (!this.StartTimeUtc.HasValue || !current.StartTime.HasValue)
        {
            // 启动时间未知时不能声称完成了实例核对，因此危险操作调用方还应调用 CanVerify。
            return true;
        }
        DateTime currentUtc = current.StartTime.Value.Kind == DateTimeKind.Utc
            ? current.StartTime.Value
            : current.StartTime.Value.ToUniversalTime();
        return this.StartTimeUtc.Value == currentUtc;
    }

    /// <summary>是否具备完整的实例核对条件（编号与启动时间均已知）。</summary>
    public bool CanVerify
    {
        get { return this.StartTimeUtc.HasValue && this.ProcessId > 0; }
    }

    /// <summary>判断两个身份是否相同。</summary>
    /// <param name="other">另一个身份。</param>
    /// <returns>编号与启动时间均相同为 true。</returns>
    public bool Equals(ProcessInstanceIdentity? other)
    {
        if (other == null)
        {
            return false;
        }
        return this.ProcessId == other.ProcessId && this.StartTimeUtc == other.StartTimeUtc;
    }

    /// <summary>判断对象是否等于本身份。</summary>
    /// <param name="obj">比较对象。</param>
    /// <returns>相等为 true。</returns>
    public override bool Equals(object? obj)
    {
        return this.Equals(obj as ProcessInstanceIdentity);
    }

    /// <summary>获取哈希值。</summary>
    /// <returns>编号与启动时间的组合哈希。</returns>
    public override int GetHashCode()
    {
        return HashCode.Combine(this.ProcessId, this.StartTimeUtc);
    }
}
