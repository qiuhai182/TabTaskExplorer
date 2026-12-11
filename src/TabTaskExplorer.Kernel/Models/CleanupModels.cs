using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace TabTaskExplorer.Kernel.Models;

/// <summary>清理风险：低风险项仍需满足年龄、路径和占用检查；谨慎项默认不选。</summary>
public enum CleanupRisk
{
    /// <summary>可重建的临时文件或本程序旧缓存。</summary>
    Low = 0,

    /// <summary>可重建但重新获取成本较高的开发工具缓存。</summary>
    Caution = 1,
}

/// <summary>隔离记录状态。只有 Quarantined 可以恢复或到期清空。</summary>
public enum CleanupRecordStatus
{
    /// <summary>文件正在移入隔离区；异常中断后需要人工核对。</summary>
    Moving = 0,

    /// <summary>文件已在隔离区且索引完整，可以恢复。</summary>
    Quarantined = 1,

    /// <summary>已恢复到原路径，保留历史索引。</summary>
    Restored = 2,

    /// <summary>移动、复制、哈希或删除失败；原文件通常仍在原处。</summary>
    Failed = 3,

    /// <summary>隔离文件已经由用户明确确认后清空。</summary>
    Purged = 4,
}

/// <summary>一条保守清理规则。所有根目录都必须是明确白名单，不支持整盘扫描。</summary>
public sealed class CleanupRule
{
    /// <summary>规则稳定标识。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>分组显示名称。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>允许扫描的目录根；不会清理根本身。</summary>
    public string RootPath { get; set; } = string.Empty;

    /// <summary>最后写入时间必须早于当前时间减去该天数。</summary>
    public int MinimumAgeDays { get; set; } = 30;

    /// <summary>风险级别。</summary>
    public CleanupRisk Risk { get; set; } = CleanupRisk.Low;

    /// <summary>是否默认勾选；开发工具缓存必须为 false。</summary>
    public bool DefaultSelected { get; set; } = true;

    /// <summary>是否为可选开发工具缓存。</summary>
    public bool IsDeveloperCache { get; set; }

    /// <summary>是否递归子目录；默认 true。</summary>
    public bool Recurse { get; set; } = true;

    /// <summary>删除方式说明，仅用于界面展示。</summary>
    public string DeleteMethod => "移入隔离区，可恢复";

    /// <summary>是否需要管理员。本功能永不提权，固定 false。</summary>
    public bool RequiresAdmin => false;
}

/// <summary>扫描发现的一个普通文件，或一个被安全规则排除的文件。</summary>
public sealed class CleanupItem
{
    /// <summary>本次扫描内的稳定标识（完整路径的规范化形式）。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>所属规则标识。</summary>
    public string RuleId { get; set; } = string.Empty;

    /// <summary>所属分组。</summary>
    public string RuleName { get; set; } = string.Empty;

    /// <summary>匹配规则的白名单根，恢复时用于重新校验原路径。</summary>
    public string RuleRootPath { get; set; } = string.Empty;

    /// <summary>完整原路径。</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>文件字节数。</summary>
    public long SizeBytes { get; set; }

    /// <summary>扫描时的最后写入时间（UTC）。</summary>
    public DateTime LastWriteTimeUtc { get; set; }

    /// <summary>风险级别。</summary>
    public CleanupRisk Risk { get; set; }

    /// <summary>是否建议清理。</summary>
    public bool IsRecommended { get; set; }

    /// <summary>是否通过全部保守规则；false 时绝不允许清理。</summary>
    public bool IsEligible { get; set; }

    /// <summary>界面是否勾选。即使被恶意改为 true，执行时仍会重新校验。</summary>
    public bool Selected { get; set; }

    /// <summary>排除原因；可清理项为空。</summary>
    public string ExclusionReason { get; set; } = string.Empty;

    /// <summary>删除方式说明。</summary>
    public string DeleteMethod => "移入隔离区，30 天内可恢复";

    /// <summary>风险中文文本。</summary>
    public string RiskText => this.Risk == CleanupRisk.Caution ? "谨慎：开发缓存" : "低：可重建";

    /// <summary>大小的人类可读文本。</summary>
    public string SizeText => FormatBytes(this.SizeBytes);

    /// <summary>最后修改时间的本地显示文本。</summary>
    public string ModifiedText => this.LastWriteTimeUtc == default
        ? string.Empty
        : this.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    /// <summary>字节数格式化，避免界面依赖额外转换器。</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes + " B";
        }

        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        int unit = -1;
        do
        {
            value /= 1024d;
            unit++;
        }
        while (value >= 1024d && unit < units.Length - 1);

        return value.ToString(value >= 100 ? "0" : "0.0") + " " + units[unit];
    }
}

