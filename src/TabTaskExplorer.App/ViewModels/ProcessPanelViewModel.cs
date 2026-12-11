using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using TabTaskExplorer.Kernel.Storage;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>
/// 进程监控标签：系统资源摘要 + 进程树列表 + 每进程处理器占用 + 详情与优先级 / 亲和性调节 + 资源走势图。
/// 只有处在台前（被选中的标签）时才周期刷新，切走立即停止，保持最小资源占用。
/// </summary>
public class ProcessPanelViewModel : INotifyPropertyChanged, IColumnWidthViewModel, ITabView
{
    /// <summary>标签类型标识：进程监控。</summary>
    public string Kind
    {
        get { return TabKinds.Process; }
    }

    /// <summary>把进程监控状态写入网页端快照（桌面与网页共用）。</summary>
    public void FillSnapshot(DebugTabState tabState)
    {
        TabSnapshotFiller.FillProcess(this, tabState);
    }

    /// <summary>走势图保留的采样点数：每 2 秒一个点，约两分钟的历史。</summary>
    private const int TrendCapacity = 60;

    private readonly ProcessSampleService sampleService;
    private readonly IProcessProvider processProvider;
    private readonly IProcessDetailService detailService;
    private readonly IProcessControlService controlService;
    private readonly IProcessDiagnosticService diagnosticService;
    private readonly IProcessWindowService windowService;
    private readonly ProcessCpuUsageTracker cpuUsageTracker = new ProcessCpuUsageTracker();
    private readonly DispatcherTimer refreshTimer;
    // 进程表头列宽：仅本次运行内有效，重启后恢复默认列宽
    private string columnWidths = string.Empty;

    /// <summary>走势图缓冲：系统处理器占用。</summary>
    private readonly List<double> systemCpuTrend = new List<double>();

    /// <summary>走势图缓冲：系统内存占用。</summary>
    private readonly List<double> systemMemoryTrend = new List<double>();

    /// <summary>走势图缓冲：当前选中进程的处理器占用（未选中时不追加）。</summary>
    private readonly List<double> selectedCpuTrend = new List<double>();

    private string resourceText = "正在加载系统资源……";
    private string summaryText = string.Empty;
    private string detailText = "未选中进程";
    private string affinityInput = string.Empty;
    private int selectedPriorityIndex = 2;
    private string sortField = string.Empty;
    private bool sortAscending = true;
    private int detailRequestVersion;
    private DateTime trendUpdatedAt;
    private ProcessRow? selectedRow;
    private bool isForeground;
    private bool closed;
    private bool refreshing;
    private DateTime selectionPauseUntilUtc;
    private bool heartbeatMode;
    private long lastVisibleTimestamp;
    private string searchText = string.Empty;
    private bool hideSystemProcesses;
    private ProcessViewMode viewMode = ProcessViewMode.Tree;
    private readonly MultiSelectionSet<int> selectedProcessIds = new MultiSelectionSet<int>();
    private readonly HashSet<int> expandedTreeProcessIds = new HashSet<int>();
    private readonly HashSet<string> expandedApplicationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> parentProcessIdsWithChildren = new HashSet<int>();
    private readonly TableColumnPreferenceStore? columnPreferenceStore;
    private readonly ListAnnotationStore? leakIgnoreStore;
    private readonly ProcessLeakTracker leakTracker = new ProcessLeakTracker();
    private readonly HashSet<string> ignoredLeakKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private TableColumnPreference columnPreference = CreateDefaultColumnPreference();
    private string visibleColumnWidths = string.Empty;
    private string leakText = string.Empty;
    private ISystemClipboardService? clipboardService;

    /// <summary>界面绑定的进程列表（按进程树层级顺序排列）。</summary>
    public ObservableCollection<ProcessRow> Rows { get; } = new ObservableCollection<ProcessRow>();

    /// <summary>标签标题（标签条与网页端镜像共用）。</summary>
    public string Title
    {
        get { return "进程监控"; }
    }

