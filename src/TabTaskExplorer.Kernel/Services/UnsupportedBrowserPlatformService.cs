using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 非 Windows 平台的浏览器空实现：明确声明内置浏览器不可用，不加载任何 Windows 专用控件。
/// 网页地址仍可识别，并可交给系统默认浏览器打开。
/// </summary>
public sealed class UnsupportedBrowserPlatformService : IBrowserPlatformService
{
    /// <summary>非 Windows 平台的统一提示文案。</summary>
    public const string UnsupportedMessage = "内置浏览器仅支持 Windows WebView2";

    /// <inheritdoc />
    public bool IsSupported
    {
        get { return false; }
    }

    /// <inheritdoc />
    public BrowserRuntimeInfo GetRuntimeInfo()
    {
        return new BrowserRuntimeInfo
        {
            IsSupported = false,
            IsAvailable = false,
            UnavailableReason = UnsupportedMessage,
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<BrowserProfileInfo> DiscoverProfiles()
    {
        return Array.Empty<BrowserProfileInfo>();
    }

    /// <inheritdoc />
    public bool OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>非 Windows 平台的书签导入空实现：发现列表为空，导入返回明确失败原因。</summary>
public sealed class UnsupportedBrowserBookmarkImporter : IBrowserBookmarkImporter
{
    /// <inheritdoc />
    public IReadOnlyList<BrowserProfileInfo> DiscoverProfiles()
    {
        return Array.Empty<BrowserProfileInfo>();
    }

    /// <inheritdoc />
    public BrowserImportResult Import(BrowserProfileInfo profile, IBrowserBookmarkStore store)
    {
        return new BrowserImportResult
        {
            Source = profile?.Browser ?? string.Empty,
            ProfileName = profile?.ProfileName ?? string.Empty,
            Success = false,
            Message = "当前平台不支持导入 Edge/Chrome 书签",
        };
    }
}
