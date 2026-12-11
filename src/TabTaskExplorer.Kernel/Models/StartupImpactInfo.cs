using System;
using System.Collections.Generic;

namespace TabTaskExplorer.Kernel.Models;

/// <summary>启动影响事件与启动项之间的匹配确定程度。</summary>
public enum StartupImpactMatchKind
{
    /// <summary>没有足够可靠的标识可关联。</summary>
    None = 0,

    /// <summary>完整可执行路径或计划任务路径唯一命中。</summary>
    Exact = 1,

    /// <summary>文件名、命令行片段等较弱标识命中，但不能排除其他同名项目。</summary>
    Probable = 2,

    /// <summary>存在多个不同候选，不能唯一确定对应关系。</summary>
    Ambiguous = 3,
}

/// <summary>
/// 一条启动性能事件。所有耗时均以毫秒表示；事件未提供或无法解释的字段为 null，
/// 不能用 0 代替“无数据”。
/// </summary>
public sealed class StartupImpactInfo
{
    /// <summary>Windows 事件记录号；无法取得时为 null。</summary>
    public long? EventRecordId { get; set; }

    /// <summary>事件 ID（例如启动应用 101、启动服务 103、启动总耗时 100）。</summary>
    public int EventId { get; set; }

    /// <summary>事件时间；无法解析时为 null。</summary>
    public DateTimeOffset? Timestamp { get; set; }

    /// <summary>事件中的文件名、服务名或后台操作名称；未提供时为 null。</summary>
    public string? Name { get; set; }

    /// <summary>事件中的友好名称（FriendlyName）；它不一定是发布者，未提供时为 null。</summary>
    public string? FriendlyName { get; set; }

    /// <summary>事件明确给出的公司/发布者（CompanyName）；未提供时为 null。</summary>
    public string? Publisher { get; set; }

    /// <summary>事件给出的产品名（ProductName）；未提供时为 null。</summary>
    public string? ProductName { get; set; }

    /// <summary>事件给出的完整可执行路径；未提供时为 null。</summary>
    public string? ExecutablePath { get; set; }

    /// <summary>事件给出的计划任务路径或命令行；未提供时为 null。</summary>
    public string? CommandLine { get; set; }

    /// <summary>启动总耗时或该项目的总启动耗时（毫秒）。</summary>
    public double? TotalMilliseconds { get; set; }

    /// <summary>相对正常启动的降级耗时（毫秒）。</summary>
    public double? DegradationMilliseconds { get; set; }

    /// <summary>启动后阶段耗时（毫秒）；仅事件明确提供对应字段时有值。</summary>
    public double? BootPostMilliseconds { get; set; }

    /// <summary>磁盘耗时（毫秒）；只有事件 XML 明确提供可解释字段时有值。</summary>
    public double? DiskMilliseconds { get; set; }

    /// <summary>CPU 耗时（毫秒）；只有事件 XML 明确提供可解释字段时有值。</summary>
    public double? CpuMilliseconds { get; set; }

    /// <summary>事件中的计划任务路径（例如 \Microsoft\Windows\...）；未提供时为 null。</summary>
    public string? TaskPath { get; set; }

    /// <summary>匹配方式说明（中文，可用于详情或诊断）；未执行匹配时为 null。</summary>
    public string? MatchMethod { get; set; }

    /// <summary>匹配置信度（0–1）；这是规则分级，不是统计概率。</summary>
    public double? MatchConfidence { get; set; }

    /// <summary>原始事件摘要；只保留名称、路径、耗时等诊断字段，不保存完整事件 XML。</summary>
    public string RawEventSummary { get; set; } = string.Empty;
}

/// <summary>单个启动项的启动影响匹配结果；歧义时保留候选而不任选其一。</summary>
public sealed class StartupImpactMatch
{
    /// <summary>匹配级别。</summary>
    public StartupImpactMatchKind Kind { get; set; }

    /// <summary>唯一或最可能的事件；无匹配及歧义时为 null。</summary>
    public StartupImpactInfo? Impact { get; set; }

    /// <summary>所有去重后的候选事件，按事件时间从新到旧排列。</summary>
    public IReadOnlyList<StartupImpactInfo> Candidates { get; set; } = Array.Empty<StartupImpactInfo>();

    /// <summary>匹配方式或歧义原因（中文）。</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>是否可把结果作为确定关联展示。</summary>
    public bool IsExact => Kind == StartupImpactMatchKind.Exact && Impact != null;

    /// <summary>是否为“可能对应”或“多个候选”。</summary>
    public bool IsPossible => Kind == StartupImpactMatchKind.Probable || Kind == StartupImpactMatchKind.Ambiguous;
}