    /// <summary>顶部资源摘要：处理器占用、内存占用（已用与总量）、进程数、线程总数与句柄总数。</summary>
    public string ResourceText
    {
        get { return this.resourceText; }
        private set
        {
            this.resourceText = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResourceText)));
        }
    }

    /// <summary>底部提示文字：刷新结果、结束进程与调节结果。</summary>
    public string SummaryText
    {
        get { return this.summaryText; }
        private set
        {
            this.summaryText = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryText)));
        }
    }

    /// <summary>选中进程的详情文字：路径、命令行、启动时间、所有者、优先级与亲和性。</summary>
    public string DetailText
    {
        get { return this.detailText; }
        private set
        {
            this.detailText = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DetailText)));
        }
    }

    /// <summary>亲和性输入框内容：当前选中进程的核心编号列表（形如 0,1,2），读不到时为空。
    /// 输入框双向绑定需要公开的写入端。</summary>
    public string AffinityInput
    {
        get { return this.affinityInput; }
        set
        {
            this.affinityInput = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AffinityInput)));
        }
    }

    /// <summary>优先级下拉框当前档位（0 低 / 1 低于标准 / 2 标准 / 3 高于标准 / 4 高 / 5 实时）。
    /// 下拉框双向绑定需要公开的写入端。</summary>
    public int SelectedPriorityIndex
    {
        get { return this.selectedPriorityIndex; }
        set
        {
            this.selectedPriorityIndex = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedPriorityIndex)));
        }
    }

    /// <summary>当前平台是否支持进程详情查询与优先级 / 亲和性调节（其他平台为 false，调节行整体禁用）。</summary>
    public bool IsDetailSupported
    {
        get { return this.detailService.IsSupported; }
    }

    /// <summary>当前排序字段：空为默认进程树顺序，Cpu / Name / Memory / ProcessId / WindowTitle。</summary>
    public string SortField
    {
        get { return this.sortField; }
    }

    /// <summary>排序方向是否为升序（降序时表头显示向下箭头）。</summary>
    public bool SortAscending
    {
        get { return this.sortAscending; }
    }

    /// <summary>进程表头列宽（逗号分隔的像素值）：同时通知表头与行模板两处网格刷新。</summary>
    public string ColumnWidths
    {
        get { return this.columnWidths.Length > 0 ? this.columnWidths : this.visibleColumnWidths; }
        set
        {
            this.columnWidths = value ?? string.Empty;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColumnWidths)));
        }
    }

    /// <summary>按显示顺序排列的列标识，供网页端生成表头和单元格。</summary>
    public string ColumnOrderText
    {
        get { return string.Join(",", this.columnPreference.Order); }
    }

    /// <summary>被隐藏的列标识。</summary>
    public string HiddenColumnsText
    {
        get { return string.Join(",", this.columnPreference.Hidden); }
    }

    /// <summary>取得当前可见列标识副本；名称列始终保留。</summary>
    public IReadOnlyList<string> GetVisibleColumns()
    {
        List<string> visible = new List<string>();
        HashSet<string> hidden = new HashSet<string>(this.columnPreference.Hidden, StringComparer.Ordinal);
        foreach (string column in this.columnPreference.Order)
        {
            if (column != "Name" && hidden.Contains(column))
            {
                continue;
            }
            visible.Add(column);
        }
        return visible;
    }

    /// <summary>判断指定列当前是否可见；名称列恒为可见。</summary>
    /// <param name="column">列标识。</param>
    /// <returns>可见为 true。</returns>
    public bool IsColumnVisible(string column)
    {
        if (column == "Name")
        {
            return true;
        }
        return !this.columnPreference.Hidden.Contains(column);
    }

    /// <summary>把列在显示顺序中上移或下移一位。</summary>
    /// <param name="column">列标识。</param>
    /// <param name="direction">-1 上移，1 下移。</param>
    public void MoveColumn(string column, int direction)
    {
        int index = this.columnPreference.Order.IndexOf(column);
        int target = index + direction;
        if (index < 0 || target < 0 || target >= this.columnPreference.Order.Count)
        {
            UiLogger.Log("进程监控", "移动进程列取消：列不存在或已到边界 列=" + column + " 方向=" + direction);
            return;
        }
        this.columnPreference.Order.RemoveAt(index);
        this.columnPreference.Order.Insert(target, column);
        this.SaveColumnPreference("移动列 " + column + " 方向=" + direction);
    }

    /// <summary>显示或隐藏指定列；名称列拒绝隐藏，保证每行都有进程标识。</summary>
    /// <param name="column">列标识。</param>
    public void ToggleColumn(string column)
    {
        if (column == "Name")
        {
            UiLogger.Log("进程监控", "隐藏进程列被拒绝：进程名称列必须保留");
            return;
        }
        if (!ProcessTableColumns.IsValid(column))
        {
            UiLogger.Log("进程监控", "切换进程列失败：未知列=" + column);
            return;
        }
        if (!this.columnPreference.Hidden.Remove(column))
        {
            this.columnPreference.Hidden.Add(column);
        }
        this.SaveColumnPreference("切换列可见性 " + column);
    }

    /// <summary>恢复全部列的默认顺序与可见性。</summary>
    public void ResetColumns()
    {
        this.columnPreference = CreateDefaultColumnPreference();
        this.SaveColumnPreference("恢复默认列");
    }

    /// <summary>保存列偏好并通知桌面、网页重新生成布局。</summary>
    private void SaveColumnPreference(string reason)
    {
        if (this.columnPreferenceStore != null)
        {
            try
            {
                this.columnPreferenceStore.Save(this.columnPreference, ProcessTableColumns.All);
            }
            catch (Exception exception)
            {
                UiLogger.LogError("进程监控", "保存进程列偏好失败：" + reason, exception);
            }
        }
        this.visibleColumnWidths = this.BuildVisibleDefaultWidths();
        this.columnWidths = string.Empty;
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColumnOrderText)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HiddenColumnsText)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColumnWidths)));
        this.ColumnLayoutVersion++;
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColumnLayoutVersion)));
        UiLogger.Log("进程监控", "进程列布局已更新：原因=" + reason + " 顺序=" + this.ColumnOrderText
            + " 隐藏=" + this.HiddenColumnsText + " 布局版本=" + this.ColumnLayoutVersion);
    }

    /// <summary>列布局版本：桌面代码后置和网页快照据此重建列定义。</summary>
    public int ColumnLayoutVersion { get; private set; }

    /// <summary>创建默认进程列偏好。</summary>
    private static TableColumnPreference CreateDefaultColumnPreference()
    {
        return new TableColumnPreference
        {
            TableKey = "process",
            Order = new List<string>(ProcessTableColumns.All),
            Hidden = new List<string>()
        };
    }

    /// <summary>按当前可见列生成默认宽度串。</summary>
    private string BuildVisibleDefaultWidths()
    {
        List<string> widths = new List<string>();
        foreach (string column in this.GetVisibleColumns())
        {
            widths.Add(ProcessTableColumns.GetDefaultWidth(column).ToString());
        }
        return string.Join(",", widths);
    }

    /// <summary>走势图数据变化时间：每次追加或清空走势图数据时更新，图表控件订阅属性变化后重绘。</summary>
    public DateTime TrendUpdatedAt
    {
        get { return this.trendUpdatedAt; }
    }

    /// <summary>走势图数据：系统处理器占用（最近 60 个采样点，0 到 100）。</summary>
    public IReadOnlyList<double> SystemCpuTrend
    {
        get { return this.systemCpuTrend; }
    }

    /// <summary>走势图数据：系统内存占用（最近 60 个采样点，0 到 100）。</summary>
    public IReadOnlyList<double> SystemMemoryTrend
    {
        get { return this.systemMemoryTrend; }
    }

    /// <summary>走势图数据：当前选中进程的处理器占用（最近 60 个采样点，0 到 100）。</summary>
    public IReadOnlyList<double> SelectedCpuTrend
    {
        get { return this.selectedCpuTrend; }
    }

    /// <summary>当前选中的进程行（结束进程与调节按钮使用）。</summary>
    public ProcessRow? SelectedRow
    {
        get { return this.selectedRow; }
        set
        {
            int previousProcessId = this.selectedRow == null ? 0 : this.selectedRow.ProcessId;
            this.selectedRow = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedRow)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSelectedRow)));
            int currentProcessId = value == null ? 0 : value.ProcessId;
            if (currentProcessId != previousProcessId)
            {
                // 选中进程变了：清空选中进程的走势历史并重新读取详情
                this.selectedCpuTrend.Clear();
                this.RaiseTrendChanged();
                this.LoadDetail();
            }
        }
    }

    /// <summary>是否已选中一个进程（决定结束进程按钮是否可用）。</summary>
    public bool HasSelectedRow
    {
        get { return this.selectedRow != null; }
    }

    /// <summary>搜索文本：匹配名称、编号、路径、命令行与用户；清空后恢复全部进程。</summary>
    public string SearchText
    {
        get { return this.searchText; }
        set
        {
            string newValue = value ?? string.Empty;
            if (this.searchText == newValue)
            {
                return;
            }
            this.searchText = newValue;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SearchText)));
            this.RebuildRowsFromLastSample();
            this.RefreshSelectedCountText();
        }
    }

    /// <summary>是否隐藏 Windows 目录下且没有窗口的系统进程。</summary>
    public bool HideSystemProcesses
    {
        get { return this.hideSystemProcesses; }
        set
        {
            if (this.hideSystemProcesses == value)
            {
                return;
            }
            this.hideSystemProcesses = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HideSystemProcesses)));
            this.RebuildRowsFromLastSample();
            this.RefreshSelectedCountText();
            UiLogger.Log("进程监控", "切换隐藏系统进程：是否隐藏=" + value + " 当前可见行数=" + this.Rows.Count);
        }
    }

    /// <summary>当前视图模式：进程树或平铺列表。</summary>
    public ProcessViewMode ViewMode
    {
        get { return this.viewMode; }
        set
        {
            if (this.viewMode == value)
            {
                return;
            }
            this.viewMode = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ViewMode)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTreeView)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsApplicationsView)));
            this.RebuildRowsFromLastSample();
            this.RefreshSelectedCountText();
            UiLogger.Log("进程监控", "切换进程视图：模式=" + value + " 当前可见行数=" + this.Rows.Count);
        }
    }

    /// <summary>是否为进程树视图，供界面切换按钮状态使用。</summary>
    public bool IsTreeView
    {
        get { return this.viewMode == ProcessViewMode.Tree; }
    }

    /// <summary>是否为应用汇总视图，供网页端显示应用按钮状态。</summary>
    public bool IsApplicationsView
    {
        get { return this.viewMode == ProcessViewMode.Applications; }
    }

    /// <summary>当前未忽略的资源泄漏提示；没有提示时为空。</summary>
    public string LeakText
    {
        get { return this.leakText; }
        private set
        {
            if (this.leakText == value)
            {
                return;
            }
            this.leakText = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LeakText)));
        }
    }

    /// <summary>已忽略的泄漏规则数量，供“恢复忽略”入口显示。</summary>
    public int IgnoredLeakCount
    {
        get { return this.ignoredLeakKeys.Count; }
    }

    /// <summary>当前多选集合中的进程数（含主选中行）。</summary>
    public int SelectedCount
    {
        get { return this.selectedProcessIds.Count; }
    }

    /// <summary>获取批量选择状态文本，供桌面与网页共用。</summary>
    public string SelectedCountText
    {
        get { return this.selectedProcessIds.Count > 0 ? "已勾选 " + this.selectedProcessIds.Count + " 个进程" : string.Empty; }
    }

    /// <summary>通知选中数量与状态文本变化。</summary>
    private void RefreshSelectedCountText()
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedCount)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedCountText)));
    }

    /// <summary>最近一次共享采样，供搜索/视图切换时立即重建，无需等待下一轮。</summary>
    private ProcessSample? lastSample;

    /// <summary>最近一次采样计算出的进程处理器占用。</summary>
    private IReadOnlyDictionary<int, double> lastCpuUsage = new Dictionary<int, double>();

    /// <summary>首次采样前请求定位的进程编号；行生成后自动选中，避免“转到进程”丢失目标。</summary>
    private int? pendingSelectProcessId;

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>把拖动得到的全像素列宽应用到界面（表头与所有行同时生效）。</summary>
    /// <param name="widths">按列序号排列的列宽，单位像素。</param>
    public void ApplyColumnWidths(double[] widths)
    {
        this.ColumnWidths = ColumnResize.FormatWidths(widths);
    }

    /// <summary>拖动结束后记录一条包含视图名与全部列宽的纯中文日志。</summary>
    public void LogColumnWidths()
    {
        if (this.columnWidths.Length == 0)
        {
            UiLogger.Log("进程监控", "表头列宽拖动结束：本次没有产生列宽变化，仍为默认列宽");
            return;
        }
        string[] parts = this.columnWidths.Split(',');
        UiLogger.Log("进程监控", "表头列宽拖动完成：列数=" + parts.Length + " 调整后列宽=" + this.columnWidths + "像素 列宽仅本次运行有效，重启后恢复默认列宽");
    }

    public ProcessPanelViewModel(
        ProcessSampleService sampleService,
        IProcessProvider processProvider,
        IProcessDetailService detailService,
        IProcessControlService controlService,
        IProcessDiagnosticService? diagnosticService = null,
        IProcessWindowService? windowService = null,
        ISystemClipboardService? clipboardService = null,
        TableColumnPreferenceStore? columnPreferenceStore = null,
        ListAnnotationStore? leakIgnoreStore = null)
    {
        this.sampleService = sampleService;
        this.processProvider = processProvider;
        this.detailService = detailService;
        this.controlService = controlService;
        this.diagnosticService = diagnosticService ?? new NullProcessDiagnosticService();
        this.windowService = windowService ?? new NullProcessWindowService();
        this.clipboardService = clipboardService;
        this.columnPreferenceStore = columnPreferenceStore;
        this.leakIgnoreStore = leakIgnoreStore;
        if (this.leakIgnoreStore != null)
        {
            foreach (ListAnnotation annotation in this.leakIgnoreStore.Load())
            {
                if (annotation.Key.StartsWith("leak:", StringComparison.Ordinal))
                {
                    this.ignoredLeakKeys.Add(annotation.Key.Substring(5));
                }
            }
            UiLogger.Log("进程监控", "读取泄漏提示忽略规则：数量=" + this.ignoredLeakKeys.Count);
        }
        if (this.columnPreferenceStore != null)
        {
            TableColumnPreference? saved = this.columnPreferenceStore.Load("process", ProcessTableColumns.All);
            if (saved != null)
            {
                this.columnPreference = saved;
            }
        }
        this.visibleColumnWidths = this.BuildVisibleDefaultWidths();
        // 显式绑定界面线程的调度器：网页端独立工作区在 HTTP 线程上构造本类，
        // 无参构造会绑定到创建线程的调度器（无人泵动），周期刷新将永远不会执行
        this.refreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.UIThread);
        this.refreshTimer.Interval = TimeSpan.FromMilliseconds(2000);
        this.refreshTimer.Tick += this.OnRefreshTimerTick;
        // 新开标签先显示共享的进程读取记录，避免一打开就整表重新读取，随后由后台采样更新
        ProcessSample? sharedSample = this.sampleService.GetCached();
        if (sharedSample != null)
        {
            this.ApplySample(sharedSample);
            UiLogger.Log("进程监控", "打开标签：直接显示共享的进程读取记录 进程数=" + sharedSample.Processes.Count
                + " 采样时间=" + sharedSample.TakenAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff")
                + " 详情调节支持=" + this.detailService.IsSupported);
        }
        else
        {
            UiLogger.Log("进程监控", "打开标签：暂无共享的进程读取记录，将执行首次采样 详情调节支持=" + this.detailService.IsSupported);
        }
        this.StartRefresh();
    }

    /// <summary>
    /// 网页端心跳：页面仍在轮询时由快照构建调用，刷新可见时间戳；
    /// 超过 15 秒没有心跳说明标签页已关闭，周期刷新自动停止。桌面端从不调用。
    /// </summary>
    public void NotifyVisible()
    {
        this.lastVisibleTimestamp = Stopwatch.GetTimestamp();
        this.heartbeatMode = true;
    }

    /// <summary>
    /// 台前台后切换：进入台前立即刷新为最新状态并启动周期刷新；离开台前停止周期刷新。
    /// </summary>
    /// <param name="foreground">是否进入台前。</param>
    public void SetForeground(bool foreground)
    {
        if (this.closed || this.isForeground == foreground)
        {
            return;
        }
        this.isForeground = foreground;
        if (foreground)
        {
            if (this.heartbeatMode)
            {
                this.lastVisibleTimestamp = Stopwatch.GetTimestamp();
            }
            UiLogger.Log("进程监控", "进入台前：启动周期刷新 间隔=" + this.refreshTimer.Interval.TotalMilliseconds + " 毫秒");
            this.StartRefresh();
            this.refreshTimer.Start();
        }
        else
        {
            UiLogger.Log("进程监控", "离开台前：停止周期刷新");
            this.refreshTimer.Stop();
        }
    }

    /// <summary>开始刷新：在后台线程采样一次系统资源与进程列表，避免阻塞界面。</summary>
    public void StartRefresh()
    {
        if (this.closed || this.refreshing)
        {
            return;
        }
        if (DateTime.UtcNow < this.selectionPauseUntilUtc)
        {
            return;
        }
        this.refreshing = true;
        Task.Run(new Action(this.RefreshInBackground));
    }

    /// <summary>点击表头排序：重复点击同一字段切换升序降序，点击新字段按升序排列。
    /// 只调换同级子树的位置，父子结构与缩进层级保持不变，选中行保持不变。</summary>
    /// <param name="field">排序字段：Cpu / Name / Memory / ProcessId / WindowTitle。</param>
    public void SetSortField(string field)
    {
        if (this.sortField == field)
        {
            this.sortAscending = !this.sortAscending;
        }
        else
        {
            this.sortField = field;
            this.sortAscending = true;
        }
        this.ReorderRowsInPlace();
        UiLogger.Log("进程监控", "点击表头排序：排序字段=" + field
            + " 排序方向=" + (this.sortAscending ? "升序" : "降序")
            + " 进程行数=" + this.Rows.Count);
    }

    /// <summary>按当前排序字段把界面行列表原地重排（逐位置交换，不增删行，选中状态不受影响）。</summary>
    private void ReorderRowsInPlace()
    {
        List<ProcessRow> sorted = new List<ProcessRow>(this.Rows);
        TreeRowSorter.SortSameLevel<ProcessRow>(sorted, ProcessPanelViewModel.SelectRowLevel, this.CompareRows);
        for (int index = 0; index < sorted.Count && index < this.Rows.Count; index++)
        {
            if (object.ReferenceEquals(this.Rows[index], sorted[index]))
            {
                continue;
            }
            for (int position = index + 1; position < this.Rows.Count; position++)
            {
                if (object.ReferenceEquals(this.Rows[position], sorted[index]))
                {
                    this.Rows.Move(position, index);
                    break;
                }
            }
        }
    }

    /// <summary>同级进程行比较器：按当前排序字段比较，降序时结果取反。</summary>
    /// <param name="left">左行。</param>
    /// <param name="right">右行。</param>
    /// <returns>小于 0 / 等于 0 / 大于 0。</returns>
    private int CompareRows(ProcessRow left, ProcessRow right)
    {
        int result;
        if (this.sortField == "Cpu")
        {
            result = left.CpuPercent.CompareTo(right.CpuPercent);
        }
        else if (this.sortField == "Memory")
        {
            result = left.MemoryBytes.CompareTo(right.MemoryBytes);
        }
        else if (this.sortField == "ProcessId")
        {
            result = left.ProcessId.CompareTo(right.ProcessId);
        }
        else if (this.sortField == "WindowTitle")
        {
            result = string.Compare(left.WindowTitle, right.WindowTitle, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            result = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        }
        if (!this.sortAscending)
        {
            result = -result;
        }
        return result;
    }

    /// <summary>取出行的树形层级（树形同级排序器使用）。</summary>
    /// <param name="row">一行进程数据。</param>
    /// <returns>树形层级，0 为顶层。</returns>
    private static int SelectRowLevel(ProcessRow row)
    {
        return row.Level;
    }

    /// <summary>按进程编号选中一行（网页端点选与结束进程共用；找不到时清空选中）。</summary>
    public void SelectProcessById(int processId)
    {
        ProcessRow? matched = null;
        foreach (ProcessRow row in this.Rows)
        {
            if (row.ProcessId == processId)
            {
                matched = row;
                break;
            }
        }
        this.SelectedRow = matched;
        if (matched == null)
        {
            this.pendingSelectProcessId = processId;
            UiLogger.Log("进程监控", "按编号选中进程：进程编号=" + processId + " 当前行尚未生成或被筛选，已保留为待选中目标，采样/筛选刷新后重试");
        }
        else
        {
            this.pendingSelectProcessId = null;
        }
    }

    /// <summary>按进程编号结束进程（网页端结束进程按钮使用）。</summary>
    public void TerminateByProcessId(int processId)
    {
        this.SelectProcessById(processId);
        this.TerminateSelected();
    }

    /// <summary>设置某一行的勾选状态（批量操作集合）。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="isChecked">是否勾选。</param>
    public void SetProcessChecked(int processId, bool isChecked)
    {
        ProcessRow? row = this.FindRow(processId);
        if (row == null)
        {
            UiLogger.Log("进程监控", "勾选进程失败：当前可见列表中不存在 进程编号=" + processId);
            return;
        }
        row.IsChecked = isChecked;
        if (isChecked)
        {
            this.selectedProcessIds.Add(processId);
        }
        else
        {
            this.selectedProcessIds.Remove(processId);
        }
        this.RefreshSelectedCountText();
        UiLogger.Log("进程监控", "勾选进程：进程编号=" + processId + " 进程名称=" + row.Name
            + " 是否勾选=" + isChecked + " 已勾选数量=" + this.selectedProcessIds.Count);
    }

    /// <summary>按当前可见行执行普通单击、Ctrl 加选或 Shift 区间选择，并同步主详情行。</summary>
    /// <param name="rowIndex">当前可见行下标。</param>
    /// <param name="additive">是否按住 Ctrl。</param>
    /// <param name="range">是否按住 Shift。</param>
    public void SelectRowAt(int rowIndex, bool additive, bool range)
    {
        if (rowIndex < 0 || rowIndex >= this.Rows.Count)
        {
            UiLogger.Log("进程监控", "选择进程失败：行下标超出范围 行下标=" + rowIndex + " 当前行数=" + this.Rows.Count);
            return;
        }
        List<int> visibleKeys = new List<int>();
        foreach (ProcessRow row in this.Rows)
        {
            if (!row.IsGroup)
            {
                visibleKeys.Add(row.ProcessId);
            }
        }
        ProcessRow target = this.Rows[rowIndex];
        if (target.IsGroup)
        {
            UiLogger.Log("进程监控", "选择进程分组标题：不改变进程选择 行下标=" + rowIndex + " 分组=" + target.Name);
            return;
        }
        int processIndex = visibleKeys.IndexOf(target.ProcessId);
        this.selectedProcessIds.Click(visibleKeys, processIndex, additive, range);
        if (additive)
        {
            this.selectionPauseUntilUtc = DateTime.UtcNow.AddSeconds(10);
        }
        this.SyncCheckedRows();
        this.SelectedRow = target;
        this.pendingSelectProcessId = null;
        this.RefreshSelectedCountText();
        UiLogger.Log("进程监控", "选择进程：进程编号=" + target.ProcessId + " 进程名称=" + target.Name
            + " 是否加选=" + additive + " 是否区间选择=" + range + " 已选择数量=" + this.selectedProcessIds.Count);
    }

    /// <summary>键盘移动主选中行；Shift 同时扩展区间，Ctrl+A 由全选入口处理。</summary>
    /// <param name="currentProcessId">当前主选中进程编号；未知时从第一行开始。</param>
    /// <param name="direction">1 向下，-1 向上。</param>
    /// <param name="range">是否按住 Shift。</param>
    public void MoveSelection(int currentProcessId, int direction, bool range)
    {
        List<ProcessRow> processRows = new List<ProcessRow>();
        foreach (ProcessRow row in this.Rows)
        {
            if (!row.IsGroup)
            {
                processRows.Add(row);
            }
        }
        if (processRows.Count == 0)
        {
            UiLogger.Log("进程监控", "键盘移动选择：当前没有可选进程 方向=" + direction);
            return;
        }
        int currentIndex = processRows.FindIndex(delegate(ProcessRow row) { return row.ProcessId == currentProcessId; });
        int targetIndex = currentIndex < 0 ? 0 : Math.Max(0, Math.Min(processRows.Count - 1, currentIndex + direction));
        ProcessRow target = processRows[targetIndex];
        this.SelectRowAt(this.Rows.IndexOf(target), false, range);
    }

    /// <summary>全选或取消全选当前可见进程。</summary>
    /// <param name="isChecked">是否全部勾选。</param>
    public void CheckAllVisible(bool isChecked)
    {
        foreach (ProcessRow row in this.Rows)
        {
            if (row.IsGroup)
            {
                row.IsChecked = false;
                continue;
            }
            row.IsChecked = isChecked;
            if (isChecked)
            {
                this.selectedProcessIds.Add(row.ProcessId);
            }
            else
            {
                this.selectedProcessIds.Remove(row.ProcessId);
            }
        }
        this.RefreshSelectedCountText();
        UiLogger.Log("进程监控", "全选当前可见进程：是否勾选=" + isChecked + " 可见行数=" + this.Rows.Count
            + " 已勾选数量=" + this.selectedProcessIds.Count);
    }

    /// <summary>结束当前勾选的全部进程；没有勾选时退化为结束当前详情行。</summary>
    public void TerminateChecked()
    {
        List<ProcessRow> targets = new List<ProcessRow>();
        foreach (ProcessRow row in this.Rows)
        {
            if (row.IsChecked)
            {
                targets.Add(row);
            }
        }
        if (targets.Count == 0)
        {
            this.TerminateSelected();
            return;
        }
        UiLogger.Log("进程监控", "批量结束进程开始：勾选进程数=" + targets.Count);
        Task.Run(new Action(delegate { this.TerminateBatchInBackground(targets); }));
    }

    /// <summary>后台逐个结束勾选进程并汇总结果，完成后只触发一次刷新。</summary>
    /// <param name="targets">开始操作前的行快照。</param>
    private void TerminateBatchInBackground(List<ProcessRow> targets)
    {
        int successCount = 0;
        int failedCount = 0;
        List<int> failedIds = new List<int>();
        foreach (ProcessRow row in targets)
        {
            ProcessOperationResult result = this.controlService.Terminate(row.ProcessId, row.StartTime, false);
            if (result.Success)
            {
                successCount++;
                UiLogger.Log("进程监控", "批量结束单个进程成功：进程编号=" + row.ProcessId + " 进程名称=" + row.Name);
            }
            else
            {
                failedCount++;
                failedIds.Add(row.ProcessId);
                UiLogger.Log("进程监控", "批量结束单个进程失败：进程编号=" + row.ProcessId + " 进程名称=" + row.Name
                    + " 原因=" + result.Message + " 错误码=" + result.ErrorCode);
            }
        }
        Dispatcher.UIThread.Post(new Action(delegate
        {
            this.SummaryText = "批量结束完成：成功=" + successCount + " 失败=" + failedCount
                + (failedIds.Count > 0 ? " 失败编号=" + string.Join(",", failedIds) : string.Empty);
            this.selectedProcessIds.Clear();
            this.sampleService.Invalidate();
            this.refreshing = false;
            this.StartRefresh();
        }));
    }

    /// <summary>结束当前选中的进程，随后立即刷新一次列表。</summary>
    public void TerminateSelected()
    {
        ProcessRow? row = this.selectedRow;
        if (row == null)
        {
            this.SummaryText = "请先在列表中选中一个进程";
            UiLogger.Log("进程监控", "结束进程：未选中任何进程，本次操作取消");
            return;
        }
        int processId = row.ProcessId;
        string processName = row.Name;
        DateTime? expectedStartTime = row.StartTime;
        this.SummaryText = "正在结束进程：" + processName + "（进程编号 " + processId + "）";
        Task.Run(new Action(delegate { this.TerminateInBackground(processId, processName, expectedStartTime); }));
    }

    /// <summary>给当前选中的进程设置优先级档位（桌面端优先级下拉框的"应用"按钮使用）。</summary>
    /// <param name="priorityIndex">优先级档位下标（0 到 5）。</param>
    public void ApplyPrioritySelected(int priorityIndex)
    {
        ProcessRow? row = this.selectedRow;
        if (row == null)
        {
            this.SummaryText = "请先在列表中选中一个进程";
            UiLogger.Log("进程监控", "调整优先级：未选中任何进程，本次操作取消 档位下标=" + priorityIndex);
            return;
        }
        this.ApplyPriorityByProcessId(row.ProcessId, priorityIndex);
    }

    /// <summary>按进程编号设置优先级档位（网页端调节按钮与桌面端共用）。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="priorityIndex">优先级档位下标（0 到 5）。</param>
    public void ApplyPriorityByProcessId(int processId, int priorityIndex)
    {
        if (priorityIndex < 0 || priorityIndex > 5)
        {
            this.SummaryText = "优先级档位无效：" + priorityIndex;
            UiLogger.Log("进程监控", "调整优先级：档位下标超出范围 进程编号=" + processId + " 档位下标=" + priorityIndex);
            return;
        }
        if (!this.detailService.IsSupported)
        {
            this.SummaryText = "当前平台不支持调整优先级";
            UiLogger.Log("进程监控", "调整优先级：当前平台不支持 进程编号=" + processId + " 档位下标=" + priorityIndex);
            return;
        }
        ProcessPriorityLevel level = (ProcessPriorityLevel)priorityIndex;
        string levelName = ProcessPanelViewModel.PriorityLevelName(level);
        this.SummaryText = "正在设置优先级：" + levelName + "（进程编号 " + processId + "）";
        UiLogger.Log("进程监控", "调整优先级：进程编号=" + processId + " 档位下标=" + priorityIndex + " 目标级别=" + levelName);
        DateTime? expectedStartTime = this.FindRow(processId)?.StartTime;
        Task.Run(new Action(delegate { this.SetPriorityInBackground(processId, level, levelName, expectedStartTime); }));
    }

    /// <summary>给当前选中的进程设置 CPU 亲和性（桌面端核心编号输入框的"应用"按钮使用）。</summary>
    /// <param name="processorIndexesText">核心编号列表文本，形如 0,1,3。</param>
    public void ApplyAffinitySelected(string processorIndexesText)
    {
        ProcessRow? row = this.selectedRow;
        if (row == null)
        {
            this.SummaryText = "请先在列表中选中一个进程";
            UiLogger.Log("进程监控", "调整处理器亲和性：未选中任何进程，本次操作取消 输入=" + processorIndexesText);
            return;
        }
        this.ApplyAffinityByProcessId(row.ProcessId, processorIndexesText);
    }

    /// <summary>按进程编号设置 CPU 亲和性（网页端调节按钮与桌面端共用）。</summary>
    /// <param name="processId">进程编号。</param>
    /// <param name="processorIndexesText">核心编号列表文本，形如 0,1,3。</param>
    public void ApplyAffinityByProcessId(int processId, string processorIndexesText)
    {
        if (!this.detailService.IsSupported)
        {
            this.SummaryText = "当前平台不支持调整处理器亲和性";
            UiLogger.Log("进程监控", "调整处理器亲和性：当前平台不支持 进程编号=" + processId + " 输入=" + processorIndexesText);
            return;
        }
        int processorCount = Environment.ProcessorCount;
        List<int> processorIndexes = AffinityMaskUtility.ParseIndexes(processorIndexesText);
        long affinityMask = AffinityMaskUtility.ToMask(processorIndexes, processorCount);
        if (affinityMask == AffinityMaskUtility.UnsupportedMask)
        {
            this.SummaryText = "核心编号无效：请填写 0 到 " + (processorCount - 1) + " 之间的编号，用逗号分隔（本机共 " + processorCount + " 个逻辑核心）";
            UiLogger.Log("进程监控", "调整处理器亲和性：核心编号无效 进程编号=" + processId
                + " 输入=" + processorIndexesText + " 核心总数=" + processorCount);
            return;
        }
        this.SummaryText = "正在设置处理器亲和性：核心 " + AffinityMaskUtility.ToText(affinityMask, processorCount)
            + "（进程编号 " + processId + "）";
        UiLogger.Log("进程监控", "调整处理器亲和性：进程编号=" + processId
            + " 核心编号列表=" + processorIndexesText + " 核心总数=" + processorCount + " 掩码=" + affinityMask);
        DateTime? expectedStartTime = this.FindRow(processId)?.StartTime;
        Task.Run(new Action(delegate { this.SetAffinityInBackground(processId, affinityMask, processorCount, expectedStartTime); }));
    }

    /// <summary>关闭标签时调用：停止周期刷新并禁止后续采样。</summary>
    public void Close()
    {
        if (this.closed)
        {
            return;
        }
        this.closed = true;
        this.refreshTimer.Stop();
        UiLogger.Log("进程监控", "关闭标签：已停止周期刷新");
    }

    /// <summary>周期刷新到点：先判网页端心跳超时，再在台前且未采样时启动一次新采样。</summary>
    private void OnRefreshTimerTick(object? sender, EventArgs e)
    {
        if (!this.isForeground || this.closed)
        {
            return;
        }
        if (this.heartbeatMode
            && Stopwatch.GetTimestamp() - this.lastVisibleTimestamp > Stopwatch.Frequency * 15)
        {
            UiLogger.Log("进程监控", "网页端心跳超时（标签页可能已关闭），自动进入台后并停止周期刷新");
            this.SetForeground(false);
            return;
        }
        this.StartRefresh();
    }

    /// <summary>后台读取共享的进程采样，读取完成后回到界面线程更新绑定。</summary>
    private void RefreshInBackground()
    {
        try
        {
            ProcessSample sample = this.sampleService.ReadShared();
            Dispatcher.UIThread.Post(new Action(delegate { this.ApplySample(sample); }));
        }
        catch (Exception error)
        {
            Dispatcher.UIThread.Post(new Action(delegate { this.OnRefreshFailed(error); }));
        }
    }

    /// <summary>后台线程结束指定进程，先核对进程实例，结果回到界面线程提示。</summary>
    private void TerminateInBackground(int processId, string processName, DateTime? expectedStartTime)
    {
        ProcessOperationResult result;
        try
        {
            result = this.controlService.Terminate(processId, expectedStartTime, false);
        }
        catch (Exception exception)
        {
            result = ProcessOperationResult.Fail("结束进程发生异常：" + exception.Message);
        }
        Dispatcher.UIThread.Post(new Action(delegate { this.OnTerminateFinished(processId, processName, result); }));
    }

    /// <summary>后台线程设置优先级，结果回到界面线程提示并刷新详情。</summary>
    private void SetPriorityInBackground(int processId, ProcessPriorityLevel level, string levelName, DateTime? expectedStartTime)
    {
        ProcessOperationResult result;
        try
        {
            result = this.controlService.SetPriority(processId, expectedStartTime, level);
        }
        catch (Exception exception)
        {
            result = ProcessOperationResult.Fail("设置优先级发生异常：" + exception.Message);
        }
        Dispatcher.UIThread.Post(new Action(delegate
        {
            this.SummaryText = result.Message;
            if (result.Success)
            {
                UiLogger.Log("进程监控", "调整优先级成功：进程编号=" + processId + " 级别=" + levelName);
            }
            else
            {
                UiLogger.Log("进程监控", "调整优先级失败：进程编号=" + processId + " 级别=" + levelName
                    + " 原因=" + result.Message + " 错误码=" + result.ErrorCode);
            }
            this.LoadDetail();
        }));
    }

    /// <summary>后台线程设置 CPU 亲和性，结果回到界面线程提示并刷新详情。</summary>
    private void SetAffinityInBackground(int processId, long affinityMask, int processorCount, DateTime? expectedStartTime)
    {
        ProcessOperationResult result;
        try
        {
            result = this.controlService.SetAffinity(processId, expectedStartTime, affinityMask);
        }
        catch (Exception exception)
        {
            result = ProcessOperationResult.Fail("设置处理器亲和性发生异常：" + exception.Message);
        }
        Dispatcher.UIThread.Post(new Action(delegate
        {
            string maskText = AffinityMaskUtility.ToText(affinityMask, processorCount);
            this.SummaryText = result.Message;
            if (result.Success)
            {
                UiLogger.Log("进程监控", "调整处理器亲和性成功：进程编号=" + processId + " 掩码=" + affinityMask + " 核心=" + maskText);
            }
            else
            {
                UiLogger.Log("进程监控", "调整处理器亲和性失败：进程编号=" + processId + " 掩码=" + affinityMask
                    + " 核心=" + maskText + " 原因=" + result.Message + " 错误码=" + result.ErrorCode);
            }
            this.LoadDetail();
        }));
    }

    /// <summary>采样失败：恢复可刷新状态并提示。</summary>
    private void OnRefreshFailed(Exception error)
    {
        this.refreshing = false;
        this.ResourceText = "系统资源采样失败：" + error.Message;
        UiLogger.Log("进程监控", "采样失败：" + error.Message);
    }

    /// <summary>结束进程结果回界面线程：记录日志、提示并刷新列表。</summary>
    private void OnTerminateFinished(int processId, string processName, ProcessOperationResult result)
    {
        this.SummaryText = result.Message;
        if (result.Success)
        {
            UiLogger.Log("进程监控", "结束进程成功：进程编号=" + processId + " 进程名称=" + processName);
            // 作废共享的进程读取记录：立刻重新采样，界面马上看不到已结束的进程
            this.sampleService.Invalidate();
        }
        else
        {
            UiLogger.Log("进程监控", "结束进程失败：进程编号=" + processId + " 进程名称=" + processName
                + " 原因=" + result.Message + " 错误码=" + result.ErrorCode + " 权限不足=" + result.IsAccessDenied);
        }
        this.refreshing = false;
        this.StartRefresh();
    }

    /// <summary>按编号查找当前行，用于取得未经格式化的启动时间。</summary>
    /// <param name="processId">进程编号。</param>
    /// <returns>进程行；不存在为 null。</returns>
    private ProcessRow? FindRow(int processId)
    {
        foreach (ProcessRow row in this.Rows)
        {
            if (row.ProcessId == processId)
            {
                return row;
            }
        }
        return null;
    }

    /// <summary>
    /// 在界面线程上用一份共享采样更新资源摘要、进程树列表与走势图缓冲。
    /// </summary>
    /// <param name="sample">共享的进程读取记录（进程列表只读，这里只转换成显示行）。</param>
    private void ApplySample(ProcessSample sample)
    {
        SystemSnapshot snapshot = sample.Snapshot;

        double memoryUsedPercent = 0;
        long memoryUsedBytes = 0;
        if (snapshot.MemoryTotalBytes > 0)
        {
            memoryUsedBytes = snapshot.MemoryTotalBytes - snapshot.MemoryAvailableBytes;
            memoryUsedPercent = Math.Round(100.0 * memoryUsedBytes / snapshot.MemoryTotalBytes, 1);
        }

        // 顶部总览指标：全部进程的线程总数与句柄总数（与进程数一起汇总展示）
        int threadTotal = 0;
        long handleTotal = 0;
        foreach (ProcessInfo process in sample.Processes)
        {
            threadTotal += process.ThreadCount;
            handleTotal += process.HandleCount;
        }

        if (snapshot.MemoryTotalBytes > 0)
        {
            this.ResourceText = "处理器占用 " + snapshot.CpuUsagePercent + "%，内存 " + FormatMemory(memoryUsedBytes) + " / " + FormatMemory(snapshot.MemoryTotalBytes) + "（已用 " + memoryUsedPercent + "%），进程数 " + sample.Processes.Count + "，线程总数 " + threadTotal + "，句柄总数 " + handleTotal;
        }
        else
        {
            this.ResourceText = "处理器占用 " + snapshot.CpuUsagePercent + "%，进程数 " + sample.Processes.Count + "，线程总数 " + threadTotal + "，句柄总数 " + handleTotal;
        }

        // 每进程处理器占用：相邻两次采样的累计处理器时间差分（首轮只有基线，显示占位横杠）
        IReadOnlyDictionary<int, double> cpuUsageByProcessId =
            this.cpuUsageTracker.Update(sample.Processes, snapshot.SampleTimeUtc, Environment.ProcessorCount);

        // 记住当前选中的进程编号，刷新后同编号的行继续保持选中，避免周期刷新打断操作；
        // 尚未选中任何行时保持不选中，避免把进程编号为 0 的系统空闲行误判为选中
        int? keepProcessId = null;
        if (this.selectedRow != null)
        {
            keepProcessId = this.selectedRow.ProcessId;
        }

        this.lastSample = sample;
        this.lastCpuUsage = cpuUsageByProcessId;
        this.leakTracker.Observe(DateTime.Now, sample.Processes);
        this.RefreshLeakText();
        this.RebuildRows(cpuUsageByProcessId);
        this.refreshing = false;
        this.AppendTrend(sample, cpuUsageByProcessId, memoryUsedPercent);
    }

    /// <summary>按当前搜索、系统进程筛选与视图模式重建行；保留选中编号和多选集合。</summary>
    private void RebuildRowsFromLastSample()
    {
        ProcessSample? sample = this.lastSample;
        if (sample == null)
        {
            return;
        }
        this.RebuildRows(this.lastCpuUsage);
    }

    /// <summary>执行行投影、排序、选择恢复与不可见选择清理。</summary>
    /// <param name="cpuUsageByProcessId">本轮处理器占用。</param>
    private void RebuildRows(IReadOnlyDictionary<int, double> cpuUsageByProcessId)
    {
        ProcessSample? sample = this.lastSample;
        if (sample == null)
        {
            return;
        }
        int? keepProcessId = this.selectedRow == null ? this.pendingSelectProcessId : this.selectedRow.ProcessId;
        string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        IReadOnlyList<ProcessInfo> visibleProcesses = ProcessListFilter.Apply(
            sample.Processes, this.searchText, this.hideSystemProcesses, windowsDirectory);
        List<ProcessPresentationNode> presentationRows = this.BuildPresentationRows(visibleProcesses, cpuUsageByProcessId);

        this.Rows.Clear();
        ProcessRow? restoredRow = null;
        List<ProcessRow> builtRows = new List<ProcessRow>();
        HashSet<int> visibleIds = new HashSet<int>();
        foreach (ProcessPresentationNode node in presentationRows)
        {
            if (node.IsGroup)
            {
                ProcessRow groupRow = new ProcessRow();
                groupRow.IsGroup = true;
                groupRow.GroupKey = node.GroupKey;
                groupRow.Name = node.GroupName;
                groupRow.DisplayNameText = (node.IsExpanded ? "▼ " : "▶ ") + node.GroupName + "（" + node.GroupProcessCount + " 个进程）";
                groupRow.MemoryBytes = node.GroupMemoryBytes;
                groupRow.MemoryText = (node.GroupMemoryBytes / 1024.0 / 1024.0).ToString("F1") + " MB";
                groupRow.CpuPercent = node.GroupCpuPercent ?? -1;
                groupRow.CpuText = node.GroupCpuPercent.HasValue ? node.GroupCpuPercent.Value.ToString("F1") + "%" : "—";
                groupRow.Level = 0;
                groupRow.CanExpand = true;
                groupRow.IsExpanded = node.IsExpanded;
                builtRows.Add(groupRow);
                continue;
            }
            ProcessTreeRow treeRow = node.TreeRow!;
            ProcessInfo info = treeRow.Process;
            visibleIds.Add(info.ProcessId);
            ProcessRow row = new ProcessRow();
            row.ProcessId = info.ProcessId;
            row.Name = info.Name;
            row.Description = info.Description;
            row.ExecutablePath = info.ExecutablePath;
            row.Level = this.viewMode == ProcessViewMode.Tree ? Math.Max(0, treeRow.Depth) : (this.viewMode == ProcessViewMode.Applications ? 1 : 0);
            row.IndentText = new string('　', row.Level);
            row.CanExpand = this.viewMode == ProcessViewMode.Tree && this.parentProcessIdsWithChildren.Contains(info.ProcessId);
            row.IsExpanded = this.expandedTreeProcessIds.Contains(info.ProcessId);
            double cpuPercent;
            bool hasCpuUsage = cpuUsageByProcessId.TryGetValue(info.ProcessId, out cpuPercent);
            row.CpuPercent = hasCpuUsage ? cpuPercent : -1;
            row.CpuText = hasCpuUsage ? cpuPercent + "%" : "—";
            row.MemoryBytes = info.MemoryBytes;
            row.MemoryText = (info.MemoryBytes / 1024.0 / 1024.0).ToString("F1") + " MB";
            row.WindowTitle = info.WindowTitle;
            // 进程详情列：用户 / 线程 / 句柄 / 优先级 / 读写流量 / 启动时间 / 命令行，读不到时显示占位横杠
            row.UserNameText = FormatAccessText(info.UserName, info.IsAccessDenied);
            row.ThreadText = info.ThreadCount > 0 ? info.ThreadCount.ToString() : "—";
            row.HandleText = info.HandleCount > 0 ? info.HandleCount.ToString() : "—";
            row.PriorityText = info.PriorityLevel.HasValue ? PriorityLevelName(info.PriorityLevel.Value) : "—";
            long ioBytes = CalculateIoBytes(info);
            row.IoText = ioBytes >= 0 ? (ioBytes / 1024.0 / 1024.0).ToString("F1") + " MB" : "—";
            row.StartTime = info.StartTime;
            row.StartTimeText = info.StartTime.HasValue ? info.StartTime.Value.ToString("yyyy-MM-dd HH:mm:ss") : "—";
            row.CommandLineText = FormatAccessText(info.CommandLine, info.IsAccessDenied);
            row.IsChecked = this.selectedProcessIds.Contains(info.ProcessId);
            row.DisplayNameText = row.IndentText + (row.CanExpand ? (row.IsExpanded ? "▼ " : "▶ ") : "  ") + row.Name;
            builtRows.Add(row);
            if (keepProcessId.HasValue && info.ProcessId == keepProcessId.Value)
            {
                restoredRow = row;
            }
        }
        if (this.sortField.Length > 0)
        {
            // 用户点了表头：每轮刷新都按同一排序字段重建同级顺序
            TreeRowSorter.SortSameLevel<ProcessRow>(builtRows, ProcessPanelViewModel.SelectRowLevel, this.CompareRows);
        }
        foreach (ProcessRow row in builtRows)
        {
            this.Rows.Add(row);
        }
        this.selectedProcessIds.PruneToVisible(visibleIds);
        if (restoredRow != null && this.pendingSelectProcessId.HasValue
            && restoredRow.ProcessId == this.pendingSelectProcessId.Value)
        {
            UiLogger.Log("进程监控", "待选中进程已在采样完成后定位：进程编号=" + this.pendingSelectProcessId.Value
                + " 进程名称=" + restoredRow.Name);
            this.pendingSelectProcessId = null;
        }
        this.SelectedRow = restoredRow;
        this.RefreshSelectedCountText();
    }

    /// <summary>把当前未忽略的泄漏提示合并为底部提示文字；没有提示时清空。</summary>
    private void RefreshLeakText()
    {
        List<string> lines = new List<string>();
        foreach (ProcessLeakFinding finding in this.leakTracker.Findings)
        {
            if (ProcessLeakIgnorePolicy.IsIgnored(finding, this.ignoredLeakKeys))
            {
                continue;
            }
            lines.Add(finding.Description);
        }
        this.LeakText = string.Join("\n", lines);
    }

    /// <summary>忽略当前选中进程所属程序的后续泄漏提示。</summary>
    public void IgnoreSelectedLeak()
    {
        ProcessInfo? process = this.FindSelectedProcessInfo();
        if (process == null)
        {
            UiLogger.Log("进程监控", "忽略泄漏提示取消：没有选中进程");
            return;
        }
        string key = ProcessLeakIgnorePolicy.GetKey(process);
        if (!this.ignoredLeakKeys.Add(key))
        {
            UiLogger.Log("进程监控", "忽略泄漏提示：规则已存在 进程编号=" + process.ProcessId + " 规则=" + key);
            return;
        }
        this.SaveLeakIgnoreRules();
        this.RefreshLeakText();
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IgnoredLeakCount)));
        UiLogger.Log("进程监控", "已忽略程序的泄漏提示：进程编号=" + process.ProcessId + " 进程名称=" + process.Name + " 规则=" + key);
    }

    /// <summary>清空全部泄漏忽略规则并恢复提示。</summary>
    public void RestoreLeakIgnores()
    {
        int count = this.ignoredLeakKeys.Count;
        this.ignoredLeakKeys.Clear();
        this.SaveLeakIgnoreRules();
        this.RefreshLeakText();
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IgnoredLeakCount)));
        UiLogger.Log("进程监控", "已恢复全部泄漏提示：清除忽略规则数量=" + count);
    }

    /// <summary>保存忽略规则；读取时保留其他页面的备注和置顶记录。</summary>
    private void SaveLeakIgnoreRules()
    {
        if (this.leakIgnoreStore == null)
        {
            return;
        }
        try
        {
            ListAnnotation[] all = this.leakIgnoreStore.Load();
            List<ListAnnotation> saved = new List<ListAnnotation>();
            foreach (ListAnnotation annotation in all)
            {
                if (!annotation.Key.StartsWith("leak:", StringComparison.Ordinal))
                {
                    saved.Add(annotation);
                }
            }
            foreach (string key in this.ignoredLeakKeys)
            {
                saved.Add(new ListAnnotation { Key = "leak:" + key, Note = "忽略资源泄漏提示", IsPinned = false });
            }
            this.leakIgnoreStore.Save(saved);
        }
        catch (Exception exception)
        {
            UiLogger.LogError("进程监控", "保存泄漏忽略规则失败", exception);
        }
    }

    /// <summary>按主选中行从最近完整采样取得进程信息。</summary>
    private ProcessInfo? FindSelectedProcessInfo()
    {
        return this.selectedRow == null ? null : this.FindProcessInfoFromLastSample(this.selectedRow.ProcessId);
    }

    /// <summary>按编号从最近完整采样取得进程信息；采样只在后台替换引用，读取侧不修改集合。</summary>
    private ProcessInfo? FindProcessInfoFromLastSample(int processId)
    {
        ProcessSample? sample = this.lastSample;
        if (sample == null)
        {
            return null;
        }
        foreach (ProcessInfo process in sample.Processes)
        {
            if (process.ProcessId == processId)
            {
                return process;
            }
        }
        return null;
    }

    /// <summary>生成当前视图的扁平节点序列：树模式剔除折叠子树，应用模式按路径汇总并按需展开。</summary>
    private List<ProcessPresentationNode> BuildPresentationRows(
        IReadOnlyList<ProcessInfo> visibleProcesses,
        IReadOnlyDictionary<int, double> cpuUsageByProcessId)
    {
        this.parentProcessIdsWithChildren.Clear();
        Dictionary<int, ProcessInfo> byProcessId = new Dictionary<int, ProcessInfo>();
        foreach (ProcessInfo process in visibleProcesses)
        {
            byProcessId[process.ProcessId] = process;
            if (process.ParentProcessId > 0 && process.ParentProcessId != process.ProcessId)
            {
                this.parentProcessIdsWithChildren.Add(process.ParentProcessId);
            }
        }
        if (this.selectedRow != null)
        {
            this.ExpandAncestors(this.selectedRow.ProcessId, byProcessId);
        }
        if (!string.IsNullOrWhiteSpace(this.searchText))
        {
            foreach (ProcessInfo process in visibleProcesses)
            {
                if (ListTextPolicy.MatchesAll(this.searchText, process.Name, process.ProcessId.ToString(),
                    process.ExecutablePath, process.CommandLine, process.UserName, process.Description))
                {
                    this.ExpandAncestors(process.ProcessId, byProcessId);
                }
            }
        }

        List<ProcessPresentationNode> result = new List<ProcessPresentationNode>();
        if (this.viewMode == ProcessViewMode.Applications)
        {
            IReadOnlyList<ProcessAppGroup> groups = ProcessAppGrouping.Build(visibleProcesses, cpuUsageByProcessId);
            foreach (ProcessAppGroup group in groups)
            {
                bool expanded = this.expandedApplicationKeys.Contains(group.Key);
                ProcessPresentationNode groupNode = new ProcessPresentationNode();
                groupNode.IsGroup = true;
                groupNode.GroupKey = group.Key;
                groupNode.GroupName = group.Name;
                groupNode.GroupProcessCount = group.Processes.Count;
                groupNode.GroupMemoryBytes = group.MemoryBytes;
                groupNode.GroupCpuPercent = group.CpuPercent;
                groupNode.IsExpanded = expanded;
                result.Add(groupNode);
                if (!expanded)
                {
                    continue;
                }
                List<ProcessInfo> members = new List<ProcessInfo>(group.Processes);
                members.Sort(delegate(ProcessInfo left, ProcessInfo right) { return left.ProcessId.CompareTo(right.ProcessId); });
                foreach (ProcessInfo member in members)
                {
                    ProcessPresentationNode child = new ProcessPresentationNode();
                    child.TreeRow = new ProcessTreeRow { Process = member, Depth = 1 };
                    result.Add(child);
                }
            }
            return result;
        }

        IReadOnlyList<ProcessTreeRow> treeRows;
        if (this.viewMode == ProcessViewMode.Tree)
        {
            treeRows = ProcessTreeBuilder.Build(visibleProcesses);
        }
        else
        {
            List<ProcessInfo> ordered = new List<ProcessInfo>(visibleProcesses);
            ordered.Sort(delegate(ProcessInfo left, ProcessInfo right) { return left.ProcessId.CompareTo(right.ProcessId); });
            List<ProcessTreeRow> listRows = new List<ProcessTreeRow>();
            foreach (ProcessInfo process in ordered)
            {
                listRows.Add(new ProcessTreeRow { Process = process, Depth = 0 });
            }
            treeRows = listRows;
        }
        IReadOnlyList<ProcessTreeRow> visibleTreeRows = treeRows;
        if (this.viewMode == ProcessViewMode.Tree)
        {
            visibleTreeRows = ProcessTreeBuilder.FilterVisibleRows(treeRows, this.expandedTreeProcessIds);
        }
        foreach (ProcessTreeRow treeRow in visibleTreeRows)
        {
            ProcessPresentationNode node = new ProcessPresentationNode();
            node.TreeRow = treeRow;
            result.Add(node);
        }
        return result;
    }

    /// <summary>把指定进程在当前可见快照中的全部祖先标记为展开，防止搜索或选中项被折叠隐藏。</summary>
    private void ExpandAncestors(int processId, Dictionary<int, ProcessInfo> byProcessId)
    {
        HashSet<int> visited = new HashSet<int>();
        ProcessInfo? current;
        if (!byProcessId.TryGetValue(processId, out current))
        {
            return;
        }
        int parentId = current.ParentProcessId;
        while (parentId > 0 && visited.Add(parentId))
        {
            if (!byProcessId.TryGetValue(parentId, out current))
            {
                break;
            }
            this.expandedTreeProcessIds.Add(parentId);
            parentId = current.ParentProcessId;
        }
    }

    /// <summary>展开或折叠树节点、应用组；普通进程行不做任何事。</summary>
    /// <param name="rowIndex">当前可见行下标。</param>
    public void ToggleRowExpansion(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= this.Rows.Count)
        {
            UiLogger.Log("进程监控", "展开或折叠失败：行下标超出范围 行下标=" + rowIndex);
            return;
        }
        ProcessRow row = this.Rows[rowIndex];
        if (row.IsGroup)
        {
            if (!this.expandedApplicationKeys.Remove(row.GroupKey))
            {
                this.expandedApplicationKeys.Add(row.GroupKey);
            }
            UiLogger.Log("进程监控", "切换应用组展开状态：应用=" + row.Name + " 是否展开=" + this.expandedApplicationKeys.Contains(row.GroupKey));
        }
        else if (row.CanExpand)
        {
            if (!this.expandedTreeProcessIds.Remove(row.ProcessId))
            {
                this.expandedTreeProcessIds.Add(row.ProcessId);
            }
            UiLogger.Log("进程监控", "切换进程树展开状态：进程编号=" + row.ProcessId + " 进程名称=" + row.Name
                + " 是否展开=" + this.expandedTreeProcessIds.Contains(row.ProcessId));
        }
        else
        {
            UiLogger.Log("进程监控", "展开或折叠跳过：目标行没有子项 进程编号=" + row.ProcessId + " 分组=" + row.IsGroup);
            return;
        }
        this.RebuildRowsFromLastSample();
    }

    /// <summary>把多选集合同步到当前行的勾选框。</summary>
    private void SyncCheckedRows()
    {
        foreach (ProcessRow row in this.Rows)
        {
            row.IsChecked = !row.IsGroup && this.selectedProcessIds.Contains(row.ProcessId);
        }
    }

    /// <summary>在文件管理器中定位选中进程的可执行文件。</summary>
    /// <param name="processId">进程编号；为 0 时使用主选中行。</param>
    public void OpenFileLocation(int processId)
    {
        ProcessInfo? process = this.ResolveDiagnosticTarget(processId);
        if (process == null)
        {
            return;
        }
        ProcessOperationResult result = this.diagnosticService.OpenFileLocation(process.ProcessId, process.ExecutablePath);
        this.SummaryText = result.Message;
        UiLogger.Log("进程监控", "打开文件位置结果：进程编号=" + process.ProcessId + " 路径=" + process.ExecutablePath
            + " 是否成功=" + result.Success + " 原因=" + result.Message);
    }

    /// <summary>把选中进程的已加载模块追加到详情文本；读取在后台执行。</summary>
    public void LoadSelectedModules()
    {
        ProcessInfo? process = this.ResolveDiagnosticTarget(0);
        if (process == null)
        {
            return;
        }
        int processId = process.ProcessId;
        this.SummaryText = "正在读取进程模块：进程编号=" + processId;
        Task.Run(new Action(delegate
        {
            IReadOnlyList<string> modules;
            string message;
            bool success = this.detailService.TryGetModules(processId, out modules, out message);
            Dispatcher.UIThread.Post(new Action(delegate
            {
                if (this.selectedRow == null || this.selectedRow.ProcessId != processId)
                {
                    UiLogger.Log("进程监控", "模块读取结果已过期：进程编号=" + processId + " 当前选中已变化");
                    return;
                }
                StringBuilder builder = new StringBuilder(this.DetailText);
                builder.AppendLine();
                builder.AppendLine("已加载模块：" + message);
                int limit = modules.Count > 200 ? 200 : modules.Count;
                for (int index = 0; index < limit; index++)
                {
                    builder.AppendLine(modules[index]);
                }
                if (modules.Count > limit)
                {
                    builder.AppendLine("其余模块数量=" + (modules.Count - limit) + "，可通过复制详情获取基础信息");
                }
                this.DetailText = builder.ToString().TrimEnd();
                this.SummaryText = message;
                UiLogger.Log("进程监控", "读取进程模块完成：进程编号=" + processId + " 是否成功=" + success
                    + " 模块数=" + modules.Count + " 说明=" + message);
            }));
        }));
    }

    /// <summary>创建选中进程的内存转储；耗时写入在后台执行。</summary>
    /// <param name="processId">进程编号；为 0 时使用主选中行。</param>
    public void CreateDump(int processId)
    {
        ProcessInfo? process = this.ResolveDiagnosticTarget(processId);
        if (process == null)
        {
            return;
        }
        int targetProcessId = process.ProcessId;
        string path = process.ExecutablePath;
        DateTime? expectedStartTime = process.StartTime;
        this.SummaryText = "正在核对进程并创建内存转储：进程编号=" + targetProcessId + "，大进程可能需要数分钟";
        UiLogger.Log("进程监控", "开始创建内存转储：进程编号=" + targetProcessId + " 映像路径=" + path);
        Task.Run(new Action(delegate
        {
            ProcessInfo? current = this.processProvider.FindProcess(targetProcessId);
            string? identityError = ProcessInstanceGuard.Verify(current, targetProcessId, expectedStartTime, expectedStartTime.HasValue);
            ProcessOperationResult result;
            if (identityError != null)
            {
                result = ProcessOperationResult.Fail(identityError);
                UiLogger.Log("进程监控", "创建内存转储前实例核对失败：进程编号=" + targetProcessId + " 原因=" + identityError);
            }
            else
            {
                result = this.diagnosticService.CreateDump(targetProcessId, path, string.Empty);
            }
            Dispatcher.UIThread.Post(new Action(delegate
            {
                this.SummaryText = result.Message;
                UiLogger.Log("进程监控", "内存转储结果：进程编号=" + targetProcessId + " 是否成功=" + result.Success
                    + " 错误码=" + result.ErrorCode + " 权限不足=" + result.IsAccessDenied + " 原因=" + result.Message);
            }));
        }));
    }

    /// <summary>启动系统注册调试器并附加到选中进程。</summary>
    /// <param name="processId">进程编号；为 0 时使用主选中行。</param>
    public void AttachDebugger(int processId)
    {
        ProcessInfo? process = this.ResolveDiagnosticTarget(processId);
        if (process == null)
        {
            return;
        }
        ProcessOperationResult result = this.diagnosticService.AttachDebugger(process.ProcessId, process.ExecutablePath);
        this.SummaryText = result.Message;
        UiLogger.Log("进程监控", "附加调试器结果：进程编号=" + process.ProcessId + " 是否成功=" + result.Success
            + " 错误码=" + result.ErrorCode + " 原因=" + result.Message);
    }

    /// <summary>对选中进程的主窗口执行前置、还原、最小化、最大化或关闭。</summary>
    /// <param name="actionText">bringfront / restore / minimize / maximize / close。</param>
    public void ControlSelectedWindow(string actionText)
    {
        ProcessInfo? process = this.FindSelectedProcessInfo();
        if (process == null)
        {
            this.SummaryText = "窗口操作取消：请先选中一个仍在运行的进程";
            UiLogger.Log("进程监控", "窗口操作取消：没有选中进程 动作=" + actionText);
            return;
        }
        ProcessWindowAction action;
        if (actionText == "restore") { action = ProcessWindowAction.Restore; }
        else if (actionText == "minimize") { action = ProcessWindowAction.Minimize; }
        else if (actionText == "maximize") { action = ProcessWindowAction.Maximize; }
        else if (actionText == "close") { action = ProcessWindowAction.Close; }
        else { action = ProcessWindowAction.BringToFront; }
        ProcessOperationResult result = this.windowService.Control(process.ProcessId, 0, action, process.StartTime);
        this.SummaryText = result.Message;
        UiLogger.Log("进程监控", "窗口操作结果：进程编号=" + process.ProcessId + " 动作=" + actionText
            + " 是否成功=" + result.Success + " 错误码=" + result.ErrorCode + " 原因=" + result.Message);
    }

    /// <summary>窗口拾取完成后定位进程；句柄只用于日志，不跨进程复用。</summary>
    /// <param name="processId">目标进程编号。</param>
    /// <param name="windowTitle">目标窗口标题。</param>
    public void OnWindowPicked(int processId, string windowTitle)
    {
        UiLogger.Log("进程监控", "窗口拾取完成：进程编号=" + processId + " 窗口标题=" + windowTitle);
        this.SelectProcessById(processId);
        this.SummaryText = "已拾取窗口并定位进程：" + processId;
    }

    /// <summary>解析诊断动作目标；没有选中或进程已消失时记录完整原因。</summary>
    private ProcessInfo? ResolveDiagnosticTarget(int processId)
    {
        if (processId <= 0 && this.selectedRow != null)
        {
            processId = this.selectedRow.ProcessId;
        }
        ProcessInfo? process = this.FindProcessInfoFromLastSample(processId);
        if (process == null)
        {
            this.SummaryText = "操作取消：进程未选中、已退出或尚未完成采样 进程编号=" + processId;
            UiLogger.Log("进程监控", "诊断操作取消：目标进程不存在 进程编号=" + processId);
        }
        return process;
    }

    /// <summary>设置桌面复制服务；网页端由浏览器直接复制，不经过系统剪贴板。</summary>
    /// <param name="clipboardService">系统剪贴板服务。</param>
    public void SetClipboardService(ISystemClipboardService clipboardService)
    {
        this.clipboardService = clipboardService;
    }

    /// <summary>生成当前选中进程的复制文本；没有勾选时使用主详情行。</summary>
    /// <param name="fieldName">Name / ImageName / ProcessId / ExecutablePath / CommandLine / Details / CurrentColumn。</param>
    /// <param name="currentColumn">当前列标识；CurrentColumn 时使用。</param>
    /// <returns>可直接写入剪贴板的文本。</returns>
    public string BuildCopyText(string fieldName, string currentColumn)
    {
        List<ProcessInfo> targets = this.GetSelectedProcessInfos();
        if (targets.Count == 0)
        {
            UiLogger.Log("进程监控", "复制进程信息取消：没有选中或勾选进程 字段=" + fieldName);
            return string.Empty;
        }
        ProcessCopyField field;
        if (fieldName == "ImageName") { field = ProcessCopyField.ImageName; }
        else if (fieldName == "ProcessId") { field = ProcessCopyField.ProcessId; }
        else if (fieldName == "ExecutablePath") { field = ProcessCopyField.ExecutablePath; }
        else if (fieldName == "CommandLine") { field = ProcessCopyField.CommandLine; }
        else if (fieldName == "Details") { field = ProcessCopyField.Details; }
        else { field = ProcessCopyField.Name; }
        if (fieldName == "CurrentColumn")
        {
            return this.BuildCurrentColumnCopyText(targets, currentColumn);
        }
        string text = ProcessCopyPolicy.Build(targets, field);
        UiLogger.Log("进程监控", "生成复制文本：字段=" + fieldName + " 进程数=" + targets.Count + " 文本长度=" + text.Length);
        return text;
    }

    /// <summary>复制到桌面操作系统剪贴板；网页端只调用 BuildCopyText 后写浏览器剪贴板。</summary>
    /// <param name="fieldName">复制字段。</param>
    /// <param name="currentColumn">当前列标识。</param>
    public async Task CopySelectedAsync(string fieldName, string currentColumn)
    {
        string text = this.BuildCopyText(fieldName, currentColumn);
        if (text.Length == 0 || this.clipboardService == null)
        {
            UiLogger.Log("进程监控", "桌面复制未执行：文本为空或剪贴板服务未注入 字段=" + fieldName);
            return;
        }
        bool copied = await this.clipboardService.WriteTextAsync(text);
        this.SummaryText = copied ? "已复制 " + text.Split('\n').Length + " 行进程信息" : "复制失败：系统剪贴板被占用或不可用";
        UiLogger.Log("进程监控", "桌面复制结果：字段=" + fieldName + " 是否成功=" + copied + " 文本长度=" + text.Length);
    }

    /// <summary>按勾选集合取得完整进程信息；未勾选时退回主选中行。</summary>
    private List<ProcessInfo> GetSelectedProcessInfos()
    {
        List<ProcessInfo> targets = new List<ProcessInfo>();
        if (this.lastSample == null)
        {
            return targets;
        }
        HashSet<int> selected = new HashSet<int>(this.selectedProcessIds.GetSelected());
        if (selected.Count == 0 && this.selectedRow != null)
        {
            selected.Add(this.selectedRow.ProcessId);
        }
        foreach (ProcessInfo process in this.lastSample.Processes)
        {
            if (selected.Contains(process.ProcessId))
            {
                targets.Add(process);
            }
        }
        return targets;
    }

    /// <summary>生成当前显示列的复制文本，缺失值使用界面占位符而不是 0。</summary>
    private string BuildCurrentColumnCopyText(List<ProcessInfo> targets, string currentColumn)
    {
        List<string> lines = new List<string>();
        foreach (ProcessInfo process in targets)
        {
            string value;
            if (currentColumn == "Cpu") { value = "—"; }
            else if (currentColumn == "Name") { value = process.Name; }
            else if (currentColumn == "User") { value = FormatAccessText(process.UserName, process.IsAccessDenied); }
            else if (currentColumn == "Pid") { value = process.ProcessId.ToString(); }
            else if (currentColumn == "Threads") { value = process.ThreadCount > 0 ? process.ThreadCount.ToString() : "—"; }
            else if (currentColumn == "Handles") { value = process.HandleCount > 0 ? process.HandleCount.ToString() : "—"; }
            else if (currentColumn == "Priority") { value = process.PriorityLevel.HasValue ? PriorityLevelName(process.PriorityLevel.Value) : "—"; }
            else if (currentColumn == "Memory") { value = (process.MemoryBytes / 1024.0 / 1024.0).ToString("F1") + " MB"; }
            else if (currentColumn == "Io") { long bytes = CalculateIoBytes(process); value = bytes >= 0 ? (bytes / 1024.0 / 1024.0).ToString("F1") + " MB" : "—"; }
            else if (currentColumn == "Started") { value = process.StartTime.HasValue ? process.StartTime.Value.ToString("yyyy-MM-dd HH:mm:ss") : "—"; }
            else if (currentColumn == "CommandLine") { value = FormatAccessText(process.CommandLine, process.IsAccessDenied); }
            else if (currentColumn == "Window") { value = process.WindowTitle; }
            else { value = process.Name; }
            lines.Add(value.Replace("\r", " ").Replace("\n", " "));
        }
        return string.Join("\n", lines);
    }

    /// <summary>把本轮的系统与选中进程占用追加进走势图缓冲，并通知图表重绘。</summary>
    private void AppendTrend(
        ProcessSample sample,
        IReadOnlyDictionary<int, double> cpuUsageByProcessId,
        double memoryUsedPercent)
    {
        ProcessPanelViewModel.AddTrendPoint(this.systemCpuTrend, sample.Snapshot.CpuUsagePercent);
        ProcessPanelViewModel.AddTrendPoint(this.systemMemoryTrend, memoryUsedPercent);
        ProcessRow? row = this.selectedRow;
        if (row != null)
        {
            double selectedPercent;
            if (!cpuUsageByProcessId.TryGetValue(row.ProcessId, out selectedPercent))
            {
                // 选中进程本轮还没有占用结果（刚出现的新进程），按 0 记点，下一轮给出真实值
                selectedPercent = 0;
            }
            ProcessPanelViewModel.AddTrendPoint(this.selectedCpuTrend, selectedPercent);
        }
        this.RaiseTrendChanged();
    }

    /// <summary>向走势图缓冲追加一个点，并按容量顶出最旧的点。</summary>
    private static void AddTrendPoint(List<double> buffer, double value)
    {
        buffer.Add(value);
        while (buffer.Count > TrendCapacity)
        {
            buffer.RemoveAt(0);
        }
    }

    /// <summary>走势图数据变化：更新时间戳属性，图表控件收到属性变化后重绘。</summary>
    private void RaiseTrendChanged()
    {
        this.trendUpdatedAt = DateTime.Now;
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrendUpdatedAt)));
    }

    /// <summary>按当前选中行读取进程详情（选中变化、调节完成、行刷新后都会调用）。</summary>
    private void LoadDetail()
    {
        this.detailRequestVersion++;
        ProcessRow? row = this.selectedRow;
        if (row == null)
        {
            this.DetailText = "未选中进程";
            this.AffinityInput = string.Empty;
            this.SelectedPriorityIndex = 2;
            return;
        }
        if (!this.detailService.IsSupported)
        {
            this.DetailText = "当前平台不支持进程详情查询与调节";
            this.AffinityInput = string.Empty;
            UiLogger.Log("进程监控", "读取进程详情：当前平台不支持 进程编号=" + row.ProcessId);
            return;
        }
        int processId = row.ProcessId;
        string processName = row.Name;
        int requestVersion = this.detailRequestVersion;
        this.DetailText = "正在读取进程详情：进程编号 " + processId + "（" + processName + "）……";
        UiLogger.Log("进程监控", "读取进程详情：进程编号=" + processId + " 进程名称=" + processName);
        Task.Run(new Action(delegate { this.LoadDetailInBackground(requestVersion, processId, processName); }));
    }

    /// <summary>后台线程读取进程详情，完成后回到界面线程回填（过期结果直接丢弃）。</summary>
    private void LoadDetailInBackground(int requestVersion, int processId, string processName)
    {
        ProcessInfo? shared = this.FindProcessInfoFromLastSample(processId);
        if (shared != null)
        {
            ProcessDetail sharedDetail = CreateDetailFromShared(shared);
            string sharedText = FormatDetail(sharedDetail, processId, processName);
            Dispatcher.UIThread.Post(new Action(delegate { this.OnDetailLoaded(requestVersion, sharedDetail, sharedText); }));
        }
        ProcessDetail? detail = null;
        try
        {
            detail = this.detailService.GetDetail(processId);
        }
        catch (Exception)
        {
            detail = null;
        }
        if (detail == null)
        {
            if (shared != null)
            {
                return;
            }
            string failureText = FormatDetail(null, processId, processName);
            Dispatcher.UIThread.Post(new Action(delegate { this.OnDetailLoaded(requestVersion, null, failureText); }));
            return;
        }
        if (shared != null)
        {
            if (!detail.ParentProcessId.HasValue && shared.ParentProcessId > 0)
            {
                detail.ParentProcessId = shared.ParentProcessId;
            }
            if (!detail.ThreadCount.HasValue && shared.ThreadCount > 0)
            {
                detail.ThreadCount = shared.ThreadCount;
            }
            if (!detail.HandleCount.HasValue && shared.HandleCount > 0)
            {
                detail.HandleCount = shared.HandleCount;
            }
            if (!detail.GdiObjectCount.HasValue)
            {
                detail.GdiObjectCount = shared.GdiObjectCount;
            }
            if (!detail.UserObjectCount.HasValue)
            {
                detail.UserObjectCount = shared.UserObjectCount;
            }
            if (!detail.SessionId.HasValue)
            {
                detail.SessionId = shared.SessionId;
            }
            if (string.IsNullOrEmpty(detail.Description))
            {
                detail.Description = shared.Description;
            }
            if (string.IsNullOrEmpty(detail.CompanyName))
            {
                detail.CompanyName = shared.CompanyName;
            }
            if (string.IsNullOrEmpty(detail.FileVersion))
            {
                detail.FileVersion = shared.FileVersion;
            }
            if (string.IsNullOrEmpty(detail.IntegrityLevel))
            {
                detail.IntegrityLevel = shared.IntegrityLevel;
            }
        }
        string detailText = ProcessPanelViewModel.FormatDetail(detail, processId, processName);
        Dispatcher.UIThread.Post(new Action(delegate { this.OnDetailLoaded(requestVersion, detail, detailText); }));
    }

    /// <summary>用最近共享采样立即构造详情，避免慢查询期间只显示“正在读取”。</summary>
    private static ProcessDetail CreateDetailFromShared(ProcessInfo shared)
    {
        return new ProcessDetail
        {
            ProcessId = shared.ProcessId,
            ExecutablePath = shared.ExecutablePath,
            CommandLine = shared.CommandLine,
            StartTimeText = shared.StartTime.HasValue ? shared.StartTime.Value.ToString("yyyy-MM-dd HH:mm:ss") : string.Empty,
            UserName = shared.UserName,
            PriorityLevel = shared.PriorityLevel,
            ParentProcessId = shared.ParentProcessId > 0 ? shared.ParentProcessId : null,
            ThreadCount = shared.ThreadCount > 0 ? shared.ThreadCount : null,
            HandleCount = shared.HandleCount > 0 ? shared.HandleCount : null,
            GdiObjectCount = shared.GdiObjectCount,
            UserObjectCount = shared.UserObjectCount,
            SessionId = shared.SessionId,
            Description = shared.Description,
            CompanyName = shared.CompanyName,
            FileVersion = shared.FileVersion,
            IntegrityLevel = shared.IntegrityLevel
        };
    }

    /// <summary>详情回填到界面线程：只接受最新一次请求的结果，并同步优先级下拉框与亲和性输入框。</summary>
    private void OnDetailLoaded(int requestVersion, ProcessDetail? detail, string detailText)
    {
        if (requestVersion != this.detailRequestVersion)
        {
            // 已有更新的详情请求（选中行又变了），本次结果作废
            return;
        }
        this.DetailText = detailText;
        if (detail == null)
        {
            return;
        }
        if (detail.PriorityLevel.HasValue)
        {
            this.SelectedPriorityIndex = (int)detail.PriorityLevel.Value;
        }
        if (detail.AffinityMask == AffinityMaskUtility.UnsupportedMask)
        {
            this.AffinityInput = string.Empty;
        }
        else
        {
            this.AffinityInput = ProcessPanelViewModel.FormatAffinityInput(detail.AffinityMask, Environment.ProcessorCount);
        }
    }

    /// <summary>格式化进程详情文字：路径、命令行、启动时间、所有者、优先级与亲和性，读不到的项写"未知 / 不支持"。</summary>
    private static string FormatDetail(ProcessDetail? detail, int processId, string processName)
    {
        if (detail == null)
        {
            return "读取进程详情失败：进程不存在或没有权限（进程编号 " + processId + "，名称 " + processName + "）";
        }
        string executablePath = string.IsNullOrEmpty(detail.ExecutablePath) ? "未知" : detail.ExecutablePath;
        string commandLine = string.IsNullOrEmpty(detail.CommandLine) ? "未知" : detail.CommandLine;
        string startTime = string.IsNullOrEmpty(detail.StartTimeText) ? "未知" : detail.StartTimeText;
        string userName = string.IsNullOrEmpty(detail.UserName) ? "未知" : detail.UserName;
        string priorityName = detail.PriorityLevel.HasValue
            ? ProcessPanelViewModel.PriorityLevelName(detail.PriorityLevel.Value)
            : "未知";
        string affinityText = AffinityMaskUtility.ToText(detail.AffinityMask, Environment.ProcessorCount);
        string parentProcessId = detail.ParentProcessId.HasValue ? detail.ParentProcessId.Value.ToString() : "未知";
        string threads = detail.ThreadCount.HasValue ? detail.ThreadCount.Value.ToString() : "未知";
        string handles = detail.HandleCount.HasValue ? detail.HandleCount.Value.ToString() : "未知";
        string gdi = detail.GdiObjectCount.HasValue ? detail.GdiObjectCount.Value.ToString() : "未知";
        string userObjects = detail.UserObjectCount.HasValue ? detail.UserObjectCount.Value.ToString() : "未知";
        string session = detail.SessionId.HasValue ? detail.SessionId.Value.ToString() : "未知";
        string version = string.IsNullOrEmpty(detail.FileVersion) ? "未知" : detail.FileVersion;
        string description = string.IsNullOrEmpty(detail.Description) ? processName : detail.Description;
        string company = string.IsNullOrEmpty(detail.CompanyName) ? "未知" : detail.CompanyName;
        string integrity = string.IsNullOrEmpty(detail.IntegrityLevel) ? "未知" : detail.IntegrityLevel;
        string architecture = string.IsNullOrEmpty(detail.Architecture) ? "未知" : detail.Architecture;
        return "应用说明：" + description
            + "\n发布者 / 版本：" + company + " / " + version
            + "\n可执行文件：" + executablePath
            + "\n启动命令行：" + commandLine
            + "\n启动时间：" + startTime
            + "\n进程所有者：" + userName + "；会话=" + session + "；完整性=" + integrity
            + "\n父进程编号：" + parentProcessId + "；架构=" + architecture
            + "\n线程 / 句柄：" + threads + " / " + handles + "；GDI / USER 对象：" + gdi + " / " + userObjects
            + "\n优先级：" + priorityName
            + "\nCPU 亲和性：" + affinityText;
    }

    /// <summary>把亲和性位掩码转成输入框可用的核心编号列表文本（形如 0,1,2）；掩码无效时为空字符串。</summary>
    private static string FormatAffinityInput(long affinityMask, int processorCount)
    {
        if (affinityMask == AffinityMaskUtility.UnsupportedMask || affinityMask == 0 || processorCount <= 0)
        {
            return string.Empty;
        }
        string result = string.Empty;
        int limit = processorCount > 64 ? 64 : processorCount;
        for (int processorIndex = 0; processorIndex < limit; processorIndex++)
        {
            if ((affinityMask & (1L << processorIndex)) == 0)
            {
                continue;
            }
            if (result.Length > 0)
            {
                result = result + ",";
            }
            result = result + processorIndex;
        }
        return result;
    }

    /// <summary>把字节数格式化成 GB 显示文字（保留 1 位小数），顶部资源摘要使用。</summary>
    private static string FormatMemory(long bytes)
    {
        return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("F1") + " GB";
    }

    /// <summary>取读取到的文本值；为空时按权限状态返回"无权限"或占位横杠。</summary>
    private static string FormatAccessText(string value, bool isAccessDenied)
    {
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }
        return isAccessDenied ? "无权限" : "—";
    }

    /// <summary>累计读写物理 I/O 字节数；读写两项都取不到时返回 -1 表示无法统计。</summary>
    private static long CalculateIoBytes(ProcessInfo info)
    {
        bool hasRead = info.ReadIoBytes >= 0;
        bool hasWrite = info.WriteIoBytes >= 0;
        if (!hasRead && !hasWrite)
        {
            return -1;
        }
        long readBytes = hasRead ? info.ReadIoBytes : 0;
        long writeBytes = hasWrite ? info.WriteIoBytes : 0;
        return readBytes + writeBytes;
    }

    /// <summary>优先级档位的显示名称（与优先级下拉框的选项文字一致）。</summary>
    public static string PriorityLevelName(ProcessPriorityLevel level)
    {
        if (level == ProcessPriorityLevel.Idle)
        {
            return "低";
        }
        if (level == ProcessPriorityLevel.BelowNormal)
        {
            return "低于标准";
        }
        if (level == ProcessPriorityLevel.Normal)
        {
            return "标准";
        }
        if (level == ProcessPriorityLevel.AboveNormal)
        {
            return "高于标准";
        }
        if (level == ProcessPriorityLevel.High)
        {
            return "高";
        }
        if (level == ProcessPriorityLevel.Realtime)
        {
            return "实时";
        }
        return "未知";
    }

    /// <summary>描述当前选中的进程（供界面操作日志使用）："进程编号 X（名称 Y）" 或 "未选中进程"。</summary>
    public static string DescribeSelected(ProcessPanelViewModel viewModel)
    {
        ProcessRow? row = viewModel.selectedRow;
        if (row == null)
        {
            return "未选中进程";
        }
        return "进程编号 " + row.ProcessId + "（" + row.Name + "）";
    }
}

