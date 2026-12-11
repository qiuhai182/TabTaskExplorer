using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>
/// 磁盘视图面板：展示指定根目录下条目的磁盘占用统计。
/// 构造时不扫描，只有进入台前后才请求扫描并启动周期探测（约每 5 秒比较一次目录修改时间）；
/// 离开台前立即停止全部扫描与探测。文件夹只支持原地展开或收起，不再进入下一级。
/// </summary>
public class DiskViewPanelViewModel : INotifyPropertyChanged, IColumnWidthViewModel, ITabView
{
    /// <summary>标签类型标识：磁盘视图。</summary>
    public string Kind
    {
        get { return TabKinds.Disk; }
    }

    /// <summary>把磁盘视图状态写入网页端快照（桌面与网页共用）。</summary>
    public void FillSnapshot(DebugTabState tabState)
    {
        TabSnapshotFiller.FillDisk(this, tabState);
    }

    private readonly IDiskUsageProvider diskUsageProvider;
    private readonly DiskScanService scanService;
    private readonly IFileSystemProvider fileSystemProvider;
    private readonly string ownerId;
    private readonly Timer probeTimer;
    private readonly HashSet<string> pendingProbePaths = new HashSet<string>();
    private readonly HashSet<string> pendingChildLoadPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> restoreExpandedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private string summaryText = "正在加载磁盘视图……";
    private string rootPathInput = string.Empty;
    private string subscribedRoot = string.Empty;
    private string sortField = string.Empty;

    /// <summary>表头列宽：仅本次运行内有效，重启后恢复界面文件里的默认列宽。</summary>
    private string columnWidths = string.Empty;

    private bool sortAscending = true;
    private bool isForeground;
    private bool closed;
    private bool heartbeatMode;
    private bool isTreemapMode;
    private bool treemapHasItems;
    private bool treemapRefreshing;
    private bool treemapLastScanFailed;
    private bool treemapHasCompletedRoot;
    private bool suppressTreemapPreferenceEvent;
    private readonly List<DiskRow> treemapNavigationPath = new List<DiskRow>();
    private readonly Dictionary<string, List<DiskRow>> treemapChildCache = new Dictionary<string, List<DiskRow>>(StringComparer.OrdinalIgnoreCase);
    private string treemapFailureText = string.Empty;
    private string treemapDirectoryError = string.Empty;
    private string treemapStatusText = "正在等待扫描数据……";
    private string treemapDisplayPath = "此电脑";
    private double treemapTotalSize;
    private IReadOnlyList<TreemapItem> treemapItems = Array.Empty<TreemapItem>();
    private long lastVisibleTimestamp;
    private CancellationTokenSource expandCancellationSource = new CancellationTokenSource();
    private string lastTogglePath = string.Empty;
    private long lastToggleTimestamp;

