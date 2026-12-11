namespace TabTaskExplorer.Kernel.Models;

/// <summary>
/// 进程信息：进程监控面板展示一行数据所需的全部字段。
/// </summary>
public class ProcessInfo
{
    /// <summary>进程编号。</summary>
    public int ProcessId { get; set; }

    /// <summary>进程名称（不含扩展名）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>物理内存占用（字节）。</summary>
    public long MemoryBytes { get; set; }

    /// <summary>主窗口标题，无窗口的进程为空字符串。</summary>
    public string WindowTitle { get; set; } = string.Empty;

    /// <summary>父进程编号，未知或读取不到时为 0。</summary>
    public int ParentProcessId { get; set; }

    /// <summary>累计占用处理器的时间（Tick），用于两次采样差分计算每进程处理器占用。</summary>
    public long CpuTimeTicks { get; set; }

    /// <summary>线程数，读取不到时为 0。</summary>
    public int ThreadCount { get; set; }

    /// <summary>句柄数，读取不到时为 0（仅 Windows 有值）。</summary>
    public int HandleCount { get; set; }

    /// <summary>进程所有者用户名，读取失败时为空字符串。</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>可执行文件完整路径，读取失败时为空字符串。</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>启动命令行，读取失败时为空字符串。</summary>
    public string CommandLine { get; set; } = string.Empty;

    /// <summary>启动时间（本地时间），读取失败时为 null；用于首轮 CPU 占用估算。</summary>
    public DateTime? StartTime { get; set; }

    /// <summary>累计读取的物理 I/O 字节数，读取不到时为 -1。</summary>
    public long ReadIoBytes { get; set; } = -1L;

    /// <summary>累计写入的物理 I/O 字节数，读取不到时为 -1。</summary>
    public long WriteIoBytes { get; set; } = -1L;

    /// <summary>当前优先级级别，读取失败时为 null。</summary>
    public ProcessPriorityLevel? PriorityLevel { get; set; }

    /// <summary>是否因权限不足读不到详细信息（界面标记为"拒绝访问"）。</summary>
    public bool IsAccessDenied { get; set; }

    /// <summary>文件描述或应用显示名，读取失败为空字符串。</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>公司或发布者名称，读取失败为空字符串。</summary>
    public string CompanyName { get; set; } = string.Empty;

    /// <summary>可执行文件版本，读取失败为空字符串。</summary>
    public string FileVersion { get; set; } = string.Empty;

    /// <summary>进程会话编号，未知为 null。</summary>
    public int? SessionId { get; set; }

    /// <summary>完整性级别文本（例如低、中、高、系统），未知为空字符串。</summary>
    public string IntegrityLevel { get; set; } = string.Empty;

    /// <summary>专用工作集大小（字节），未知为 null；WorkingSetBytes 仍表示完整工作集。</summary>
    public long? PrivateWorkingSetBytes { get; set; }

    /// <summary>进程已提交的私有内存（字节），未知为 null。</summary>
    public long? CommitBytes { get; set; }

    /// <summary>分页缓冲池占用（字节），未知为 null。</summary>
    public long? PagedPoolBytes { get; set; }

    /// <summary>非分页缓冲池占用（字节），未知为 null。</summary>
    public long? NonPagedPoolBytes { get; set; }

    /// <summary>当前磁盘读取速率（字节/秒），由采样服务差分；未知为 null。</summary>
    public double? ReadRateBytesPerSecond { get; set; }

    /// <summary>当前磁盘写入速率（字节/秒），由采样服务差分；未知为 null。</summary>
    public double? WriteRateBytesPerSecond { get; set; }

    /// <summary>当前网络接收速率（字节/秒），需要每进程网络来源；未知为 null。</summary>
    public double? NetworkReceiveBytesPerSecond { get; set; }

    /// <summary>当前网络发送速率（字节/秒），需要每进程网络来源；未知为 null。</summary>
    public double? NetworkSendBytesPerSecond { get; set; }

    /// <summary>GPU 总占用百分比（0 到 100），未知为 null。</summary>
    public double? GpuUsagePercent { get; set; }

    /// <summary>专用 GPU 内存占用（字节），未知为 null。</summary>
    public long? GpuMemoryBytes { get; set; }

    /// <summary>GDI 对象数，未知为 null（仅 Windows 有值）。</summary>
    public int? GdiObjectCount { get; set; }

    /// <summary>USER 对象数，未知为 null（仅 Windows 有值）。</summary>
    public int? UserObjectCount { get; set; }

    /// <summary>进程是否已暂停；无法判定为 null。</summary>
    public bool? IsSuspended { get; set; }

    /// <summary>是否开启效率模式；无法判定为 null。</summary>
    public bool? EfficiencyMode { get; set; }

    /// <summary>应用包标识（MSIX/UWP），非打包应用为空字符串。</summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>服务主机中承载的服务名列表，普通进程为空。</summary>
    public string ServicesText { get; set; } = string.Empty;
}
