using System.Collections.Generic;

namespace TabTaskExplorer.Kernel.Models;

/// <summary>
/// 表格列的可见性与顺序偏好。
/// 按用户此前的明确要求，列宽只在本次运行内有效，因此这里不保存像素宽度。
/// </summary>
public sealed class TableColumnPreference
{
    /// <summary>表格键，例如 process:list、service、startup、connections。</summary>
    public string TableKey { get; set; } = string.Empty;

    /// <summary>按显示顺序排列的列标识。</summary>
    public List<string> Order { get; set; } = new List<string>();

    /// <summary>被隐藏的列标识集合。</summary>
    public List<string> Hidden { get; set; } = new List<string>();
}