    /// <summary>构造函数：注入磁盘用量统计服务、共享扫描服务与文件系统服务；构造时不做任何扫描。</summary>
    /// <param name="diskUsageProvider">平台磁盘用量提供者。</param>
    /// <param name="scanService">共享磁盘扫描服务（单例）。</param>
    /// <param name="fileSystemProvider">文件系统服务（删除走回收站）。</param>
    public DiskViewPanelViewModel(IDiskUsageProvider diskUsageProvider, DiskScanService scanService,
        IFileSystemProvider fileSystemProvider)
    {
        this.diskUsageProvider = diskUsageProvider;
        this.scanService = scanService;
        this.fileSystemProvider = fileSystemProvider;
        this.ownerId = "磁盘视图-" + Guid.NewGuid().ToString("N");
        this.lastVisibleTimestamp = Stopwatch.GetTimestamp();
        this.scanService.ProgressChanged += this.OnScanProgress;
        this.scanService.ScanCompleted += this.OnScanCompleted;
        this.probeTimer = new Timer(new TimerCallback(this.ProbeTick), null, Timeout.Infinite, Timeout.Infinite);
        UiLogger.Log("磁盘视图", "创建磁盘视图标签：进入台前后才会开始扫描 请求方=" + this.ownerId);
    }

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
            UiLogger.Log("磁盘视图", "表头列宽拖动结束：本次没有产生列宽变化，仍为默认列宽");
            return;
        }
        string[] parts = this.columnWidths.Split(',');
        UiLogger.Log("磁盘视图", "表头列宽拖动完成：列数=" + parts.Length
            + " 调整后列宽=" + this.columnWidths + "像素 列宽仅本次运行有效，重启后恢复默认列宽");
    }

    /// <summary>标签条显示的标题。</summary>
    public string Title { get; set; } = "磁盘视图";

    /// <summary>扫描结果行集合（扁平可见列表：子行紧跟在父行之后）。</summary>
    public ObservableCollection<DiskRow> Rows { get; } = new ObservableCollection<DiskRow>();

    /// <summary>当前排序字段：空为扫描服务默认顺序，Name / Type / Size / Free / Usage / FileSystem。</summary>
    public string SortField
    {
        get { return this.sortField; }
    }

    /// <summary>排序方向是否为升序（降序时表头显示向下箭头）。</summary>
    public bool SortAscending
    {
        get { return this.sortAscending; }
    }

    /// <summary>表头列宽（逗号分隔的像素值）：同时通知表头与行模板两处网格刷新。</summary>
    public string ColumnWidths
    {
        get { return this.columnWidths; }
        set
        {
            this.columnWidths = value ?? string.Empty;
            this.OnPropertyChanged(nameof(this.ColumnWidths));
        }
    }

    /// <summary>属性变化通知事件。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>扫描状态摘要文本。</summary>
    public string SummaryText
    {
        get { return this.summaryText; }
        private set
        {
            this.summaryText = value;
            this.OnPropertyChanged(nameof(this.SummaryText));
        }
    }

    /// <summary>用户输入的根目录路径，留空表示此电脑视图。</summary>
    public string RootPathInput
    {
        get { return this.rootPathInput; }
        set
        {
            this.rootPathInput = value == null ? string.Empty : value;
            this.OnPropertyChanged(nameof(this.RootPathInput));
        }
    }

    /// <summary>是否显示矩形图；关闭时仍显示原有树形列表。</summary>
    public bool IsTreemapMode
    {
        get { return this.isTreemapMode; }
        set
        {
            if (this.isTreemapMode == value)
            {
                return;
            }
            this.isTreemapMode = value;
            this.OnPropertyChanged(nameof(this.IsTreemapMode));
            this.OnPropertyChanged(nameof(this.IsListMode));
            UiLogger.Log("磁盘视图", "切换占用展示方式：模式=" + (value ? "矩形图" : "列表"));
            if (value)
            {
                this.RefreshTreemap();
            }
            if (!this.suppressTreemapPreferenceEvent)
            {
                this.TreemapPreferenceChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>界面切换矩形图时通知宿主保存偏好；初始化旧配置时不触发。</summary>
    public event EventHandler? TreemapPreferenceChanged;

    /// <summary>用现有应用设置初始化显示模式；旧配置缺少 DiskShowTreemap 时为 false。</summary>
    /// <param name="showTreemap">是否默认显示矩形图。</param>
    public void InitializeViewMode(bool showTreemap)
    {
        this.suppressTreemapPreferenceEvent = true;
        try
        {
            this.IsTreemapMode = showTreemap;
        }
        finally
        {
            this.suppressTreemapPreferenceEvent = false;
        }
    }

    /// <summary>是否显示原有列表（供界面绑定）。</summary>
    public bool IsListMode
    {
        get { return !this.isTreemapMode; }
    }

    /// <summary>当前矩形图层级经过前 300 项与“其他”聚合后的节点。</summary>
    public IReadOnlyList<TreemapItem> TreemapItems
    {
        get { return this.treemapItems; }
        private set
        {
            this.treemapItems = value ?? Array.Empty<TreemapItem>();
            this.OnPropertyChanged(nameof(this.TreemapItems));
        }
    }

    /// <summary>当前层级所有正数大小项的合计，用于计算悬停占比。</summary>
    public double TreemapTotalSize
    {
        get { return this.treemapTotalSize; }
        private set
        {
            this.treemapTotalSize = value;
            this.OnPropertyChanged(nameof(this.TreemapTotalSize));
            this.OnPropertyChanged(nameof(this.TreemapTotalText));
        }
    }

    /// <summary>当前层级合计大小与节点数文本。</summary>
    public string TreemapTotalText
    {
        get
        {
            if (this.treemapTotalSize <= 0D)
            {
                return "当前层暂无可绘制大小";
            }
            return "当前层合计 " + DiskScanService.FormatSize((long)Math.Round(this.treemapTotalSize))
                + "，显示 " + this.treemapItems.Count + " 个矩形";
        }
    }

    /// <summary>矩形图当前目录完整路径；根扫描时为扫描根，此电脑视图为空时显示“此电脑”。</summary>
    public string TreemapDisplayPath
    {
        get { return this.treemapDisplayPath; }
        private set
        {
            this.treemapDisplayPath = value;
            this.OnPropertyChanged(nameof(this.TreemapDisplayPath));
        }
    }

    /// <summary>是否可从矩形图当前层级返回。</summary>
    public bool TreemapCanGoUp
    {
        get
        {
            return this.treemapNavigationPath.Count > 0 || this.CurrentRoot().Length > 0;
        }
    }

    /// <summary>矩形图状态、进度、错误或操作提示。</summary>
    public string TreemapStatusText
    {
        get { return this.treemapStatusText; }
        private set
        {
            this.treemapStatusText = value ?? string.Empty;
            this.OnPropertyChanged(nameof(this.TreemapStatusText));
        }
    }

    /// <summary>当前是否存在可绘制矩形；没有时显示居中的明确空/错状态。</summary>
    public bool TreemapHasItems
    {
        get { return this.treemapHasItems; }
        private set
        {
            if (this.treemapHasItems == value)
            {
                return;
            }
            this.treemapHasItems = value;
            this.OnPropertyChanged(nameof(this.TreemapHasItems));
            this.OnPropertyChanged(nameof(this.TreemapShowEmptyState));
        }
    }

    /// <summary>是否显示矩形图空状态文字。</summary>
    public bool TreemapShowEmptyState
    {
        get { return !this.treemapHasItems; }
    }

    /// <summary>当前矩形图下钻目录；为空表示扫描根层级。</summary>
    internal DiskRow? TreemapCurrentDirectory
    {
        get
        {
            return this.treemapNavigationPath.Count == 0
                ? null
                : this.treemapNavigationPath[this.treemapNavigationPath.Count - 1];
        }
    }

    /// <summary>当前是否位于扫描根之内的矩形图下钻层级。</summary>
    private bool IsTreemapInsideDirectory
    {
        get { return this.treemapNavigationPath.Count > 0; }
    }

    /// <summary>进入某个真实目录的直接子项层级；“其他”聚合项与文件禁止下钻。</summary>
    /// <param name="item">矩形图节点。</param>
    /// <returns>是否接受下钻；正在加载或已进入目录时也返回 true。</returns>
    public bool DrillIntoTreemapDirectory(TreemapItem item)
    {
        return this.DrillIntoTreemapDirectory(item, true);
    }

    /// <summary>下钻的可测试实现；loadChildren=false 仅用于已有直接子行的纯导航测试。</summary>
    internal bool DrillIntoTreemapDirectory(TreemapItem item, bool loadChildren)
    {
        if (item == null || item.IsOther || !item.IsDirectory || string.IsNullOrWhiteSpace(item.FullPath))
        {
            UiLogger.Log("磁盘视图", "矩形图下钻被拒绝：路径=" + (item == null ? "无" : item.FullPath)
                + " 原因=“其他”聚合项、文件或空路径不能下钻");
            return false;
        }
        DiskRow? row = this.FindTreemapRow(item);
        if (row == null)
        {
            this.treemapStatusText = "未在当前扫描快照中找到该目录，请刷新后重试：" + item.FullPath;
            this.OnPropertyChanged(nameof(this.TreemapStatusText));
            UiLogger.Log("磁盘视图", "矩形图下钻失败：路径=" + item.FullPath + " 原因=当前层级行数据已失效");
            return false;
        }
        this.treemapNavigationPath.Add(row);
        this.treemapDirectoryError = string.Empty;
        if (loadChildren)
        {
            this.EnsureTreemapChildrenLoaded(row);
        }
        this.RefreshTreemap();
        UiLogger.Log("磁盘视图", "矩形图下钻：目录=" + row.FullPath
            + " 已有直接子行=" + row.Children.Count + " 结果=已进入该层级"
            + (row.Children.Count == 0 ? "，子项可能正在加载" : string.Empty));
        return true;
    }

    /// <summary>显示一次矩形图操作提示（例如点击“其他”不可下钻），下一次数据刷新会恢复状态说明。</summary>
    public void SetTreemapTransientMessage(string message)
    {
        this.TreemapStatusText = message ?? string.Empty;
    }

    /// <summary>从矩形图当前目录返回上一级；位于扫描根时返回扫描根的父目录。</summary>
    public void NavigateTreemapUp()
    {
        if (this.treemapNavigationPath.Count > 0)
        {
            this.treemapNavigationPath.RemoveAt(this.treemapNavigationPath.Count - 1);
            this.treemapDirectoryError = string.Empty;
            this.RefreshTreemap();
            UiLogger.Log("磁盘视图", "矩形图返回上一级：目录=" + this.TreemapDisplayPath);
            return;
        }
        string root = this.CurrentRoot();
        if (root.Length == 0)
        {
            return;
        }
        UiLogger.Log("磁盘视图", "矩形图从扫描根返回上级：原根目录=" + root);
        this.NavigateUp();
    }

    /// <summary>按完整路径在当前矩形图层级查找真实磁盘行；“其他”聚合项不会匹配。</summary>
    /// <param name="item">矩形图节点。</param>
    /// <returns>对应磁盘行；找不到时为空。</returns>
    internal DiskRow? FindTreemapRow(TreemapItem item)
    {
        if (item == null || item.IsOther || string.IsNullOrEmpty(item.FullPath))
        {
            return null;
        }
        List<DiskRow> rows = this.GetTreemapSourceRows();
        foreach (DiskRow row in rows)
        {
            if (string.Equals(row.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                return row;
            }
        }
        return null;
    }

    /// <summary>根目录扫描完成或目录大小变化后重建矩形图数据；非矩形图模式不做额外工作。</summary>
    private void RefreshTreemap()
    {
        if (!this.isTreemapMode)
        {
            return;
        }
        string unsupported = this.GetUnsupportedTreemapPathReason();
        if (unsupported.Length > 0)
        {
            this.treemapItems = Array.Empty<TreemapItem>();
            this.OnPropertyChanged(nameof(this.TreemapItems));
            this.TreemapTotalSize = 0D;
            this.TreemapHasItems = false;
            this.TreemapDisplayPath = this.CurrentRoot();
            this.TreemapStatusText = unsupported;
            this.OnPropertyChanged(nameof(this.TreemapCanGoUp));
            return;
        }

        List<DiskRow> source = this.GetTreemapSourceRows();
        DiskRow? currentDirectory = this.TreemapCurrentDirectory;
        string currentPath = currentDirectory == null
            ? (this.CurrentRoot().Length == 0 ? "此电脑" : this.CurrentRoot())
            : currentDirectory.FullPath;
        DiskTreemapMapping mapping = BuildTreemapMapping(source, TreemapLayout.DefaultMaxVisible, string.Empty);

        this.TreemapDisplayPath = currentPath;
        this.TreemapTotalSize = mapping.TotalSize;
        this.TreemapItems = mapping.Items;
        this.TreemapHasItems = mapping.Items.Count > 0;
        this.OnPropertyChanged(nameof(this.TreemapCanGoUp));
        this.UpdateTreemapStatus(mapping.SourceCount, mapping.PositiveCount, mapping.PendingCount, mapping.Items);
    }

    /// <summary>
    /// 把当前层的 <see cref="DiskRow"/> 直接子行映射为矩形图节点并执行 Top-N 聚合。
    /// 大小只取 <see cref="DiskRow.SizeBytes"/>：它表示文件逻辑长度及目录内文件递归长度，
    /// 与列表排序、扫描汇总使用同一数值；不从可能包含“已用/总量”的 SizeText 解析。
    /// </summary>
    /// <param name="source">当前目录的直接子行，不应包含已展开的后代。</param>
    /// <param name="maxVisible">保留的最大真实项数量。</param>
    /// <param name="otherFullPath">“其他”项携带的路径；默认空路径，且其 IsOther 始终禁止下钻。</param>
    /// <returns>聚合后的节点、合计大小以及扫描中/零大小计数。</returns>
    internal static DiskTreemapMapping BuildTreemapMapping(
        IEnumerable<DiskRow>? source,
        int maxVisible = TreemapLayout.DefaultMaxVisible,
        string otherFullPath = "")
    {
        List<TreemapItem> items = new List<TreemapItem>();
        int sourceCount = 0;
        int positiveCount = 0;
        int pendingCount = 0;
        double totalSize = 0D;
        double compensation = 0D;
        if (source != null)
        {
            foreach (DiskRow row in source)
            {
                if (row == null)
                {
                    continue;
                }
                sourceCount++;
                if (row.IsPendingSize)
                {
                    pendingCount++;
                }
                if (row.SizeBytes <= 0L)
                {
                    continue;
                }
                positiveCount++;
                double size = row.SizeBytes;
                double adjusted = size - compensation;
                double next = totalSize + adjusted;
                compensation = (next - totalSize) - adjusted;
                totalSize = next;
                string id = string.IsNullOrEmpty(row.FullPath) ? row.Name : row.FullPath;
                items.Add(new TreemapItem(id, row.FullPath, row.Name, row.IsDirectory, size)
                {
                    Id = id,
                });
            }
        }
        List<TreemapItem> aggregated = TreemapLayout.AggregateTopItems(
            items,
            maxVisible,
            TreemapLayout.DefaultOtherName,
            otherFullPath ?? string.Empty,
            null);
        return new DiskTreemapMapping(sourceCount, positiveCount, pendingCount, totalSize, aggregated);
    }

    /// <summary>矩形图映射结果：保留源行计数、大小合计与聚合节点，供界面和状态文字使用。</summary>
    internal sealed class DiskTreemapMapping
    {
        /// <summary>创建映射结果。</summary>
        public DiskTreemapMapping(int sourceCount, int positiveCount, int pendingCount,
            double totalSize, IReadOnlyList<TreemapItem> items)
        {
            this.SourceCount = sourceCount;
            this.PositiveCount = positiveCount;
            this.PendingCount = pendingCount;
            this.TotalSize = totalSize;
            this.Items = items;
        }

        /// <summary>源行数。</summary>
        public int SourceCount { get; private set; }

        /// <summary>已有正数大小的行数。</summary>
        public int PositiveCount { get; private set; }

        /// <summary>仍在计算大小的行数。</summary>
        public int PendingCount { get; private set; }

        /// <summary>源行大小合计（字节）。</summary>
        public double TotalSize { get; private set; }

        /// <summary>聚合后的矩形图节点。</summary>
        public IReadOnlyList<TreemapItem> Items { get; private set; }
    }

    /// <summary>仅刷新状态文字，避免扫描进度频繁重建 300 个节点。</summary>
    private void UpdateTreemapStatus()
    {
        if (!this.isTreemapMode)
        {
            return;
        }
        List<DiskRow> source = this.GetTreemapSourceRows();
        int positiveCount = 0;
        int pendingCount = 0;
        foreach (DiskRow row in source)
        {
            if (row.SizeBytes > 0L)
            {
                positiveCount++;
            }
            if (row.IsPendingSize)
            {
                pendingCount++;
            }
        }
        this.UpdateTreemapStatus(source.Count, positiveCount, pendingCount, this.treemapItems);
    }

    /// <summary>生成扫描中、空目录、无权限、不支持路径与普通操作提示。</summary>
    private void UpdateTreemapStatus(int sourceCount, int positiveCount, int pendingCount,
        IReadOnlyList<TreemapItem> aggregated)
    {
        if (this.treemapDirectoryError.Length > 0)
        {
            this.TreemapStatusText = this.treemapDirectoryError;
            return;
        }
        if (this.treemapLastScanFailed && !this.IsTreemapInsideDirectory)
        {
            string summary = this.treemapFailureText;
            bool permission = summary.IndexOf("拒绝访问", StringComparison.OrdinalIgnoreCase) >= 0
                || summary.IndexOf("权限", StringComparison.OrdinalIgnoreCase) >= 0
                || summary.IndexOf("Access to the path", StringComparison.OrdinalIgnoreCase) >= 0
                || summary.IndexOf("Unauthorized", StringComparison.OrdinalIgnoreCase) >= 0;
            this.TreemapStatusText = (permission
                ? "无法读取该目录：权限不足或被拒绝。可换用有权限的本地目录，或以管理员身份运行。"
                : "磁盘扫描失败：无法读取该路径；请确认目录存在、网络连接正常且当前账户有读取权限。")
                + Environment.NewLine + summary;
            return;
        }
        if (this.treemapRefreshing && !this.IsTreemapInsideDirectory)
        {
            this.TreemapStatusText = this.SummaryText;
            return;
        }

        bool directoryLoading = this.TreemapCurrentDirectory != null
            && this.pendingChildLoadPaths.Contains(this.TreemapCurrentDirectory.FullPath);
        if (directoryLoading || (this.IsTreemapInsideDirectory && this.TreemapCurrentDirectory != null
            && !this.treemapChildCache.ContainsKey(this.TreemapCurrentDirectory.FullPath)
            && this.TreemapCurrentDirectory.Children.Count == 0 && pendingCount == 0))
        {
            directoryLoading = true;
        }
        if (directoryLoading || pendingCount > 0)
        {
            this.TreemapStatusText = "正在枚举目录或补齐子项大小；当前先显示已统计的项目，完成后自动重绘。";
            return;
        }
        if (this.TreemapCurrentDirectory != null && sourceCount == 0)
        {
            this.TreemapStatusText = "该目录为空，或当前账户无权列出其中的项目；可返回上一级后切换列表查看详细状态。";
            return;
        }
        if (!this.IsTreemapInsideDirectory && this.treemapHasCompletedRoot && sourceCount == 0)
        {
            this.TreemapStatusText = this.CurrentRoot().Length == 0
                ? "未发现可用驱动器；请连接磁盘后点击刷新。"
                : "当前目录为空，或没有可统计的文件与目录。";
            return;
        }
        if (!this.treemapHasCompletedRoot && sourceCount == 0)
        {
            this.TreemapStatusText = this.CurrentRoot().Length == 0
                ? "正在读取驱动器列表……"
                : "正在等待当前目录的扫描数据……";
            return;
        }
        if (positiveCount == 0)
        {
            this.TreemapStatusText = "当前层项目均为 0 字节或大小尚未统计，无法按面积绘制；可切换列表查看空目录与详细状态。";
            return;
        }

        int otherCount = 0;
        int omittedCount = 0;
        foreach (TreemapItem item in aggregated)
        {
            if (item.IsOther)
            {
                otherCount++;
                omittedCount = item.AggregatedCount;
            }
        }
        string limit = otherCount > 0
            ? "已保留最大的 300 个真实项，其余 " + omittedCount + " 项合并为“其他”（不可下钻或打开）。"
            : "最多显示 300 个最大的真实项。";
        string zeroHint = sourceCount > positiveCount
            ? " 另有 " + (sourceCount - positiveCount) + " 个 0 字节或未完成统计的项目不参与面积绘制，可在列表中查看。"
            : string.Empty;
        this.TreemapStatusText = limit + zeroHint + " 单击目录下钻，右键使用打开/复制路径等菜单，F5 完全重扫。";
    }

    /// <summary>取当前层级的直接子行；根层级只取根行，避免把已展开的后代混入。</summary>
    private List<DiskRow> GetTreemapSourceRows()
    {
        List<DiskRow> rows = new List<DiskRow>();
        if (this.IsTreemapInsideDirectory && this.TreemapCurrentDirectory != null)
        {
            DiskRow directory = this.TreemapCurrentDirectory;
            if (this.treemapChildCache.TryGetValue(directory.FullPath, out List<DiskRow>? cached))
            {
                rows.AddRange(cached);
            }
            else
            {
                rows.AddRange(directory.Children);
            }
            return rows;
        }
        foreach (DiskRow row in this.Rows)
        {
            if (row.Parent == null && row.Level == 0)
            {
                rows.Add(row);
            }
        }
        return rows;
    }

    /// <summary>识别明确不支持的远程 URI、压缩包虚拟路径和普通文件路径，避免发起无意义扫描。</summary>
    private string GetUnsupportedTreemapPathReason()
    {
        string root = this.CurrentRoot();
        if (root.Length == 0)
        {
            return string.Empty;
        }
        if (root.StartsWith("sftp://", StringComparison.OrdinalIgnoreCase)
            || root.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
            || root.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase)
            || root.StartsWith("ftps://", StringComparison.OrdinalIgnoreCase))
        {
            return "远程连接路径暂不支持磁盘矩形图；请在远程文件标签中查看，或切换本地磁盘视图。";
        }
        if (IsArchiveVirtualOrFilePath(root))
        {
            return "压缩包及其虚拟目录不支持磁盘矩形图；请在压缩包文件标签中浏览，或解压到本地目录后再统计。";
        }
        try
        {
            if (File.Exists(root) && !Directory.Exists(root))
            {
                return "该路径是文件而不是目录，不能生成当前目录的占用矩形图；请选择磁盘或文件夹。";
            }
        }
        catch (Exception)
        {
            // 路径格式异常交给现有扫描流程显示失败，避免在这里吞掉具体错误。
        }
        return string.Empty;
    }

    /// <summary>检查路径中是否存在“真实压缩包文件 + 内部路径”的片段；仅对看起来像压缩包的前缀做磁盘探测。</summary>
    private static bool IsArchiveVirtualOrFilePath(string root)
    {
        if (ArchiveFormats.IsArchivePath(root))
        {
            try
            {
                if (File.Exists(root))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return true;
            }
        }
        for (int index = 0; index < root.Length; index++)
        {
            if (root[index] != Path.DirectorySeparatorChar && root[index] != Path.AltDirectorySeparatorChar)
            {
                continue;
            }
            string prefix = root.Substring(0, index);
            if (prefix.Length < 4 || !ArchiveFormats.IsArchivePath(prefix))
            {
                continue;
            }
            try
            {
                if (File.Exists(prefix))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>点击表头排序：重复点击同一字段切换升序降序，点击新字段按升序排列。
    /// 只调换同级子树的位置，树形层级与展开状态保持不变。</summary>
    /// <param name="field">排序字段：Name / Type / Size / Free / Usage / FileSystem。</param>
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
        this.ReapplySort();
        UiLogger.Log("磁盘视图", "点击表头排序：排序字段=" + field
            + " 排序方向=" + (this.sortAscending ? "升序" : "降序")
            + " 行数=" + this.Rows.Count);
    }

    /// <summary>按当前排序字段把可见行列表整体重排（同级子树整体换位，父子结构与展开状态不变）。</summary>
    private void ReapplySort()
    {
        if (this.Rows.Count <= 1)
        {
            return;
        }
        List<DiskRow> sorted = new List<DiskRow>(this.Rows);
        TreeRowSorter.SortSameLevel<DiskRow>(sorted, DiskViewPanelViewModel.SelectRowLevel, this.CompareDiskRows);
        this.Rows.Clear();
        foreach (DiskRow row in sorted)
        {
            this.Rows.Add(row);
        }
    }

    /// <summary>同级磁盘行比较器：目录始终在前（与文件列表一致），再按当前排序字段比较；
    /// 未排序时用扫描服务的默认顺序（目录在前、大小降序）。</summary>
    /// <param name="left">左行。</param>
    /// <param name="right">右行。</param>
    /// <returns>小于 0 / 等于 0 / 大于 0。</returns>
    private int CompareDiskRows(DiskRow left, DiskRow right)
    {
        if (this.sortField.Length == 0)
        {
            return DiskScanService.CompareRows(left, right);
        }
        int directoryCompare = right.IsDirectory.CompareTo(left.IsDirectory);
        if (directoryCompare != 0)
        {
            return directoryCompare;
        }
        int result;
        if (this.sortField == "Name")
        {
            result = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        }
        else if (this.sortField == "Type")
        {
            result = string.Compare(left.EntryTypeText, right.EntryTypeText, StringComparison.OrdinalIgnoreCase);
        }
        else if (this.sortField == "Size")
        {
            result = left.SizeBytes.CompareTo(right.SizeBytes);
        }
        else if (this.sortField == "Free")
        {
            result = left.FreeBytes.CompareTo(right.FreeBytes);
        }
        else if (this.sortField == "Usage")
        {
            result = left.UsagePercent.CompareTo(right.UsagePercent);
        }
        else
        {
            result = string.Compare(left.FileSystemText, right.FileSystemText, StringComparison.OrdinalIgnoreCase);
        }
        if (!this.sortAscending)
        {
            result = -result;
        }
        return result;
    }

    /// <summary>取出行的树形层级（树形同级排序器使用）。</summary>
    /// <param name="row">一行磁盘数据。</param>
    /// <returns>树形层级，0 为顶层。</returns>
    private static int SelectRowLevel(DiskRow row)
    {
        return row.Level;
    }

    /// <summary>
    /// 台前台后切换：进入台前立即刷新为最新状态并启动周期探测；
    /// 离开台前停止周期探测、释放扫描订阅并取消展开回填。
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
            string root = this.CurrentRoot();
            UiLogger.Log("磁盘视图", "进入台前：根目录=" + (root.Length == 0 ? "此电脑" : root)
                + " 请求方=" + this.ownerId);
            if (this.heartbeatMode)
            {
                this.lastVisibleTimestamp = Stopwatch.GetTimestamp();
            }
            this.treemapLastScanFailed = false;
            if (root.Length == 0)
            {
                this.SummaryText = "正在加载磁盘视图……";
                this.treemapRefreshing = false;
                this.RefreshTreemap();
                this.BeginLoadDrives();
            }
            else
            {
                this.SummaryText = "正在扫描 " + root + " ……";
                this.subscribedRoot = root;
                this.treemapRefreshing = true;
                this.RefreshTreemap();
                this.scanService.RequestScan(root, this.ownerId, false, true);
            }
            if (this.IsTreemapInsideDirectory && this.TreemapCurrentDirectory != null)
            {
                this.EnsureTreemapChildrenLoaded(this.TreemapCurrentDirectory);
            }
            this.probeTimer.Change(2000, 5000);
        }
        else
        {
            UiLogger.Log("磁盘视图", "离开台前：停止周期探测并释放扫描订阅 请求方=" + this.ownerId);
            this.probeTimer.Change(Timeout.Infinite, Timeout.Infinite);
            this.ReleaseCurrentScan();
            this.CancelExpandWork();
        }
    }

    /// <summary>
    /// 网页端心跳：页面仍在构建状态时由轮询调用，刷新可见时间戳；
    /// 超过 15 秒没有心跳说明标签页已关闭，周期探测自动停止。桌面端从不调用。
    /// </summary>
    public void NotifyVisible()
    {
        this.lastVisibleTimestamp = Stopwatch.GetTimestamp();
        this.heartbeatMode = true;
    }

    /// <summary>开始刷新：按路径输入框中的路径重新扫描。</summary>
    public void StartRefresh()
    {
        this.StartRefresh(this.rootPathInput);
    }

    /// <summary>按指定根目录刷新：空路径回到此电脑视图，否则请求增量扫描。</summary>
    /// <param name="rootPath">新的根目录路径。</param>
    public void StartRefresh(string rootPath)
    {
        this.ReloadRoot(rootPath, false);
    }

    /// <summary>完全重扫当前根目录：忽略快照与近期结果，重新统计全部目录（刷新按钮）。</summary>
    public void StartFullRefresh()
    {
        this.ReloadRoot(this.rootPathInput, true);
    }

    /// <summary>按指定根目录重新加载视图：释放旧订阅、清掉展开状态后按新模式请求扫描。</summary>
    /// <param name="rootPath">新的根目录路径。</param>
    /// <param name="forceFull">是否完全重扫。</param>
    private void ReloadRoot(string rootPath, bool forceFull)
    {
        string path = rootPath == null ? string.Empty : rootPath.Trim();
        string previousRoot = this.CurrentRoot();
        this.rootPathInput = path;
        this.OnPropertyChanged(nameof(this.RootPathInput));
        this.ReleaseCurrentScan();
        this.CancelExpandWork();
        if (path != previousRoot)
        {
            this.Rows.Clear();
            this.restoreExpandedPaths.Clear();
            this.treemapHasCompletedRoot = false;
            this.treemapChildCache.Clear();
        }
        this.treemapNavigationPath.Clear();
        this.treemapDirectoryError = string.Empty;
        this.treemapLastScanFailed = false;
        this.treemapFailureText = string.Empty;
        this.treemapRefreshing = path.Length > 0;
        this.RefreshTreemap();
        if (path.Length == 0)
        {
            this.SummaryText = "正在加载磁盘视图……";
            UiLogger.Log("磁盘视图", "加载此电脑视图（仅读取驱动器容量，不进行目录扫描）");
            this.BeginLoadDrives();
            return;
        }
        this.SummaryText = forceFull ? "正在完全重扫 " + path + " ……" : "正在扫描 " + path + " ……";
        UiLogger.Log("磁盘视图", (forceFull ? "开始完全重扫：" : "开始扫描：") + "根目录=" + path);
        this.subscribedRoot = path;
        this.RefreshTreemap();
        if (this.isForeground)
        {
            this.scanService.RequestScan(path, this.ownerId, forceFull, !forceFull);
        }
    }

    /// <summary>返回上一级目录；没有上级时回到此电脑视图。</summary>
    public void NavigateUp()
    {
        string parent = string.Empty;
        try
        {
            string current = this.CurrentRoot();
            if (current.Length > 0)
            {
                DirectoryInfo? parentInfo = Directory.GetParent(current);
                if (parentInfo != null)
                {
                    parent = parentInfo.FullName;
                }
            }
        }
        catch (Exception)
        {
            parent = string.Empty;
        }
        this.StartRefresh(parent);
    }

    /// <summary>取一行的所在目录：目录行用自己的路径，文件行用上级目录；取不到时返回空。</summary>
    /// <param name="row">目标行；为空时用当前根目录。</param>
    public string ResolveTargetDirectory(DiskRow? row)
    {
        if (row == null)
        {
            if (this.isTreemapMode && this.TreemapCurrentDirectory != null)
            {
                return this.TreemapCurrentDirectory.FullPath;
            }
            return this.CurrentRoot();
        }
        if (row.IsDirectory)
        {
            return row.FullPath;
        }
        return System.IO.Path.GetDirectoryName(row.FullPath) ?? string.Empty;
    }

    /// <summary>在指定目录下新建文件夹，成功后就地刷新该目录并保留展开状态。</summary>
    /// <param name="directory">目标目录。</param>
    /// <param name="folderName">新文件夹名称（不含路径）。</param>
    /// <returns>给界面的中文结果提示。</returns>
    public string CreateFolder(string directory, string folderName)
    {
        string target = this.BuildTargetPath(directory, folderName);
        if (target.Length == 0)
        {
            return "新建文件夹失败：目录或名称为空";
        }
        try
        {
            Directory.CreateDirectory(target);
        }
        catch (Exception error)
        {
            string message = DescribeFileError("新建文件夹", target, error);
            UiLogger.Log("磁盘视图", "新建文件夹失败：目标=" + target + " 原因=" + error.Message);
            return message;
        }
        this.RefreshAfterChange(directory);
        UiLogger.Log("磁盘视图", "新建文件夹：目标=" + target + " 结果=成功，已刷新该目录");
        return "已新建文件夹：" + folderName;
    }

    /// <summary>在指定目录下新建空文件，成功后就地刷新该目录。</summary>
    /// <param name="directory">目标目录。</param>
    /// <param name="fileName">新文件名称（不含路径）。</param>
    /// <returns>给界面的中文结果提示。</returns>
    public string CreateFile(string directory, string fileName)
    {
        string target = this.BuildTargetPath(directory, fileName);
        if (target.Length == 0)
        {
            return "新建文件失败：目录或名称为空";
        }
        try
        {
            using (File.Create(target))
            {
            }
        }
        catch (Exception error)
        {
            string message = DescribeFileError("新建文件", target, error);
            UiLogger.Log("磁盘视图", "新建文件失败：目标=" + target + " 原因=" + error.Message);
            return message;
        }
        this.RefreshAfterChange(directory);
        UiLogger.Log("磁盘视图", "新建文件：目标=" + target + " 结果=成功，已刷新该目录");
        return "已新建文件：" + fileName;
    }

    /// <summary>重命名一行：只改这一个条目（目录连同其可见子树一起改路径前缀），完成后不重建列表。</summary>
    /// <param name="row">要重命名的行。</param>
    /// <param name="newName">新名称（不含路径）。</param>
    /// <returns>给界面的中文结果提示。</returns>
    public string Rename(DiskRow row, string newName)
    {
        string trimmedName = newName == null ? string.Empty : newName.Trim();
        if (trimmedName.Length == 0)
        {
            return "重命名失败：名称不能为空";
        }
        if (trimmedName.IndexOfAny(new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
        {
            return "重命名失败：名称不能包含 \\ / : * ? \" < > | 等字符";
        }
        string parent = System.IO.Path.GetDirectoryName(row.FullPath) ?? string.Empty;
        if (parent.Length == 0)
        {
            return "重命名失败：不能在盘符根目录重命名该条目";
        }
        string target = System.IO.Path.Combine(parent, trimmedName);
        if (string.Equals(target, row.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            return "重命名未变化：" + row.Name;
        }
        if (File.Exists(target) || Directory.Exists(target))
        {
            return "重命名失败：目标名称已存在 " + trimmedName;
        }
        string originalPath = row.FullPath;
        try
        {
            if (row.IsDirectory)
            {
                Directory.Move(originalPath, target);
            }
            else
            {
                File.Move(originalPath, target);
            }
        }
        catch (Exception error)
        {
            string message = DescribeFileError("重命名", originalPath, error);
            UiLogger.Log("磁盘视图", "重命名失败：原路径=" + originalPath + " 新名称=" + trimmedName
                + " 原因=" + error.Message);
            return message;
        }
        this.UpdateSubtreePath(row, originalPath, target);
        row.Name = trimmedName;
        row.EntryTypeText = row.IsDirectory ? "目录" : "文件";
        this.OrderSiblings(row);
        UiLogger.Log("磁盘视图", "重命名成功：原路径=" + originalPath + " 新路径=" + target
            + " 条目类型=" + (row.IsDirectory ? "目录" : "文件") + " 结果=已就地更新行，不重建列表");
        return "已重命名：" + trimmedName;
    }

    /// <summary>删除一行：默认移入回收站；永久删除由调用方确认后传入 permanent=true。</summary>
    /// <param name="row">要删除的行。</param>
    /// <param name="permanent">是否永久删除（不进入回收站）。</param>
    /// <returns>给界面的中文结果提示。</returns>
    public string Delete(DiskRow row, bool permanent)
    {
        if (row.Parent == null && string.Equals(row.EntryTypeText, "驱动器", StringComparison.Ordinal))
        {
            UiLogger.Log("磁盘视图", "拒绝删除驱动器：路径=" + row.FullPath + " 结果=未执行任何删除操作");
            return "不能删除驱动器：" + row.Name;
        }
        string directory = System.IO.Path.GetDirectoryName(row.FullPath) ?? string.Empty;
        string originalPath = row.FullPath;
        try
        {
            if (permanent)
            {
                if (row.IsDirectory)
                {
                    Directory.Delete(originalPath, true);
                }
                else
                {
                    File.Delete(originalPath);
                }
            }
            else
            {
                this.fileSystemProvider.Delete(originalPath);
            }
        }
        catch (Exception error)
        {
            string message = DescribeFileError(permanent ? "永久删除" : "删除到回收站", originalPath, error);
            UiLogger.Log("磁盘视图", (permanent ? "永久删除" : "删除到回收站") + "失败：路径=" + originalPath
                + " 原因=" + error.Message);
            return message;
        }
        this.RemoveRowWithDescendants(row);
        if (directory.Length > 0)
        {
            this.RefreshAfterChange(directory);
        }
        UiLogger.Log("磁盘视图", (permanent ? "永久删除" : "删除到回收站") + "：路径=" + originalPath
            + " 结果=成功，已移除该行并刷新所在目录");
        return permanent ? "已永久删除：" + row.Name : "已删除到回收站：" + row.Name;
    }

    /// <summary>把一批路径移动或复制到指定目录，完成后刷新源目录与目标目录。</summary>
    /// <param name="sourcePaths">源路径列表。</param>
    /// <param name="targetDirectory">目标目录。</param>
    /// <param name="isMove">true 为移动，false 为复制。</param>
    /// <param name="failedCount">失败条目数。</param>
    /// <returns>成功条目数。</returns>
    public int TransferPaths(IReadOnlyList<string> sourcePaths, string targetDirectory, bool isMove, out int failedCount)
    {
        failedCount = 0;
        int successCount = 0;
        HashSet<string> affectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in sourcePaths)
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }
            try
            {
                if (isMove)
                {
                    this.fileSystemProvider.Move(path, targetDirectory);
                }
                else
                {
                    this.fileSystemProvider.Copy(path, targetDirectory);
                }
                successCount++;
                affectedDirectories.Add(System.IO.Path.GetDirectoryName(path) ?? string.Empty);
            }
            catch (Exception error)
            {
                failedCount++;
                UiLogger.Log("磁盘视图", "拖放" + (isMove ? "移动" : "复制") + "失败：源=" + path
                    + " 目标目录=" + targetDirectory + " 原因=" + error.Message);
            }
        }
        affectedDirectories.Add(targetDirectory);
        foreach (string directory in affectedDirectories)
        {
            if (directory.Length > 0)
            {
                this.RefreshAfterChange(directory);
            }
        }
        return successCount;
    }

    /// <summary>
    /// 增删改后刷新指定目录：先记住全部已展开节点，再就地重建该目录的子行，
    /// 展开状态会在子行回填后按路径恢复，避免一次改名或粘贴让整棵树塌回顶部。
    /// </summary>
    /// <param name="directoryPath">发生变化的目录。</param>
    public void RefreshAfterChange(string? directoryPath)
    {
        if (this.closed)
        {
            return;
        }
        string target = directoryPath == null ? string.Empty : directoryPath.Trim();
        if (target.Length == 0)
        {
            return;
        }
        this.RememberExpandedState();
        if (string.Equals(WebContextMenuPolicy.NormalizePath(target), this.CurrentRoot(), StringComparison.OrdinalIgnoreCase))
        {
            this.StartRefresh(this.rootPathInput);
            return;
        }
        DiskRow? visibleDirectory = null;
        foreach (DiskRow row in this.Rows)
        {
            if (row.IsDirectory
                && string.Equals(WebContextMenuPolicy.NormalizePath(row.FullPath), WebContextMenuPolicy.NormalizePath(target),
                    StringComparison.OrdinalIgnoreCase))
            {
                visibleDirectory = row;
                break;
            }
        }
        bool isTreemapCurrentDirectory = this.IsTreemapInsideDirectory && this.TreemapCurrentDirectory != null
            && string.Equals(WebContextMenuPolicy.NormalizePath(this.TreemapCurrentDirectory.FullPath),
                WebContextMenuPolicy.NormalizePath(target), StringComparison.OrdinalIgnoreCase);
        if (isTreemapCurrentDirectory)
        {
            this.treemapChildCache.Remove(this.TreemapCurrentDirectory!.FullPath);
        }
        if (visibleDirectory == null)
        {
            if (isTreemapCurrentDirectory)
            {
                this.pendingChildLoadPaths.Remove(this.TreemapCurrentDirectory!.FullPath);
                this.EnsureTreemapChildrenLoaded(this.TreemapCurrentDirectory);
                this.RefreshTreemap();
                return;
            }
            UiLogger.Log("磁盘视图", "刷新目录：目录不在当前可见树内，保持现状 路径=" + target);
            return;
        }
        if (visibleDirectory.IsExpanded)
        {
            this.CollapseRow(visibleDirectory);
            this.ExpandRow(visibleDirectory);
        }
        else
        {
            this.StartRowBackfill(visibleDirectory);
        }
    }

    /// <summary>记住当前全部已展开目录路径，供刷新重建后恢复。</summary>
    private void RememberExpandedState()
    {
        foreach (DiskRow row in this.Rows)
        {
            if (row.IsDirectory && row.IsExpanded)
            {
                this.restoreExpandedPaths.Add(row.FullPath);
            }
        }
    }

    /// <summary>按记住的路径恢复展开状态；子行尚未加载的路径保留到下一次子行应用时再试。</summary>
    private void RestoreExpandedState()
    {
        if (this.restoreExpandedPaths.Count == 0)
        {
            return;
        }
        List<string> restored = new List<string>();
        foreach (DiskRow row in this.Rows)
        {
            if (!row.IsDirectory || row.IsExpanded)
            {
                continue;
            }
            if (this.restoreExpandedPaths.Contains(row.FullPath))
            {
                restored.Add(row.FullPath);
                this.ExpandRow(row);
            }
        }
        foreach (string path in restored)
        {
            this.restoreExpandedPaths.Remove(path);
        }
    }

    /// <summary>把子树内全部行的路径从旧前缀换成新前缀（重命名目录时保持子行可用）。</summary>
    private void UpdateSubtreePath(DiskRow root, string oldPrefix, string newPrefix)
    {
        int rootIndex = this.Rows.IndexOf(root);
        if (rootIndex < 0)
        {
            return;
        }
        int endIndex = rootIndex;
        while (endIndex + 1 < this.Rows.Count && this.Rows[endIndex + 1].Level > root.Level)
        {
            endIndex++;
        }
        for (int index = rootIndex + 1; index <= endIndex; index++)
        {
            DiskRow row = this.Rows[index];
            if (row.FullPath.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                row.FullPath = newPrefix + row.FullPath.Substring(oldPrefix.Length);
            }
        }
        root.FullPath = newPrefix;
    }

    /// <summary>按当前排序规则重排一行的同级分组（有已展开子行时保持原位，避免打乱子树）。</summary>
    private void OrderSiblings(DiskRow row)
    {
        this.ReorderChildrenGroup(row);
    }

    /// <summary>从可见列表中移除一行及其全部后代，并同步父行的子集合。</summary>
    private void RemoveRowWithDescendants(DiskRow row)
    {
        if (row.Parent != null)
        {
            row.Parent.Children.Remove(row);
        }
        int index = this.Rows.IndexOf(row);
        if (index < 0)
        {
            return;
        }
        int descendants = this.CountDescendants(index);
        for (int count = 0; count < descendants; count++)
        {
            this.Rows.RemoveAt(index + 1);
        }
        this.Rows.RemoveAt(index);
        if (row.Parent != null)
        {
            this.StartRowBackfill(row.Parent);
        }
    }

    /// <summary>把目录与名称拼成完整路径；任一部分为空或名称含路径分隔符时返回空。</summary>
    private string BuildTargetPath(string directory, string name)
    {
        string trimmedDirectory = directory == null ? string.Empty : directory.Trim();
        string trimmedName = name == null ? string.Empty : name.Trim();
        if (trimmedDirectory.Length == 0 || trimmedName.Length == 0)
        {
            return string.Empty;
        }
        if (trimmedName.IndexOfAny(new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
        {
            return string.Empty;
        }
        return System.IO.Path.Combine(trimmedDirectory, trimmedName);
    }

    /// <summary>把文件操作异常翻译成明确的中文提示（权限不足、文件被占用、只读介质、网络断开等）。</summary>
    private static string DescribeFileError(string action, string path, Exception error)
    {
        if (error is UnauthorizedAccessException)
        {
            return action + "失败：权限不足或被拒绝，请以管理员身份运行或换一个有写入权限的位置（路径=" + path + "）";
        }
        if (error is DirectoryNotFoundException)
        {
            return action + "失败：目录不存在或已被移除（路径=" + path + "）";
        }
        if (error is FileNotFoundException)
        {
            return action + "失败：文件不存在或已被移除（路径=" + path + "）";
        }
        if (error is IOException)
        {
            string lower = error.Message.ToLowerInvariant();
            if (lower.Contains("space") || lower.Contains("磁盘"))
            {
                return action + "失败：目标磁盘空间不足（路径=" + path + "）";
            }
            if (lower.Contains("read-only") || lower.Contains("只读"))
            {
                return action + "失败：目标为只读介质（路径=" + path + "）";
            }
            if (lower.Contains("network") || lower.Contains("网络"))
            {
                return action + "失败：网络连接已断开（路径=" + path + "）";
            }
            return action + "失败：文件可能正被其他程序占用，或目标名称冲突（路径=" + path + "，原因=" + error.Message + "）";
        }
        return action + "失败：" + error.Message + "（路径=" + path + "）";
    }


    /// <summary>点击行：目录原地展开或收起（不进入下一级），文件忽略；400 毫秒内同路径忽略重复点击。</summary>
    /// <param name="row">被点击的行。</param>
    public void ToggleRow(DiskRow? row)
    {
        if (row == null || !row.IsDirectory)
        {
            return;
        }
        long now = Stopwatch.GetTimestamp();
        if (row.FullPath == this.lastTogglePath
            && now - this.lastToggleTimestamp < Stopwatch.Frequency * 2 / 5)
        {
            return;
        }
        this.lastTogglePath = row.FullPath;
        this.lastToggleTimestamp = now;
        if (row.IsExpanded)
        {
            this.CollapseRow(row);
        }
        else
        {
            this.ExpandRow(row);
        }
    }

    /// <summary>
    /// 按路径切换展开状态（网页端导航入口）：空路径或根路径回到根视图，
    /// 其余路径在当前列表中找到对应行后原地展开或收起。
    /// </summary>
    /// <param name="path">目标路径。</param>
    public void ToggleRowByPath(string path)
    {
        string target = path == null ? string.Empty : path.Trim();
        string root = this.CurrentRoot();
        if (target.Length == 0 || target == root)
        {
            this.StartRefresh(root);
            return;
        }
        foreach (DiskRow row in this.Rows)
        {
            if (row.FullPath == target)
            {
                this.ToggleRow(row);
                return;
            }
        }
        UiLogger.Log("磁盘视图", "展开目标不在当前列表中，已忽略：路径=" + target);
    }

    /// <summary>关闭标签：退订扫描事件、停止周期探测、释放订阅并取消全部展开回填。</summary>
    public void Close()
    {
        if (this.closed)
        {
            return;
        }
        this.closed = true;
        this.scanService.ProgressChanged -= this.OnScanProgress;
        this.scanService.ScanCompleted -= this.OnScanCompleted;
        this.probeTimer.Change(Timeout.Infinite, Timeout.Infinite);
        this.probeTimer.Dispose();
        this.ReleaseCurrentScan();
        this.CancelExpandWork();
        UiLogger.Log("磁盘视图", "关闭磁盘视图标签，已停止探测与扫描 请求方=" + this.ownerId);
    }

    /// <summary>周期探测回调（线程池线程）：先做网页端心跳超时判定，再投递到界面线程探测。</summary>
    /// <param name="state">计时器状态（未使用）。</param>
    private void ProbeTick(object? state)
    {
        if (this.closed || !this.isForeground)
        {
            return;
        }
        if (this.heartbeatMode
            && Stopwatch.GetTimestamp() - this.lastVisibleTimestamp > Stopwatch.Frequency * 15)
        {
            Dispatcher.UIThread.Post(new Action(this.StopFromHeartbeatTimeout));
            return;
        }
        Dispatcher.UIThread.Post(new Action(this.ProbeOnUIThread));
    }

    /// <summary>网页端心跳超时：自动回到台后，停止全部扫描。</summary>
    private void StopFromHeartbeatTimeout()
    {
        UiLogger.Log("磁盘视图", "网页端心跳超时（标签页可能已关闭），自动进入台后并停止扫描 请求方=" + this.ownerId);
        this.SetForeground(false);
    }

    /// <summary>
    /// 界面线程上的台前探测：此电脑视图直接刷新驱动器容量；
    /// 根目录一级有变化时请求增量扫描，其余可见目录有变化时只重算该目录自身或重新展开。
    /// </summary>
    private void ProbeOnUIThread()
    {
        if (this.closed || !this.isForeground)
        {
            return;
        }
        string root = this.CurrentRoot();
        if (root.Length == 0)
        {
            // 此电脑视图：先原地刷新驱动器容量，再继续探测已展开驱动器与其子行
            this.UpdateDriveRows();
        }
        else
        {
            List<string> rootPath = new List<string>();
            rootPath.Add(root);
            if (this.scanService.NeedsRefresh(rootPath))
            {
                UiLogger.Log("磁盘视图", "台前探测到根目录一级变化，请求增量扫描：根目录=" + root);
                this.SummaryText = "检测到目录有变化，正在增量刷新 ……";
                this.subscribedRoot = root;
                this.scanService.RequestScan(root, this.ownerId, false, false);
                return;
            }
        }
        List<DiskRow> candidates = new List<DiskRow>();
        foreach (DiskRow row in this.Rows)
        {
            if (!row.IsDirectory)
            {
                continue;
            }
            bool isDriveRow = row.Parent == null;
            if (root.Length == 0 && isDriveRow && !row.IsExpanded)
            {
                // 此电脑视图的驱动器行容量由 UpdateDriveRows 直接刷新，不参与目录探测
                continue;
            }
            candidates.Add(row);
        }
        foreach (DiskRow row in candidates)
        {
            if (this.pendingProbePaths.Contains(row.FullPath))
            {
                continue;
            }
            if (this.scanService.IsScanning)
            {
                break;
            }
            if (!this.Rows.Contains(row))
            {
                continue;
            }
            if (row.IsPendingSize)
            {
                // 回填曾在切后台时被中断：重新进入台前后按原样继续补齐该行大小
                this.StartRowBackfill(row);
                continue;
            }
            List<string> onePath = new List<string>();
            onePath.Add(row.FullPath);
            if (!this.scanService.NeedsRefresh(onePath))
            {
                continue;
            }
            if (row.IsExpanded)
            {
                UiLogger.Log("磁盘视图", "台前探测到已展开目录变化，重新加载子行：路径=" + row.FullPath);
                this.CollapseRow(row);
                this.ExpandRow(row);
            }
            else
            {
                this.StartRowBackfill(row);
            }
        }
    }

    /// <summary>对单个可见目录发起一次最小补算：只重算该行大小并回写快照。</summary>
    /// <param name="row">需要重算的目录行。</param>
    private void StartRowBackfill(DiskRow row)
    {
        List<DiskRow> rowsToCompute = new List<DiskRow>();
        rowsToCompute.Add(row);
        List<DiskRow> anchors = new List<DiskRow>();
        anchors.Add(row);
        this.pendingProbePaths.Add(row.FullPath);
        UiLogger.Log("磁盘视图", "台前探测到目录变化，重算该行大小：路径=" + row.FullPath);
        BackfillRequest request = new BackfillRequest(this, rowsToCompute, anchors, this.expandCancellationSource.Token);
        Task.Run(request.Execute);
    }

    /// <summary>扫描进度事件（后台线程触发）：过滤自己的根目录后把进度文本投递到界面线程。</summary>
    /// <param name="progress">进度快照。</param>
    private void OnScanProgress(DiskScanService.DiskScanProgress progress)
    {
        if (!this.isForeground || this.closed)
        {
            return;
        }
        string root = this.CurrentRoot();
        if (progress.RootPath != root)
        {
            return;
        }
        string text = DiskViewPanelViewModel.BuildProgressText(progress);
        ProgressTextRequest request = new ProgressTextRequest(this, text, root);
        Dispatcher.UIThread.Post(request.Apply);
    }

    /// <summary>扫描完成事件（后台线程或请求线程触发）：只在台前且根目录一致时应用结果。</summary>
    /// <param name="result">完成结果。</param>
    private void OnScanCompleted(DiskScanService.DiskScanResult result)
    {
        if (!this.isForeground || this.closed)
        {
            return;
        }
        if (result.RootPath != this.CurrentRoot())
        {
            return;
        }
        CompletedRequest request = new CompletedRequest(this, result);
        Dispatcher.UIThread.Post(request.Apply);
    }

    /// <summary>把共享扫描服务的完成结果克隆后应用到本视图的行集合。</summary>
    /// <param name="result">完成结果。</param>
    private void ApplyCompleted(DiskScanService.DiskScanResult result)
    {
        if (this.closed || !this.isForeground || result.RootPath != this.CurrentRoot())
        {
            return;
        }
        this.Rows.Clear();
        foreach (DiskRow row in result.Rows)
        {
            this.Rows.Add(row.Clone());
        }
        this.treemapNavigationPath.Clear();
        this.treemapChildCache.Clear();
        this.treemapDirectoryError = string.Empty;
        this.treemapRefreshing = false;
        this.treemapHasCompletedRoot = true;
        this.treemapLastScanFailed = result.Failed;
        this.treemapFailureText = result.Failed ? result.SummaryText : string.Empty;
        if (this.sortField.Length > 0)
        {
            this.ReapplySort();
        }
        this.SummaryText = result.SummaryText;
        this.RestoreExpandedState();
        this.RefreshTreemap();
    }

    /// <summary>展开目录：置展开标记后在后台枚举一层子项，再回填到界面。</summary>
    /// <param name="row">要展开的目录行。</param>
    private void ExpandRow(DiskRow row)
    {
        row.IsExpanded = true;
        this.EnsureChildrenLoaded(row, false);
    }

    /// <summary>矩形图下钻只取直接子行；不改变列表展开状态，也不向可见列表插入后代。</summary>
    private void EnsureTreemapChildrenLoaded(DiskRow row)
    {
        if (this.treemapChildCache.ContainsKey(row.FullPath) || this.pendingChildLoadPaths.Contains(row.FullPath))
        {
            return;
        }
        if (row.Children.Count > 0)
        {
            this.treemapChildCache[row.FullPath] = new List<DiskRow>(row.Children);
            return;
        }
        this.EnsureChildrenLoaded(row, true);
    }

    /// <summary>枚举一层子项；treemapOnly 时结果只进入矩形图缓存，不影响列表。</summary>
    private void EnsureChildrenLoaded(DiskRow row, bool treemapOnly)
    {
        if (!treemapOnly)
        {
            row.IsExpanded = true;
        }
        this.pendingProbePaths.Add(row.FullPath);
        this.pendingChildLoadPaths.Add(row.FullPath);
        CancellationToken token = this.expandCancellationSource.Token;
        LoadChildrenRequest request = new LoadChildrenRequest(this, row, token)
        {
            TreemapOnly = treemapOnly,
        };
        UiLogger.Log("磁盘视图", treemapOnly ? "矩形图加载直接子项：路径=" + row.FullPath : "展开目录：路径=" + row.FullPath);
        Task.Run(request.Execute);
    }

    /// <summary>收起目录：清除展开标记并移除其全部后代行。</summary>
    /// <param name="row">要收起的目录行。</param>
    private void CollapseRow(DiskRow row)
    {
        row.IsExpanded = false;
        this.ClearChildrenTree(row);
        int index = this.Rows.IndexOf(row);
        if (index >= 0)
        {
            int descendants = this.CountDescendants(index);
            for (int count = 0; count < descendants; count++)
            {
                this.Rows.RemoveAt(index + 1);
            }
        }
        UiLogger.Log("磁盘视图", "收起目录：路径=" + row.FullPath);
    }

    /// <summary>递归清空行的子行记录。</summary>
    /// <param name="row">目标行。</param>
    private void ClearChildrenTree(DiskRow row)
    {
        foreach (DiskRow child in row.Children)
        {
            this.ClearChildrenTree(child);
        }
        row.Children.Clear();
    }

    /// <summary>统计某行之后紧跟着的后代行数量（层级大于该行的连续行）。</summary>
    /// <param name="index">该行在集合中的位置。</param>
    /// <returns>后代行数量。</returns>
    private int CountDescendants(int index)
    {
        int level = this.Rows[index].Level;
        int descendants = 0;
        for (int position = index + 1; position < this.Rows.Count && this.Rows[position].Level > level; position++)
        {
            descendants++;
        }
        return descendants;
    }

    /// <summary>把后台枚举到的子行应用到界面，并启动子目录大小回填。</summary>
    /// <param name="request">加载请求（含子行列表与错误）。</param>
    private void ApplyChildren(LoadChildrenRequest request)
    {
        if (this.closed)
        {
            return;
        }
        DiskRow parent = request.Parent;
        if (request.Token.IsCancellationRequested)
        {
            // 取消时待探测集合已随取消操作清空，这里不能再动，避免误删新一轮的标记
            return;
        }
        this.pendingProbePaths.Remove(parent.FullPath);
        this.pendingChildLoadPaths.Remove(parent.FullPath);
        if (request.Error != null || request.Children == null)
        {
            if (!request.TreemapOnly)
            {
                parent.IsExpanded = false;
            }
            if (request.TreemapOnly)
            {
                this.treemapChildCache[parent.FullPath] = new List<DiskRow>();
            }
            if (object.ReferenceEquals(parent, this.TreemapCurrentDirectory))
            {
                this.treemapDirectoryError = "无法列出该目录的直接子项：可能权限不足、路径已失效或网络不可用。"
                    + Environment.NewLine + (request.Error == null ? "扫描服务未返回子项数据。" : request.Error.Message);
                this.RefreshTreemap();
            }
            return;
        }
        if (!request.TreemapOnly && !parent.IsExpanded)
        {
            return;
        }
        int parentIndex = this.Rows.IndexOf(parent);
        if ((!request.TreemapOnly && parentIndex < 0) || parent.Children.Count > 0)
        {
            return;
        }
        List<DiskRow> pending = new List<DiskRow>();
        int insertIndex = parentIndex + 1;
        foreach (DiskRow child in request.Children)
        {
            if (!request.TreemapOnly)
            {
                parent.Children.Add(child);
                this.Rows.Insert(insertIndex, child);
                insertIndex++;
            }
            if (child.IsDirectory && child.IsPendingSize)
            {
                pending.Add(child);
            }
        }
        this.treemapChildCache[parent.FullPath] = new List<DiskRow>(request.Children);
        if (request.TreemapOnly)
        {
            foreach (DiskRow child in request.Children)
            {
                child.Parent = null;
                child.Level = 0;
            }
        }
        if (parent.IsPendingSize)
        {
            pending.Add(parent);
        }
        if (!request.TreemapOnly)
        {
            this.RestoreExpandedState();
        }
        if (object.ReferenceEquals(parent, this.TreemapCurrentDirectory))
        {
            this.RefreshTreemap();
        }
        if (pending.Count == 0)
        {
            return;
        }
        List<DiskRow> anchors = new List<DiskRow>();
        if (parent.IsPendingSize)
        {
            anchors.Add(parent);
        }
        if (request.Children.Count > 0)
        {
            anchors.Add(request.Children[0]);
        }
        foreach (DiskRow row in pending)
        {
            this.pendingProbePaths.Add(row.FullPath);
        }
        BackfillRequest backfill = new BackfillRequest(this, pending, anchors, this.expandCancellationSource.Token);
        Task.Run(backfill.Execute);
    }

    /// <summary>把后台回填的子目录大小应用到界面，并按新大小重排同级分组。</summary>
    /// <param name="request">回填请求（含各行结果）。</param>
    private void ApplyBackfill(BackfillRequest request)
    {
        if (this.closed)
        {
            return;
        }
        bool cancelled = request.Token.IsCancellationRequested;
        for (int index = 0; index < request.Rows.Count; index++)
        {
            DiskRow row = request.Rows[index];
            if (request.Completed[index])
            {
                row.SizeBytes = request.Sizes[index];
                row.SizeText = DiskScanService.FormatSize(request.Sizes[index]);
                row.IsPendingSize = false;
            }
            else if (request.Failed[index])
            {
                row.SizeText = "无法统计";
                row.IsPendingSize = false;
            }
            if (!cancelled)
            {
                this.pendingProbePaths.Remove(row.FullPath);
            }
        }
        if (cancelled)
        {
            return;
        }
        foreach (DiskRow anchor in request.Anchors)
        {
            this.ReorderChildrenGroup(anchor);
        }
        if (this.isTreemapMode)
        {
            this.RefreshTreemap();
        }
        // 回填完成后把新记录的目录大小与修改时间持久化，下次启动可直接复用
        this.scanService.SaveSnapshot();
    }

    /// <summary>
    /// 把锚点所在行的同级连续分组按「目录在前、大小降序」重新排序；
    /// 分组内有已展开且带子行的行时会打乱其子行位置，此时跳过本次重排。
    /// </summary>
    /// <param name="anchor">分组内的任意一行。</param>
    private void ReorderChildrenGroup(DiskRow anchor)
    {
        int anchorIndex = this.Rows.IndexOf(anchor);
        if (anchorIndex < 0)
        {
            return;
        }
        DiskRow? parent = anchor.Parent;
        int start = anchorIndex;
        while (start > 0 && object.ReferenceEquals(this.Rows[start - 1].Parent, parent))
        {
            start--;
        }
        int end = anchorIndex;
        while (end + 1 < this.Rows.Count && object.ReferenceEquals(this.Rows[end + 1].Parent, parent))
        {
            end++;
        }
        int count = end - start + 1;
        if (count <= 1)
        {
            return;
        }
        for (int index = start; index <= end; index++)
        {
            DiskRow row = this.Rows[index];
            if (row.IsExpanded && row.Children.Count > 0)
            {
                return;
            }
        }
        List<DiskRow> group = new List<DiskRow>(count);
        for (int index = start; index <= end; index++)
        {
            group.Add(this.Rows[index]);
        }
        group.Sort(this.CompareDiskRows);
        for (int index = 0; index < count; index++)
        {
            this.Rows[start + index] = group[index];
        }
    }

    /// <summary>在后台读取驱动器列表（此电脑视图，仅读容量，不进行目录扫描）。</summary>
    private void BeginLoadDrives()
    {
        Task.Run(new Action(this.LoadDrives));
    }

    /// <summary>后台枚举全部驱动器并构建行，完成后投递到界面线程。</summary>
    private void LoadDrives()
    {
        try
        {
            List<DiskRow> rows = new List<DiskRow>();
            DriveInfo[] drives = DriveInfo.GetDrives();
            foreach (DriveInfo drive in drives)
            {
                DiskRow row = DiskViewPanelViewModel.BuildDriveRow(drive);
                this.RecordDriveMtime(row);
                rows.Add(row);
            }
            string summary = "扫描完成：此电脑，共 " + rows.Count + " 个驱动器（读取驱动器容量，未进行目录扫描）";
            DriveRowsApplyRequest request = new DriveRowsApplyRequest(this, rows, summary);
            Dispatcher.UIThread.Post(request.Apply);
        }
        catch (Exception exception)
        {
            UiLogger.LogError("磁盘视图", "读取驱动器列表失败", exception);
            DriveRowsApplyRequest request = new DriveRowsApplyRequest(this, new List<DiskRow>(), "扫描失败：" + exception.Message);
            Dispatcher.UIThread.Post(request.Apply);
        }
    }

    /// <summary>把后台读到的驱动器行应用到界面；根目录已切走时丢弃过期结果。</summary>
    /// <param name="rows">驱动器行列表。</param>
    /// <param name="summary">摘要文本。</param>
    private void ApplyDriveRows(List<DiskRow> rows, string summary)
    {
        if (this.closed || this.CurrentRoot().Length != 0)
        {
            return;
        }
        if (this.Rows.Count == 0)
        {
            foreach (DiskRow row in rows)
            {
                this.Rows.Add(row);
            }
            if (this.sortField.Length > 0)
            {
                this.ReapplySort();
            }
        }
        else
        {
            // 重新进入台前后：只合并刷新驱动器容量，保留已展开的树与子行，不重建列表
            this.MergeDriveRows(rows);
        }
        this.SummaryText = summary;
        this.treemapRefreshing = false;
        this.treemapHasCompletedRoot = true;
        this.treemapLastScanFailed = summary.StartsWith("扫描失败：", StringComparison.Ordinal);
        this.treemapFailureText = this.treemapLastScanFailed ? summary : string.Empty;
        this.RefreshTreemap();
    }

    /// <summary>台前周期里直接刷新此电脑视图的驱动器容量（仅读 DriveInfo，成本极低）。</summary>
    private void UpdateDriveRows()
    {
        if (this.closed || !this.isForeground || this.CurrentRoot().Length != 0)
        {
            return;
        }
        try
        {
            List<DiskRow> freshRows = new List<DiskRow>();
            DriveInfo[] drives = DriveInfo.GetDrives();
            foreach (DriveInfo drive in drives)
            {
                freshRows.Add(DiskViewPanelViewModel.BuildDriveRow(drive));
            }
            this.MergeDriveRows(freshRows);
            this.RefreshTreemap();
        }
        catch (Exception exception)
        {
            UiLogger.LogError("磁盘视图", "刷新驱动器容量失败", exception);
        }
    }

    /// <summary>
    /// 把新的驱动器行合并进当前列表：按路径原地更新容量等字段、追加新出现的盘、
    /// 移除消失的盘及其子行；已存在的驱动器行保留展开状态与子行。
    /// </summary>
    /// <param name="freshRows">后台新构建的驱动器行。</param>
    private void MergeDriveRows(List<DiskRow> freshRows)
    {
        HashSet<string> seen = new HashSet<string>();
        foreach (DiskRow fresh in freshRows)
        {
            seen.Add(fresh.FullPath);
            DiskRow? existing = null;
            foreach (DiskRow row in this.Rows)
            {
                if (row.Parent == null && row.FullPath == fresh.FullPath)
                {
                    existing = row;
                    break;
                }
            }
            if (existing != null)
            {
                existing.SizeBytes = fresh.SizeBytes;
                existing.SizeText = fresh.SizeText;
                existing.FreeText = fresh.FreeText;
                existing.FreeBytes = fresh.FreeBytes;
                existing.UsageText = fresh.UsageText;
                existing.UsagePercent = fresh.UsagePercent;
                existing.FileSystemText = fresh.FileSystemText;
                this.RecordDriveMtime(existing);
            }
            else
            {
                this.RecordDriveMtime(fresh);
                this.Rows.Add(fresh);
            }
        }
        for (int index = this.Rows.Count - 1; index >= 0; index--)
        {
            DiskRow row = this.Rows[index];
            if (row.Parent == null && row.EntryTypeText == "驱动器" && !seen.Contains(row.FullPath))
            {
                int descendants = this.CountDescendants(index);
                for (int count = 0; count < descendants; count++)
                {
                    this.Rows.RemoveAt(index + 1);
                }
                this.Rows.RemoveAt(index);
            }
        }
        if (this.sortField.Length > 0)
        {
            this.ReapplySort();
        }
    }

    /// <summary>把驱动器根目录的修改时间记入快照，供已展开驱动器行的台前探测比较。</summary>
    /// <param name="row">驱动器行。</param>
    private void RecordDriveMtime(DiskRow row)
    {
        try
        {
            long lastWriteTicks = Directory.GetLastWriteTimeUtc(row.FullPath).Ticks;
            this.scanService.RecordDirectoryMtime(row.FullPath, lastWriteTicks, row.SizeBytes);
        }
        catch (Exception)
        {
            // 驱动器不可访问时跳过记录，探测会保持静默
        }
    }

    /// <summary>构建一行驱动器数据（容量、剩余、使用率与文件系统）。</summary>
    /// <param name="drive">驱动器信息。</param>
    /// <returns>驱动器行。</returns>
    private static DiskRow BuildDriveRow(DriveInfo drive)
    {
        long totalBytes = 0;
        long freeBytes = 0;
        try
        {
            totalBytes = drive.TotalSize;
            freeBytes = drive.AvailableFreeSpace;
        }
        catch (Exception)
        {
            // 驱动器不可访问时忽略容量信息
        }
        long usedBytes = totalBytes - freeBytes;
        DiskRow row = new DiskRow();
        row.Name = drive.Name;
        row.FullPath = drive.Name;
        row.EntryTypeText = "驱动器";
        row.IsDirectory = true;
        row.SizeBytes = usedBytes;
        row.SizeText = DiskScanService.FormatSize(usedBytes) + " / " + DiskScanService.FormatSize(totalBytes);
        if (totalBytes > 0)
        {
            row.FreeText = DiskScanService.FormatSize(freeBytes);
            row.FreeBytes = freeBytes;
            row.UsagePercent = usedBytes * 100D / totalBytes;
            row.UsageText = row.UsagePercent.ToString("F1") + "%";
        }
        try
        {
            row.FileSystemText = drive.DriveFormat;
        }
        catch (Exception)
        {
            // 无介质或不可访问的驱动器取不到文件系统，保持占位符
            row.FileSystemText = "—";
        }
        return row;
    }

    /// <summary>释放当前根目录的扫描订阅（没有订阅时不做事）。</summary>
    private void ReleaseCurrentScan()
    {
        if (this.subscribedRoot.Length == 0)
        {
            return;
        }
        this.scanService.ReleaseScan(this.subscribedRoot, this.ownerId);
        this.subscribedRoot = string.Empty;
    }

    /// <summary>取消全部在途的展开加载与大小回填，并清空待探测路径集合。</summary>
    private void CancelExpandWork()
    {
        this.expandCancellationSource.Cancel();
        this.expandCancellationSource = new CancellationTokenSource();
        this.pendingProbePaths.Clear();
        this.pendingChildLoadPaths.Clear();
    }

    /// <summary>取当前根目录（去除首尾空白，留空表示此电脑视图）。</summary>
    /// <returns>根目录文本。</returns>
    private string CurrentRoot()
    {
        return this.rootPathInput == null ? string.Empty : this.rootPathInput.Trim();
    }

    /// <summary>触发属性变化通知。</summary>
    /// <param name="propertyName">属性名。</param>
    private void OnPropertyChanged(string propertyName)
    {
        PropertyChangedEventHandler? handler = this.PropertyChanged;
        if (handler != null)
        {
            handler(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    /// <summary>把扫描服务的进度快照转成本视图的进度文本。</summary>
    /// <param name="progress">进度快照。</param>
    /// <returns>进度文本。</returns>
    private static string BuildProgressText(DiskScanService.DiskScanProgress progress)
    {
        string text = "正在扫描 " + progress.RootPath + " …… 已完成 " + progress.FinishedCount + "/" + progress.TotalCount
            + " 项，已统计 " + DiskScanService.FormatSize(progress.CountedBytes);
        if (progress.CurrentName.Length > 0)
        {
            text = text + "，正在统计：" + progress.CurrentName;
        }
        return text;
    }

    /// <summary>一次展开加载：后台枚举父行的一层子项并构建子行，完成后投递回界面线程。</summary>
    private sealed class LoadChildrenRequest
    {
        private readonly DiskViewPanelViewModel owner;
        private readonly DiskRow parent;
        private readonly CancellationToken token;

        public LoadChildrenRequest(DiskViewPanelViewModel owner, DiskRow parent, CancellationToken token)
        {
            this.owner = owner;
            this.parent = parent;
            this.token = token;
        }

        /// <summary>父行（展开目标）。</summary>
        public DiskRow Parent
        {
            get { return this.parent; }
        }

        /// <summary>加载令牌：用于界面应用时判定是否已取消。</summary>
        public CancellationToken Token
        {
            get { return this.token; }
        }

        /// <summary>是否仅供矩形图使用；为 true 时不改变列表展开状态和可见行集合。</summary>
        public bool TreemapOnly { get; init; }

        /// <summary>枚举得到的子行列表；失败时为空。</summary>
        public List<DiskRow>? Children { get; private set; }

        /// <summary>加载失败的异常；成功时为空。</summary>
        public Exception? Error { get; private set; }

        /// <summary>后台执行：枚举一层子项、构建子行并排序，最后投递到界面线程。</summary>
        public void Execute()
        {
            try
            {
                IReadOnlyList<DiskEntry> entries = this.owner.diskUsageProvider.GetTopLevelEntries(this.parent.FullPath);
                if (this.token.IsCancellationRequested)
                {
                    // 已取消：待探测集合随取消操作清空，不再投递
                    return;
                }
                List<DiskRow> children = new List<DiskRow>();
                foreach (DiskEntry entry in entries)
                {
                    DiskRow child = new DiskRow();
                    child.Name = entry.Name;
                    child.FullPath = entry.FullPath;
                    child.IsDirectory = entry.EntryType == DiskEntryKind.Directory;
                    child.Level = this.parent.Level + 1;
                    child.Parent = this.parent;
                    child.EntryTypeText = child.IsDirectory ? "目录" : "文件";
                    if (child.IsDirectory)
                    {
                        child.SizeText = "计算中……";
                        child.IsPendingSize = true;
                    }
                    else
                    {
                        child.SizeBytes = entry.SizeBytes;
                        child.SizeText = DiskScanService.FormatSize(entry.SizeBytes);
                    }
                    children.Add(child);
                }
                children.Sort(this.owner.CompareDiskRows);
                this.Children = children;
            }
            catch (Exception exception)
            {
                this.Error = exception;
                UiLogger.LogError("磁盘视图", "展开目录失败：路径=" + this.parent.FullPath, exception);
            }
            Dispatcher.UIThread.Post(this.Apply);
        }

        /// <summary>界面线程入口：交给视图应用子行。</summary>
        public void Apply()
        {
            this.owner.ApplyChildren(this);
        }
    }

    /// <summary>一批目录大小回填：并行统计各行大小，完成后一次性回填并重排同级分组。</summary>
    private sealed class BackfillRequest
    {
        private readonly DiskViewPanelViewModel owner;
        private readonly List<DiskRow> rows;
        private readonly List<DiskRow> anchors;
        private readonly CancellationToken token;
        private readonly long[] sizes;
        private readonly bool[] completed;
        private readonly bool[] failed;

        public BackfillRequest(DiskViewPanelViewModel owner, List<DiskRow> rows, List<DiskRow> anchors, CancellationToken token)
        {
            this.owner = owner;
            this.rows = rows;
            this.anchors = anchors;
            this.token = token;
            this.sizes = new long[rows.Count];
            this.completed = new bool[rows.Count];
            this.failed = new bool[rows.Count];
        }

        /// <summary>待回填的行列表。</summary>
        public List<DiskRow> Rows
        {
            get { return this.rows; }
        }

        /// <summary>回填完成后需要重排的同级分组锚点。</summary>
        public List<DiskRow> Anchors
        {
            get { return this.anchors; }
        }

        /// <summary>回填令牌。</summary>
        public CancellationToken Token
        {
            get { return this.token; }
        }

        /// <summary>各行统计结果（与 Rows 一一对应）。</summary>
        public long[] Sizes
        {
            get { return this.sizes; }
        }

        /// <summary>各行是否统计成功。</summary>
        public bool[] Completed
        {
            get { return this.completed; }
        }

        /// <summary>各行是否统计失败。</summary>
        public bool[] Failed
        {
            get { return this.failed; }
        }

        /// <summary>后台执行：并行统计各行大小，无论成败都把结果投递回界面线程。</summary>
        public void Execute()
        {
            try
            {
                ParallelOptions options = new ParallelOptions();
                options.MaxDegreeOfParallelism = Environment.ProcessorCount;
                options.CancellationToken = this.token;
                Parallel.For(0, this.rows.Count, options, this.ComputeOne);
            }
            catch (OperationCanceledException)
            {
                UiLogger.Log("磁盘视图", "子目录大小回填已取消（视图已离开台前或已切换根目录）");
            }
            catch (Exception exception)
            {
                UiLogger.LogError("磁盘视图", "子目录大小回填失败", exception);
            }
            finally
            {
                Dispatcher.UIThread.Post(this.Apply);
            }
        }

        /// <summary>统计单个目录的大小：经共享服务单飞，同路径并发回填只实际扫描一次。</summary>
        /// <param name="index">行序号。</param>
        private void ComputeOne(int index)
        {
            DiskRow row = this.rows[index];
            try
            {
                long sizeBytes = this.owner.scanService.ComputeSizeShared(row.FullPath, this.token);
                this.sizes[index] = sizeBytes;
                this.completed[index] = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                this.failed[index] = true;
                UiLogger.LogError("磁盘视图", "统计子目录失败：路径=" + row.FullPath, exception);
            }
        }

        /// <summary>界面线程入口：交给视图回填结果。</summary>
        public void Apply()
        {
            this.owner.ApplyBackfill(this);
        }
    }

    /// <summary>把一条进度文本在界面线程上应用到摘要栏（过期时丢弃）。</summary>
    private sealed class ProgressTextRequest
    {
        private readonly DiskViewPanelViewModel owner;
        private readonly string text;
        private readonly string root;

        public ProgressTextRequest(DiskViewPanelViewModel owner, string text, string root)
        {
            this.owner = owner;
            this.text = text;
            this.root = root;
        }

        /// <summary>界面线程入口：校验视图状态后更新摘要文本。</summary>
        public void Apply()
        {
            if (this.owner.closed || !this.owner.isForeground || this.owner.CurrentRoot() != this.root)
            {
                return;
            }
            this.owner.SummaryText = this.text;
            this.owner.UpdateTreemapStatus();
        }
    }

    /// <summary>把一条扫描完成结果在界面线程上应用到行集合（过期时丢弃）。</summary>
    private sealed class CompletedRequest
    {
        private readonly DiskViewPanelViewModel owner;
        private readonly DiskScanService.DiskScanResult result;

        public CompletedRequest(DiskViewPanelViewModel owner, DiskScanService.DiskScanResult result)
        {
            this.owner = owner;
            this.result = result;
        }

        /// <summary>界面线程入口：校验视图状态后应用结果。</summary>
        public void Apply()
        {
            this.owner.ApplyCompleted(this.result);
        }
    }

    /// <summary>把后台读取的驱动器行在界面线程上应用到行集合。</summary>
    private sealed class DriveRowsApplyRequest
    {
        private readonly DiskViewPanelViewModel owner;
        private readonly List<DiskRow> rows;
        private readonly string summary;

        public DriveRowsApplyRequest(DiskViewPanelViewModel owner, List<DiskRow> rows, string summary)
        {
            this.owner = owner;
            this.rows = rows;
            this.summary = summary;
        }

        /// <summary>界面线程入口：应用驱动器行与摘要。</summary>
        public void Apply()
        {
            this.owner.ApplyDriveRows(this.rows, this.summary);
        }
    }
}

/// <summary>磁盘视图列表的一行：文件或目录的占用统计，支持树形层级展开。</summary>
public class DiskRow : INotifyPropertyChanged
{
    private string name = string.Empty;
    private string sizeText = string.Empty;
    private long sizeBytes;
    private bool isExpanded;
    private int level;

    /// <summary>条目显示名称（重命名后就地更新并通知界面刷新该行）。</summary>
    public string Name
    {
        get { return this.name; }
        set
        {
            this.name = value;
            this.OnPropertyChanged(nameof(this.Name));
        }
    }

    /// <summary>条目完整路径。</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>条目类型文本：驱动器、目录或文件。</summary>
    public string EntryTypeText { get; set; } = string.Empty;

    /// <summary>剩余可用空间文本；非驱动器行显示占位符。</summary>
    public string FreeText { get; set; } = "—";

    /// <summary>剩余可用空间字节数（非驱动器行为 0，排序使用）。</summary>
    public long FreeBytes { get; set; }

    /// <summary>已用空间占比文本（如 82.7%）；非驱动器行显示占位符。</summary>
    public string UsageText { get; set; } = "—";

    /// <summary>已用空间占比数值（0 到 100，非驱动器行为 0，排序使用）。</summary>
    public double UsagePercent { get; set; }

    /// <summary>文件系统格式（如 NTFS）；非驱动器行显示占位符。</summary>
    public string FileSystemText { get; set; } = "—";

    /// <summary>是否为目录（驱动器也视为目录，可展开）。</summary>
    public bool IsDirectory { get; set; }

    /// <summary>父行；根层行为空。</summary>
    public DiskRow? Parent { get; set; }

    /// <summary>目录大小是否仍在统计中（显示「计算中……」占位）。</summary>
    public bool IsPendingSize { get; set; }

    /// <summary>直接子行列表（仅展开过的目录才有内容）。</summary>
    public List<DiskRow> Children { get; } = new List<DiskRow>();

    /// <summary>占用字节数。</summary>
    public long SizeBytes
    {
        get { return this.sizeBytes; }
        set
        {
            this.sizeBytes = value;
            this.OnPropertyChanged(nameof(this.SizeBytes));
        }
    }

    /// <summary>格式化后的大小文本。</summary>
    public string SizeText
    {
        get { return this.sizeText; }
        set
        {
            this.sizeText = value;
            this.OnPropertyChanged(nameof(this.SizeText));
        }
    }

    /// <summary>树形层级：0 为根层，每展开一层加 1。</summary>
    public int Level
    {
        get { return this.level; }
        set
        {
            this.level = value;
            this.OnPropertyChanged(nameof(this.Level));
            this.OnPropertyChanged(nameof(this.IndentMargin));
        }
    }

    /// <summary>是否已展开（仅目录行有意义）。</summary>
    public bool IsExpanded
    {
        get { return this.isExpanded; }
        set
        {
            this.isExpanded = value;
            this.OnPropertyChanged(nameof(this.IsExpanded));
            this.OnPropertyChanged(nameof(this.ExpandGlyph));
        }
    }

    /// <summary>名称列缩进：每层 16 像素。</summary>
    public Thickness IndentMargin
    {
        get { return new Thickness(this.level * 16, 0, 0, 0); }
    }

    /// <summary>展开指示符号：目录未展开显示 ▸、已展开显示 ▾，文件为空。</summary>
    public string ExpandGlyph
    {
        get
        {
            if (!this.IsDirectory)
            {
                return string.Empty;
            }
            return this.isExpanded ? "▾" : "▸";
        }
    }

    /// <summary>属性变化通知事件。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>克隆一行（共享扫描服务的结果行由各视图克隆后使用，保证多视图互不干扰）。</summary>
    /// <returns>本行的副本（不含父子关系与展开状态）。</returns>
    public DiskRow Clone()
    {
        DiskRow copy = new DiskRow();
        copy.Name = this.Name;
        copy.FullPath = this.FullPath;
        copy.EntryTypeText = this.EntryTypeText;
        copy.FreeText = this.FreeText;
        copy.FreeBytes = this.FreeBytes;
        copy.UsageText = this.UsageText;
        copy.UsagePercent = this.UsagePercent;
        copy.FileSystemText = this.FileSystemText;
        copy.IsDirectory = this.IsDirectory;
        copy.sizeBytes = this.sizeBytes;
        copy.sizeText = this.sizeText;
        copy.level = this.level;
        return copy;
    }

    /// <summary>触发属性变化通知。</summary>
    /// <param name="propertyName">属性名。</param>
    private void OnPropertyChanged(string propertyName)
    {
        PropertyChangedEventHandler? handler = this.PropertyChanged;
        if (handler != null)
        {
            handler(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