/// <summary>行投影节点：应用组标题或一个真实进程树节点。</summary>
internal sealed class ProcessPresentationNode
{
    /// <summary>是否为应用组标题。</summary>
    public bool IsGroup { get; set; }

    /// <summary>进程树节点；应用组标题为空。</summary>
    public ProcessTreeRow? TreeRow { get; set; }

    /// <summary>应用组稳定键。</summary>
    public string GroupKey { get; set; } = string.Empty;

    /// <summary>应用组名称。</summary>
    public string GroupName { get; set; } = string.Empty;

    /// <summary>组内进程数。</summary>
    public int GroupProcessCount { get; set; }

    /// <summary>组内内存合计。</summary>
    public long GroupMemoryBytes { get; set; }

    /// <summary>组内处理器占用合计。</summary>
    public double? GroupCpuPercent { get; set; }

    /// <summary>组是否展开。</summary>
    public bool IsExpanded { get; set; }
}

/// <summary>进程列表中的一行显示数据（树形缩进 + 每进程处理器占用 + 内存 + 窗口标题）。</summary>
public class ProcessRow
{
    /// <summary>是否为应用组标题；组标题不对应真实进程，不能结束或选为详情进程。</summary>
    public bool IsGroup { get; set; }

    /// <summary>应用组稳定键；普通进程为空。</summary>
    public string GroupKey { get; set; } = string.Empty;

