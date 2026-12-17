using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>浏览器平台服务：运行时检测、浏览器配置发现与外部打开。</summary>
public interface IBrowserPlatformService
{
    /// <summary>当前平台是否支持内置浏览器。</summary>
    bool IsSupported { get; }

    /// <summary>检测内置浏览器运行时是否可用。</summary>
    BrowserRuntimeInfo GetRuntimeInfo();

    /// <summary>枚举可导入书签的 Edge/Chrome 配置文件。</summary>
    IReadOnlyList<BrowserProfileInfo> DiscoverProfiles();

    /// <summary>用系统默认浏览器打开指定 URL。</summary>
    bool OpenExternal(string url);
}
