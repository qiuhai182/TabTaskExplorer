using System.Collections.Generic;

namespace TabTaskExplorer.Kernel.Models;

/// <summary>
/// 单个进程的详情：只在用户选中进程时按需查询，不做周期轮询。
/// </summary>
public class ProcessDetail
{
    /// <summary>进程编号。</summary>
    public int ProcessId { get; set; }

    /// <summary>可执行文件完整路径，读取失败时为空字符串。</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>启动命令行，读取失败时为空字符串。</summary>
    public string CommandLine { get; set; } = string.Empty;

    /// <summary>启动时间（本地时间，格式：yyyy-MM-dd HH:mm:ss），读取失败时为空字符串。</summary>
    public string StartTimeText { get; set; } = string.Empty;

    /// <summary>进程所有者（域名\用户名），读取失败时为空字符串。</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>当前优先级级别，读取失败时为 null。</summary>
    public ProcessPriorityLevel? PriorityLevel { get; set; }

    /// <summary>CPU 亲和性位掩码（第 n 位代表第 n 个处理器），读取失败时为 -1。</summary>
    public long AffinityMask { get; set; } = -1;

    /// <summary>父进程编号，未知为 null。</summary>
    public int? ParentProcessId { get; set; }

    /// <summary>线程数，未知为 null；不得把读取失败显示为 0。</summary>
    public int? ThreadCount { get; set; }

    /// <summary>句柄数，未知为 null。</summary>
    public int? HandleCount { get; set; }

    /// <summary>GDI 对象数，未知为 null。</summary>
    public int? GdiObjectCount { get; set; }

    /// <summary>USER 对象数，未知为 null。</summary>
    public int? UserObjectCount { get; set; }

    /// <summary>会话编号，未知为 null。</summary>
    public int? SessionId { get; set; }

    /// <summary>文件描述或应用显示名。</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>公司或发布者名称。</summary>
    public string CompanyName { get; set; } = string.Empty;

    /// <summary>可执行文件版本。</summary>
    public string FileVersion { get; set; } = string.Empty;

    /// <summary>完整性级别文本，未知为空字符串。</summary>
    public string IntegrityLevel { get; set; } = string.Empty;

    /// <summary>进程架构文本，例如 x64、x86、Arm64；未知为空字符串。</summary>
    public string Architecture { get; set; } = string.Empty;

    /// <summary>已加载模块路径；仅在用户显式展开或请求时读取，权限不足的模块跳过。</summary>
    public List<string> Modules { get; set; } = new List<string>();

    /// <summary>环境变量文本，每行“名称=值”；默认不读取，避免把敏感内容写入日志。</summary>
    public string EnvironmentText { get; set; } = string.Empty;

    /// <summary>模块或环境信息读取说明；没有额外说明时为空。</summary>
    public string OptionalReadMessage { get; set; } = string.Empty;
}
