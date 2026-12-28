using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>
/// 桌面既有四参数构造路径无法由 MainWindowViewModel 追加依赖时的进程级组合入口。
/// CompositionRoot 构建服务时写入同一提供器，网页端则通过构造函数显式注入。
/// </summary>
internal static class StartupImpactProviderContext
{
    private static IStartupImpactProvider current = new NullStartupImpactProvider();

    public static IStartupImpactProvider Current
    {
        get { return current; }
    }

    public static void SetCurrent(IStartupImpactProvider provider)
    {
        current = provider ?? throw new ArgumentNullException(nameof(provider));
    }
}

/// <summary>系统启动项列表中的一行：展示字段由内核模型换算而来。</summary>
public class StartupRow : INotifyPropertyChanged
{
    private string impactText = "正在读取最近启动影响……";
    private string impactDetail = "启动项列表已显示，正在后台读取启动性能事件；不会阻塞列表或启停操作。";

    public StartupRow(StartupItem item)
    {
        this.Item = item;
    }

    /// <summary>行内启动影响文字；无记录或读取失败时也显示真实原因，不显示虚构的 0。</summary>
    public string ImpactText
    {
        get { return this.impactText; }
        private set
        {
            if (string.Equals(this.impactText, value, StringComparison.Ordinal))
            {
                return;
            }
            this.impactText = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.ImpactText)));
        }
    }

    /// <summary>启动影响详情：事件时间、各项耗时、匹配依据与候选；供选中项详情和网页提示使用。</summary>
    public string ImpactDetail
    {
        get { return this.impactDetail; }
        private set
        {
            if (string.Equals(this.impactDetail, value, StringComparison.Ordinal))
            {
                return;
            }
            this.impactDetail = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.ImpactDetail)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.ImpactToolTip)));
        }
    }

    /// <summary>名称列的提示同时保留原说明和启动影响，不覆盖 <see cref="StartupItem.Description"/>。</summary>
    public string ImpactToolTip
    {
        get
        {
            string description = this.Item.Description ?? string.Empty;
            return string.IsNullOrWhiteSpace(description)
                ? this.ImpactDetail
                : description + Environment.NewLine + Environment.NewLine + this.ImpactDetail;
        }
    }

    /// <summary>对应的系统启动项模型。</summary>
    public StartupItem Item { get; private set; }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>合并后台匹配结果；仅更新展示字段，不修改启动项及启停状态。</summary>
    internal void ApplyImpact(string text, string detail)
    {
        this.ImpactText = text;
        this.ImpactDetail = detail;
    }

    /// <summary>启动项编号（网页端启停时回传）。</summary>
    public string Id
    {
        get { return this.Item.Id; }
    }

    /// <summary>显示名称。</summary>
    public string Name
    {
        get { return this.Item.Name; }
    }

    /// <summary>列表展示名称：本程序自身的自启项额外标注，避免用户误操作后不清楚影响范围。</summary>
    public string DisplayName
    {
        get { return this.Item.IsSelfAutoStart ? this.Item.Name + "（本程序）" : this.Item.Name; }
    }

    /// <summary>类型文字。</summary>
    public string KindText
    {
        get { return StartupItemType.Describe(this.Item.ItemType); }
    }

    /// <summary>来源文字。</summary>
    public string SourceText
    {
        get { return DescribeSource(this.Item.Source); }
    }

    /// <summary>作用范围文字。</summary>
    public string ScopeText
    {
        get { return StartupItemScope.Describe(this.Item.Scope); }
    }

    /// <summary>启动目标显示文字：目标与参数合并。</summary>
    public string CommandText
    {
        get
        {
            if (string.IsNullOrEmpty(this.Item.Arguments))
            {
                return this.Item.Command;
            }
            return this.Item.Command + " " + this.Item.Arguments;
        }
    }

    /// <summary>当前状态文字。</summary>
    public string StateText
    {
        get { return this.Item.Enabled ? "已启用" : "已禁用" ; }
    }

    /// <summary>是否处于启用状态。</summary>
    public bool IsEnabled
    {
        get { return this.Item.Enabled; }
    }

    /// <summary>是否允许修改启停状态。</summary>
    public bool CanToggle
    {
        get { return this.Item.CanToggle; }
    }

    /// <summary>不可修改时的原因提示。</summary>
    public string ToggleHint
    {
        get { return this.Item.ToggleHint; }
    }

    /// <summary>行内启停按钮文字。</summary>
    public string ToggleActionText
    {
        get { return this.Item.Enabled ? "禁用" : "启用"; }
    }

    /// <summary>把来源枚举转成界面文字。</summary>
    private static string DescribeSource(StartupItemSource source)
    {
        if (source == StartupItemSource.RegistryRun)
        {
            return "注册表 Run";
        }
        if (source == StartupItemSource.StartupFolder)
        {
            return "启动文件夹";
        }
        if (source == StartupItemSource.Service)
        {
            return "服务";
        }
        if (source == StartupItemSource.AutoStartFile)
        {
            return "自启动文件";
        }
        if (source == StartupItemSource.LaunchAgent)
        {
            return "launchd";
        }
        if (source == StartupItemSource.ScheduledTask)
        {
            return "计划任务";
        }
        return "未知";
    }
}

/// <summary>后台生成的一行影响文本，回到 UI 线程后才应用到可见行。</summary>
internal sealed class ImpactRowUpdate
{
    public ImpactRowUpdate(string text, string detail)
    {
        this.Text = text;
        this.Detail = detail;
    }

    public string Text { get; }

    public string Detail { get; }
}

/// <summary>自定义启动项列表中的一行：展示编辑字段与本次开机执行状态。</summary>
public class CustomStartupRow
{
    public CustomStartupRow(CustomStartupItem item, string bootStateText)
    {
        this.Item = item;
        this.BootStateText = bootStateText;
    }

    /// <summary>对应的自定义启动项模型。</summary>
    public CustomStartupItem Item { get; private set; }

    /// <summary>条目编号。</summary>
    public string Id
    {
        get { return this.Item.Id; }
    }

    /// <summary>显示名称。</summary>
    public string Name
    {
        get { return this.Item.Name; }
    }

    /// <summary>类型文字。</summary>
    public string KindText
    {
        get { return StartupItemType.Describe(this.Item.ItemType); }
    }

    /// <summary>启动目标显示文字。</summary>
    public string TargetText
    {
        get
        {
            if (string.IsNullOrEmpty(this.Item.Arguments))
            {
                return this.Item.Target;
            }
            return this.Item.Target + " " + this.Item.Arguments;
        }
    }