/// <summary>扫描进度。路径只用于进度显示，不写入摘要日志。</summary>
public sealed class CleanupScanProgress
{
    /// <summary>已检查目录数。</summary>
    public int DirectoriesScanned { get; set; }

    /// <summary>已检查文件数（含排除项）。</summary>
    public int FilesScanned { get; set; }

    /// <summary>发现的可清理文件数。</summary>
    public int EligibleFiles { get; set; }

    /// <summary>可清理字节数。</summary>
    public long EligibleBytes { get; set; }

    /// <summary>当前目录。</summary>
    public string CurrentDirectory { get; set; } = string.Empty;
}

/// <summary>清理/恢复/清空的逐项进度。</summary>
public sealed class CleanupOperationProgress
{
    /// <summary>操作名称。</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>已处理项数。</summary>
    public int Completed { get; set; }

    /// <summary>总项数。</summary>
    public int Total { get; set; }

    /// <summary>成功项数。</summary>
    public int Succeeded { get; set; }

    /// <summary>失败项数。</summary>
    public int Failed { get; set; }

    /// <summary>跳过/冲突项数。</summary>
    public int Skipped { get; set; }

    /// <summary>因取消而未执行的项数。</summary>
    public int Cancelled { get; set; }

    /// <summary>已成功处理字节数。</summary>
    public long Bytes { get; set; }

    /// <summary>当前原路径或隔离记录编号。</summary>
    public string CurrentPath { get; set; } = string.Empty;
}

/// <summary>一次扫描的结果。Items 只含可清理项；最近修改、占用、受保护等位于 ExcludedItems。</summary>
public sealed class CleanupScanResult
{
    /// <summary>可清理项。</summary>
    public List<CleanupItem> Items { get; set; } = new List<CleanupItem>();

    /// <summary>被排除的文件及中文原因，供界面审计。</summary>
    public List<CleanupItem> ExcludedItems { get; set; } = new List<CleanupItem>();

    /// <summary>扫描过程中的非致命错误。</summary>
    public List<string> Errors { get; set; } = new List<string>();

    /// <summary>扫描摘要和中文事件。</summary>
    public List<string> Messages { get; set; } = new List<string>();

    /// <summary>已扫描文件数。</summary>
    public int FilesScanned { get; set; }

    /// <summary>已扫描目录数。</summary>
    public int DirectoriesScanned { get; set; }

    /// <summary>是否因达到安全上限而提前停止。</summary>
    public bool LimitReached { get; set; }

    /// <summary>是否被取消。</summary>
    public bool Cancelled { get; set; }

    /// <summary>是否正常完成；取消或根目录致命错误时为 false。</summary>
    public bool Completed { get; set; } = true;

    /// <summary>致命错误摘要；普通无权限子目录只进入 Errors。</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>开始时间（UTC）。</summary>
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>结束时间（UTC）。</summary>
    public DateTime FinishedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>可清理总字节数。</summary>
    public long TotalBytes => this.Items.Sum(item => item.SizeBytes);

    /// <summary>当前勾选的总字节数。</summary>
    public long SelectedBytes => this.Items.Where(item => item.Selected).Sum(item => item.SizeBytes);

    /// <summary>当前勾选项。</summary>
    [JsonIgnore]
    public IEnumerable<CleanupItem> SelectedItems => this.Items.Where(item => item.Selected && item.IsEligible);
}

/// <summary>单项清理、恢复或清空结果。</summary>
public sealed class CleanupItemResult
{
    /// <summary>关联隔离记录或扫描项标识。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>原路径；清空操作也只记录索引中的原路径用于报告。</summary>
    public string OriginalPath { get; set; } = string.Empty;

    /// <summary>是否真正完成目标动作。</summary>
    public bool Succeeded { get; set; }

    /// <summary>是否因冲突、占用、取消或安全规则而跳过。</summary>
    public bool Skipped { get; set; }

    /// <summary>是否失败；与跳过分开统计，避免把冲突当成系统错误。</summary>
    public bool Failed { get; set; }

    /// <summary>是否因取消而未执行。</summary>
    public bool Cancelled { get; set; }

    /// <summary>处理字节数。</summary>
    public long SizeBytes { get; set; }

    /// <summary>中文原因或成功说明。</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>成功后关联的隔离记录。</summary>
    public CleanupRecord? Record { get; set; }
}

/// <summary>批量操作真实结果；未处理项不会被计为成功。</summary>
public sealed class CleanupOperationResult
{
    /// <summary>操作名称：清理、恢复、清空。</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>本批预期总数。</summary>
    public int TotalCount { get; set; }