    /// <summary>是否有子项并允许展开或折叠。</summary>
    public bool CanExpand { get; set; }

    /// <summary>当前是否展开。</summary>
    public bool IsExpanded { get; set; }

    /// <summary>包含展开箭头的完整显示文本；未设置时回退为缩进加名称。</summary>
    public string DisplayNameText { get; set; } = string.Empty;

    /// <summary>应用组的附加汇总；普通进程为空。</summary>
    public string GroupSummaryText
    {
        get
        {
            if (!this.IsGroup)
            {
                return string.Empty;
            }
            return "合计内存 " + this.MemoryText + "，处理器 " + this.CpuText;
        }
    }

    /// <summary>进程编号。</summary>
    public int ProcessId { get; set; }

    /// <summary>树形层级：0 为顶层，每层加 1（树形同级排序器使用）。</summary>
    public int Level { get; set; }

    /// <summary>树形缩进前缀（每层一个全角空格，顶层为空）。</summary>
    public string IndentText { get; set; } = string.Empty;

    /// <summary>显示名称：树形缩进 + 进程名称（行每次刷新整体重建，无需变更通知）。</summary>
    public string DisplayName
    {
        get { return this.DisplayNameText.Length > 0 ? this.DisplayNameText : this.IndentText + this.Name; }
    }