    /// <summary>延迟文字。</summary>
    public string DelayText
    {
        get
        {
            if (this.Item.DelaySeconds <= 0)
            {
                return "立即";
            }
            return "延迟 " + this.Item.DelaySeconds + " 秒";
        }
    }

    /// <summary>启用状态文字。</summary>
    public string StateText
    {
        get { return this.Item.Enabled ? "已启用" : "已禁用"; }
    }

    /// <summary>是否启用。</summary>
    public bool IsEnabled
    {
        get { return this.Item.Enabled; }
    }

    /// <summary>按类型推导的列表图标标识（由目标类型推导，不额外持久化字段）。</summary>
    public string IconKind
    {
        get
        {
            if (this.Item.ItemType == StartupItemType.WebLink)
            {
                return "globe";
            }
            if (this.Item.ItemType == StartupItemType.Script)
            {
                return "code";
            }
            if (this.Item.ItemType == StartupItemType.Shortcut)
            {
                return "file";
            }
            return "monitor";
        }
    }

    /// <summary>本次开机的执行状态文字。</summary>
    public string BootStateText { get; private set; }

    /// <summary>最后一次拉起结果。</summary>
    public string ResultText
    {
        get
        {
            if (string.IsNullOrEmpty(this.Item.LastResult))
            {
                return "尚未拉起";
            }
            return this.Item.LastResult;
        }
    }
}

/// <summary>
/// 启动项管理标签：系统启动项（注册表 Run、启动文件夹、自动启动服务）的枚举与启停，
/// 以及自定义启动项（程序 / 快捷方式 / 脚本 / 网页链接）的增删改、立即运行与本次开机执行状态展示。
/// </summary>
public class StartupManagerViewModel : INotifyPropertyChanged, IColumnWidthViewModel, ITabView
{
    private readonly IStartupItemProvider provider;
    private readonly IStartupImpactProvider impactProvider;
    private readonly AppSettings settings;
    private readonly AppSettingsStore settingsStore;
    private readonly CustomStartupService customService;
    private readonly List<StartupItem> enumeratedItems = new List<StartupItem>();
    private readonly object impactGate = new object();
    private CancellationTokenSource? impactReadCancellation;
    private int impactGeneration;
    private bool refreshInProgress;
    private bool closed;
    private string summaryText = "正在读取启动项……";
    private string statusText = "就绪";
    private string environmentText = string.Empty;
    private string impactStatusText = "启动影响：等待系统启动项列表刷新后在后台读取。";
    private string columnWidths = string.Empty;
    private StartupRow? selectedSystemItem;
    private CustomStartupRow? selectedCustomItem;
    private string editingId = string.Empty;
    private string editName = string.Empty;
    private int editKindIndex = 0;
    private string editTarget = string.Empty;
    private string editArguments = string.Empty;
    private int editDelaySeconds = 0;
    private bool editEnabled = true;
    private string autoDerivedName = string.Empty;
    private string autoDerivedArguments = string.Empty;
    private string editDerivedInfo = string.Empty;

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    public StartupManagerViewModel(IStartupItemProvider provider, AppSettings settings,
        AppSettingsStore settingsStore, CustomStartupService customService)
        : this(provider, StartupImpactProviderContext.Current, settings, settingsStore, customService)
    {
    }

    /// <summary>显式注入启动影响提供器；网页工作区与可测试组合使用此构造函数。</summary>
    public StartupManagerViewModel(IStartupItemProvider provider, IStartupImpactProvider impactProvider,
        AppSettings settings, AppSettingsStore settingsStore, CustomStartupService customService)
    {
        this.provider = provider;
        this.impactProvider = impactProvider ?? throw new ArgumentNullException(nameof(impactProvider));
        this.settings = settings;
        this.settingsStore = settingsStore;
        this.customService = customService;
        this.environmentText = this.provider.PlatformText + " · 本次开机标识=" + this.customService.CurrentBootId;
        this.RefreshCustomItems();
        this.Refresh();
        UiLogger.Log("启动项", "启动项管理标签创建：平台=" + this.provider.PlatformText
            + " 支持=" + this.provider.IsSupported + " 自定义启动项条数=" + this.customService.List().Count
            + " 本次开机标识=" + this.customService.CurrentBootId);
    }

    /// <inheritdoc />
    public string Kind
    {
        get { return TabKinds.Startup; }
    }

    /// <inheritdoc />
    public string Title
    {
        get { return "启动项管理"; }
    }

    /// <inheritdoc />
    public void FillSnapshot(DebugTabState tabState)
    {
        TabSnapshotFiller.FillStartup(this, tabState);
    }

    /// <summary>系统启动项列表。</summary>
    public ObservableCollection<StartupRow> SystemItems { get; } = new ObservableCollection<StartupRow>();

    /// <summary>自定义启动项列表。</summary>
    public ObservableCollection<CustomStartupRow> CustomItems { get; } = new ObservableCollection<CustomStartupRow>();

    /// <summary>当前选中的系统启动项。</summary>
    public StartupRow? SelectedSystemItem
    {
        get { return this.selectedSystemItem; }
        set
        {
            this.selectedSystemItem = value;
            this.RaisePropertyChanged(nameof(this.SelectedSystemItem));
            this.RaisePropertyChanged(nameof(this.SelectedImpactDetail));
        }
    }

    /// <summary>当前选中系统启动项的完整启动影响；未选择时给出操作提示。</summary>
    public string SelectedImpactDetail
    {
        get
        {
            return this.selectedSystemItem == null
                ? "选择一条系统启动项后，在此查看最近启动事件时间、耗时、匹配依据和多个候选。"
                : this.selectedSystemItem.ImpactDetail;
        }
    }

    /// <summary>当前选中的自定义启动项；选中后编辑表单自动回填。</summary>
    public CustomStartupRow? SelectedCustomItem
    {
        get { return this.selectedCustomItem; }
        set
        {
            this.selectedCustomItem = value;
            this.RaisePropertyChanged(nameof(this.SelectedCustomItem));
            if (value != null)
            {
                this.LoadEditFields(value.Item);
            }
        }
    }

    /// <summary>数量摘要。</summary>
    public string SummaryText
    {
        get { return this.summaryText; }
        private set
        {
            this.summaryText = value;
            this.RaisePropertyChanged(nameof(this.SummaryText));
        }
    }

    /// <summary>最近一次操作结果。</summary>
    public string StatusText
    {
        get { return this.statusText; }
        private set
        {
            this.statusText = value;
            this.RaisePropertyChanged(nameof(this.StatusText));
        }
    }

    /// <summary>平台能力、开机标识与自动拉起说明。</summary>
    public string EnvironmentText
    {
        get { return this.environmentText; }
        private set
        {
            this.environmentText = value;
            this.RaisePropertyChanged(nameof(this.EnvironmentText));
        }
    }

