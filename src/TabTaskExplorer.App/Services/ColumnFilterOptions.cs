using System;
using System.Collections.Generic;
using TabTaskExplorer.App.ViewModels;

namespace TabTaskExplorer.App.Services;

/// <summary>列头筛选下拉中的单个可勾选项。</summary>
public sealed class ColumnFilterOption
{
    /// <summary>选项标识（用于匹配条目，不依赖显示文字）。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>下拉列表显示的标题。</summary>
    public string Label { get; set; } = string.Empty;
}

/// <summary>
/// 详细信息视图列头临时筛选的候选项定义与匹配规则：
/// 名称按首字母/拼音区间，修改日期按相对日期，类型按当前目录实际类型，
/// 大小按字节区间，属性按属性位。筛选状态只保存在标签页内存中，不写入任何配置。
/// </summary>
public static class ColumnFilterOptions
{
    /// <summary>名称列固定筛选项（与资源管理器名称分组一致，含拼音区间）。</summary>
    private static readonly string[] NameOptionIds = new string[]
    {
        "0-9", "A-H", "I-P", "Q-Z", "PyA-F", "PyG-L", "PyM-S", "PyT-Z"
    };

    /// <summary>名称列显示文字（按序号与 <see cref="NameOptionIds"/> 对应）。</summary>
    private static readonly string[] NameOptionLabels = new string[]
    {
        "0-9", "A-H", "I-P", "Q-Z", "拼音 A-F", "拼音 G-L", "拼音 M-S", "拼音 T-Z"
    };

    /// <summary>修改日期列筛选项。</summary>
    private static readonly string[] ModifiedOptionIds = new string[]
    {
        "Today", "Yesterday", "Last7Days", "Last30Days", "ThisYear", "Older"
    };

    /// <summary>修改日期列显示文字。</summary>
    private static readonly string[] ModifiedOptionLabels = new string[]
    {
        "今天", "昨天", "最近 7 天", "最近 30 天", "今年", "更早"
    };

    /// <summary>大小列筛选项。</summary>
    private static readonly string[] SizeOptionIds = new string[]
    {
        "Zero", "Lt1K", "1K-1M", "1M-10M", "10M-100M", "Gt100M"
    };

    /// <summary>大小列显示文字。</summary>
    private static readonly string[] SizeOptionLabels = new string[]
    {
        "0 B", "小于 1 KB", "1 KB - 1 MB", "1 MB - 10 MB", "10 MB - 100 MB", "大于 100 MB"
    };

    /// <summary>属性列筛选项。</summary>
    private static readonly string[] AttributeOptionIds = new string[]
    {
        "ReadOnly", "Hidden", "System", "Archive", "None"
    };

    /// <summary>属性列显示文字。</summary>
    private static readonly string[] AttributeOptionLabels = new string[]
    {
        "只读", "隐藏", "系统", "存档", "无属性"
    };