    /// <summary>进程名称。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>文件描述或应用显示名。</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>可执行文件完整路径，未知为空字符串。</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>是否被勾选用于批量操作（与单击选中的主详情行相互独立）。</summary>
    public bool IsChecked { get; set; }

    /// <summary>本进程处理器占用的显示文字（首轮采样前为占位横杠）。</summary>
    public string CpuText { get; set; } = "—";

    /// <summary>本进程处理器占用百分比（首轮采样前为 -1，排序使用）。</summary>
    public double CpuPercent { get; set; } = -1;

    /// <summary>内存占用字节数（排序使用）。</summary>
    public long MemoryBytes { get; set; }

    /// <summary>内存占用的显示文字。</summary>
    public string MemoryText { get; set; } = string.Empty;

    /// <summary>主窗口标题。</summary>
    public string WindowTitle { get; set; } = string.Empty;

    /// <summary>进程所属用户；读取失败时按权限状态为空、"无权限"或占位横杠。</summary>
    public string UserNameText { get; set; } = string.Empty;

    /// <summary>线程数的显示文字（读取不到时为占位横杠）。</summary>
    public string ThreadText { get; set; } = "—";

    /// <summary>句柄数的显示文字（读取不到时为占位横杠）。</summary>
    public string HandleText { get; set; } = "—";

    /// <summary>优先级档位的显示文字（读取不到时为占位横杠）。</summary>
    public string PriorityText { get; set; } = "—";

    /// <summary>累计读写物理 I/O 字节数的显示文字（无法统计时为占位横杠）。</summary>
    public string IoText { get; set; } = "—";

    /// <summary>原始启动时间，供结束/调节前核对进程实例；未知为 null。</summary>
    public DateTime? StartTime { get; set; }

    /// <summary>启动时间的显示文字（读取不到时为占位横杠）。</summary>
    public string StartTimeText { get; set; } = "—";

    /// <summary>启动命令行；读取失败时按权限状态为空、"无权限"或占位横杠。</summary>
    public string CommandLineText { get; set; } = "—";
}
