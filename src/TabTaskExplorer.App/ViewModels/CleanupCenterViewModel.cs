using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>扫描结果中的一个规则分组，组内只放可执行/已发现的清理项。</summary>
public sealed class CleanupGroupViewModel : INotifyPropertyChanged
{
    /// <summary>创建分组。</summary>
    public CleanupGroupViewModel(string ruleId, string name, CleanupRisk risk,
        IEnumerable<CleanupItem> items)
    {
        this.RuleId = ruleId;
        this.DisplayName = name;
        this.Risk = risk;
        foreach (CleanupItem item in items)
        {
            this.Items.Add(item);
        }
    }

    /// <summary>规则标识。</summary>
    public string RuleId { get; }

    /// <summary>分组名称。</summary>
    public string DisplayName { get; }

    /// <summary>风险级别。</summary>
    public CleanupRisk Risk { get; }

    /// <summary>风险中文说明。</summary>
    public string RiskText => this.Risk == CleanupRisk.Caution ? "谨慎选择：开发工具缓存" : "低风险：可重建文件";

    /// <summary>组内文件。</summary>
    public ObservableCollection<CleanupItem> Items { get; } = new ObservableCollection<CleanupItem>();

    /// <summary>组内文件数。</summary>
    public int Count => this.Items.Count;

    /// <summary>组内总字节数。</summary>
    public long TotalBytes => this.Items.Sum(item => item.SizeBytes);

    /// <summary>组内大小文本。</summary>
    public string TotalSizeText => CleanupItem.FormatBytes(this.TotalBytes);

    /// <summary>组标题。</summary>
    public string Header => this.DisplayName + "（" + this.Count + " 项，" + this.TotalSizeText + "）";

