using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>启动性能事件读取结果。</summary>
public enum StartupImpactReadStatus
{
    /// <summary>成功读取到至少一条受支持事件。</summary>
    Success = 0,

    /// <summary>通道可读，但查询范围内没有受支持事件。</summary>
    NoEvents = 1,

    /// <summary>没有事件日志读取权限；通常需要管理员权限或加入事件日志读取组。</summary>
    AccessDenied = 2,

    /// <summary>事件日志通道不存在或事件日志服务不可用。</summary>
    LogUnavailable = 3,

    /// <summary>当前平台不支持。</summary>
    Unsupported = 4,

    /// <summary>事件存在，但全部无法解析。</summary>
    InvalidData = 5,

    /// <summary>读取已取消。</summary>
    Canceled = 6,
}

/// <summary>最近启动性能事件及读取状态；错误不会以抛异常方式交给界面。</summary>
public sealed class StartupImpactReadResult
{
    /// <summary>读取状态。</summary>
    public StartupImpactReadStatus Status { get; set; }

    /// <summary>可直接展示的中文说明；成功时可为空。</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>按事件时间从新到旧排列的事件；失败时为空列表。</summary>
    public IReadOnlyList<StartupImpactInfo> Events { get; set; } = System.Array.Empty<StartupImpactInfo>();

    /// <summary>本次实际读取或缓存产生的时间。</summary>
    public System.DateTimeOffset? RetrievedAt { get; set; }

    /// <summary>是否来自限频缓存。</summary>
    public bool IsCached { get; set; }

    /// <summary>是否至少有一条可展示事件。</summary>
    public bool HasEvents => Events.Count > 0;
}

/// <summary>读取系统启动性能证据；实现不得修改启动项或订阅常驻事件。</summary>
public interface IStartupImpactProvider
{
    /// <summary>当前平台是否支持该事件源。</summary>
    bool IsSupported { get; }

    /// <summary>平台和事件通道说明。</summary>
    string PlatformText { get; }

    /// <summary>在后台读取最近的启动性能事件；同一提供器实例合并在途读取并限制刷新频率。</summary>
    Task<StartupImpactReadResult> ReadRecentAsync(int maxEvents = 256, CancellationToken cancellationToken = default);

    /// <summary>同步读取入口；调用方应放到后台线程。同样遵循限频与错误降级约定。</summary>
    StartupImpactReadResult ReadRecent(int maxEvents = 256);
}
