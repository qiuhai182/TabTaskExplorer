namespace TabTaskExplorer.Kernel.Models;

/// <summary>列表条目的本地备注与置顶状态；键由页面类型和稳定条目标识组成。</summary>
public sealed class ListAnnotation
{
    /// <summary>条目标识，例如 service:服务名、startup:位置+名称、connection:协议+端点。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>用户备注；没有备注时为空字符串。</summary>
    public string Note { get; set; } = string.Empty;

    /// <summary>是否置顶显示。</summary>
    public bool IsPinned { get; set; }
}