    /// <summary>逐项结果。</summary>
    public List<CleanupItemResult> Results { get; set; } = new List<CleanupItemResult>();

    /// <summary>成功数。</summary>
    public int Succeeded { get; set; }

    /// <summary>失败数。</summary>
    public int Failed { get; set; }

    /// <summary>冲突、占用或安全排除导致的跳过数。</summary>
    public int Skipped { get; set; }

    /// <summary>取消数。</summary>
    public int Cancelled { get; set; }

    /// <summary>成功处理的字节数。</summary>
    public long Bytes { get; set; }

    /// <summary>是否在批次中途取消。</summary>
    public bool CancelledBatch { get; set; }

    /// <summary>清空调用未给出确认时为 true，且不会删除任何文件。</summary>
    public bool ConfirmationRequired { get; set; }

    /// <summary>中文摘要与逐项消息。</summary>
    public List<string> Messages { get; set; } = new List<string>();

    /// <summary>是否没有失败、跳过、取消或确认缺失。</summary>
    [JsonIgnore]
    public bool CompleteSuccess => this.Failed == 0 && this.Skipped == 0
        && this.Cancelled == 0 && !this.CancelledBatch && !this.ConfirmationRequired;
}

/// <summary>隔离区索引根文档。</summary>
public sealed class CleanupIndexDocument
{
    /// <summary>索引结构版本，当前为 1。</summary>
    public int Version { get; set; } = 1;

    /// <summary>记录列表，包含恢复/清空后的历史状态。</summary>
    public List<CleanupRecord> Entries { get; set; } = new List<CleanupRecord>();
}

/// <summary>一个隔离文件的完整索引信息。</summary>
public sealed class CleanupRecord
{
    /// <summary>记录唯一标识，同时用于隔离文件名。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>原文件完整路径。</summary>
    public string OriginalPath { get; set; } = string.Empty;

    /// <summary>原路径所属白名单根，恢复时重新验证。</summary>
    public string RuleRootPath { get; set; } = string.Empty;

    /// <summary>规则标识。</summary>
    public string RuleId { get; set; } = string.Empty;

    /// <summary>隔离文件完整路径。</summary>
    public string QuarantinePath { get; set; } = string.Empty;

    /// <summary>文件大小。</summary>
    public long SizeBytes { get; set; }

    /// <summary>SHA-256 小写十六进制字符串。</summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>移入隔离区时间（UTC）。</summary>
    public DateTime QuarantinedAtUtc { get; set; }

    /// <summary>原文件最后写入时间（UTC）。</summary>
    public DateTime OriginalLastWriteTimeUtc { get; set; }

    /// <summary>当前状态。</summary>
    public CleanupRecordStatus Status { get; set; } = CleanupRecordStatus.Moving;

    /// <summary>最近一次错误或冲突原因。</summary>
    public string ErrorMessage { get; set; } = string.Empty;

    /// <summary>恢复时间（UTC）。</summary>
    public DateTime? RestoredAtUtc { get; set; }

    /// <summary>清空时间（UTC）。</summary>
    public DateTime? PurgedAtUtc { get; set; }

    /// <summary>界面是否选中恢复；不写入索引。</summary>
    [JsonIgnore]
    public bool IsSelected { get; set; }

    /// <summary>界面显示大小。</summary>
    [JsonIgnore]
    public string SizeText => CleanupItem.FormatBytes(this.SizeBytes);

    /// <summary>界面显示隔离时间。</summary>
    [JsonIgnore]
    public string QuarantinedAtText => this.QuarantinedAtUtc == default
        ? string.Empty
        : this.QuarantinedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    /// <summary>状态中文文本。</summary>
    [JsonIgnore]
    public string StatusText => this.Status switch
    {
        CleanupRecordStatus.Quarantined => "隔离中，可恢复",
        CleanupRecordStatus.Moving => "中断/待核对",
        CleanupRecordStatus.Restored => "已恢复",
        CleanupRecordStatus.Failed => "失败",
        CleanupRecordStatus.Purged => "已清空",
        _ => this.Status.ToString(),
    };
}

/// <summary>清理后台日志消息；App 层可转发到现有 UiLogger。</summary>
public sealed class CleanupLogMessage
{
    /// <summary>信息级别：Info/Warn/Error。</summary>
    public string Level { get; set; } = "Info";

    /// <summary>事件名称。</summary>
    public string EventName { get; set; } = "安全清理";

    /// <summary>中文详情；调用方不应写入文件内容。</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>发生时间（UTC）。</summary>
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
}
