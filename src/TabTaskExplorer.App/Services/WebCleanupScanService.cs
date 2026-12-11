using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Services;

/// <summary>
/// 网页端安全清理只读扫描服务：只创建内核扫描器，不引用隔离区写入、恢复或清空能力。
/// 同一时刻最多执行一次扫描；进行中的请求共享同一个后台任务，避免重复枚举磁盘。
/// </summary>
public sealed class WebCleanupScanService
{
    /// <summary>网页端唯一允许的清理动作名称。</summary>
    public const string ActionName = "cleanupscan";

    /// <summary>网页最多返回的可清理文件样本数；分组总数与字节数仍来自完整扫描结果。</summary>
    public const int MaxItemSamples = 200;

    /// <summary>网页最多返回的排除项样本数。</summary>
    public const int MaxExcludedSamples = 50;

    /// <summary>网页最多返回的错误摘要数。</summary>
    public const int MaxErrorSamples = 10;

    private readonly object operationGate = new object();
    private readonly Func<IReadOnlyList<CleanupRule>> rulesFactory;
    private Task<WebCleanupScanResponse>? currentScan;

    /// <summary>创建使用默认真实规则的扫描服务；只有请求到达后才访问这些固定目录。</summary>
    public WebCleanupScanService()
        : this(() => CleanupRuleFactory.CreateDefaultRules())
    {
    }

    /// <summary>注入规则工厂，供测试只扫描临时目录；网页请求本身不能传入规则或路径。</summary>
    internal WebCleanupScanService(Func<IReadOnlyList<CleanupRule>> rulesFactory)
    {
        this.rulesFactory = rulesFactory ?? throw new ArgumentNullException(nameof(rulesFactory));
    }

    /// <summary>获取一次扫描；已有扫描正在运行时直接共享其任务。</summary>
    public Task<WebCleanupScanResponse> ScanAsync()
    {
        lock (this.operationGate)
        {
            if (this.currentScan != null && !this.currentScan.IsCompleted)
            {
                return this.currentScan;
            }

            this.currentScan = Task.Run(this.ScanCoreAsync);
            return this.currentScan;
        }
    }

    private async Task<WebCleanupScanResponse> ScanCoreAsync()
    {
        IReadOnlyList<CleanupRule> rules = this.rulesFactory();
        CleanupPathPolicy pathPolicy = new CleanupPathPolicy();
        CleanupScanner scanner = new CleanupScanner(rules, pathPolicy);
        CleanupScanResult result = await scanner.ScanAsync().ConfigureAwait(false);

        string status;
        string statusText;
        if (result.Cancelled)
        {
            status = "cancelled";
            statusText = "扫描已取消，以下为已完成部分的统计";
        }
        else if (!result.Completed)
        {
            status = "failed";
            statusText = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "扫描未完成" : result.ErrorMessage;
        }
        else if (result.LimitReached)
        {
            status = "limit-reached";
            statusText = "已达到扫描安全上限，结果为提前停止时的部分统计";
        }
        else
        {
            status = "completed";
            statusText = "扫描完成；仅发现可重建的候选文件，未删除或移动任何内容";
        }

        WebCleanupScanResponse response = new WebCleanupScanResponse
        {
            Status = status,
            StatusText = statusText,
            Completed = result.Completed,
            Cancelled = result.Cancelled,
            LimitReached = result.LimitReached,
            FilesScanned = result.FilesScanned,
            DirectoriesScanned = result.DirectoriesScanned,
            EligibleCount = result.Items.Count,
            TotalBytes = result.TotalBytes,
            TotalSizeText = CleanupItem.FormatBytes(result.TotalBytes),
            ExcludedCount = result.ExcludedItems.Count,
            ErrorCount = result.Errors.Count,
            RuleCount = rules.Count,
            StartedAtUtc = result.StartedAtUtc,
            FinishedAtUtc = result.FinishedAtUtc,
            ScopeText = "仅使用内置用户临时文件、本程序旧日志与缓存规则；不接受网页传入路径，不扫描文档、桌面、下载、源码项目或系统关键目录。",
            OperationHint = "网页端仅扫描，不提供清理、恢复或清空；清理与恢复请在桌面端安全清理中心操作。",
        };

        foreach (IGrouping<string, CleanupItem> grouping in result.Items
                     .GroupBy(item => item.RuleId ?? string.Empty, StringComparer.Ordinal)
                     .OrderByDescending(group => group.Sum(item => item.SizeBytes))
                     .ThenBy(group => group.Key, StringComparer.Ordinal))
        {
            CleanupItem first = grouping.First();
            response.Groups.Add(new WebCleanupGroup
            {
                RuleId = grouping.Key,
                DisplayName = first.RuleName,
                RiskText = first.RiskText,
                Count = grouping.Count(),
                TotalBytes = grouping.Sum(item => item.SizeBytes),
                TotalSizeText = CleanupItem.FormatBytes(grouping.Sum(item => item.SizeBytes)),
                RecommendedCount = grouping.Count(item => item.IsRecommended),
                DeleteMethod = first.DeleteMethod,
            });
        }

        foreach (CleanupItem item in result.Items.Take(MaxItemSamples))
        {
            response.Items.Add(new WebCleanupFileSample
            {
                RuleId = item.RuleId,
                RuleName = item.RuleName,
                FullPath = item.FullPath,
                SizeBytes = item.SizeBytes,
                SizeText = item.SizeText,
                ModifiedText = item.ModifiedText,
                RiskText = item.RiskText,
                IsRecommended = item.IsRecommended,
                DeleteMethod = item.DeleteMethod,
            });
        }

        response.ItemSampleCount = response.Items.Count;
        response.HasMoreItems = result.Items.Count > response.Items.Count;

        foreach (CleanupItem item in result.ExcludedItems.Take(MaxExcludedSamples))
        {
            response.ExcludedItems.Add(new WebCleanupExcludedSample
            {
                RuleName = item.RuleName,
                FullPath = item.FullPath,
                Reason = item.ExclusionReason,
                SizeBytes = item.SizeBytes,
                ModifiedText = item.ModifiedText,
            });
        }

        response.ExcludedSampleCount = response.ExcludedItems.Count;
        response.HasMoreExcludedItems = result.ExcludedItems.Count > response.ExcludedItems.Count;
        foreach (string error in result.Errors.Take(MaxErrorSamples))
        {
            response.ErrorSamples.Add(error);
        }

        return response;
    }
}

