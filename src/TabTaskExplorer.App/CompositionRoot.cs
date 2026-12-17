using Microsoft.Extensions.DependencyInjection;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Services;
using TabTaskExplorer.Kernel.Storage;
using TabTaskExplorer.Platform.Linux;
using TabTaskExplorer.Platform.MacOS;
using TabTaskExplorer.Platform.Windows;
using TabTaskExplorer.Platform.Windows.Ocr;
using TabTaskExplorer.Protocol.Ssh;

namespace TabTaskExplorer.App;

/// <summary>
/// 组合根：整个项目唯一允许按操作系统分支的位置。
/// 应用层其余代码只认识内核接口，不接触任何平台类型。
/// </summary>
public static class CompositionRoot
{
    /// <summary>解析转储输出目录：开发时使用仓库 output，发布时使用程序目录 output。</summary>
    private static string ResolveProcessDumpDirectory()
    {
        string? directory = new System.IO.DirectoryInfo(AppContext.BaseDirectory).FullName;
        while (!string.IsNullOrEmpty(directory))
        {
            if (System.IO.Directory.Exists(System.IO.Path.Combine(directory, ".trae"))
                || System.IO.File.Exists(System.IO.Path.Combine(directory, "TabTaskExplorer.sln")))
            {
                return System.IO.Path.Combine(directory, "output", "ProcessDumps");
            }
            directory = System.IO.Directory.GetParent(directory)?.FullName;
        }
        return System.IO.Path.Combine(AppContext.BaseDirectory, "output", "ProcessDumps");
    }

    public static IServiceProvider BuildServices()
    {
        ServiceCollection services = new ServiceCollection();

        // 任务存储：内核自带的跨平台 JSON 实现
        services.AddSingleton<ITaskStore, JsonTaskStore>();

        // 连接管理：内核自带的跨平台 JSON 存储与 TCP 连通性测试
        services.AddSingleton<IConnectionStore, JsonConnectionStore>();
        services.AddSingleton<IConnectivityTester, TcpConnectivityTester>();
        // 已知主机密钥：SSH 首次信任与后续校验共用的 known_hosts 存储
        services.AddSingleton<KnownHostStore>();

        // 本机文本文件服务：IDE 模式本地文件读写与编码探测（跨平台）
        services.AddSingleton<ITextFileService, DefaultTextFileService>();

        // 压缩包服务：服务本体为内核跨平台实现（tar 原始字节引擎 + SharpCompress），桌面与网页端共用；
        // 路径访问 Linux 走平台层原始字节透传，其余平台用内核跨平台字符串实现
        if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<IArchivePathAccess, LinuxArchivePathAccess>();
        }
        else
        {
            services.AddSingleton<IArchivePathAccess, DefaultArchivePathAccess>();
        }
        services.AddSingleton<IArchiveService, ArchiveService>();