    /// <summary>页级启动影响读取状态；启动项为空时也能看到无权限、无事件或不支持的真实原因。</summary>
    public string ImpactStatusText
    {
        get { return this.impactStatusText; }
        private set
        {
            if (string.Equals(this.impactStatusText, value, StringComparison.Ordinal))
            {
                return;
            }
            this.impactStatusText = value;
            this.RaisePropertyChanged(nameof(this.ImpactStatusText));
        }
    }

    /// <summary>系统启动项表头列宽。</summary>
    public string ColumnWidths
    {
        get { return this.columnWidths; }
        set
        {
            this.columnWidths = value ?? string.Empty;
            this.RaisePropertyChanged(nameof(this.ColumnWidths));
        }
    }

    /// <summary>正在编辑的自定义启动项编号；空文本表示新建。</summary>
    public string EditingId
    {
        get { return this.editingId; }
        private set
        {
            this.editingId = value;
            this.RaisePropertyChanged(nameof(this.EditingId));
        }
    }

    /// <summary>编辑表单：名称。</summary>
    public string EditName
    {
        get { return this.editName; }
        set
        {
            this.editName = value ?? string.Empty;
            this.RaisePropertyChanged(nameof(this.EditName));
        }
    }

    /// <summary>编辑表单：类型下拉框下标（0 程序、1 快捷方式、2 脚本、3 网页链接）。</summary>
    public int EditKindIndex
    {
        get { return this.editKindIndex; }
        set
        {
            this.editKindIndex = value;
            this.RaisePropertyChanged(nameof(this.EditKindIndex));
        }
    }

    /// <summary>编辑表单：启动目标；修改后自动解析并填充名称、类型、参数等字段。</summary>
    public string EditTarget
    {
        get { return this.editTarget; }
        set
        {
            this.editTarget = value ?? string.Empty;
            this.ApplyTargetAutoFill(this.editTarget);
            this.RaisePropertyChanged(nameof(this.EditTarget));
        }
    }

    /// <summary>启动目标解析结果摘要（展示推导出的类型、名称、参数、工作目录与图标）。</summary>
    public string EditDerivedInfo
    {
        get { return this.editDerivedInfo; }
        private set
        {
            this.editDerivedInfo = value ?? string.Empty;
            this.RaisePropertyChanged(nameof(this.EditDerivedInfo));
        }
    }

    /// <summary>编辑表单：启动参数。</summary>
    public string EditArguments
    {
        get { return this.editArguments; }
        set
        {
            this.editArguments = value ?? string.Empty;
            this.RaisePropertyChanged(nameof(this.EditArguments));
        }
    }

    /// <summary>编辑表单：延迟秒数。</summary>
    public int EditDelaySeconds
    {
        get { return this.editDelaySeconds; }
        set
        {
            this.editDelaySeconds = value < 0 ? 0 : value;
            this.RaisePropertyChanged(nameof(this.EditDelaySeconds));
        }
    }

    /// <summary>编辑表单：是否启用。</summary>
    public bool EditEnabled
    {
        get { return this.editEnabled; }
        set
        {
            this.editEnabled = value;
            this.RaisePropertyChanged(nameof(this.EditEnabled));
        }
    }

    /// <summary>当前平台的启动项服务是否可用。</summary>
    public bool IsSupported
    {
        get { return this.provider.IsSupported; }
    }

    /// <summary>标签被选中时刷新系统启动项与自定义启动项状态。</summary>
    public void OnActivated()
    {
        this.Refresh();
    }

    /// <summary>
    /// 刷新系统启动项：在后台线程枚举，完成后回到界面线程更新列表。
    /// 启动项枚举可能调用 systemctl 等外部命令，不能阻塞界面。
    /// </summary>
    public void Refresh()
    {
        if (this.closed || this.refreshInProgress)
        {
            return;
        }
        this.refreshInProgress = true;
        this.CancelImpactWork();
        this.StatusText = "正在刷新启动项……";
        UiLogger.Log("启动项", "开始刷新系统启动项：平台=" + this.provider.PlatformText);
        Task.Run(new Action(this.EnumerateInBackground));
    }

    /// <summary>后台枚举系统启动项，完成后调度回界面线程。</summary>
    private void EnumerateInBackground()
    {
        try
        {
            IReadOnlyList<StartupItem> items = this.provider.Enumerate();
            lock (this.enumeratedItems)
            {
                this.enumeratedItems.Clear();
                foreach (StartupItem item in items)
                {
                    this.enumeratedItems.Add(item);
                }
            }
            Dispatcher.UIThread.Post(new Action(this.ApplyEnumeratedItems));
        }
        catch (Exception error)
        {
            UiLogger.LogError("启动项", "刷新系统启动项失败：平台=" + this.provider.PlatformText, error);
            Dispatcher.UIThread.Post(new Action(delegate { this.ApplyEnumerateFailure(error.Message); }));
        }
    }

    /// <summary>把后台枚举结果填入界面列表。</summary>
    private void ApplyEnumeratedItems()
    {
        this.refreshInProgress = false;
        if (this.closed)
        {
            return;
        }
        string previousSelectedId = this.selectedSystemItem == null ? string.Empty : this.selectedSystemItem.Id;
        List<StartupItem> items;
        lock (this.enumeratedItems)
        {
            items = new List<StartupItem>(this.enumeratedItems);
        }
        this.SystemItems.Clear();
        StartupRow? restored = null;
        foreach (StartupItem item in items)
        {
            StartupRow row = new StartupRow(item);
            this.SystemItems.Add(row);
            if (previousSelectedId.Length > 0 && string.Equals(row.Id, previousSelectedId, StringComparison.Ordinal))
            {
                restored = row;
            }
        }
        if (restored != null)
        {
            this.SelectedSystemItem = restored;
        }
        else
        {
            // 刷新后原选中条目已不存在（已被系统移除或改名）：清空选择，避免对旧条目误操作
            this.SelectedSystemItem = null;
        }
        int enabledCount = 0;
        foreach (StartupRow row in this.SystemItems)
        {
            if (row.IsEnabled)
            {
                enabledCount++;
            }
        }
        this.UpdateSummary();
        if (string.Equals(this.statusText, "正在刷新启动项……", StringComparison.Ordinal))
        {
            this.StatusText = "系统启动项已刷新：共 " + this.SystemItems.Count + " 项，启用 " + enabledCount + " 项";
        }
        UiLogger.Log("启动项", "系统启动项刷新完成：平台=" + this.provider.PlatformText
            + " 总条数=" + this.SystemItems.Count + " 启用条数=" + enabledCount);
        this.StartImpactMatch(items);
    }