    /// <summary>取某一列的全部筛选项；类型列按当前目录实际出现的类型动态生成。</summary>
    /// <param name="field">列标识：Name / Modified / Type / Size / Attributes。</param>
    /// <param name="rows">当前目录全部条目（含被搜索或其他列筛掉的条目）。</param>
    /// <returns>可勾选的筛选项列表。</returns>
    public static List<ColumnFilterOption> GetOptions(string field, IReadOnlyList<FileRow> rows)
    {
        List<ColumnFilterOption> options = new List<ColumnFilterOption>();
        if (field == "Name")
        {
            AddFixed(options, NameOptionIds, NameOptionLabels);
        }
        else if (field == "Modified")
        {
            AddFixed(options, ModifiedOptionIds, ModifiedOptionLabels);
        }
        else if (field == "Size")
        {
            AddFixed(options, SizeOptionIds, SizeOptionLabels);
        }
        else if (field == "Attributes")
        {
            AddFixed(options, AttributeOptionIds, AttributeOptionLabels);
        }
        else if (field == "Type")
        {
            SortedSet<string> types = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FileRow row in rows)
            {
                if (!string.IsNullOrWhiteSpace(row.TypeText))
                {
                    types.Add(row.TypeText);
                }
            }
            foreach (string type in types)
            {
                if (options.Count >= 60)
                {
                    break;
                }
                options.Add(new ColumnFilterOption { Id = type, Label = type });
            }
        }
        return options;
    }

    /// <summary>判断某一行是否命中指定列的某个筛选项。</summary>
    /// <param name="row">文件行。</param>
    /// <param name="field">列标识。</param>
    /// <param name="optionId">选项标识。</param>
    /// <returns>命中返回真。</returns>
    public static bool Matches(FileRow row, string field, string optionId)
    {
        if (row == null || string.IsNullOrEmpty(optionId))
        {
            return false;
        }
        if (field == "Name")
        {
            return MatchesName(row.DisplayName, optionId);
        }
        if (field == "Modified")
        {
            return MatchesModified(row.ModifiedTimeUtc, optionId);
        }
        if (field == "Type")
        {
            return string.Equals(row.TypeText, optionId, StringComparison.OrdinalIgnoreCase);
        }
        if (field == "Size")
        {
            return MatchesSize(row, optionId);
        }
        if (field == "Attributes")
        {
            return MatchesAttributes(row, optionId);
        }
        return false;
    }

    /// <summary>名称区间匹配：数字、英文字母区间或汉字拼音首字母区间（只看名称开头）。</summary>
    private static bool MatchesName(string displayName, string optionId)
    {
        int index = 0;
        while (index < displayName.Length && char.IsWhiteSpace(displayName[index]))
        {
            index++;
        }
        if (index >= displayName.Length)
        {
            return false;
        }
        char first = displayName[index];
        if (optionId == "0-9")
        {
            return first >= '0' && first <= '9';
        }
        if (optionId == "A-H" || optionId == "I-P" || optionId == "Q-Z")
        {
            char lower = first >= 'A' && first <= 'Z' ? (char)(first + 32) : first;
            if (lower < 'a' || lower > 'z')
            {
                return false;
            }
            if (optionId == "A-H") { return lower <= 'h'; }
            if (optionId == "I-P") { return lower >= 'i' && lower <= 'p'; }
            return lower >= 'q' && lower <= 'z';
        }
        if (optionId == "PyA-F" || optionId == "PyG-L" || optionId == "PyM-S" || optionId == "PyT-Z")
        {
            int mask = PinyinInitials.GetInitialMask(first);
            if (mask == 0)
            {
                return false;
            }
            if (optionId == "PyA-F") { return (mask & 0x0003F) != 0; }  // A-F: 位 0..5
            if (optionId == "PyG-L") { return (mask & 0x00FC0) != 0; }  // G-L: 位 6..11
            if (optionId == "PyM-S") { return (mask & 0x7F000) != 0; }  // M-S: 位 12..18
            return (mask & ~0x7FFFF) != 0;                              // T-Z: 位 19..25
        }
        return false;
    }

    /// <summary>修改日期相对区间匹配（按本地日期）。</summary>
    private static bool MatchesModified(DateTime modifiedUtc, string optionId)
    {
        DateTime local = modifiedUtc.ToLocalTime();
        DateTime today = DateTime.Today;
        DateTime date = local.Date;
        if (optionId == "Today") { return date == today; }
        if (optionId == "Yesterday") { return date == today.AddDays(-1); }
        if (optionId == "Last7Days") { return date >= today.AddDays(-6) && date <= today; }
        if (optionId == "Last30Days") { return date >= today.AddDays(-29) && date <= today; }
        if (optionId == "ThisYear") { return date.Year == today.Year; }
        if (optionId == "Older") { return date.Year < today.Year; }
        return false;
    }

    /// <summary>大小区间匹配；文件夹无大小数据，不参与大小筛选命中。</summary>
    private static bool MatchesSize(FileRow row, string optionId)
    {
        if (row.IsDirectory)
        {
            return false;
        }
        long bytes = row.LengthBytes;
        if (optionId == "Zero") { return bytes == 0; }
        if (optionId == "Lt1K") { return bytes > 0 && bytes < 1024L; }
        if (optionId == "1K-1M") { return bytes >= 1024L && bytes < 1024L * 1024L; }
        if (optionId == "1M-10M") { return bytes >= 1024L * 1024L && bytes < 10L * 1024L * 1024L; }
        if (optionId == "10M-100M") { return bytes >= 10L * 1024L * 1024L && bytes < 100L * 1024L * 1024L; }
        if (optionId == "Gt100M") { return bytes >= 100L * 1024L * 1024L; }
        return false;
    }

    /// <summary>属性筛选项匹配。</summary>
    private static bool MatchesAttributes(FileRow row, string optionId)
    {
        if (optionId == "None")
        {
            return string.IsNullOrEmpty(row.AttributesText);
        }
        return !string.IsNullOrEmpty(row.AttributesText)
            && row.AttributesText.IndexOf(optionId, StringComparison.Ordinal) >= 0;
    }

    private static void AddFixed(List<ColumnFilterOption> options, string[] ids, string[] labels)
    {
        for (int index = 0; index < ids.Length && index < labels.Length; index++)
        {
            options.Add(new ColumnFilterOption { Id = ids[index], Label = labels[index] });
        }
    }
}