        // 凭据加密：Windows 使用 DPAPI 当前用户作用域；其他平台使用 AES-256-GCM + 用户主密钥文件
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<ISecretProtector, WindowsSecretProtector>();
        }
        else
        {
            services.AddSingleton<ISecretProtector, AesGcmFileSecretProtector>();
        }
        services.AddSingleton<ConnectionManager>(provider => new ConnectionManager(
            provider.GetRequiredService<IConnectionStore>(),
            provider.GetRequiredService<ISecretProtector>(),
            provider.GetRequiredService<IConnectivityTester>(),
            message => UiLogger.Log("凭据迁移", message)));

        // 远程协议适配：按连接协议分派 SSH / SFTP 与 FTP 实现（终端、远程文件系统与传输队列）
        services.AddSingleton<IRemoteSessionFactory, CompositeRemoteSessionFactory>();

        // 系统标题隐藏：Windows 去除 WS_CAPTION 样式位；其他平台留空
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IWindowCaptionHider, WindowsCaptionHider>();
        }
        else
        {
            services.AddSingleton<IWindowCaptionHider, NullWindowCaptionHider>();
        }

        // 辅助窗口任务栏行为：Windows 附加 WS_EX_TOOLWINDOW 并设置 AppUserModelID；
        // 其他平台不改变 Avalonia 默认窗口行为
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IWindowHostService, WindowsWindowHostService>();
        }
        else
        {
            services.AddSingleton<IWindowHostService, NullWindowHostService>();
        }

        // 系统右键菜单：Windows 枚举真实系统菜单项；其他平台此能力留空
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<ISystemContextMenuService, WindowsSystemContextMenuService>();
        }
        else
        {
            services.AddSingleton<ISystemContextMenuService, NullSystemContextMenuService>();
        }

        // 系统剪贴板：三平台共用同一套 Avalonia 实现，复制 / 剪切与外部程序双向互通
        services.AddSingleton<ISystemClipboardService, AvaloniaSystemClipboardService>();

        // 图片剪贴板：Windows 一次写入 PNG / CF_DIBV5 / CF_DIB 与 CF_HDROP 文件列表；
        // 其他平台留空实现，上层自动回退为仅写文件路径
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IClipboardImageWriter, WindowsClipboardImageWriter>();
        }
        else
        {
            services.AddSingleton<IClipboardImageWriter, NullClipboardImageWriter>();
        }

        // 启动性能事件：Windows 读取 Diagnostics-Performance，其他平台返回明确的不支持原因；
        // 全部启动页共享同一单例，以复用在途读取和 30 秒限频缓存
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IStartupImpactProvider, WindowsStartupImpactProvider>();
        }
        else
        {
            services.AddSingleton<IStartupImpactProvider, NullStartupImpactProvider>();
        }

        // 网页端服务：仅绑定本机回环地址，页面与程序界面实时同构
        services.AddSingleton<Services.WebServiceHost>();

        // 内置浏览器：书签库、广告规则匹配器跨平台；平台能力与书签导入按 Windows / 非 Windows 分支
        services.AddSingleton<IBrowserBookmarkStore, JsonBrowserBookmarkStore>();
        services.AddSingleton<IAdBlockRuleMatcher>(provider => AdBlockRuleMatcher.CreateDefault());
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<WindowsBrowserPlatformService>();
            services.AddSingleton<IBrowserPlatformService>(provider => provider.GetRequiredService<WindowsBrowserPlatformService>());
            services.AddSingleton<IBrowserBookmarkImporter, WindowsBrowserBookmarkImporter>();
        }
        else
        {
            services.AddSingleton<IBrowserPlatformService, UnsupportedBrowserPlatformService>();
            services.AddSingleton<IBrowserBookmarkImporter, UnsupportedBrowserBookmarkImporter>();
        }

        // 平台专用实现：文件系统、进程枚举与系统资源采样
        if (OperatingSystem.IsWindows())
        {
            // Windows 文件系统实现：删除移入回收站
            services.AddSingleton<IFileSystemProvider, WindowsFileSystemProvider>();
            services.AddSingleton<IProcessProvider, WindowsProcessProvider>();
            services.AddSingleton<ISystemMetricsProvider, WindowsSystemMetricsProvider>();
            // 磁盘占用统计：Windows 平台实现
            services.AddSingleton<IDiskUsageProvider, WindowsDiskUsageProvider>();

            // 全盘搜索：内核遍历实现作为兜底，Windows 上优先走 Everything 消息接口
            services.AddSingleton<FileSystemWalkSearchService>();
            services.AddSingleton<IFileSearchService, EverythingIpcSearchService>();

            // 进程详情与调节（优先级、CPU 亲和性）：Windows 平台实现
            services.AddSingleton<IProcessDetailService, WindowsProcessDetailService>();
            // 进程实例安全核对、结束树、暂停恢复与效率模式
            services.AddSingleton<IProcessControlService, WindowsProcessControlService>();
            services.AddSingleton<IProcessDiagnosticService>(provider => new WindowsProcessDiagnosticService(
                ResolveProcessDumpDirectory()));
            services.AddSingleton<IProcessWindowService, WindowsProcessWindowService>();
            services.AddSingleton<INetworkEndpointProvider, WindowsNetworkEndpointProvider>();

            // 启动项管理：注册表 Run / RunOnce、启动文件夹与 Win32 自动启动服务
            services.AddSingleton<IStartupItemProvider, WindowsStartupItemProvider>();
        }
        else
        {
            // 其他平台：文件系统使用内核跨平台默认实现，全盘搜索仅用内置遍历实现
            services.AddSingleton<IFileSystemProvider, DefaultFileSystemProvider>();
            // 磁盘占用统计：其他平台内核默认实现
            services.AddSingleton<IDiskUsageProvider, DefaultDiskUsageProvider>();
            services.AddSingleton<FileSystemWalkSearchService>();
            services.AddSingleton<IFileSearchService, FileSystemWalkSearchService>();
            if (OperatingSystem.IsLinux())
            {
                services.AddSingleton<IProcessProvider, LinuxProcessProvider>();
                services.AddSingleton<ISystemMetricsProvider, LinuxSystemMetricsProvider>();
                // 进程详情与调节（优先级、CPU 亲和性）：Linux 平台实现
                services.AddSingleton<IProcessDetailService, LinuxProcessDetailService>();
                services.AddSingleton<IProcessControlService, LinuxProcessControlService>();
                services.AddSingleton<IProcessDiagnosticService, NullProcessDiagnosticService>();
                services.AddSingleton<IProcessWindowService, NullProcessWindowService>();
                services.AddSingleton<INetworkEndpointProvider, LinuxNetworkEndpointProvider>();
                // 启动项管理：XDG autostart 桌面文件与 systemd 服务
                services.AddSingleton<IStartupItemProvider, LinuxStartupItemProvider>();
            }
            else if (OperatingSystem.IsMacOS())
            {
                services.AddSingleton<IProcessProvider, MacProcessProvider>();
                services.AddSingleton<ISystemMetricsProvider, MacSystemMetricsProvider>();
                // 进程详情与调节（优先级、CPU 亲和性）：macOS 平台实现
                services.AddSingleton<IProcessDetailService, MacOSProcessDetailService>();
                services.AddSingleton<IProcessControlService, MacOSProcessControlService>();
                services.AddSingleton<IProcessDiagnosticService, NullProcessDiagnosticService>();
                services.AddSingleton<IProcessWindowService, NullProcessWindowService>();
                services.AddSingleton<INetworkEndpointProvider, MacOSNetworkEndpointProvider>();
                // 启动项管理：launchd 代理与守护进程 plist
                services.AddSingleton<IStartupItemProvider, MacStartupItemProvider>();
            }
            else
            {
                services.AddSingleton<IStartupItemProvider, NullStartupItemProvider>();
                services.AddSingleton<IProcessWindowService, NullProcessWindowService>();
                services.AddSingleton<INetworkEndpointProvider, NullNetworkEndpointProvider>();
            }
        }

        // 磁盘扫描服务：共享增量快照与同路径单飞调度，桌面与全部网页工作区共用一个实例
        services.AddSingleton<Services.DiskScanService>();

        // 进程采样服务：共享的进程读取记录与单飞调度，新开标签先复用记录不重新读取
        services.AddSingleton<Services.ProcessSampleService>();
        // 进程列顺序与可见性：跨桌面和网页保存，列宽仍按既有约定仅本次运行有效
        services.AddSingleton<TableColumnPreferenceStore>(provider => new TableColumnPreferenceStore(
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TabTaskExplorer")));
        services.AddSingleton<ListAnnotationStore>(provider => new ListAnnotationStore(
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TabTaskExplorer", "annotations.json")));

        // 媒体播放引擎：每个媒体标签一个实例；libvlc 缺失时引擎自动降级为不可用
        services.AddTransient<Kernel.Media.IMediaPlaybackEngine, Services.Media.VlcPlaybackEngine>();

        // 截图、录屏与全局快捷键：Windows 使用 WGC 主路径（失败回退 GDI）与 RegisterHotKey，
        // Linux / macOS 使用系统工具或 FFmpeg；不提供平台适配的操作系统统一降级为空实现，界面按能力清单禁用入口
        if (OperatingSystem.IsWindows())
        {
            // 采集主路径：WGC 优先，不可用或无帧时逐帧回退 GDI，回退原因写入界面日志
            services.AddSingleton<Kernel.Capture.IScreenCaptureService>(provider =>
            {
                WindowsGraphicsCaptureService capture = new WindowsGraphicsCaptureService();
                capture.Log = message => UiLogger.Log("截图", message);
                return capture;
            });
            services.AddSingleton<Kernel.Capture.IScreenRecordingService, WindowsScreenRecordingService>();
            services.AddSingleton<Kernel.Capture.IGlobalHotkeyService, WindowsGlobalHotkeyService>();
            // 滚动长截图：Windows 用区域逐帧采集 + 重叠匹配拼接；其他平台为空实现
            services.AddSingleton<Kernel.Capture.IScrollCaptureService, WindowsScrollCaptureService>();
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<Kernel.Capture.IScreenCaptureService, LinuxScreenCaptureService>();
            services.AddSingleton<Kernel.Capture.IScreenRecordingService, LinuxScreenRecordingService>();
            services.AddSingleton<Kernel.Capture.IGlobalHotkeyService, NullGlobalHotkeyService>();
            services.AddSingleton<Kernel.Capture.IScrollCaptureService, Kernel.Capture.NullScrollCaptureService>();
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<Kernel.Capture.IScreenCaptureService, MacScreenCaptureService>();
            services.AddSingleton<Kernel.Capture.IScreenRecordingService, MacScreenRecordingService>();
            services.AddSingleton<Kernel.Capture.IGlobalHotkeyService, NullGlobalHotkeyService>();
            services.AddSingleton<Kernel.Capture.IScrollCaptureService, Kernel.Capture.NullScrollCaptureService>();
        }
        else
        {
            services.AddSingleton<Kernel.Capture.IScreenCaptureService, NullScreenCaptureService>();
            services.AddSingleton<Kernel.Capture.IScreenRecordingService, NullScreenRecordingService>();
            services.AddSingleton<Kernel.Capture.IGlobalHotkeyService, NullGlobalHotkeyService>();
            services.AddSingleton<Kernel.Capture.IScrollCaptureService, Kernel.Capture.NullScrollCaptureService>();
        }

        // 区域截图预选：Windows 枚举可见窗口与 Win32 子视图；其他平台留空，框选窗口回落为全屏与手工拖动
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<Kernel.Capture.IScreenRegionDetector, WindowsScreenRegionDetector>();
        }
        else
        {
            services.AddSingleton<Kernel.Capture.IScreenRegionDetector, Kernel.Capture.NullScreenRegionDetector>();
        }

        // 截图取消输入：Windows 轮询鼠标右键与 Esc 的全局按下状态；其他平台返回空实现
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<Kernel.Capture.ICaptureCancelInput, WindowsCaptureCancelInput>();
            services.AddSingleton<IForegroundWindowService, WindowsForegroundWindowService>();
        }
        else
        {
            services.AddSingleton<Kernel.Capture.ICaptureCancelInput, Kernel.Capture.NullCaptureCancelInput>();
            services.AddSingleton<IForegroundWindowService, NullForegroundWindowService>();
        }
        services.AddSingleton<Services.Capture.CaptureCoordinator>();

        // 文字识别：Windows 使用系统内置 Windows.Media.Ocr（离线），其他平台使用可选的 Tesseract；
        // 两个实现都实现同一内核接口，找不到引擎时通过能力说明明确告知用户
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<Kernel.Ocr.ITextRecognitionService, WindowsOcrService>();
        }
        else
        {
            services.AddSingleton<Kernel.Ocr.ITextRecognitionService, TesseractTextRecognitionServicePlaceholder>();
        }

        IServiceProvider serviceProvider = services.BuildServiceProvider();
        StartupImpactProviderContext.SetCurrent(serviceProvider.GetRequiredService<IStartupImpactProvider>());
        return serviceProvider;
    }
}

/// <summary>
/// 非 Windows 平台的 Tesseract 文字识别占位服务：运行时按用户设置构造真实的 Tesseract 服务，
/// 保证 Linux 与 macOS 的接口与 Windows 完全一致。
/// </summary>
internal sealed class TesseractTextRecognitionServicePlaceholder : Kernel.Ocr.ITextRecognitionService
{
    /// <inheritdoc />
    public bool IsAvailable
    {
        get { return false; }
    }

    /// <inheritdoc />
    public string ProviderName
    {
        get { return "Tesseract"; }
    }

    /// <inheritdoc />
    public string DescribeAvailability()
    {
        return "文字识别=Tesseract 需在设置中指定可执行文件路径后可用";
    }

    /// <inheritdoc />
    public System.Threading.Tasks.Task<Kernel.Ocr.TextRecognitionResult> RecognizeAsync(byte[] pngBytes, string language)
    {
        return System.Threading.Tasks.Task.FromResult(
            Kernel.Ocr.TextRecognitionResult.CreateFailure(
                "请在设置中指定 Tesseract 可执行文件路径后重试", this.ProviderName));
    }
}