    /// <summary>
    /// 列表显示后在后台读取一次最近事件并逐项匹配。每次列表刷新使用新代号和取消令牌，
    /// 旧读取或旧匹配结果不能覆盖新列表；同一标签同时最多只有一轮影响任务。
    /// </summary>
    private void StartImpactMatch(List<StartupItem> items)
    {
        if (this.closed)
        {
            return;
        }

        CancellationTokenSource cancellation = new CancellationTokenSource();
        int generation;
        lock (this.impactGate)
        {
            generation = ++this.impactGeneration;
            // 旧源由旧任务的 finally 自行释放；这里只替换引用，避免释放仍在读取的令牌源。
            this.impactReadCancellation = cancellation;
        }

        List<StartupRow> rows = new List<StartupRow>(this.SystemItems);
        List<StartupItem> snapshot = new List<StartupItem>(items);
        this.ImpactStatusText = "启动影响：正在后台读取最近事件；列表显示和启停操作不等待该读取。";
        UiLogger.Log("启动影响", "提交后台读取与匹配：代号=" + generation + " 启动项=" + snapshot.Count
            + " 提供器=" + this.impactProvider.PlatformText);
        _ = this.ReadAndApplyImpactAsync(generation, rows, snapshot, cancellation, cancellation.Token);
    }