    /// <summary>组内文件被移走后刷新标题和合计。</summary>
    internal void RefreshSummary()
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.Count)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.TotalBytes)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.TotalSizeText)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.Header)));
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 安全清理中心桌面视图模型：默认只扫描和展示；清理、恢复、清空均由用户动作触发，
/// 清空必须把二次确认结果传给内核服务。不包含任何定时或自动清空任务。
/// </summary>
public sealed class CleanupCenterViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly CleanupScanner scanner;
    private readonly CleanupQuarantineService quarantineService;

    private CancellationTokenSource? currentCancellation;
    private bool isBusy;
    private string statusText = "尚未扫描。点击“开始扫描”只检查白名单内的旧文件，不会删除或移动任何内容。";
    private string scanSummary = "未扫描";
    private string selectionSummary = "已选 0 项，0 B";
    private string quarantineSummary = "正在读取隔离区索引……";
    private string progressText = string.Empty;
    private double progressValue;
    private double progressMaximum = 1;
    private bool isProgressIndeterminate;
    private string indexWarning = string.Empty;
    private string lastOperationSummary = string.Empty;

    /// <summary>供设计器和独立窗口使用：创建默认规则与默认隔离服务，但不自动扫描。</summary>
    public CleanupCenterViewModel()
        : this(CleanupRuleFactory.CreateDefaultRules(), null, null)
    {
    }

    /// <summary>使用规则、可选隔离服务和路径策略创建视图模型；测试可注入临时目录服务。</summary>
    public CleanupCenterViewModel(IEnumerable<CleanupRule> rules,
        CleanupQuarantineService? quarantineService = null, CleanupPathPolicy? pathPolicy = null)
    {
        this.quarantineService = quarantineService
            ?? new CleanupQuarantineService((CleanupQuarantineOptions?)null, pathPolicy);
        this.PathPolicy = pathPolicy ?? this.quarantineService.PathPolicy;
        this.scanner = new CleanupScanner(rules, this.PathPolicy,
            new[] { this.quarantineService.QuarantineDirectory });
        this.RefreshRecords(retryIndexLoad: true);
    }

    /// <summary>直接注入扫描器与隔离服务，供测试或后续组合根复用。</summary>
    public CleanupCenterViewModel(CleanupScanner scanner, CleanupQuarantineService quarantineService)
    {
        this.scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        this.quarantineService = quarantineService ?? throw new ArgumentNullException(nameof(quarantineService));
        this.PathPolicy = scanner.PathPolicy;
        this.RefreshRecords();
    }

    /// <summary>属性变更通知。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>可清理项的规则分组。</summary>
    public ObservableCollection<CleanupGroupViewModel> Groups { get; } =
        new ObservableCollection<CleanupGroupViewModel>();

    /// <summary>最近修改、占用、越界、源码保护等排除项及原因。</summary>
    public ObservableCollection<CleanupItem> ExcludedItems { get; } =
        new ObservableCollection<CleanupItem>();

    /// <summary>扫描错误和中文提示。</summary>
    public ObservableCollection<string> ScanMessages { get; } = new ObservableCollection<string>();

    /// <summary>隔离索引中的活动与历史记录。</summary>
    public ObservableCollection<CleanupRecord> Records { get; } =
        new ObservableCollection<CleanupRecord>();

    /// <summary>最近一次批量操作的逐项真实结果。</summary>
    public ObservableCollection<CleanupItemResult> Results { get; } =
        new ObservableCollection<CleanupItemResult>();

    /// <summary>批量结果摘要与消息。</summary>
    public ObservableCollection<string> ResultMessages { get; } = new ObservableCollection<string>();

    /// <summary>当前状态中文文本。</summary>
    public string StatusText
    {
        get { return this.statusText; }
        private set { this.SetField(ref this.statusText, value); }
    }

    /// <summary>供窗口在未进入后台流程时更新明确的中文提示。</summary>
    public string StatusTextForUi
    {
        set { this.StatusText = value; }
    }

    /// <summary>扫描文件数、可清理大小和排除数量。</summary>
    public string ScanSummary
    {
        get { return this.scanSummary; }
        private set { this.SetField(ref this.scanSummary, value); }
    }

    /// <summary>当前勾选数量与字节数。</summary>
    public string SelectionSummary
    {
        get { return this.selectionSummary; }
        private set { this.SetField(ref this.selectionSummary, value); }
    }

    /// <summary>隔离区位置、活动记录数与容量信息。</summary>
    public string QuarantineSummary
    {
        get { return this.quarantineSummary; }
        private set { this.SetField(ref this.quarantineSummary, value); }
    }

    /// <summary>索引损坏/保护错误；非空时禁止文件变更。</summary>
    public string IndexWarning
    {
        get { return this.indexWarning; }
        private set
        {
            if (this.SetField(ref this.indexWarning, value))
            {
                this.OnPropertyChanged(nameof(this.HasIndexWarning));
            }
        }
    }

    /// <summary>是否存在索引警告。</summary>
    public bool HasIndexWarning => !string.IsNullOrWhiteSpace(this.IndexWarning);

    /// <summary>最近一次操作摘要。</summary>
    public string LastOperationSummary
    {
        get { return this.lastOperationSummary; }
        private set { this.SetField(ref this.lastOperationSummary, value); }
    }

    /// <summary>是否正在扫描或执行文件操作。</summary>
    public bool IsBusy
    {
        get { return this.isBusy; }
        private set
        {
            if (this.SetField(ref this.isBusy, value))
            {
                this.OnPropertyChanged(nameof(this.IsIdle));
                this.OnPropertyChanged(nameof(this.CanCancel));
                this.OnPropertyChanged(nameof(this.CanStart));
                this.OnPropertyChanged(nameof(this.CanExecuteActions));
            }
        }
    }

    /// <summary>是否空闲。</summary>
    public bool IsIdle => !this.IsBusy;

    /// <summary>是否可取消当前任务。</summary>
    public bool CanCancel => this.IsBusy;

    /// <summary>是否可开始新扫描。</summary>
    public bool CanStart => !this.IsBusy;

    /// <summary>是否可执行清理/恢复/清空。</summary>
    public bool CanExecuteActions => !this.IsBusy && !this.quarantineService.IsIndexFaulted;

    /// <summary>进度文字。</summary>
    public string ProgressText
    {
        get { return this.progressText; }
        private set { this.SetField(ref this.progressText, value); }
    }

    /// <summary>进度条当前值。</summary>
    public double ProgressValue
    {
        get { return this.progressValue; }
        private set { this.SetField(ref this.progressValue, value); }
    }

    /// <summary>进度条最大值。</summary>
    public double ProgressMaximum
    {
        get { return this.progressMaximum; }
        private set { this.SetField(ref this.progressMaximum, value); }
    }

    /// <summary>扫描总数未知时使用不确定进度。</summary>
    public bool IsProgressIndeterminate
    {
        get { return this.isProgressIndeterminate; }
        private set { this.SetField(ref this.isProgressIndeterminate, value); }
    }

    /// <summary>路径策略，供窗口或测试核对。</summary>
    public CleanupPathPolicy PathPolicy { get; }

    /// <summary>隔离服务，供主线或测试读取结果与索引。</summary>
    public CleanupQuarantineService QuarantineService => this.quarantineService;

    /// <summary>开始后台只读扫描；不会自动勾选谨慎项，也不会删除任何文件。</summary>
    public async Task<CleanupScanResult?> ScanAsync(CancellationToken? cancellationToken = null)
    {
        if (this.IsBusy)
        {
            return null;
        }

        CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken ?? CancellationToken.None);
        this.currentCancellation = linked;
        this.IsBusy = true;
        this.IsProgressIndeterminate = true;
        this.ProgressText = "正在枚举白名单目录……";
        this.StatusText = "正在扫描；此阶段只读取文件信息，不移动、不删除。";
        this.ScanMessages.Clear();

        Progress<CleanupScanProgress> progress = new Progress<CleanupScanProgress>(value =>
        {
            this.ProgressText = "目录=" + value.DirectoriesScanned + "，文件=" + value.FilesScanned
                + "，可清理=" + value.EligibleFiles + "（"
                + CleanupItem.FormatBytes(value.EligibleBytes) + "）";
        });

        try
        {
            CleanupScanResult result = await this.scanner.ScanAsync(linked.Token, progress);
            this.ApplyScanResult(result);
            return result;
        }
        catch (Exception error)
        {
            this.StatusText = "扫描失败：" + error.Message;
            this.ScanMessages.Add(this.StatusText);
            UiLogger.LogError(LogCategories.File, "安全清理扫描", "扫描发生未预期异常", error);
            return null;
        }
        finally
        {
            this.IsProgressIndeterminate = false;
            this.ProgressText = string.Empty;
            this.IsBusy = false;
            linked.Dispose();
            if (ReferenceEquals(this.currentCancellation, linked))
            {
                this.currentCancellation = null;
            }
        }
    }

    /// <summary>清理当前勾选且仍通过资格检查的扫描项。</summary>
    public async Task<CleanupOperationResult?> CleanSelectedAsync()
    {
        List<CleanupItem> selected = this.Groups.SelectMany(group => group.Items)
            .Where(item => item.Selected && item.IsEligible)
            .ToList();
        if (selected.Count == 0)
        {
            this.StatusText = "没有勾选可清理项；未移动任何文件。";
            this.RefreshSelectionSummary();
            return null;
        }

        return await this.RunOperationAsync("清理", selected.Count,
            (token, progress) => this.quarantineService.QuarantineAsync(selected, token, progress,
                this.OnServiceLog),
            this.RemoveCleanedItems);
    }

    /// <summary>恢复勾选的隔离中记录。目标冲突、无权限或哈希不符均不会覆盖。</summary>
    public async Task<CleanupOperationResult?> RestoreSelectedAsync()
    {
        List<CleanupRecord> selected = this.Records
            .Where(record => record.IsSelected && record.Status == CleanupRecordStatus.Quarantined)
            .ToList();
        if (selected.Count == 0)
        {
            this.StatusText = "没有勾选“隔离中”的记录；未恢复任何文件。";
            return null;
        }

        return await this.RunOperationAsync("恢复", selected.Count,
            (token, progress) => this.quarantineService.RestoreAsync(selected, token, progress,
                this.OnServiceLog),
            null);
    }

    /// <summary>
    /// 清空勾选记录。confirmed 必须来自窗口的二次确认；false 时内核直接返回
    /// ConfirmationRequired，不删除任何文件。未到保留期的记录仍会被逐项跳过。
    /// </summary>
    public async Task<CleanupOperationResult?> PurgeSelectedAsync(bool confirmed)
    {
        List<CleanupRecord> selected = this.Records
            .Where(record => record.IsSelected && record.Status == CleanupRecordStatus.Quarantined)
            .ToList();
        if (selected.Count == 0)
        {
            this.StatusText = "没有勾选“隔离中”的记录；未清空任何文件。";
            return null;
        }

        if (!confirmed)
        {
            CleanupOperationResult confirmation = await this.quarantineService.PurgeAsync(
                selected, false, CancellationToken.None, null, this.OnServiceLog);
            this.ApplyOperationResult(confirmation);
            this.StatusText = "已取消清空：需要二次确认，未删除任何文件。";
            return confirmation;
        }

        return await this.RunOperationAsync("清空", selected.Count,
            (token, progress) => this.quarantineService.PurgeAsync(selected, true, token, progress,
                this.OnServiceLog),
            null);
    }

    /// <summary>显式清空所有已到期记录；仍需 confirmed=true，且不会自动调用。</summary>
    public async Task<CleanupOperationResult?> PurgeExpiredAsync(bool confirmed)
    {
        if (!confirmed)
        {
            this.StatusText = "清空到期记录需要二次确认；未删除任何文件。";
            return null;
        }

        List<CleanupRecord> expired = this.quarantineService.GetRecords()
            .Where(record => record.Status == CleanupRecordStatus.Quarantined
                && this.quarantineService.IsPurgeDue(record))
            .ToList();
        if (expired.Count == 0)
        {
            this.StatusText = "当前没有已到保留期的隔离记录；未删除任何文件。";
            return null;
        }

        return await this.RunOperationAsync("清空到期", expired.Count,
            (token, progress) => this.quarantineService.PurgeAsync(expired, true, token, progress,
                this.OnServiceLog),
            null);
    }

    /// <summary>勾选所有低风险、建议清理且合法的项目；谨慎开发缓存不会被选中。</summary>
    public int SelectSafeItems()
    {
        int changed = 0;
        foreach (CleanupItem item in this.Groups.SelectMany(group => group.Items))
        {
            bool safe = item.IsEligible && item.IsRecommended && item.Risk == CleanupRisk.Low;
            item.Selected = safe;
            if (safe)
            {
                changed++;
            }
        }

        this.RebuildGroupBindings();
        this.RefreshSelectionSummary();
        this.StatusText = "已选择 " + changed + " 个建议的低风险项；请核对路径后再点击“清理选中”。";
        return changed;
    }

    /// <summary>取消所有扫描项勾选。</summary>
    public void SelectNone()
    {
        foreach (CleanupItem item in this.Groups.SelectMany(group => group.Items))
        {
            item.Selected = false;
        }

        this.RebuildGroupBindings();
        this.RefreshSelectionSummary();
    }

    /// <summary>重新计算勾选数量；CheckBox 的 Click/Checked 事件应调用此方法。</summary>
    public void RefreshSelectionSummary()
    {
        List<CleanupItem> selected = this.Groups.SelectMany(group => group.Items)
            .Where(item => item.Selected && item.IsEligible)
            .ToList();
        long bytes = selected.Sum(item => item.SizeBytes);
        this.SelectionSummary = "已选 " + selected.Count + " 项，" + CleanupItem.FormatBytes(bytes)
            + "；清理后进入隔离区，可恢复";
    }

    /// <summary>重新读取容量显示；用户点击刷新时可显式重试损坏/冲突索引。</summary>
    public void RefreshRecords(bool retryIndexLoad = false)
    {
        string error = this.quarantineService.IndexError ?? string.Empty;
        if (retryIndexLoad)
        {
            this.quarantineService.TryReloadIndex(out error);
        }
        this.IndexWarning = this.quarantineService.IsIndexFaulted
            ? error + (string.IsNullOrWhiteSpace(this.quarantineService.LastIndexBackupPath)
                ? string.Empty
                : "；备份=" + this.quarantineService.LastIndexBackupPath)
            : string.Empty;
        this.OnPropertyChanged(nameof(this.CanExecuteActions));

        IReadOnlyList<CleanupRecord> records = this.quarantineService.GetRecords();
        this.Records.Clear();
        foreach (CleanupRecord record in records.OrderByDescending(record => record.QuarantinedAtUtc))
        {
            record.IsSelected = false;
            this.Records.Add(record);
        }

        int active = records.Count(record => record.Status == CleanupRecordStatus.Quarantined);
        long activeBytes = records.Where(record => record.Status == CleanupRecordStatus.Quarantined)
            .Sum(record => record.SizeBytes);
        int due = records.Count(record => record.Status == CleanupRecordStatus.Quarantined
            && this.quarantineService.IsPurgeDue(record));
        string usage = this.quarantineService.TryGetQuarantineUsageBytes(out long actualBytes,
            out string usageError)
            ? "实际文件=" + CleanupItem.FormatBytes(actualBytes)
            : "容量读取失败：" + usageError;
        this.QuarantineSummary = "隔离区=" + this.quarantineService.QuarantineDirectory
            + "；可恢复=" + active + " 项 / " + CleanupItem.FormatBytes(activeBytes)
            + "；已到期=" + due + " 项；" + usage
            + "；默认保留 " + this.quarantineService.RetentionDays + " 天，不会自动删除";
    }

    /// <summary>更新隔离记录勾选数量。</summary>
    public void RefreshRecordSelectionSummary()
    {
        int selected = this.Records.Count(record => record.IsSelected
            && record.Status == CleanupRecordStatus.Quarantined);
        this.StatusText = selected == 0
            ? "未勾选隔离记录。"
            : "已勾选 " + selected + " 条隔离记录；恢复不会覆盖同名目标，清空需二次确认。";
    }

    /// <summary>请求取消当前扫描或文件批次；已完成项保留真实结果。</summary>
    public void CancelCurrent()
    {
        if (this.currentCancellation == null || !this.IsBusy)
        {
            this.StatusText = "当前没有可取消的任务。";
            return;
        }

        try
        {
            this.currentCancellation.Cancel();
            this.StatusText = "已请求取消；正在完成当前文件操作，已完成项不会被计为未执行。";
            this.ProgressText = "正在取消……";
            UiLogger.LogInfo(LogCategories.File, "安全清理取消", "用户请求取消当前扫描或文件操作");
        }
        catch (ObjectDisposedException)
        {
            // 任务恰好在点击时结束，忽略竞态。
        }
    }

    /// <summary>关闭窗口时取消后台任务；不会自动清空或删除隔离文件。</summary>
    public void Dispose()
    {
        try
        {
            this.currentCancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task<CleanupOperationResult?> RunOperationAsync(string operation, int total,
        Func<CancellationToken, IProgress<CleanupOperationProgress>,
            Task<CleanupOperationResult>> invoke,
        Action<CleanupOperationResult>? onSuccess)
    {
        if (this.IsBusy)
        {
            return null;
        }

        if (this.quarantineService.IsIndexFaulted)
        {
            this.RefreshRecords(retryIndexLoad: true);
            this.StatusText = "索引处于保护状态，未执行" + operation + "。请先处理 IndexWarning 中的问题。";
            return new CleanupOperationResult
            {
                Operation = operation,
                TotalCount = total,
                Failed = total,
                Messages = { this.StatusText },
            };
        }

        CancellationTokenSource linked = new CancellationTokenSource();
        this.currentCancellation = linked;
        this.IsBusy = true;
        this.IsProgressIndeterminate = false;
        this.ProgressMaximum = Math.Max(1, total);
        this.ProgressValue = 0;
        this.ProgressText = operation + "准备中，共 " + total + " 项……";
        this.StatusText = "正在" + operation + "；单项失败不会中断整批。";
        this.Results.Clear();
        this.ResultMessages.Clear();

        Progress<CleanupOperationProgress> progress = new Progress<CleanupOperationProgress>(value =>
        {
            this.ProgressMaximum = Math.Max(1, value.Total);
            this.ProgressValue = value.Completed;
            this.ProgressText = operation + " " + value.Completed + "/" + value.Total
                + "；成功=" + value.Succeeded + "，失败=" + value.Failed
                + "，跳过=" + value.Skipped;
        });

        try
        {
            CleanupOperationResult result = await invoke(linked.Token, progress);
            this.ApplyOperationResult(result);
            if (result.Succeeded > 0)
            {
                onSuccess?.Invoke(result);
                this.RebuildGroupBindings();
            }

            this.RefreshSelectionSummary();
            this.RefreshRecords();
            this.StatusText = operation + (result.CancelledBatch ? "已取消" : "完成")
                + "：总数=" + result.TotalCount + "，成功=" + result.Succeeded
                + "，失败=" + result.Failed + "，跳过=" + result.Skipped
                + "，取消=" + result.Cancelled + "，成功字节="
                + CleanupItem.FormatBytes(result.Bytes) + "。";
            this.LastOperationSummary = this.StatusText;
            UiLogger.LogInfo(LogCategories.File, "安全清理批次", this.StatusText
                + " 操作=" + operation + " 确认=" + (operation == "清空" || operation == "清空到期"
                    ? "调用方已明确确认" : "不适用"));
            return result;
        }
        catch (Exception error)
        {
            this.StatusText = operation + "发生未预期错误：" + error.Message;
            this.ResultMessages.Add(this.StatusText);
            UiLogger.LogError(LogCategories.File, "安全清理批次", operation + "发生未预期异常", error);
            return null;
        }
        finally
        {
            this.IsBusy = false;
            this.ProgressText = string.Empty;
            linked.Dispose();
            if (ReferenceEquals(this.currentCancellation, linked))
            {
                this.currentCancellation = null;
            }
        }
    }

    private void ApplyScanResult(CleanupScanResult result)
    {
        this.Groups.Clear();
        this.ExcludedItems.Clear();
        this.ScanMessages.Clear();

        foreach (IGrouping<string, CleanupItem> grouping in result.Items
                     .GroupBy(item => item.RuleId)
                     .OrderBy(group => group.First().RuleName, StringComparer.CurrentCulture))
        {
            CleanupItem first = grouping.First();
            this.Groups.Add(new CleanupGroupViewModel(first.RuleId, first.RuleName, first.Risk,
                grouping));
        }

        foreach (CleanupItem item in result.ExcludedItems)
        {
            this.ExcludedItems.Add(item);
        }

        foreach (string message in result.Messages)
        {
            this.ScanMessages.Add(message);
        }

        foreach (string error in result.Errors)
        {
            if (!result.Messages.Contains(error))
            {
                this.ScanMessages.Add(error);
            }
        }

        this.ScanSummary = "扫描文件=" + result.FilesScanned + "，目录=" + result.DirectoriesScanned
            + "；可清理=" + result.Items.Count + " 项 / " + CleanupItem.FormatBytes(result.TotalBytes)
            + "；排除=" + result.ExcludedItems.Count + "；错误=" + result.Errors.Count
            + (result.LimitReached ? "；达到安全上限" : string.Empty)
            + (result.Cancelled ? "；已取消" : result.Completed ? "；已完成" : "；未完整完成");
        this.StatusText = result.Cancelled
            ? "扫描已取消，保留已发现结果；尚未移动或删除任何文件。"
            : "扫描完成。默认仅勾选低风险建议项；请展开分组核对路径、风险和排除原因。";
        this.RefreshSelectionSummary();
        this.RefreshRecords();
        UiLogger.LogInfo(LogCategories.File, "安全清理扫描", this.ScanSummary
            + "；扫描阶段未修改文件");
    }

    private void ApplyOperationResult(CleanupOperationResult result)
    {
        this.Results.Clear();
        foreach (CleanupItemResult item in result.Results)
        {
            this.Results.Add(item);
        }

        this.ResultMessages.Clear();
        foreach (string message in result.Messages)
        {
            this.ResultMessages.Add(message);
        }

        if (result.ConfirmationRequired)
        {
            this.StatusText = "清空需要二次确认；未删除任何文件。";
        }
    }

    /// <summary>批量替换分组集合，确保 POCO 的勾选状态在“全选/全不选”后刷新到复选框。</summary>
    private void RebuildGroupBindings()
    {
        List<CleanupGroupViewModel> rebuilt = new List<CleanupGroupViewModel>();
        foreach (CleanupGroupViewModel group in this.Groups)
        {
            rebuilt.Add(new CleanupGroupViewModel(group.RuleId, group.DisplayName, group.Risk,
                group.Items));
        }

        this.Groups.Clear();
        foreach (CleanupGroupViewModel group in rebuilt)
        {
            this.Groups.Add(group);
        }
    }

    private void RemoveCleanedItems(CleanupOperationResult result)
    {
        // 成功结果的 Id 是隔离记录 Id，因此按原路径而不是 Id 移除扫描行。
        HashSet<string> succeededPaths = new HashSet<string>(result.Results
            .Where(item => item.Succeeded)
            .Select(item => item.OriginalPath), StringComparer.OrdinalIgnoreCase);
        List<CleanupGroupViewModel> emptyGroups = new List<CleanupGroupViewModel>();
        foreach (CleanupGroupViewModel group in this.Groups)
        {
            List<CleanupItem> remove = group.Items
                .Where(item => succeededPaths.Contains(item.FullPath))
                .ToList();
            foreach (CleanupItem item in remove)
            {
                group.Items.Remove(item);
            }

            group.RefreshSummary();
            if (group.Items.Count == 0)
            {
                emptyGroups.Add(group);
            }
        }

        foreach (CleanupGroupViewModel group in emptyGroups)
        {
            this.Groups.Remove(group);
        }
    }

    private void OnServiceLog(CleanupLogMessage message)
    {
        if (string.Equals(message.Level, "Error", StringComparison.OrdinalIgnoreCase))
        {
            UiLogger.LogError(LogCategories.File, message.EventName, message.Detail);
        }
        else if (string.Equals(message.Level, "Warn", StringComparison.OrdinalIgnoreCase))
        {
            UiLogger.LogWarn(LogCategories.File, message.EventName, message.Detail);
        }
        else
        {
            UiLogger.LogInfo(LogCategories.File, message.EventName, message.Detail);
        }
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        this.OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChangedEventHandler? handler = this.PropertyChanged;
        if (handler == null)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            handler(this, new PropertyChangedEventArgs(propertyName));
        }
        else
        {
            Dispatcher.UIThread.Post(() => handler(this, new PropertyChangedEventArgs(propertyName)));
        }
    }
}