/// <summary>扫描传输范围校验：会话、CSRF、同源、来源白名单仍由 WebServiceHost 统一执行。</summary>
public static class WebCleanupScanPolicy
{
    /// <summary>只允许回环地址发起只读清理扫描；即使其他端口已通过账号认证也不开放。</summary>
    public static bool IsLoopback(IPAddress? address)
    {
        return address != null && IPAddress.IsLoopback(WebAccessControl.NormalizeAddress(address));
    }

    /// <summary>检查回环来源和路径方案；受限路径方案不能扫描固定默认根，避免超出已授权目录。</summary>
    public static bool IsAllowedScope(WebAccessProfile profile, IPAddress? remoteAddress, out string reason)
    {
        if (!IsLoopback(remoteAddress))
        {
            reason = "安全清理只读扫描仅允许本机回环来源";
            return false;
        }

        if (profile.AllowedPaths != null && profile.AllowedPaths.Count > 0)
        {
            reason = "当前权限方案限定了可访问目录，不能执行默认真实清理规则扫描";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>cleanupscan 只接受动作名与工作区编号；出现 arg、路径、规则、其他查询键或请求体都拒绝。</summary>
    public static bool HasUnsupportedParameters(int bodyLength, IEnumerable<string> queryKeys)
    {
        if (bodyLength > 0)
        {
            return true;
        }

        foreach (string key in queryKeys)
        {
            if (!string.Equals(key, "a", StringComparison.Ordinal)
                && !string.Equals(key, "w", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>网页只读扫描响应：只包含统计、分组与样本，不包含勾选执行或隔离记录。</summary>
public sealed class WebCleanupScanResponse
{
    /// <summary>固定动作名，便于客户端识别响应。</summary>
    public string Action => WebCleanupScanService.ActionName;

    /// <summary>固定为 true；网页没有对应的写操作。</summary>
    public bool ReadOnly => true;

    /// <summary>completed / limit-reached / cancelled / failed。</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>状态中文说明。</summary>
    public string StatusText { get; set; } = string.Empty;

    /// <summary>扫描是否正常结束。</summary>
    public bool Completed { get; set; }

    /// <summary>是否取消；当前 Web 请求不会主动取消。</summary>
    public bool Cancelled { get; set; }

    /// <summary>是否达到文件或目录安全上限。</summary>
    public bool LimitReached { get; set; }

    /// <summary>已检查文件数。</summary>
    public int FilesScanned { get; set; }

    /// <summary>已检查目录数。</summary>
    public int DirectoriesScanned { get; set; }

    /// <summary>通过全部保守规则的候选文件数。</summary>
    public int EligibleCount { get; set; }

    /// <summary>候选文件总字节数。</summary>
    public long TotalBytes { get; set; }

    /// <summary>候选文件总大小的中文显示。</summary>
    public string TotalSizeText { get; set; } = string.Empty;

    /// <summary>被最近修改、占用、重解析点等原因排除的文件数。</summary>
    public int ExcludedCount { get; set; }

    /// <summary>无权限、目录读取失败等错误数。</summary>
    public int ErrorCount { get; set; }

    /// <summary>本次使用的固定规则数量。</summary>
    public int RuleCount { get; set; }

    /// <summary>扫描开始时间（UTC）。</summary>
    public DateTime StartedAtUtc { get; set; }

    /// <summary>扫描结束时间（UTC）。</summary>
    public DateTime FinishedAtUtc { get; set; }

    /// <summary>扫描范围与路径边界说明。</summary>
    public string ScopeText { get; set; } = string.Empty;

    /// <summary>网页端能力边界提示。</summary>
    public string OperationHint { get; set; } = string.Empty;

    /// <summary>按规则分组的统计。</summary>
    public List<WebCleanupGroup> Groups { get; } = new List<WebCleanupGroup>();

    /// <summary>可清理文件样本，最多 200 项。</summary>
    public List<WebCleanupFileSample> Items { get; } = new List<WebCleanupFileSample>();

    /// <summary>实际返回的可清理样本数。</summary>
    public int ItemSampleCount { get; set; }

    /// <summary>是否还有未放入样本列表的可清理文件。</summary>
    public bool HasMoreItems { get; set; }

    /// <summary>排除项样本，最多 50 项。</summary>
    public List<WebCleanupExcludedSample> ExcludedItems { get; } = new List<WebCleanupExcludedSample>();

    /// <summary>实际返回的排除项样本数。</summary>
    public int ExcludedSampleCount { get; set; }

    /// <summary>是否还有未返回的排除项。</summary>
    public bool HasMoreExcludedItems { get; set; }

    /// <summary>有限的中文错误摘要。</summary>
    public List<string> ErrorSamples { get; } = new List<string>();
}

/// <summary>一个规则分组的只读统计。</summary>
public sealed class WebCleanupGroup
{
    /// <summary>规则标识。</summary>
    public string RuleId { get; set; } = string.Empty;

    /// <summary>规则中文名称。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>风险中文说明。</summary>
    public string RiskText { get; set; } = string.Empty;

    /// <summary>组内候选文件数。</summary>
    public int Count { get; set; }

    /// <summary>组内候选文件总字节数。</summary>
    public long TotalBytes { get; set; }

    /// <summary>组内大小中文显示。</summary>
    public string TotalSizeText { get; set; } = string.Empty;

    /// <summary>其中建议清理的数量。</summary>
    public int RecommendedCount { get; set; }

    /// <summary>桌面端删除方式说明；网页不执行该动作。</summary>
    public string DeleteMethod { get; set; } = string.Empty;
}

/// <summary>可清理候选文件的只读样本。</summary>
public sealed class WebCleanupFileSample
{
    /// <summary>所属规则标识。</summary>
    public string RuleId { get; set; } = string.Empty;

    /// <summary>所属规则名称。</summary>
    public string RuleName { get; set; } = string.Empty;

    /// <summary>文件完整路径，供用户在桌面端核对。</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>文件字节数。</summary>
    public long SizeBytes { get; set; }

    /// <summary>文件大小中文显示。</summary>
    public string SizeText { get; set; } = string.Empty;

    /// <summary>最后修改时间的本地显示。</summary>
    public string ModifiedText { get; set; } = string.Empty;

    /// <summary>风险中文说明。</summary>
    public string RiskText { get; set; } = string.Empty;

    /// <summary>是否属于桌面端建议项；网页不提供勾选。</summary>
    public bool IsRecommended { get; set; }

    /// <summary>桌面端删除方式说明。</summary>
    public string DeleteMethod { get; set; } = string.Empty;
}

/// <summary>被排除文件的只读样本。</summary>
public sealed class WebCleanupExcludedSample
{
    /// <summary>所属规则名称。</summary>
    public string RuleName { get; set; } = string.Empty;

    /// <summary>文件完整路径。</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>中文排除原因。</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>文件大小；无法读取时为 0。</summary>
    public long SizeBytes { get; set; }

    /// <summary>最后修改时间的本地显示；无法读取时为空。</summary>
    public string ModifiedText { get; set; } = string.Empty;
}