    private async Task ReadAndApplyImpactAsync(
        int generation,
        List<StartupRow> rows,
        List<StartupItem> items,
        CancellationTokenSource cancellationSource,
        CancellationToken cancellationToken)
    {
        try
        {
            // 提供器调用本身也放到线程池；即使其实现同步返回，后续逐项匹配也不会占用 UI 线程。
            StartupImpactReadResult result = await Task.Run(
                () => this.impactProvider.ReadRecentAsync(256, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || this.closed || !this.IsCurrentImpactGeneration(generation))
            {
                return;
            }

            List<ImpactRowUpdate> updates = BuildImpactUpdates(result, items);
            string pageStatus = DescribeImpactReadResult(result);
            await Dispatcher.UIThread.InvokeAsync(new Action(delegate
            {
                if (this.closed || cancellationToken.IsCancellationRequested ||
                    !this.IsCurrentImpactGeneration(generation))
                {
                    return;
                }

                this.ImpactStatusText = pageStatus;
                for (int index = 0; index < rows.Count && index < updates.Count; index++)
                {
                    // 行对象仍在当前集合中才回写，防止任何延迟回调误更新已移除的旧行。
                    if (this.SystemItems.Contains(rows[index]))
                    {
                        rows[index].ApplyImpact(updates[index].Text, updates[index].Detail);
                    }
                }

                this.NotifySelectedImpactChanged();
            }), DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
            // 切换、刷新或关闭导致的主动取消不覆盖新状态，也不弹错误。
        }
        catch (Exception error)
        {
            UiLogger.LogError("启动影响", "后台读取或匹配启动影响失败：代号=" + generation, error);
            if (cancellationToken.IsCancellationRequested || this.closed ||
                !this.IsCurrentImpactGeneration(generation))
            {
                return;
            }

            string failureDetail = "读取启动影响失败：" + error.Message
                + Environment.NewLine + "未生成任何耗时数据，也未修改启动项。";
            List<ImpactRowUpdate> updates = BuildFailureUpdates("启动影响读取失败", failureDetail);
            await this.ApplyImpactUpdatesAsync(generation, rows, updates, failureDetail, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (this.impactGate)
            {
                if (object.ReferenceEquals(this.impactReadCancellation, cancellationSource))
                {
                    this.impactReadCancellation = null;
                }
            }
            cancellationSource.Dispose();
        }
    }

    /// <summary>在后台根据读取状态和匹配器生成每行文本，不访问 ObservableCollection。</summary>
    private static List<ImpactRowUpdate> BuildImpactUpdates(
        StartupImpactReadResult result,
        List<StartupItem> items)
    {
        List<ImpactRowUpdate> updates = new List<ImpactRowUpdate>(items.Count);
        bool hasEvents = result.Status == StartupImpactReadStatus.Success && result.HasEvents;
        foreach (StartupItem item in items)
        {
            if (!hasEvents)
            {
                StartupImpactReadStatus displayStatus = result.Status == StartupImpactReadStatus.Success
                    ? StartupImpactReadStatus.NoEvents
                    : result.Status;
                string reason = string.IsNullOrWhiteSpace(result.Message)
                    ? DescribeImpactStatus(displayStatus)
                    : result.Message.Trim();
                string shortText = DescribeImpactShortStatus(displayStatus);
                updates.Add(new ImpactRowUpdate(shortText,
                    reason + Environment.NewLine + "未生成启动耗时数据；不会把缺失值显示为 0。"));
                continue;
            }

            StartupImpactMatch match = StartupImpactMatcher.Match(item, result.Events, items);
            updates.Add(FormatImpactMatch(match, result));
        }

        return updates;
    }

    private static List<ImpactRowUpdate> BuildFailureUpdates(string shortText, string detail)
    {
        return new List<ImpactRowUpdate> { new ImpactRowUpdate(shortText, detail) };
    }

    private async Task ApplyImpactUpdatesAsync(
        int generation,
        List<StartupRow> rows,
        List<ImpactRowUpdate> updates,
        string pageStatus,
        CancellationToken cancellationToken)
    {
        await Dispatcher.UIThread.InvokeAsync(new Action(delegate
        {
            if (this.closed || cancellationToken.IsCancellationRequested ||
                !this.IsCurrentImpactGeneration(generation))
            {
                return;
            }

            this.ImpactStatusText = pageStatus;
            foreach (StartupRow row in rows)
            {
                if (this.SystemItems.Contains(row))
                {
                    row.ApplyImpact(updates[0].Text, updates[0].Detail);
                }
            }
            this.NotifySelectedImpactChanged();
        }), DispatcherPriority.Background);
    }

    /// <summary>把匹配结果转换为简短行文本和完整中文详情；所有数值均可空，不以 0 代替缺失。</summary>
    private static ImpactRowUpdate FormatImpactMatch(StartupImpactMatch match, StartupImpactReadResult result)
    {
        if (match.Kind == StartupImpactMatchKind.Ambiguous)
        {
            bool multipleEventCandidates = match.Candidates.Count > 1;
            string shortText = multipleEventCandidates
                ? "歧义：" + match.Candidates.Count + " 个事件候选，可能对应"
                : "歧义：多个启动项无法唯一区分";
            StringBuilder detail = new StringBuilder(multipleEventCandidates
                ? "多个事件候选，不能唯一确定；可能对应以下事件："
                : "多个启动项共享相同标识，不能把唯一事件确定到当前启动项；候选事件如下：")
                .AppendLine().AppendLine(match.Reason);
            int index = 1;
            foreach (StartupImpactInfo candidate in match.Candidates)
            {
                detail.AppendLine().Append(index.ToString(CultureInfo.InvariantCulture))
                    .Append(". ").Append(DescribeImpact(candidate));
                index++;
            }
            AppendReadNote(detail, result);
            return new ImpactRowUpdate(shortText, detail.ToString().TrimEnd());
        }

        if (match.Kind == StartupImpactMatchKind.Probable && match.Impact != null)
        {
            string possible = "可能对应 · " + DescribeDuration(match.Impact);
            StringBuilder detail = new StringBuilder("可能对应（非确定关联）：")
                .AppendLine(match.Reason)
                .Append(DescribeImpact(match.Impact));
            AppendReadNote(detail, result);
            return new ImpactRowUpdate(possible, detail.ToString().TrimEnd());
        }

        if (match.Kind == StartupImpactMatchKind.Exact && match.Impact != null)
        {
            StartupImpactInfo impact = match.Impact;
            string text = "匹配 · " + DescribeDuration(impact) + " · " + DescribeTimestampShort(impact);
            StringBuilder detail = new StringBuilder();
            detail.Append("确定匹配：").AppendLine(match.Reason)
                .Append(DescribeImpact(impact));
            AppendReadNote(detail, result);
            return new ImpactRowUpdate(text, detail.ToString().TrimEnd());
        }

        string reason = string.IsNullOrWhiteSpace(match.Reason)
            ? "最近事件中未找到可保守关联的记录。"
            : match.Reason;
        string noMatchText = "无对应记录";
        string noMatchDetail = reason + Environment.NewLine
            + "这不表示启动耗时为 0；仅表示最近事件不能可靠关联到此启动项。";
        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            noMatchDetail += Environment.NewLine + "读取说明：" + result.Message.Trim();
        }
        return new ImpactRowUpdate(noMatchText, noMatchDetail);
    }

    private static string DescribeImpact(StartupImpactInfo impact)
    {
        StringBuilder builder = new StringBuilder();
        builder.Append("事件时间：").AppendLine(DescribeTimestamp(impact));
        builder.Append("总启动耗时：").AppendLine(DescribeMilliseconds(impact.TotalMilliseconds));
        if (impact.DegradationMilliseconds.HasValue)
        {
            builder.Append("相对正常启动的降级耗时：")
                .AppendLine(DescribeMilliseconds(impact.DegradationMilliseconds));
        }
        if (impact.BootPostMilliseconds.HasValue)
        {
            builder.Append("启动后阶段耗时：")
                .AppendLine(DescribeMilliseconds(impact.BootPostMilliseconds));
        }
        if (impact.DiskMilliseconds.HasValue)
        {
            builder.Append("磁盘耗时：").AppendLine(DescribeMilliseconds(impact.DiskMilliseconds));
        }
        if (impact.CpuMilliseconds.HasValue)
        {
            builder.Append("CPU 耗时：").AppendLine(DescribeMilliseconds(impact.CpuMilliseconds));
        }
        if (!string.IsNullOrWhiteSpace(impact.Name))
        {
            builder.Append("事件名称：").AppendLine(impact.Name.Trim());
        }
        if (!string.IsNullOrWhiteSpace(impact.FriendlyName))
        {
            builder.Append("友好名称：").AppendLine(impact.FriendlyName.Trim());
        }
        if (!string.IsNullOrWhiteSpace(impact.Publisher))
        {
            builder.Append("发布者：").AppendLine(impact.Publisher.Trim());
        }
        if (!string.IsNullOrWhiteSpace(impact.ProductName))
        {
            builder.Append("产品：").AppendLine(impact.ProductName.Trim());
        }
        if (!string.IsNullOrWhiteSpace(impact.ExecutablePath))
        {
            builder.Append("事件路径：").AppendLine(impact.ExecutablePath.Trim());
        }
        if (!string.IsNullOrWhiteSpace(impact.TaskPath))
        {
            builder.Append("任务路径：").AppendLine(impact.TaskPath.Trim());
        }
        if (impact.EventRecordId.HasValue)
        {
            builder.Append("事件：ID ").Append(impact.EventId.ToString(CultureInfo.InvariantCulture))
                .Append("，记录号 ")
                .Append(impact.EventRecordId.Value.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            builder.Append("事件 ID：").Append(impact.EventId.ToString(CultureInfo.InvariantCulture));
        }
        return builder.ToString().TrimEnd();
    }

    private static string DescribeDuration(StartupImpactInfo impact)
    {
        if (impact.TotalMilliseconds.HasValue)
        {
            return DescribeMilliseconds(impact.TotalMilliseconds);
        }
        if (impact.DegradationMilliseconds.HasValue)
        {
            return "降级 " + DescribeMilliseconds(impact.DegradationMilliseconds.Value);
        }
        if (impact.BootPostMilliseconds.HasValue)
        {
            return "启动后 " + DescribeMilliseconds(impact.BootPostMilliseconds.Value);
        }
        return "事件未提供可识别耗时";
    }

    private static string DescribeMilliseconds(double? milliseconds)
    {
        if (!milliseconds.HasValue || double.IsNaN(milliseconds.Value) || double.IsInfinity(milliseconds.Value))
        {
            return "事件未提供";
        }

        double value = milliseconds.Value;
        if (value >= 10000d)
        {
            return (value / 1000d).ToString("0.##", CultureInfo.CurrentCulture) + " 秒";
        }
        return value.ToString("0.##", CultureInfo.CurrentCulture) + " 毫秒";
    }

    private static string DescribeTimestampShort(StartupImpactInfo impact)
    {
        if (!impact.Timestamp.HasValue)
        {
            return "时间未提供";
        }
        return impact.Timestamp.Value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
    }

    private static string DescribeTimestamp(StartupImpactInfo impact)
    {
        if (!impact.Timestamp.HasValue)
        {
            return "事件未提供可解析时间";
        }
        return impact.Timestamp.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.CurrentCulture);
    }

    private static void AppendReadNote(StringBuilder builder, StartupImpactReadResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            builder.AppendLine().Append("读取说明：").Append(result.Message.Trim());
        }
        if (result.RetrievedAt.HasValue)
        {
            builder.AppendLine().Append("读取时间：")
                .Append(result.RetrievedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
            if (result.IsCached)
            {
                builder.Append("（使用限频缓存）");
            }
        }
    }

    private static string DescribeImpactReadResult(StartupImpactReadResult result)
    {
        if (result.Status == StartupImpactReadStatus.Success && result.HasEvents)
        {
            string success = "启动影响：已读取最近 " + result.Events.Count
                + " 条受支持事件，按完整路径、任务/服务标识或较弱名称证据保守匹配。";
            return string.IsNullOrWhiteSpace(result.Message)
                ? success
                : success + Environment.NewLine + result.Message.Trim();
        }

        StartupImpactReadStatus status = result.Status == StartupImpactReadStatus.Success
            ? StartupImpactReadStatus.NoEvents
            : result.Status;
        string reason = string.IsNullOrWhiteSpace(result.Message)
            ? DescribeImpactStatus(status)
            : result.Message.Trim();
        return "启动影响：" + reason;
    }

    private static string DescribeImpactStatus(StartupImpactReadStatus status)
    {
        switch (status)
        {
            case StartupImpactReadStatus.NoEvents:
                return "最近没有可读取的启动性能事件；无记录，而不是启动耗时为 0。";
            case StartupImpactReadStatus.AccessDenied:
                return "无权读取启动性能事件日志；不会请求提权，也没有启动耗时数据。";
            case StartupImpactReadStatus.LogUnavailable:
                return "启动性能事件日志通道不可用或查询失败；没有可匹配数据。";
            case StartupImpactReadStatus.Unsupported:
                return "当前平台不支持 Windows 启动性能事件；没有启动耗时记录。";
            case StartupImpactReadStatus.InvalidData:
                return "最近事件存在但无法解析；没有生成任何启动耗时数据。";
            case StartupImpactReadStatus.Canceled:
                return "本次启动影响读取已取消；没有生成耗时数据。";
            default:
                return "未取得可匹配的启动性能事件；缺失数据不等于 0。";
        }
    }

    private static string DescribeImpactShortStatus(StartupImpactReadStatus status)
    {
        switch (status)
        {
            case StartupImpactReadStatus.AccessDenied:
                return "无权限读取启动事件";
            case StartupImpactReadStatus.Unsupported:
                return "当前平台不支持启动事件";
            case StartupImpactReadStatus.InvalidData:
                return "启动事件无法解析";
            case StartupImpactReadStatus.LogUnavailable:
                return "启动事件日志不可用";
            case StartupImpactReadStatus.Canceled:
                return "启动事件读取已取消";
            case StartupImpactReadStatus.NoEvents:
                return "最近无启动事件记录";
            default:
                return "未取得启动事件数据";
        }
    }

    private bool IsCurrentImpactGeneration(int generation)
    {
        lock (this.impactGate)
        {
            return generation == this.impactGeneration;
        }
    }

    private void NotifySelectedImpactChanged()
    {
        this.RaisePropertyChanged(nameof(this.SelectedImpactDetail));
    }

    private void CancelImpactWork()
    {
        lock (this.impactGate)
        {
            this.impactGeneration++;
            this.impactReadCancellation?.Cancel();
        }
    }

    /// <summary>枚举失败时回到界面线程展示原因。</summary>
    private void ApplyEnumerateFailure(string message)
    {
        this.refreshInProgress = false;
        if (this.closed)
        {
            return;
        }
        this.SystemItems.Clear();
        this.UpdateSummary();
        this.ImpactStatusText = "启动影响：系统启动项枚举失败，本轮未进行匹配；原因：" + message;
        this.StatusText = "读取系统启动项失败：" + message;
        UiLogger.Log("启动项", "读取系统启动项失败：平台=" + this.provider.PlatformText + " 原因=" + message);
    }

    /// <summary>自定义启动项列表是否为空（为空时显示引导提示）。</summary>
    public bool HasNoCustomItems
    {
        get { return this.CustomItems.Count == 0; }
    }

    /// <summary>重建自定义启动项列表。</summary>
    public void RefreshCustomItems()
    {
        string previousSelectedId = this.selectedCustomItem == null ? string.Empty : this.selectedCustomItem.Id;
        List<CustomStartupItem> items = this.customService.List();
        this.CustomItems.Clear();
        CustomStartupRow? restored = null;
        foreach (CustomStartupItem item in items)
        {
            CustomStartupRow row = new CustomStartupRow(item, this.customService.DescribeBootState(item));
            this.CustomItems.Add(row);
            if (previousSelectedId.Length > 0 && string.Equals(row.Id, previousSelectedId, StringComparison.Ordinal))
            {
                restored = row;
            }
        }
        if (restored != null)
        {
            this.selectedCustomItem = restored;
            this.RaisePropertyChanged(nameof(this.SelectedCustomItem));
        }
        else if (!string.IsNullOrEmpty(previousSelectedId))
        {
            // 刷新后原选中条目已被删除：清空选择，避免对已删除条目继续操作
            this.selectedCustomItem = null;
            this.RaisePropertyChanged(nameof(this.SelectedCustomItem));
        }
        this.RaisePropertyChanged(nameof(this.HasNoCustomItems));
        this.UpdateSummary();
    }

    /// <summary>按系统启动项与自定义启动项数量更新摘要。</summary>
    private void UpdateSummary()
    {
        int enabledSystem = 0;
        foreach (StartupRow row in this.SystemItems)
        {
            if (row.IsEnabled)
            {
                enabledSystem++;
            }
        }
        int enabledCustom = 0;
        foreach (CustomStartupRow row in this.CustomItems)
        {
            if (row.IsEnabled)
            {
                enabledCustom++;
            }
        }
        this.SummaryText = "系统启动项 " + this.SystemItems.Count + " 项（启用 " + enabledSystem
            + " 项）· 自定义启动项 " + this.CustomItems.Count + " 项（启用 " + enabledCustom + " 项）";
    }

    /// <summary>启用或禁用一条系统启动项，返回给界面的提示文字。</summary>
    public string ToggleSystem(StartupRow row)
    {
        if (row == null)
        {
            this.StatusText = "请先选择要启用或禁用的系统启动项";
            UiLogger.Log("启动项", "切换系统启动项被忽略：没有选中条目");
            return this.StatusText;
        }
        if (!row.CanToggle)
        {
            this.StatusText = "无法修改「" + row.Name + "」：" + row.ToggleHint;
            UiLogger.Log("启动项", "切换系统启动项被忽略：条目不允许修改 名称=" + row.Name
                + " 来源=" + row.SourceText + " 位置=" + row.Item.Location + " 原因=" + row.ToggleHint);
            return this.StatusText;
        }
        bool targetEnabled = !row.IsEnabled;
        bool success = this.provider.SetEnabled(row.Item, targetEnabled);
        string resultText = success ? "成功" : "失败（可能权限不足或条目已被系统移除）";
        string resultMessage = (success ? "" : "操作失败：") + "「" + row.Name + "」已" + (targetEnabled ? "启用" : "禁用")
            + (success ? "" : "，请以管理员权限重新尝试");
        UiLogger.Log("启动项", "切换系统启动项：名称=" + row.Name + " 类型=" + row.KindText
            + " 来源=" + row.SourceText + " 位置=" + row.Item.Location + " 目标=" + row.CommandText
            + " 原状态=" + (row.IsEnabled ? "已启用" : "已禁用") + " 目标状态=" + (targetEnabled ? "已启用" : "已禁用")
            + " 结果=" + resultText);
        if (success && row.Item.IsSelfAutoStart)
        {
            // 本程序自身的自启项：同步「开机启动」配置，避免下次启动时按旧配置重新写回
            this.settings.AutoStart = targetEnabled;
            this.settingsStore.Save(this.settings);
            UiLogger.Log("启动项", "同步本程序开机启动配置：系统启动项已" + (targetEnabled ? "启用" : "禁用")
                + " 配置值=" + this.settings.AutoStart);
        }
        this.Refresh();
        this.StatusText = resultMessage;
        return resultMessage;
    }

    /// <summary>启用或禁用当前选中的系统启动项。</summary>
    public string ToggleSelectedSystem()
    {
        return this.ToggleSystem(this.selectedSystemItem);
    }

    /// <summary>切换一条自定义启动项的启用状态。</summary>
    public string ToggleCustom(CustomStartupRow row)
    {
        if (row == null)
        {
            this.StatusText = "请先选择要启用或禁用的自定义启动项";
            UiLogger.Log("启动项", "切换自定义启动项被忽略：没有选中条目");
            return this.StatusText;
        }
        bool targetEnabled = !row.IsEnabled;
        bool success = this.customService.SetEnabled(row.Id, targetEnabled);
        this.StatusText = success
            ? "「" + row.Name + "」已" + (targetEnabled ? "启用" : "禁用")
            : "切换自定义启动项失败：" + row.Name;
        this.RefreshCustomItems();
        return this.StatusText;
    }

    /// <summary>切换当前选中自定义启动项的启用状态。</summary>
    public string ToggleSelectedCustom()
    {
        return this.ToggleCustom(this.selectedCustomItem);
    }

    /// <summary>立即拉起一条自定义启动项。</summary>
    public string RunCustom(CustomStartupRow row)
    {
        if (row == null)
        {
            this.StatusText = "请先选择要立即运行的自定义启动项";
            UiLogger.Log("启动项", "立即运行自定义启动项被忽略：没有选中条目");
            return this.StatusText;
        }
        StartupLaunchResult result = this.customService.LaunchNow(row.Item);
        this.StatusText = "立即运行「" + row.Name + "」：" + result.Message;
        UiLogger.Log("启动项", "立即运行自定义启动项：编号=" + row.Id + " 名称=" + row.Name
            + " 类型=" + row.KindText + " 目标=" + row.Item.Target + " 参数=" + row.Item.Arguments
            + " 结果=" + (result.Success ? "成功" : "失败") + " 说明=" + result.Message);
        this.RefreshCustomItems();
        return this.StatusText;
    }

    /// <summary>立即拉起当前选中的自定义启动项。</summary>
    public string RunSelectedCustom()
    {
        return this.RunCustom(this.selectedCustomItem);
    }

    /// <summary>删除当前选中的自定义启动项。</summary>
    public string DeleteSelectedCustom()
    {
        CustomStartupRow? row = this.selectedCustomItem;
        if (row == null)
        {
            this.StatusText = "请先选择要删除的自定义启动项";
            UiLogger.Log("启动项", "删除自定义启动项被忽略：没有选中条目");
            return this.StatusText;
        }
        bool success = this.customService.Remove(row.Id);
        if (success)
        {
            this.SelectedCustomItem = null;
            this.NewCustom();
            this.StatusText = "已删除自定义启动项：" + row.Name;
        }
        else
        {
            this.StatusText = "删除自定义启动项失败：" + row.Name;
        }
        this.RefreshCustomItems();
        return this.StatusText;
    }

    /// <summary>清空编辑表单，进入新建自定义启动项状态。</summary>
    public void NewCustom()
    {
        this.autoDerivedName = string.Empty;
        this.autoDerivedArguments = string.Empty;
        this.EditingId = string.Empty;
        this.EditName = string.Empty;
        this.EditKindIndex = 0;
        this.editTarget = string.Empty;
        this.EditArguments = string.Empty;
        this.EditDelaySeconds = 0;
        this.EditEnabled = true;
        this.EditDerivedInfo = string.Empty;
        this.selectedCustomItem = null;
        this.RaisePropertyChanged(nameof(this.SelectedCustomItem));
        this.RaisePropertyChanged(nameof(this.EditTarget));
        this.StatusText = "已切换到新建自定义启动项，填写启动目标后其余字段自动填充，再点「保存」";
        UiLogger.Log("启动项", "界面操作：新建自定义启动项，编辑表单已清空");
    }

    /// <summary>
    /// 根据启动目标自动推导类型、名称、参数与工作目录；
    /// 用户已手工修改的名称或参数不会被覆盖，只有空值或沿仍是上次自动推导值时才更新。
    /// </summary>
    private void ApplyTargetAutoFill(string target)
    {
        CustomStartupTargetInfo? parsed = CustomStartupTargetParser.Parse(target);
        if (parsed == null)
        {
            this.EditDerivedInfo = string.Empty;
            return;
        }
        this.EditKindIndex = StartupItemType.ToIndex(parsed.ItemType);
        if (string.IsNullOrWhiteSpace(this.editName)
            || string.Equals(this.editName, this.autoDerivedName, StringComparison.Ordinal))
        {
            this.EditName = parsed.Name;
            this.autoDerivedName = parsed.Name;
        }
        if (string.IsNullOrWhiteSpace(this.editArguments)
            || string.Equals(this.editArguments, this.autoDerivedArguments, StringComparison.Ordinal))
        {
            this.EditArguments = parsed.Arguments;
            this.autoDerivedArguments = parsed.Arguments;
        }
        StringBuilder info = new StringBuilder();
        info.Append("已解析：类型=").Append(StartupItemType.Describe(parsed.ItemType))
            .Append(" · 名称=").Append(parsed.Name);
        if (!string.IsNullOrWhiteSpace(parsed.Arguments))
        {
            info.Append(" · 参数=").Append(parsed.Arguments);
        }
        if (!string.IsNullOrWhiteSpace(parsed.WorkingDirectory))
        {
            info.Append(" · 工作目录=").Append(parsed.WorkingDirectory);
        }
        info.Append(" · 图标=").Append(parsed.IconKind);
        this.EditDerivedInfo = info.ToString();
        this.StatusText = "已根据启动目标自动填充其余字段，可直接点「保存」";
        UiLogger.Log("启动项", "自动解析启动目标：目标=" + parsed.Target + " 类型=" + parsed.ItemType
            + " 名称=" + parsed.Name + " 参数=" + parsed.Arguments
            + " 工作目录=" + parsed.WorkingDirectory);
    }

    /// <summary>保存编辑表单中的自定义启动项。</summary>
    public string SaveCustom()
    {
        // 兜底：若文本框尚未回写绑定，保存前仍按启动目标补齐自动推导字段
        if (string.IsNullOrWhiteSpace(this.EditName) && !string.IsNullOrWhiteSpace(this.EditTarget))
        {
            this.ApplyTargetAutoFill(this.EditTarget);
        }
        CustomStartupItem? saved = this.customService.Save(this.EditingId, this.EditName,
            StartupItemType.FromIndex(this.EditKindIndex), this.EditTarget, this.EditArguments,
            this.EditDelaySeconds, this.EditEnabled);
        if (saved == null)
        {
            this.StatusText = "保存失败：名称与启动目标不能为空";
            return this.StatusText;
        }
        this.EditingId = saved.Id;
        this.RefreshCustomItems();
        this.SelectCustomById(saved.Id);
        this.StatusText = "已保存自定义启动项：" + saved.Name;
        UiLogger.Log("启动项", "界面操作：保存自定义启动项 编号=" + saved.Id + " 名称=" + saved.Name
            + " 类型=" + saved.ItemType + " 目标=" + saved.Target + " 延迟秒数=" + saved.DelaySeconds
            + " 启用=" + saved.Enabled);
        return this.StatusText;
    }

    /// <summary>把一条自定义启动项的字段回填到编辑表单。</summary>
    private void LoadEditFields(CustomStartupItem item)
    {
        this.EditingId = item.Id;
        this.EditTarget = item.Target;
        CustomStartupTargetInfo? parsed = CustomStartupTargetParser.Parse(item.Target);
        this.autoDerivedName = parsed == null ? string.Empty : parsed.Name;
        this.autoDerivedArguments = parsed == null ? string.Empty : parsed.Arguments;
        this.EditName = item.Name;
        this.EditKindIndex = StartupItemType.ToIndex(item.ItemType);
        this.EditArguments = item.Arguments;
        this.EditDelaySeconds = item.DelaySeconds;
        this.EditEnabled = item.Enabled;
        UiLogger.Log("启动项", "编辑表单已载入自定义启动项：编号=" + item.Id + " 名称=" + item.Name);
    }

    /// <summary>按编号选中自定义启动项列表中的一行。</summary>
    private void SelectCustomById(string id)
    {
        foreach (CustomStartupRow row in this.CustomItems)
        {
            if (string.Equals(row.Id, id, StringComparison.Ordinal))
            {
                this.SelectedCustomItem = row;
                return;
            }
        }
    }

    /// <summary>执行网页端传来的启动项管理动作，返回给页面的提示文字。</summary>
    public string ExecuteAction(string action, string argument)
    {
        if (action == "startuprefresh")
        {
            this.Refresh();
            this.RefreshCustomItems();
            return "正在刷新启动项……";
        }
        if (action == "startuptoggle")
        {
            return this.ToggleSystem(this.FindSystemRow(argument));
        }
        if (action == "startupcustomtoggle")
        {
            return this.ToggleCustom(this.FindCustomRow(argument));
        }
        if (action == "startupcustomrun")
        {
            return this.RunCustom(this.FindCustomRow(argument));
        }
        if (action == "startupcustomdelete")
        {
            this.SelectedCustomItem = this.FindCustomRow(argument);
            return this.DeleteSelectedCustom();
        }
        if (action == "startupcustomsave")
        {
            return this.SaveCustomFromArgument(argument);
        }
        return "未知动作：" + action;
    }

    /// <summary>按编号查找系统启动项行。</summary>
    private StartupRow? FindSystemRow(string id)
    {
        foreach (StartupRow row in this.SystemItems)
        {
            if (string.Equals(row.Id, id, StringComparison.Ordinal))
            {
                return row;
            }
        }
        return null;
    }

    /// <summary>按编号查找自定义启动项行。</summary>
    private CustomStartupRow? FindCustomRow(string id)
    {
        foreach (CustomStartupRow row in this.CustomItems)
        {
            if (string.Equals(row.Id, id, StringComparison.Ordinal))
            {
                return row;
            }
        }
        return null;
    }

    /// <summary>
    /// 解析网页端保存自定义启动项的参数：共 7 行，依次为编号、名称、类型下标、目标、参数、延迟秒数、启用标志。
    /// </summary>
    private string SaveCustomFromArgument(string argument)
    {
        string[] parts = argument == null ? new string[0] : argument.Split(new char[] { '\n' }, 7);
        if (parts.Length < 7)
        {
            return "保存参数不完整，需要编号、名称、类型、目标、参数、延迟秒数与启用标志共 7 行";
        }
        string id = parts[0].Trim();
        string name = parts[1].Trim();
        int kindIndex = 0;
        int.TryParse(parts[2].Trim(), out kindIndex);
        string target = parts[3].Trim();
        string arguments = parts[4].Trim();
        int delaySeconds = 0;
        int.TryParse(parts[5].Trim(), out delaySeconds);
        bool enabled = parts[6].Trim() == "1";
        CustomStartupItem? saved = this.customService.Save(id, name, StartupItemType.FromIndex(kindIndex),
            target, arguments, delaySeconds, enabled);
        if (saved == null)
        {
            return "保存失败：名称与启动目标不能为空";
        }
        this.RefreshCustomItems();
        this.SelectCustomById(saved.Id);
        return "已保存自定义启动项：" + saved.Name;
    }

    /// <summary>关闭标签时停止后续刷新。</summary>
    public void Close()
    {
        this.closed = true;
        this.CancelImpactWork();
        UiLogger.Log("启动项", "启动项管理标签已关闭：停止后续枚举与启动影响读取");
    }

    /// <summary>把拖动得到的列宽应用到界面。</summary>
    public void ApplyColumnWidths(double[] widths)
    {
        this.ColumnWidths = ColumnResize.FormatWidths(widths);
    }

    /// <summary>记录表头列宽拖动完成日志。</summary>
    public void LogColumnWidths()
    {
        if (this.columnWidths.Length == 0)
        {
            UiLogger.Log("启动项", "表头列宽拖动结束：本次没有产生列宽变化，仍为默认列宽");
            return;
        }
        UiLogger.Log("启动项", "表头列宽拖动结束：调整后列宽=" + this.columnWidths + "像素");
    }

    /// <summary>通知界面属性变化。</summary>
    private void RaisePropertyChanged(string propertyName)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
