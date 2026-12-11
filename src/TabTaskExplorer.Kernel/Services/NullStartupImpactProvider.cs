using System.Threading;
using System.Threading.Tasks;
using TabTaskExplorer.Kernel.Abstractions;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>不支持启动性能事件的平台实现：返回明确的不支持状态，不伪造数据。</summary>
public sealed class NullStartupImpactProvider : IStartupImpactProvider
{
    /// <inheritdoc />
    public bool IsSupported => false;

    /// <inheritdoc />
    public string PlatformText => "当前平台不支持 Windows 启动性能事件";

    /// <inheritdoc />
    public Task<StartupImpactReadResult> ReadRecentAsync(int maxEvents = 256, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ReadRecent(maxEvents));
    }

    /// <inheritdoc />
    public StartupImpactReadResult ReadRecent(int maxEvents = 256)
    {
        return new StartupImpactReadResult
        {
            Status = StartupImpactReadStatus.Unsupported,
            Message = "当前平台没有 Windows Diagnostics-Performance 启动事件；无启动耗时记录。",
            RetrievedAt = System.DateTimeOffset.Now,
        };
    }
}
