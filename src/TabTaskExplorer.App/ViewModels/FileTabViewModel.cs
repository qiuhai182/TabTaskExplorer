using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Media;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>
/// 文件视图模式：详细信息、大图标、中图标。
/// </summary>
public enum FileViewMode
{
    Details = 0,         // 详细信息
    List = 1,            // 列表
    ExtraLargeIcons = 2, // 超大图标
    LargeIcons = 3,      // 大图标
    MediumIcons = 4,     // 中图标
    SmallIcons = 5,      // 小图标
    Tile = 6,            // 平铺
    Content = 7,         // 内容
}

/// <summary>请求文件列表显示并滚动到指定条目。</summary>
public sealed class RevealEntryEventArgs : EventArgs
{
    /// <summary>待定位条目的完整路径。</summary>
    public string FullPath { get; }

    /// <summary>条目在当前 VisibleRows 中的序号；-1 表示当前可见列表未找到。</summary>
    public int VisibleIndex { get; }

    public RevealEntryEventArgs(string fullPath, int visibleIndex)
    {
        this.FullPath = fullPath ?? string.Empty;
        this.VisibleIndex = visibleIndex;
    }
}

/// <summary>本地开发工具启动结果；失败时包含可直接展示的中文原因。</summary>
public sealed class DevelopmentToolLaunchResult
{
    public bool Success { get; init; }

    public string Message { get; init; } = string.Empty;

    public string ExecutablePath { get; init; } = string.Empty;

    public static DevelopmentToolLaunchResult Ok(string message, string executablePath)
    {
        return new DevelopmentToolLaunchResult { Success = true, Message = message, ExecutablePath = executablePath };
    }

    public static DevelopmentToolLaunchResult Fail(string message)
    {
        return new DevelopmentToolLaunchResult { Success = false, Message = message };
    }
}

/// <summary>
/// 文件标签页：一个标签对应一个独立的目录浏览上下文（当前路径、历史、排序、搜索、视图模式）。
/// 路径为空字符串时表示"此电脑"根视图，展示全部磁盘分区。
/// 目录枚举在后台线程执行，避免大文件夹冻结界面。
/// </summary>
public class FileTabViewModel : INotifyPropertyChanged, IColumnWidthViewModel, IColumnAutoFitViewModel, ITabView
{
    /// <summary>标签类型标识：文件列表。</summary>
    public virtual string Kind
    {
        get { return TabKinds.File; }
    }

    /// <summary>把文件列表状态写入网页端快照（桌面与网页共用）；位置标签在网页模式改写为桌面专用状态。</summary>
    public virtual void FillSnapshot(DebugTabState tabState)
    {
        TabSnapshotFiller.FillFile(this, tabState);
    }

    private readonly IFileSystemProvider fileSystemProvider;
    private readonly AppSettings appSettings;
    private readonly AppSettingsStore? settingsStore;

    /// <summary>列标识到网格列序号的映射：0 勾选框、1 图标、2 名称、3 修改日期、4 类型、5 大小、6 属性。</summary>
    private static readonly string[] ColumnNames = new string[] { "Select", "Icon", "Name", "Modified", "Type", "Size", "Attributes" };

    /// <summary>默认列宽（像素），与界面文件中的初始列定义保持一致（名称列 3* 上限 560）。</summary>
    private static readonly double[] DefaultColumnWidths = new double[] { 30, 26, 560, 140, 130, 110, 100 };

    /// <summary>按表头实测宽度同步得到的行宽缓存；负值表示按列宽字符串计算。</summary>
    private double measuredContentRowWidth = -1.0;

    /// <summary>压缩包服务：识别压缩包文件并触发预览标签打开请求（与提供者无关，始终可用）。</summary>
    private readonly IArchiveService archiveService;

    /// <summary>磁盘扫描服务：提供目录大小的单飞共享计算与快照复用；远程标签为 null，不做本机回填。</summary>
    private readonly DiskScanService? scanService;

    private readonly List<string> backStack = new List<string>();
    private readonly List<string> forwardStack = new List<string>();
    private List<FileRow> allRows = new List<FileRow>();

    /// <summary>列头临时筛选：列标识 → 勾选的筛选项标识集合；只存内存，刷新或切换目录即清空，不写入配置。</summary>
    private readonly Dictionary<string, HashSet<string>> columnFilters =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

    private string currentPath = string.Empty;
    private string title = "此电脑";
    private string remoteRootTitle = string.Empty;
    private string searchText = string.Empty;
    private string sortField = "Name";
    private bool sortAscending = true;
    private bool canGoBack;
    private bool canGoForward;
    private string summaryText = "正在加载……";
    private string failedTaskWorkspaceId = string.Empty;
    private string failedTaskId = string.Empty;
    private FileViewMode viewMode = FileViewMode.Details;
    private bool showInfoPane;
    private IReadOnlyList<FileRow> visibleRows = new List<FileRow>();

    /// <summary>表头列宽：仅本次运行内有效，重启后恢复界面文件里的默认列宽。</summary>
    private string columnWidths = string.Empty;

    // 后台加载的状态：分代令牌用于丢弃过期的加载结果
    private int loadGeneration;
    private string fetchPath = string.Empty;
    private int fetchGeneration = -1;
    private List<FileRow> fetchedRows = new List<FileRow>();
    private int fetchedGeneration = -1;

    // 已经在界面线程应用到 allRows 的加载分代：必须与 fetchedGeneration 区分，
    // 后者由后台线程先写入、界面行数还没填充，用它判断会误认为“列表已就绪”
    private int appliedGeneration = -1;

    // 系统唤起“在文件夹中显示”挂起的待选中条目：列表加载完成后自动应用
    private string? pendingSelectPath;

    /// <summary>最近一次由外部定位请求成功选中的完整路径；视图切换到该标签时据此补做滚动。</summary>
    public string? SelectedPath { get; private set; }

    /// <summary>用户手动改变选择后清除外部定位锚点，避免切换标签时滚回旧目标。</summary>
    public void ClearSelectedPath()
    {
        this.SelectedPath = null;
    }

    // 目录大小回填：切路径、刷新或关闭标签时取消，只让本订阅者退出共享计算
    private CancellationTokenSource? sizeBackfillCancellation;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>当前目录变化事件（供主窗口记录"最近访问"）。</summary>
    public event EventHandler<string>? PathChanged;

    /// <summary>请求视图把指定完整路径滚动到可见区域；参数为 VisibleRows 中的序号。</summary>
    public event EventHandler<RevealEntryEventArgs>? EntryRevealRequested;

    /// <summary>本地开发工具检测缓存：避免每次菜单绑定都扫描 PATH 与常见安装目录。</summary>
    private static readonly Lazy<LocalDevelopmentToolAvailability> DevelopmentTools =
        new Lazy<LocalDevelopmentToolAvailability>(DetectDevelopmentTools, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>当前目录全部条目（未经过搜索与列头筛选），供列头筛选下拉生成类型等动态选项。</summary>
    public IReadOnlyList<FileRow> AllRows
    {
        get { return this.allRows; }
    }

    /// <summary>当前是否存在生效的列头临时筛选。</summary>
    public bool HasColumnFilter
    {
        get
        {
            foreach (KeyValuePair<string, HashSet<string>> pair in this.columnFilters)
            {
                if (pair.Value.Count > 0)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>生成当前列头筛选的中文摘要，供日志与提示使用。</summary>
    public string DescribeColumnFilters()
    {
        List<string> parts = new List<string>();
        foreach (KeyValuePair<string, HashSet<string>> pair in this.columnFilters)
        {
            if (pair.Value.Count > 0)
            {
                parts.Add(pair.Key + "=[" + string.Join("/", pair.Value) + "]");
            }
        }
        return parts.Count == 0 ? "无筛选" : string.Join("；", parts);
    }

    /// <summary>读取某一列当前勾选的筛选项标识（换行分隔）；无筛选时返回 null。</summary>
    public string? GetColumnFilterSelection(string field)
    {
        if (string.IsNullOrWhiteSpace(field) || !this.columnFilters.TryGetValue(field, out HashSet<string>? selected)
            || selected.Count == 0)
        {
            return null;
        }
        List<string> parts = new List<string>(selected);
        parts.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join("\n", parts);
    }

    /// <summary>设置某一列的临时筛选项：空集合表示清除该列筛选；立即重建可见列表。</summary>
    public void SetColumnFilterOptions(string field, IReadOnlyCollection<string> optionIds)
    {
        if (string.IsNullOrWhiteSpace(field))
        {
            return;
        }
        if (optionIds == null || optionIds.Count == 0)
        {
            this.columnFilters.Remove(field);
        }
        else
        {
            HashSet<string> selected = new HashSet<string>(optionIds, StringComparer.OrdinalIgnoreCase);
            this.columnFilters[field] = selected;
        }
        this.ApplyFilter();
    }

    /// <summary>清除全部列头临时筛选（刷新或切换目录时由加载流程调用）。</summary>
    public void ClearColumnFilters(bool apply = true)
    {
        if (this.columnFilters.Count == 0)
        {
            return;
        }
        this.columnFilters.Clear();
        if (apply)
        {
            this.ApplyFilter();
        }
    }

    /// <summary>界面绑定的条目列表（已经过排序与搜索过滤）。整表替换而非逐项增删，配合虚拟化保证大目录流畅。</summary>
    public IReadOnlyList<FileRow> VisibleRows
    {
        get { return this.visibleRows; }
        private set
        {
            this.visibleRows = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(VisibleRows)));
        }
    }

    /// <summary>关联的连接配置编号；本地标签为空文本。</summary>
    public string AttachedProfileId { get; set; } = string.Empty;

    /// <summary>表头列宽（逗号分隔的像素值）：同时通知表头与行模板两处网格刷新。</summary>
    public string ColumnWidths
    {
        get { return this.columnWidths; }
        set
        {
            this.columnWidths = value ?? string.Empty;
            // 列宽拖动后改由列宽字符串决定行宽，清除布局阶段缓存的实测宽度
            this.measuredContentRowWidth = -1.0;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColumnWidths)));
            // 行内容总宽依赖列宽，列宽变化时同步通知行模板按新总宽收缩热区
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ContentRowWidth)));
        }
    }

    /// <summary>列宽是否处于按表头与可见行内容自适应模式；用户手动拖动后关闭，双击分隔线恢复。</summary>
    public bool AutoFitColumns
    {
        get { return this.appSettings.FileColumnAutoFit; }
    }

    /// <summary>名称列是否显示。</summary>
    public bool ShowNameColumn
    {
        get { return this.IsColumnVisible("Name"); }
    }

    /// <summary>修改日期列是否显示。</summary>
    public bool ShowModifiedColumn
    {
        get { return this.IsColumnVisible("Modified"); }
    }

    /// <summary>类型列是否显示。</summary>
    public bool ShowTypeColumn
    {
        get { return this.IsColumnVisible("Type"); }
    }

    /// <summary>大小列是否显示。</summary>
    public bool ShowSizeColumn
    {
        get { return this.IsColumnVisible("Size"); }
    }

    /// <summary>属性列是否显示。</summary>
    public bool ShowAttributesColumn
    {
        get { return this.IsColumnVisible("Attributes"); }
    }

    /// <summary>紧凑模式：行高与内边距压缩，同屏显示更多条目。</summary>
    public bool IsCompactMode
    {
        get { return this.appSettings.FileCompactMode; }
        set
        {
            if (this.appSettings.FileCompactMode == value)
            {
                return;
            }
            this.appSettings.FileCompactMode = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCompactMode)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowHeight)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowPadding)));
            this.settingsStore?.Save(this.appSettings);
            UiLogger.Log("文件列表", "紧凑模式切换：新状态=" + (value ? "开启" : "关闭") + " 结果=已保存到设置");
        }
    }

    /// <summary>行高：紧凑模式 22 像素，普通模式 28 像素。</summary>
    public double RowHeight
    {
        get { return this.appSettings.FileCompactMode ? 22.0 : 28.0; }
    }

    /// <summary>行内边距：紧凑模式上下各 1 像素。</summary>
    public Thickness RowPadding
    {
        get { return this.appSettings.FileCompactMode ? new Thickness(2, 1) : new Thickness(2, 3); }
    }

    /// <summary>
    /// 行内容实际需要的总宽度：把所有列宽相加得到。
    /// 列表条目行（Border）的命中热区只占这个宽度，右侧超出部分归背景，
    /// 这样行内的高亮、右键菜单、双击只作用于内容列覆盖到的区域；
    /// 右侧留白处右键弹当前文件夹菜单，双击返回上一级。
    /// </summary>
    public double ContentRowWidth
    {
        get
        {
            if (this.measuredContentRowWidth > 0.0)
            {
                return this.measuredContentRowWidth;
            }
            double total = 0.0;
            if (!string.IsNullOrEmpty(this.columnWidths))
            {
                string[] parts = this.columnWidths.Split(',');
                for (int index = 0; index < parts.Length; index++)
                {
                    double parsed;
                    if (double.TryParse(parts[index], out parsed) && parsed > 0.0)
                    {
                        total += parsed;
                    }
                }
            }
            if (total <= 0.0)
            {
                for (int index = 0; index < DefaultColumnWidths.Length; index++)
                {
                    total += DefaultColumnWidths[index];
                }
            }
            return total;
        }
        set
        {
            if (value > 0.0 && Math.Abs(value - this.measuredContentRowWidth) > 0.5)
            {
                this.measuredContentRowWidth = value;
                this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ContentRowWidth)));
            }
        }
    }

    /// <summary>切换指定列的显示状态；隐藏列宽置 0，显示时恢复默认列宽。</summary>
    public void SetColumnVisible(string columnName, bool visible)
    {
        int columnIndex = Array.IndexOf(ColumnNames, columnName);
        // 名称列是文件列表的必备列，任何设置入口都不能把它隐藏
        if (columnIndex < 2 || (columnName == "Name" && !visible))
        {
            return;
        }
        List<string> columns = this.ReadVisibleColumns();
        bool changed;
        if (visible)
        {
            changed = columns.Contains(columnName) == false;
            if (changed)
            {
                columns.Add(columnName);
            }
        }
        else
        {
            changed = columns.Contains(columnName);
            columns.Remove(columnName);
        }
        if (!changed)
        {
            return;
        }
        this.appSettings.FileVisibleColumns = string.Join(",", columns);
        this.NormalizeColumnWidths();
        this.ColumnWidths = this.columnWidths;
        this.NotifyColumnLayoutChanged();
        this.settingsStore?.Save(this.appSettings);
        UiLogger.Log("文件列表", "列显示切换：列=" + columnName + " 新状态=" + (visible ? "显示" : "隐藏")
            + " 可见列=" + this.appSettings.FileVisibleColumns + " 列宽=" + this.columnWidths
            + " 结果=已保存到设置");
    }

    /// <summary>
    /// 应用完整列配置（网页端与桌面端共用）：可见列、列宽、紧凑模式一次生效，
    /// persist 为真时写回设置；网页端写入后桌面所有文件标签随即刷新。
    /// </summary>
    public void ApplyColumnConfiguration(string visibleColumns, string columnWidths, bool compactMode, bool persist)
    {
        if (!string.IsNullOrWhiteSpace(visibleColumns))
        {
            this.appSettings.FileVisibleColumns = visibleColumns;
        }
        if (columnWidths != null)
        {
            this.columnWidths = columnWidths;
        }
        this.appSettings.FileCompactMode = compactMode;
        this.NormalizeColumnWidths();
        this.appSettings.FileColumnWidths = this.columnWidths;
        this.ColumnWidths = this.columnWidths;
        this.NotifyColumnLayoutChanged();
        if (persist)
        {
            this.settingsStore?.Save(this.appSettings);
        }
    }

    /// <summary>应用共享排序配置：字段与方向立即生效，persist 为真时写回设置。</summary>
    public void ApplySortConfiguration(string field, bool ascending, bool persist)
    {
        if (!IsSupportedSortField(field))
        {
            return;
        }
        this.sortField = field;
        this.sortAscending = ascending;
        this.allRows.Sort(new Comparison<FileRow>(this.CompareRows));
        this.ApplyFilter();
        this.appSettings.FileSortField = field;
        this.appSettings.FileSortAscending = ascending;
        if (persist)
        {
            this.settingsStore?.Save(this.appSettings);
        }
    }

    private static bool IsSupportedSortField(string field)
    {
        return field == "Name" || field == "Modified" || field == "Type" || field == "Size" || field == "Attributes";
    }

    /// <summary>列显示配置变化后通知界面刷新所有列可见性与行高。</summary>
    public void NotifyColumnLayoutChanged()
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowNameColumn)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowModifiedColumn)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowTypeColumn)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowSizeColumn)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowAttributesColumn)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCompactMode)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowHeight)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowPadding)));
    }

    /// <summary>规范化列宽：解析已保存列宽或使用默认值，隐藏列一律置 0，显示列宽度为 0 时恢复默认。</summary>
    private void NormalizeColumnWidths()
    {
        double[] widths = new double[DefaultColumnWidths.Length];
        Array.Copy(DefaultColumnWidths, widths, widths.Length);
        if (!string.IsNullOrEmpty(this.columnWidths))
        {
            string[] parts = this.columnWidths.Split(',');
            for (int index = 0; index < widths.Length && index < parts.Length; index++)
            {
                double parsed;
                if (double.TryParse(parts[index], out parsed) && parsed >= 0)
                {
                    widths[index] = parsed;
                }
            }
        }
        for (int index = 2; index < ColumnNames.Length; index++)
        {
            bool visible = this.IsColumnVisible(ColumnNames[index]);
            if (!visible)
            {
                widths[index] = 0;
            }
            else if (widths[index] <= 0)
            {
                widths[index] = DefaultColumnWidths[index];
            }
        }
        this.columnWidths = ColumnResize.FormatWidths(widths);
    }

    private bool IsColumnVisible(string columnName)
    {
        if (columnName == "Name")
        {
            return true;
        }
        return this.ReadVisibleColumns().Contains(columnName);
    }

    private List<string> ReadVisibleColumns()
    {
        List<string> columns = new List<string>();
        string[] parts = (this.appSettings.FileVisibleColumns ?? string.Empty).Split(',');
        foreach (string part in parts)
        {
            string trimmed = part.Trim();
            if (trimmed.Length > 0 && !columns.Contains(trimmed))
            {
                columns.Add(trimmed);
            }
        }
        return columns;
    }

    /// <summary>当前目录完整路径，空字符串表示此电脑根视图。</summary>
    public virtual string CurrentPath
    {
        get { return this.currentPath; }
        protected set
        {
            this.currentPath = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentPath)));
        }
    }

    /// <summary>远程根目录的标题（连接名称）：远程标签停在根路径时用它，避免显示成「本地磁盘 ()」。</summary>
    public string RemoteRootTitle
    {
        get { return this.remoteRootTitle; }
        set
        {
            this.remoteRootTitle = value ?? string.Empty;
            if (!string.IsNullOrEmpty(this.currentPath))
            {
                string trimmed = this.currentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if ((trimmed.Length == 0 || trimmed == "/") && this.fileSystemProvider is not DefaultFileSystemProvider)
                {
                    this.Title = this.remoteRootTitle.Length == 0 ? "远程根目录" : this.remoteRootTitle;
                }
            }
        }
    }

    /// <summary>标签标题：此电脑、本地磁盘或文件夹名称。</summary>
    public virtual string Title
    {
        get { return this.title; }
        protected set
        {
            this.title = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayTitle)));
        }
    }

    /// <summary>标签条统一显示的标题：网页模式为网页标题，目录模式为目录标题。</summary>
    public virtual string DisplayTitle
    {
        get { return this.Title; }
    }

    /// <summary>当前标签是否处于网页模式（位置标签在网页模式覆盖为 true）。</summary>
    public virtual bool IsWebMode
    {
        get { return false; }
    }

    /// <summary>当前标签是否处于目录模式。</summary>
    public virtual bool IsFileMode
    {
        get { return !this.IsWebMode; }
    }

    /// <summary>当前位置文本：网页模式为完整 URL，目录模式为当前路径。</summary>
    public virtual string LocationText
    {
        get { return this.CurrentPath; }
    }

    /// <summary>由派生类触发属性变更通知（事件只能在声明类内引发）。</summary>
    protected void RaisePropertyChanged(string propertyName)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    /// <summary>搜索关键字，输入时即时过滤当前列表。</summary>
    public string SearchText
    {
        get { return this.searchText; }
        set
        {
            this.searchText = value;
            this.ApplyFilter();
        }
    }

    /// <summary>当前排序字段：Name / Modified / Type / Size（供网页端快照与列头高亮）。</summary>
    public string SortField
    {
        get { return this.sortField; }
    }

    /// <summary>排序是否为升序（供网页端快照与列头箭头方向）。</summary>
    public bool SortAscending
    {
        get { return this.sortAscending; }
    }

    /// <summary>是否可以后退。</summary>
    public virtual bool CanGoBack
    {
        get { return this.canGoBack; }
        protected set
        {
            this.canGoBack = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanGoBack)));
        }
    }

    /// <summary>是否可以前进。</summary>
    public virtual bool CanGoForward
    {
        get { return this.canGoForward; }
        protected set
        {
            this.canGoForward = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanGoForward)));
        }
    }

    /// <summary>当前标签是否能作为本机终端/VS Code 的工作目录。远程、压缩包、此电脑根视图均为 false。</summary>
    public bool CanOpenLocalDevelopmentTools
    {
        get
        {
            return this.fileSystemProvider is DefaultFileSystemProvider
                && !string.IsNullOrWhiteSpace(this.currentPath)
                && Directory.Exists(this.currentPath);
        }
    }

    /// <summary>是否检测到可启动的 Windows Terminal、cmd 或 PowerShell。</summary>
    public bool CanOpenTerminal
    {
        get { return CanOpenLocalDevelopmentTools && DevelopmentTools.Value.TerminalPath.Length > 0; }
    }

    /// <summary>是否检测到 Visual Studio Code 且当前是本地目录。</summary>
    public bool CanOpenVsCode
    {
        get { return CanOpenLocalDevelopmentTools && DevelopmentTools.Value.VsCodePath.Length > 0; }
    }

    /// <summary>终端菜单应显示的程序名称；未检测到时为空字符串。</summary>
    public string TerminalToolName
    {
        get { return DevelopmentTools.Value.TerminalName; }
    }

    /// <summary>VS Code 菜单应显示的程序名称；未检测到时为空字符串。</summary>
    public string VsCodeToolName
    {
        get { return DevelopmentTools.Value.VsCodePath.Length > 0 ? "Visual Studio Code" : string.Empty; }
    }

    /// <summary>底部摘要文字：项目数量或提示信息。</summary>
    public virtual string SummaryText
    {
        get { return this.summaryText; }
        internal set
        {
            this.summaryText = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryText)));
        }
    }

    /// <summary>当前视图模式。</summary>
    public FileViewMode ViewMode
    {
        get { return this.viewMode; }
        private set
        {
            this.viewMode = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ViewMode)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDetailsLayout)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIconsLayout)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsListLayout)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTileLayout)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsContentLayout)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRowStyleLayout)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileWidth)));
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileIconSize)));
        }
    }

    /// <summary>是否为详细信息布局。</summary>
    public bool IsDetailsLayout
    {
        get { return this.viewMode == FileViewMode.Details; }
    }

    /// <summary>是否为图标布局（超大 / 大 / 中 / 小图标）。</summary>
    public bool IsIconsLayout
    {
        get
        {
            return this.viewMode == FileViewMode.ExtraLargeIcons
                || this.viewMode == FileViewMode.LargeIcons
                || this.viewMode == FileViewMode.MediumIcons
                || this.viewMode == FileViewMode.SmallIcons;
        }
    }

    /// <summary>是否为列表布局（仅名称列）。</summary>
    public bool IsListLayout
    {
        get { return this.viewMode == FileViewMode.List; }
    }

    /// <summary>是否为平铺布局（图标 + 名称 + 类型两行）。</summary>
    public bool IsTileLayout
    {
        get { return this.viewMode == FileViewMode.Tile; }
    }

    /// <summary>是否为内容布局（名称 + 类型行式展示）。</summary>
    public bool IsContentLayout
    {
        get { return this.viewMode == FileViewMode.Content; }
    }

    /// <summary>是否为行式布局（详细信息 / 列表 / 内容 共用列表控件）。</summary>
    public bool IsRowStyleLayout
    {
        get
        {
            return this.viewMode == FileViewMode.Details
                || this.viewMode == FileViewMode.List
                || this.viewMode == FileViewMode.Content;
        }
    }

    /// <summary>图标模式的磁贴宽度。</summary>
    public double TileWidth
    {
        get
        {
            if (this.viewMode == FileViewMode.ExtraLargeIcons)
            {
                return 220;
            }
            if (this.viewMode == FileViewMode.LargeIcons)
            {
                return 160;
            }
            if (this.viewMode == FileViewMode.SmallIcons)
            {
                return 72;
            }
            if (this.viewMode == FileViewMode.Tile)
            {
                return 120;
            }
            return 112;
        }
    }

    /// <summary>图标模式下缩略图显示边长：按视图模式放大，让图片缩略图尽量填满格子并保持宽高比。</summary>
    public double TileIconSize
    {
        get
        {
            if (this.viewMode == FileViewMode.ExtraLargeIcons)
            {
                return 160;
            }
            if (this.viewMode == FileViewMode.LargeIcons)
            {
                return 112;
            }
            if (this.viewMode == FileViewMode.MediumIcons)
            {
                return 72;
            }
            if (this.viewMode == FileViewMode.SmallIcons)
            {
                return 36;
            }
            if (this.viewMode == FileViewMode.Tile)
            {
                return 72;
            }
            return 48;
        }
    }

    private bool isPinned;

    /// <summary>标签是否被固定（固定后排在标签条最前）。</summary>
    public bool IsPinned
    {
        get { return this.isPinned; }
        set
        {
            this.isPinned = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPinned)));
        }
    }

    /// <summary>是否显示右侧信息窗格。</summary>
    public bool ShowInfoPane
    {
        get { return this.showInfoPane; }
        set
        {
            this.showInfoPane = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowInfoPane)));
        }
    }

    /// <summary>把拖动得到的全像素列宽应用到界面（表头与所有行同时生效），此后以用户拖动为准。</summary>
    /// <param name="widths">按列序号排列的列宽，单位像素。</param>
    public void ApplyColumnWidths(double[] widths)
    {
        this.ColumnWidths = ColumnResize.FormatWidths(widths);
        this.appSettings.FileColumnWidths = this.ColumnWidths;
        this.SetColumnAutoFit(false, false);
        this.settingsStore?.Save(this.appSettings);
    }

    /// <summary>把按内容自适应计算得到的全像素列宽应用到界面，不关闭自适应模式。</summary>
    /// <param name="widths">按列序号排列的列宽，单位像素。</param>
    public void ApplyAutoFitWidths(double[] widths)
    {
        this.ColumnWidths = ColumnResize.FormatWidths(widths);
        this.appSettings.FileColumnWidths = this.ColumnWidths;
        this.settingsStore?.Save(this.appSettings);
    }

    /// <summary>切换列宽自适应模式并通知视图刷新。</summary>
    /// <param name="enabled">是否启用。</param>
    /// <param name="save">是否立即保存设置。</param>
    public void SetColumnAutoFit(bool enabled, bool save)
    {
        if (this.appSettings.FileColumnAutoFit == enabled)
        {
            return;
        }
        this.appSettings.FileColumnAutoFit = enabled;
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AutoFitColumns)));
        if (save)
        {
            this.settingsStore?.Save(this.appSettings);
        }
    }

    /// <summary>双击列分隔线或菜单触发：恢复按表头与当前可见行内容自适应列宽。</summary>
    public void RestoreAutoFitColumnWidths()
    {
        this.SetColumnAutoFit(true, true);
        UiLogger.Log("文件列表", "列宽恢复按内容自适应：结果=已关闭用户拖动列宽，按表头与可见行内容重新计算列宽");
    }

    /// <summary>拖动结束后记录一条包含视图名与全部列宽的纯中文日志。</summary>
    public void LogColumnWidths()
    {
        if (this.columnWidths.Length == 0)
        {
            UiLogger.Log("文件列表", "表头列宽拖动结束：本次没有产生列宽变化，仍为默认列宽");
            return;
        }
        string[] parts = this.columnWidths.Split(',');
        UiLogger.Log("文件列表", "表头列宽拖动完成：列数=" + parts.Length
            + " 调整后列宽=" + this.columnWidths + "像素 结果=已保存到设置");
    }

    public FileTabViewModel(IFileSystemProvider fileSystemProvider, AppSettings appSettings,
        string openPath, DiskScanService? diskScanService, IArchiveService archiveService,
        AppSettingsStore? settingsStore = null)
    {
        this.fileSystemProvider = fileSystemProvider;
        this.appSettings = appSettings;
        this.scanService = diskScanService;
        this.archiveService = archiveService;
        this.settingsStore = settingsStore;
        this.sortField = IsSupportedSortField(appSettings.FileSortField) ? appSettings.FileSortField : "Name";
        this.sortAscending = appSettings.FileSortAscending;
        this.columnWidths = appSettings.FileColumnWidths;
        this.NormalizeColumnWidths();
        this.LoadCore(openPath, true);
    }

    /// <summary>跳转到指定路径并记录历史。</summary>
    public virtual void OpenPath(string path)
    {
        if (path == this.currentPath)
        {
            this.SelectedPath = null;
            this.Refresh();
            return;
        }
        this.SelectedPath = null;
        this.LoadCore(path, true);
    }

    /// <summary>后退到上一个路径。</summary>
    public virtual void GoBack()
    {
        if (this.backStack.Count == 0)
        {
            return;
        }
        int lastIndex = this.backStack.Count - 1;
        string target = this.backStack[lastIndex];
        this.backStack.RemoveAt(lastIndex);
        this.forwardStack.Add(this.currentPath);
        this.LoadCore(target, false);
    }

    /// <summary>前进到下一个路径。</summary>
    public virtual void GoForward()
    {
        if (this.forwardStack.Count == 0)
        {
            return;
        }
        int lastIndex = this.forwardStack.Count - 1;
        string target = this.forwardStack[lastIndex];
        this.forwardStack.RemoveAt(lastIndex);
        this.backStack.Add(this.currentPath);
        this.LoadCore(target, false);
    }

    /// <summary>鼠标后退侧键入口；无历史时返回 false，由视图保持事件未处理，不吞掉系统默认行为。</summary>
    public bool TryGoBack()
    {
        if (!this.CanGoBack || this.backStack.Count == 0)
        {
            UiLogger.Log("导航行为", "鼠标后退被忽略：标签没有后退历史，保持事件未处理");
            return false;
        }

        UiLogger.Log("导航行为", "鼠标后退：出发目录=" + DescribeDirectory(this.currentPath));
        this.GoBack();
        return true;
    }

    /// <summary>鼠标前进侧键入口；无历史时返回 false，不重复发目录枚举请求。</summary>
    public bool TryGoForward()
    {
        if (!this.CanGoForward || this.forwardStack.Count == 0)
        {
            UiLogger.Log("导航行为", "鼠标前进被忽略：标签没有前进历史，保持事件未处理");
            return false;
        }

        UiLogger.Log("导航行为", "鼠标前进：出发目录=" + DescribeDirectory(this.currentPath));
        this.GoForward();
        return true;
    }

    private static string DescribeDirectory(string path)
    {
        return string.IsNullOrEmpty(path) ? "此电脑" : path;
    }

    /// <summary>在当前本地目录打开终端；优先 Windows Terminal，其次 PowerShell、cmd。</summary>
    public DevelopmentToolLaunchResult OpenTerminal()
    {
        if (!this.CanOpenLocalDevelopmentTools)
        {
            const string reason = "终端仅适用于已打开的本机文件夹；远程、压缩包和此电脑根视图不支持。";
            UiLogger.Log("开发工具", "打开终端失败：当前目录=" + DescribeDirectory(this.currentPath) + " 原因=" + reason);
            return DevelopmentToolLaunchResult.Fail(reason);
        }

        LocalDevelopmentToolAvailability tools = DevelopmentTools.Value;
        if (tools.TerminalPath.Length == 0)
        {
            const string reason = "未检测到 Windows Terminal、PowerShell 或 cmd，无法打开终端。";
            UiLogger.Log("开发工具", "打开终端失败：目录=" + this.currentPath + " 原因=" + reason);
            return DevelopmentToolLaunchResult.Fail(reason);
        }

        try
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = tools.TerminalPath,
                WorkingDirectory = this.currentPath,
                UseShellExecute = false,
            };

            // 路径只通过 WorkingDirectory 传递，绝不拼接进命令字符串；wt 也不接收可能含分号的目录参数。
            // PowerShell/cmd 不附加 -Command/set-location，启动时直接继承该工作目录。
            if (tools.TerminalKind == TerminalKind.PowerShell)
            {
                startInfo.ArgumentList.Add("-NoLogo");
            }
            else if (tools.TerminalKind == TerminalKind.CommandPrompt)
            {
                startInfo.ArgumentList.Add("/V:OFF");
            }

            Process? process = Process.Start(startInfo);
            string message = "已在终端中打开：" + this.currentPath;
            UiLogger.Log("开发工具", "打开终端成功：目录=" + this.currentPath + " 程序=" + tools.TerminalPath
                + " 进程号=" + (process?.Id.ToString() ?? "未返回") + " 参数方式=独立参数列表，工作目录单独传递");
            return DevelopmentToolLaunchResult.Ok(message, tools.TerminalPath);
        }
        catch (Exception error)
        {
            string reason = "启动终端失败：" + error.Message;
            UiLogger.LogError("开发工具", "打开终端失败：目录=" + this.currentPath + " 程序=" + tools.TerminalPath, error);
            return DevelopmentToolLaunchResult.Fail(reason);
        }
    }

    /// <summary>在当前本地目录显式打开 Windows cmd 窗口（不受默认终端设置影响）。</summary>
    public DevelopmentToolLaunchResult OpenCmd()
    {
        if (!this.CanOpenLocalDevelopmentTools)
        {
            const string reason = "Windows cmd 仅适用于已打开的本机文件夹；远程、压缩包和此电脑根视图不支持。";
            UiLogger.Log("开发工具", "打开 Windows cmd 失败：当前目录=" + DescribeDirectory(this.currentPath) + " 原因=" + reason);
            return DevelopmentToolLaunchResult.Fail(reason);
        }

        try
        {
            string cmdPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            if (!System.IO.File.Exists(cmdPath))
            {
                cmdPath = "cmd.exe";
            }
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = cmdPath,
                WorkingDirectory = this.currentPath,
                UseShellExecute = false,
            };
            // /K 保持命令提示符窗口打开；工作目录只通过 WorkingDirectory 单独传递，不拼接命令字符串
            startInfo.ArgumentList.Add("/K");
            Process? process = Process.Start(startInfo);
            string message = "已在 Windows cmd 中打开：" + this.currentPath;
            UiLogger.Log("开发工具", "打开 Windows cmd 成功：目录=" + this.currentPath + " 程序=" + cmdPath
                + " 进程号=" + (process?.Id.ToString() ?? "未返回") + " 参数方式=独立参数列表，工作目录单独传递");
            return DevelopmentToolLaunchResult.Ok(message, cmdPath);
        }
        catch (Exception error)
        {
            string reason = "启动 Windows cmd 失败：" + error.Message;
            UiLogger.LogError("开发工具", "打开 Windows cmd 失败：目录=" + this.currentPath + " 程序=cmd.exe", error);
            return DevelopmentToolLaunchResult.Fail(reason);
        }
    }

    /// <summary>用 VS Code 打开指定路径；传入选中条目时打开该文件/文件夹，否则打开当前目录。</summary>
    public DevelopmentToolLaunchResult OpenVsCode(string? targetPath = null)
    {
        if (!this.CanOpenLocalDevelopmentTools)
        {
            const string reason = "VS Code 仅适用于已打开的本机文件夹；远程、压缩包和此电脑根视图不支持。";
            UiLogger.Log("开发工具", "打开 VS Code 失败：当前目录=" + DescribeDirectory(this.currentPath) + " 原因=" + reason);
            return DevelopmentToolLaunchResult.Fail(reason);
        }

        string target = string.IsNullOrWhiteSpace(targetPath) ? this.currentPath : targetPath.Trim();
        if (!Path.IsPathFullyQualified(target))
        {
            target = Path.GetFullPath(Path.Combine(this.currentPath, target));
        }

        if (!string.Equals(target, this.currentPath, StringComparison.OrdinalIgnoreCase)
            && !File.Exists(target) && !Directory.Exists(target))
        {
            string reason = "要交给 VS Code 的路径不存在：" + target;
            UiLogger.Log("开发工具", "打开 VS Code 失败：" + reason);
            return DevelopmentToolLaunchResult.Fail(reason);
        }

        string codePath = DevelopmentTools.Value.VsCodePath;
        if (codePath.Length == 0)
        {
            const string reason = "未检测到 Visual Studio Code。请安装后重试，或确认 Code.exe 位于常见安装目录或 PATH 中。";
            UiLogger.Log("开发工具", "打开 VS Code 失败：目录=" + this.currentPath + " 原因=" + reason);
            return DevelopmentToolLaunchResult.Fail(reason);
        }

        try
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = codePath,
                WorkingDirectory = this.currentPath,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(target);
            Process? process = Process.Start(startInfo);
            UiLogger.Log("开发工具", "打开 VS Code 成功：当前目录=" + this.currentPath + " 目标=" + target
                + " 程序=" + codePath + " 进程号=" + (process?.Id.ToString() ?? "未返回")
                + " 参数方式=ArgumentList 单参数传递");
            return DevelopmentToolLaunchResult.Ok("已用 VS Code 打开：" + target, codePath);
        }
        catch (Exception error)
        {
            string reason = "启动 VS Code 失败：" + error.Message;
            UiLogger.LogError("开发工具", "打开 VS Code 失败：目标=" + target + " 程序=" + codePath, error);
            return DevelopmentToolLaunchResult.Fail(reason);
        }
    }

    private static LocalDevelopmentToolAvailability DetectDevelopmentTools()
    {
        string? terminal = FindTerminal(out TerminalKind kind, out string terminalName);
        string code = FindVsCode();
        UiLogger.Log("开发工具", "本机程序检测完成：终端=" + (terminal ?? "未检测到")
            + " 终端类型=" + kind + " VS Code=" + (code.Length == 0 ? "未检测到" : code));
        return new LocalDevelopmentToolAvailability
        {
            TerminalPath = terminal ?? string.Empty,
            TerminalKind = kind,
            TerminalName = terminalName,
            VsCodePath = code,
        };
    }

    private static string? FindTerminal(out TerminalKind kind, out string name)
    {
        string? windowsTerminal = FindExecutable(new string[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe"),
            "wt.exe",
        });
        if (!string.IsNullOrEmpty(windowsTerminal))
        {
            kind = TerminalKind.WindowsTerminal;
            name = "Windows Terminal";
            return windowsTerminal;
        }

        if (OperatingSystem.IsWindows())
        {
            string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string powerShell = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(powerShell))
            {
                kind = TerminalKind.PowerShell;
                name = "Windows PowerShell";
                return powerShell;
            }

            string commandPrompt = Path.Combine(systemDirectory, "cmd.exe");
            if (File.Exists(commandPrompt))
            {
                kind = TerminalKind.CommandPrompt;
                name = "命令提示符";
                return commandPrompt;
            }
        }

        string? powerShellCrossPlatform = FindExecutable(new string[] { "pwsh", "powershell" });
        if (!string.IsNullOrEmpty(powerShellCrossPlatform))
        {
            kind = TerminalKind.PowerShell;
            name = "PowerShell";
            return powerShellCrossPlatform;
        }

        string? shell = FindExecutable(new string[]
        {
            OperatingSystem.IsMacOS() ? "Terminal" : "x-terminal-emulator",
            "gnome-terminal", "konsole", "xfce4-terminal",
        });
        if (!string.IsNullOrEmpty(shell))
        {
            kind = TerminalKind.Other;
            name = Path.GetFileName(shell);
            return shell;
        }

        kind = TerminalKind.None;
        name = string.Empty;
        return null;
    }

    private static string FindVsCode()
    {
        List<string> candidates = new List<string>();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        candidates.Add(Path.Combine(localAppData, "Programs", "Microsoft VS Code", "Code.exe"));
        candidates.Add(Path.Combine(programFiles, "Microsoft VS Code", "Code.exe"));
        candidates.Add(Path.Combine(programFilesX86, "Microsoft VS Code", "Code.exe"));
        if (!OperatingSystem.IsWindows())
        {
            candidates.Add("/Applications/Visual Studio Code.app/Contents/MacOS/Electron");
            candidates.Add("/usr/bin/code");
            candidates.Add("/usr/local/bin/code");
        }

        foreach (string candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // 个别系统目录不可枚举时继续尝试其他安装位置。
            }
        }

        return FindExecutable(new string[] { OperatingSystem.IsWindows() ? "code.cmd" : "code", "code" }) ?? string.Empty;
    }

    private static string? FindExecutable(IEnumerable<string> candidates)
    {
        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            try
            {
                if (Path.IsPathFullyQualified(candidate) || candidate.Contains(Path.DirectorySeparatorChar)
                    || candidate.Contains(Path.AltDirectorySeparatorChar))
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }

                    continue;
                }

                string? pathEnvironment = Environment.GetEnvironmentVariable("PATH");
                if (string.IsNullOrWhiteSpace(pathEnvironment))
                {
                    continue;
                }

                foreach (string directory in pathEnvironment.Split(Path.PathSeparator))
                {
                    if (string.IsNullOrWhiteSpace(directory))
                    {
                        continue;
                    }

                    string fullPath = Path.Combine(directory.Trim(), candidate);
                    if (File.Exists(fullPath))
                    {
                        return fullPath;
                    }

                    if (OperatingSystem.IsWindows() && !Path.HasExtension(candidate))
                    {
                        // 只返回可由 CreateProcess 直接启动的 exe；code.cmd 等批处理垫片不作为可用入口，
                        // 避免为了启动它再拼接 cmd /c。常见安装目录的 Code.exe 已在上方优先检测。
                        string executableWithExtension = fullPath + ".exe";
                        if (File.Exists(executableWithExtension))
                        {
                            return executableWithExtension;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                UiLogger.Log("开发工具", "检测程序时跳过无效路径：候选=" + candidate + " 原因=" + ex.Message);
            }
        }

        return null;
    }

    private enum TerminalKind
    {
        None,
        WindowsTerminal,
        PowerShell,
        CommandPrompt,
        Other,
    }

    private sealed class LocalDevelopmentToolAvailability
    {
        public string TerminalPath { get; init; } = string.Empty;

        public string TerminalName { get; init; } = string.Empty;

        public TerminalKind TerminalKind { get; init; }

        public string VsCodePath { get; init; } = string.Empty;
    }

    /// <summary>返回上一层目录；已在磁盘根目录时回到此电脑视图，已在压缩包根时停住。</summary>
    public void NavigateUp()
    {
        if (string.IsNullOrEmpty(this.currentPath))
        {
            return;
        }
        ArchiveFileSystemProvider? archiveProvider = this.fileSystemProvider as ArchiveFileSystemProvider;
        if (archiveProvider != null && archiveProvider.IsRoot(this.currentPath))
        {
            // 已在压缩包根：再向上会离开压缩包，虚拟路径无法对应真实目录，停住不动
            return;
        }
        DirectoryInfo? parent = Directory.GetParent(this.currentPath);
        if (parent == null)
        {
            this.OpenPath(string.Empty);
        }
        else
        {
            this.OpenPath(parent.FullName);
        }
    }

    /// <summary>按当前设置重新加载当前目录。</summary>
    public virtual void Refresh()
    {
        this.LoadCore(this.currentPath, false);
    }

    /// <summary>设置视图模式（供查看菜单调用）。</summary>
    public void SetViewMode(FileViewMode mode)
    {
        this.ViewMode = mode;
    }

    /// <summary>切换视图模式：按超大 → 大 → 中 → 小 → 列表 → 平铺 → 内容 → 详细信息 循环。</summary>
    public void CycleViewMode()
    {
        FileViewMode next;
        if (this.viewMode == FileViewMode.Details)
        {
            next = FileViewMode.ExtraLargeIcons;
        }
        else if (this.viewMode == FileViewMode.ExtraLargeIcons)
        {
            next = FileViewMode.LargeIcons;
        }
        else if (this.viewMode == FileViewMode.LargeIcons)
        {
            next = FileViewMode.MediumIcons;
        }
        else if (this.viewMode == FileViewMode.MediumIcons)
        {
            next = FileViewMode.SmallIcons;
        }
        else if (this.viewMode == FileViewMode.SmallIcons)
        {
            next = FileViewMode.List;
        }
        else if (this.viewMode == FileViewMode.List)
        {
            next = FileViewMode.Tile;
        }
        else if (this.viewMode == FileViewMode.Tile)
        {
            next = FileViewMode.Content;
        }
        else
        {
            next = FileViewMode.Details;
        }
        this.ViewMode = next;
    }

    /// <summary>设置排序字段；重复点击同一字段时切换升序降序。</summary>
    public void SetSortField(string field)
    {
        bool ascending = this.sortField == field ? !this.sortAscending : true;
        this.ApplySortConfiguration(field, ascending, true);
    }

    /// <summary>在当前目录下创建新文件夹。</summary>
    public void CreateFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName) || string.IsNullOrEmpty(this.currentPath))
        {
            return;
        }
        try
        {
            this.fileSystemProvider.CreateDirectory(Path.Combine(this.currentPath, folderName));
            this.Refresh();
        }
        catch (Exception error)
        {
            this.SummaryText = "创建文件夹失败：" + error.Message;
        }
    }

    /// <summary>重命名唯一勾选的条目。</summary>
    public void RenameChecked(string newName)
    {
        FileRow? row = this.GetSingleCheckedRow();
        if (row == null || string.IsNullOrWhiteSpace(newName))
        {
            return;
        }
        this.RenameRow(row, newName);
    }

    /// <summary>重命名指定条目。</summary>
    public void RenameRow(FileRow row, string newName)
    {
        try
        {
            this.fileSystemProvider.Rename(row.FullPath, newName);
            this.Refresh();
        }
        catch (Exception error)
        {
            this.SummaryText = "重命名失败：" + error.Message;
        }
    }

    /// <summary>删除全部勾选的条目（Windows 移入回收站）。</summary>
    public void DeleteChecked()
    {
        int deletedCount = 0;
        int failedCount = 0;
        foreach (FileRow row in this.allRows)
        {
            if (!row.IsSelected)
            {
                continue;
            }
            try
            {
                this.fileSystemProvider.Delete(row.FullPath);
                deletedCount++;
            }
            catch
            {
                failedCount++;
            }
        }
        if (failedCount > 0)
        {
            this.SummaryText = "已删除 " + deletedCount + " 项，" + failedCount + " 项删除失败";
        }
        this.Refresh();
    }

    /// <summary>删除单个条目（Windows 移入回收站）。</summary>
    public void DeleteRow(FileRow row)
    {
        try
        {
            this.fileSystemProvider.Delete(row.FullPath);
            this.Refresh();
        }
        catch (Exception error)
        {
            this.SummaryText = "删除失败：" + error.Message;
        }
    }

    /// <summary>执行批量改名计划：entry[0] 为旧路径，entry[1] 为新名称。</summary>
    public void ApplyBatchRenames(List<string[]> renamePlan)
    {
        // 自底向上执行：路径更深（分隔符更多）的先改，避免先改父目录后子路径失效
        renamePlan.Sort(CompareRenameDepth);
        int successCount = 0;
        int failedCount = 0;
        foreach (string[] entry in renamePlan)
        {
            if (entry.Length < 2)
            {
                continue;
            }
            string originalName = Path.GetFileName(entry[0]);
            if (originalName == entry[1])
            {
                continue;
            }
            try
            {
                this.fileSystemProvider.Rename(entry[0], entry[1]);
                successCount++;
            }
            catch
            {
                failedCount++;
            }
        }
        this.SummaryText = "批量改名完成：成功 " + successCount + " 项，失败 " + failedCount + " 项";
        this.Refresh();
    }

    /// <summary>比较两条改名计划的路径深度：分隔符多（更深）的排在前面，实现自底向上执行。</summary>
    private static int CompareRenameDepth(string[] left, string[] right)
    {
        int leftDepth = CountSeparators(left.Length > 0 ? left[0] : string.Empty);
        int rightDepth = CountSeparators(right.Length > 0 ? right[0] : string.Empty);
        return rightDepth.CompareTo(leftDepth);
    }

    /// <summary>统计路径里的分隔符个数，作为路径深度的近似。</summary>
    private static int CountSeparators(string path)
    {
        int count = 0;
        for (int index = 0; index < path.Length; index++)
        {
            if (path[index] == '/' || path[index] == '\\')
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// 为选中路径生成编码转换计划（递归时收集全部后代），
    /// 供桌面对话框预览与网页端预览共用。
    /// </summary>
    /// <param name="paths">选中的完整路径列表。</param>
    /// <param name="recursive">是否递归处理选中目录的全部后代。</param>
    /// <param name="fromCodePage">源编码代码页。</param>
    /// <param name="toCodePage">目标编码代码页。</param>
    /// <returns>转换计划列表（旧路径、新名称、原因）。</returns>
    public List<EncodeConvertEntry> PreviewEncodeConvert(List<string> paths, bool recursive,
        int fromCodePage, int toCodePage)
    {
        List<EncodeConvertEntry> plan = FileNameEncodingConverter.BuildPlan(
            this.fileSystemProvider, paths, recursive, fromCodePage, toCodePage);
        int executableCount = 0;
        foreach (EncodeConvertEntry entry in plan)
        {
            if (entry.Reason.Length == 0
                && entry.NewName != FileNameEncodingConverter.GetEntryName(entry.OldPath))
            {
                executableCount++;
            }
        }
        UiLogger.Log("编码转换", "预览编码转换：路径数=" + paths.Count
            + " 源编码=" + FileNameEncodingConverter.GetEncodingName(fromCodePage)
            + " 目标编码=" + FileNameEncodingConverter.GetEncodingName(toCodePage)
            + " 递归=" + (recursive ? "是" : "否")
            + " 计划条数=" + plan.Count + " 可执行条数=" + executableCount);
        return plan;
    }

    /// <summary>远程文件内容打开请求（仅当提供者支持内容读写时触发），参数为文件完整路径。</summary>
    public event EventHandler<string>? RemoteFileOpenRequested;

    /// <summary>压缩包打开请求：主窗口据此在对应压缩包文件系统上新开预览标签，参数为压缩包完整路径。</summary>
    public event EventHandler<string>? ArchiveOpenRequested;

    /// <summary>
    /// 媒体文件打开请求：主窗口据此新开（或复用）媒体标签，参数为媒体文件完整路径。
    /// 仅当「媒体打开方式」不是「系统默认程序」时触发；图片 / 视频 / 音频统一走这里。
    /// </summary>
    public event EventHandler<string>? MediaOpenRequested;

    /// <summary>远程文件内容访问能力；本地提供者不支持时为 null。</summary>
    public IFileContentAccess? ContentAccess
    {
        get { return this.fileSystemProvider as IFileContentAccess; }
    }

    /// <summary>当前文件系统提供者（IDE 模式据此把当前目录作为工作区，本机 / 远程通用）。</summary>
    public IFileSystemProvider FileSystemProvider
    {
        get { return this.fileSystemProvider; }
    }

    /// <summary>远程权限修改能力；本地提供者不支持时为 null。</summary>
    public IRemotePermissionChanger? PermissionChanger
    {
        get { return this.fileSystemProvider as IRemotePermissionChanger; }
    }

    /// <summary>打开一个条目：文件夹进入目录，远程文件在线编辑，压缩包开预览标签，本地文件用系统默认程序打开。</summary>
    public void OpenEntry(FileRow row)
    {
        if (row.IsDirectory)
        {
            this.OpenPath(row.FullPath);
            return;
        }
        // 远程文件（提供者支持内容读写）双击后进入在线编辑标签
        if (this.ContentAccess != null)
        {
            EventHandler<string>? handler = this.RemoteFileOpenRequested;
            if (handler != null)
            {
                handler(this, row.FullPath);
            }
            return;
        }
        ArchiveFileSystemProvider? archiveProvider = this.fileSystemProvider as ArchiveFileSystemProvider;
        if (archiveProvider != null)
        {
            // 压缩包标签内：压缩包条目再开一层预览标签，其余文件解出临时文件后交给系统程序打开
            if (this.archiveService.IsArchivePath(row.FullPath))
            {
                this.RaiseArchiveOpenRequested(row.FullPath);
                return;
            }
            try
            {
                string tempFile = archiveProvider.ExtractFileToTemp(row.FullPath);
                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.FileName = tempFile;
                startInfo.UseShellExecute = true;
                Process.Start(startInfo);
            }
            catch (Exception error)
            {
                this.SummaryText = "无法打开该文件：" + error.Message;
            }
            return;
        }
        // 普通标签：压缩包文件开预览标签（经魔数校验，防止伪装扩展名的普通文件被误判）
        if (this.archiveService.IsArchivePath(row.FullPath) && this.archiveService.Probe(row.FullPath) != null)
        {
            this.RaiseArchiveOpenRequested(row.FullPath);
            return;
        }
        // 媒体文件：按「媒体打开方式」设置交给内置媒体标签（图片 / 视频 / 音频）；
        // 设置为「系统默认程序」时不触发事件，继续走下方系统打开分支
        MediaKind mediaKind = MediaFormatCatalog.Classify(row.FullPath);
        if (mediaKind != MediaKind.Unknown && MediaFormatCatalog.IsPlayable(row.FullPath))
        {
            string mediaMode = MediaOpenPolicy.ResolveMode(
                this.appSettings.MediaOpenRules, this.appSettings.MediaOpenMode, mediaKind);
            if (mediaMode != MediaOpenModeValues.System)
            {
                EventHandler<string>? mediaHandler = this.MediaOpenRequested;
                if (mediaHandler != null)
                {
                    mediaHandler(this, row.FullPath);
                    return;
                }
            }
        }
        // 本机文件一律交给系统默认程序打开（IDE 模式下的打开方式由 IDE 侧设置决定）。
        // 工作目录显式设为文件所在文件夹，保证批处理和程序里的相对路径、%CD% 与资源管理器双击一致。
        try
        {
            ShellLauncher.OpenFile(row.FullPath);
        }
        catch (Exception error)
        {
            this.SummaryText = "无法打开该文件：" + error.Message;
        }
    }

    /// <summary>
    /// 处理地址栏显式提交的本机路径或命令。
    /// 现有目录仍走原导航；文件按双击规则打开；其余裸命令按 PATH/PATHEXT 启动。
    /// 返回 false 表示输入不是可直接启动的目标，由调用方保留原目录导航行为。
    /// </summary>
    public bool TryOpenAddressInput(string? input, out string message)
    {
        message = string.Empty;
        if (this.fileSystemProvider is not DefaultFileSystemProvider || string.IsNullOrWhiteSpace(input)
            || CommandParser.LooksLikeUrl(input.Trim()))
        {
            return false;
        }

        string expandedInput = ShellLauncher.ExpandPath(input);
        string pathInput = expandedInput.Trim().Trim('"');
        string baseDirectory = Directory.Exists(this.currentPath) ? this.currentPath : Environment.CurrentDirectory;
        try
        {
            if (pathInput.Length > 0)
            {
                // 先按完整输入判断路径，保证含空格且未加引号的目录不会被误拆成命令和参数。
                string fullInputPath = Path.IsPathFullyQualified(pathInput)
                    ? pathInput
                    : Path.GetFullPath(Path.Combine(baseDirectory, pathInput));
                if (Directory.Exists(fullInputPath))
                {
                    // 目录使用解析后的完整路径打开，避免相对路径按进程工作目录而不是当前标签目录解析
                    this.OpenPath(fullInputPath);
                    message = "已打开文件夹：" + fullInputPath;
                    return true;
                }
                if (File.Exists(fullInputPath))
                {
                    // 本机文件统一按双击规则打开：程序与脚本执行，普通文档交系统默认程序，媒体与压缩包走各自的既定入口
                    FileRow fileRow = new FileRow { FullPath = fullInputPath, IsDirectory = false };
                    this.OpenEntry(fileRow);
                    message = "已打开文件：" + fullInputPath;
                    return true;
                }
            }
        }
        catch (ArgumentException)
        {
            // 含命令参数的输入不是合法路径，继续按命令拆分。
        }
        catch (NotSupportedException)
        {
            // 同上。
        }

        try
        {
            ShellLauncher.StartCommand(input, baseDirectory, out string resolvedFileName);
            message = "已启动命令：" + resolvedFileName;
            UiLogger.Log("导航行为", "地址栏启动命令：原始输入=" + input + " 解析目标=" + resolvedFileName
                + " 工作目录=" + baseDirectory + " 结果=已启动");
            return true;
        }
        catch (FileNotFoundException)
        {
            // 找不到的带路径目标保持原有“当作路径跳转”的回退，不额外改变错误路径的处理。
            return false;
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 2 || error.NativeErrorCode == 3)
        {
            // ShellExecute 对未知裸命令同样返回“找不到文件”，此时保留原地址栏行为。
            return false;
        }
        catch (Exception error)
        {
            message = "无法启动命令：" + error.Message;
            this.SummaryText = message;
            UiLogger.LogError("导航行为", "地址栏启动命令失败：输入=" + input + " 工作目录=" + baseDirectory, error);
            return true;
        }
    }

    /// <summary>发出压缩包打开请求（无订阅方时静默忽略）。</summary>
    private void RaiseArchiveOpenRequested(string path)
    {
        EventHandler<string>? handler = this.ArchiveOpenRequested;
        if (handler != null)
        {
            handler(this, path);
        }
    }

    /// <summary>右键"解压到"前置判断：压缩包标签内任意条目可解出，普通标签仅压缩包条目可解。</summary>
    public bool IsExtractableRow(FileRow row)
    {
        if (this.fileSystemProvider is ArchiveFileSystemProvider)
        {
            return true;
        }
        return this.archiveService.IsArchivePath(row.FullPath) && this.archiveService.Probe(row.FullPath) != null;
    }

    /// <summary>
    /// 把指定条目压缩为新压缩包（后台执行，进度显示在摘要栏）；
    /// 目标格式按扩展名自动识别（zip / 7z / tar / tar.gz 等）。
    /// </summary>
    public void CompressSelection(List<FileRow> rows, string archivePath)
    {
        if (rows == null || rows.Count == 0)
        {
            return;
        }
        if (this.fileSystemProvider is ArchiveFileSystemProvider)
        {
            this.SummaryText = "压缩包内条目暂不支持直接压缩，请先解压到普通文件夹再压缩";
            return;
        }
        List<string> sources = new List<string>();
        foreach (FileRow row in rows)
        {
            sources.Add(row.FullPath);
        }

        Progress<ArchiveProgress> progress = new Progress<ArchiveProgress>(delegate (ArchiveProgress report)
        {
            this.SummaryText = report.EntriesTotal > 0
                ? "正在压缩：" + report.EntriesDone + "/" + report.EntriesTotal + " " + report.CurrentEntryName
                : "正在压缩：" + report.CurrentEntryName;
        });
        this.SummaryText = "正在压缩 " + sources.Count + " 个条目……";
        UiLogger.Log("压缩", "开始压缩：目标=" + archivePath + " 源条目数=" + sources.Count);
        Task.Run(delegate
        {
            try
            {
                ArchiveCreateOptions options = new ArchiveCreateOptions();
                this.archiveService.Create(archivePath, sources, options, progress);
                UiLogger.Log("压缩", "压缩完成：目标=" + archivePath);
                Dispatcher.UIThread.Post(delegate
                {
                    this.SummaryText = "已创建压缩包：" + Path.GetFileName(archivePath);
                    this.Refresh();
                });
            }
            catch (Exception error)
            {
                UiLogger.Log("压缩", "压缩失败：目标=" + archivePath + " 原因=" + error.Message);
                Dispatcher.UIThread.Post(delegate
                {
                    this.SummaryText = "压缩失败：" + error.Message;
                });
            }
        });
    }

    /// <summary>
    /// 把选中条目解压到指定真实目录（后台执行，进度显示在摘要栏）：
    /// 普通标签解压选中的压缩包本体；压缩包标签逐条把包内条目解出到目标目录。
    /// </summary>
    public void ExtractSelectionTo(List<FileRow> rows, string targetDirectory)
    {
        if (rows == null || rows.Count == 0)
        {
            return;
        }
        ArchiveFileSystemProvider? archiveProvider = this.fileSystemProvider as ArchiveFileSystemProvider;
        List<string> targets = new List<string>();
        foreach (FileRow row in rows)
        {
            if (archiveProvider != null
                || (this.archiveService.IsArchivePath(row.FullPath) && this.archiveService.Probe(row.FullPath) != null))
            {
                targets.Add(row.FullPath);
            }
        }
        if (targets.Count == 0)
        {
            this.SummaryText = "选中的条目里没有可解压的压缩包";
            return;
        }

        Progress<ArchiveProgress> progress = new Progress<ArchiveProgress>(delegate (ArchiveProgress report)
        {
            this.SummaryText = report.EntriesTotal > 0
                ? "正在解压：" + report.EntriesDone + "/" + report.EntriesTotal + " " + report.CurrentEntryName
                : "正在解压：" + report.CurrentEntryName;
        });
        this.SummaryText = "正在解压到：" + targetDirectory;
        UiLogger.Log("解压", "开始解压：目标目录=" + targetDirectory + " 条目数=" + targets.Count);
        Task.Run(delegate
        {
            int successCount = 0;
            int failedCount = 0;
            string firstError = string.Empty;
            for (int i = 0; i < targets.Count; i++)
            {
                string target = targets[i];
                int displayIndex = i;
                if (archiveProvider == null)
                {
                    // 普通标签：解压整个压缩包到目标目录
                    try
                    {
                        ArchiveExtractOptions options = new ArchiveExtractOptions();
                        options.TargetDirectory = targetDirectory;
                        options.Overwrite = true;
                        this.archiveService.Extract(target, options, progress);
                        successCount++;
                    }
                    catch (Exception error)
                    {
                        failedCount++;
                        if (firstError.Length == 0)
                        {
                            firstError = error.Message;
                        }
                    }
                }
                else
                {
                    // 压缩包标签：包内条目跨界解压到目标目录（保留原名称，同名目录合并）
                    Dispatcher.UIThread.Post(delegate
                    {
                        this.SummaryText = "正在解压：" + (displayIndex + 1) + "/" + targets.Count + " " + Path.GetFileName(target);
                    });
                    try
                    {
                        archiveProvider.Copy(target, targetDirectory);
                        successCount++;
                    }
                    catch (Exception error)
                    {
                        failedCount++;
                        if (firstError.Length == 0)
                        {
                            firstError = error.Message;
                        }
                    }
                }
            }
            UiLogger.Log("解压", "解压结束：目标目录=" + targetDirectory
                + " 成功=" + successCount + " 失败=" + failedCount
                + (firstError.Length > 0 ? " 首个错误=" + firstError : string.Empty));
            Dispatcher.UIThread.Post(delegate
            {
                this.SummaryText = failedCount > 0
                    ? "解压完成：成功 " + successCount + " 项，失败 " + failedCount + " 项（" + firstError + "）"
                    : "解压完成：成功 " + successCount + " 项 → " + targetDirectory;
            });
        });
    }

    /// <summary>返回唯一勾选的条目；没有勾选或勾选多项时返回 null 并提示。</summary>
    public FileRow? GetSingleCheckedRow()
    {
        FileRow? found = this.FindSingleCheckedRow();
        if (found == null)
        {
            int checkedCount = this.GetCheckedRows().Count;
            this.SummaryText = checkedCount == 0 ? "请先勾选一个条目" : "一次只能操作一个条目";
        }
        return found;
    }

    /// <summary>查找唯一勾选的条目，无副作用。</summary>
    public FileRow? FindSingleCheckedRow()
    {
        FileRow? found = null;
        int checkedCount = 0;
        foreach (FileRow row in this.allRows)
        {
            if (row.IsSelected)
            {
                checkedCount++;
                found = row;
            }
        }
        if (checkedCount == 1)
        {
            return found;
        }
        return null;
    }

    /// <summary>获取全部勾选的条目。</summary>
    public List<FileRow> GetCheckedRows()
    {
        List<FileRow> checkedRows = new List<FileRow>();
        foreach (FileRow row in this.allRows)
        {
            if (row.IsSelected)
            {
                checkedRows.Add(row);
            }
        }
        return checkedRows;
    }

    /// <summary>获取全部勾选条目的完整路径（供复制剪切粘贴使用）。</summary>
    public List<string> GetCheckedPaths()
    {
        List<string> paths = new List<string>();
        foreach (FileRow row in this.allRows)
        {
            if (row.IsSelected)
            {
                paths.Add(row.FullPath);
            }
        }
        return paths;
    }

    /// <summary>直接设置底部提示文字。</summary>
    public void ShowMessage(string message)
    {
        this.SummaryText = message;
    }

    /// <summary>任务重试回调：由所属窗口注入（工作区编号, 任务编号）。</summary>
    public Action<string, string>? RetryTaskRequested { get; set; }

    /// <summary>底部摘要旁是否显示「重试失败项」按钮。</summary>
    public bool CanRetryFailedTask
    {
        get { return this.failedTaskId.Length > 0; }
    }

    /// <summary>记录最近一次失败任务，供摘要栏重试按钮使用。</summary>
    public void SetFailedTask(string workspaceId, string taskId)
    {
        this.failedTaskWorkspaceId = workspaceId ?? string.Empty;
        this.failedTaskId = taskId ?? string.Empty;
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.CanRetryFailedTask)));
    }

    /// <summary>清除摘要栏的重试入口。</summary>
    public void ClearFailedTask()
    {
        this.failedTaskWorkspaceId = string.Empty;
        this.failedTaskId = string.Empty;
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(this.CanRetryFailedTask)));
    }

    /// <summary>点击摘要栏「重试失败项」：交给所属窗口重新提交失败任务。</summary>
    public void RetryFailedTask()
    {
        if (this.failedTaskId.Length == 0)
        {
            return;
        }
        string workspaceId = this.failedTaskWorkspaceId;
        string taskId = this.failedTaskId;
        this.ClearFailedTask();
        Action<string, string>? handler = this.RetryTaskRequested;
        if (handler != null)
        {
            handler(workspaceId, taskId);
        }
    }

    /// <summary>清空全部勾选。</summary>
    public void ClearChecked()
    {
        foreach (FileRow row in this.allRows)
        {
            row.IsSelected = false;
        }
    }

    /// <summary>把勾选状态设置为指定路径集合（网页端多选回传用，路径比较不区分大小写）。</summary>
    public void SetCheckedPaths(IReadOnlyCollection<string> paths)
    {
        HashSet<string> lookup = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        foreach (FileRow row in this.allRows)
        {
            row.IsSelected = lookup.Contains(row.FullPath);
        }
    }

    /// <summary>
    /// 系统唤起“在文件夹中显示”：选中指定条目。
    /// 目录列表尚未加载完成时先挂起，待本次加载结果应用后再勾选。
    /// </summary>
    public void SelectEntry(string fullPath)
    {
        this.pendingSelectPath = fullPath;
        bool listIsCurrent = this.appliedGeneration == this.loadGeneration;
        UiLogger.Log("文件标签", "系统唤起选中条目登记：路径=" + fullPath + " 标签路径=" + this.currentPath
            + " 列表已是最新结果=" + listIsCurrent + " 当前行数=" + this.allRows.Count);
        this.TryApplyPendingSelect();
    }

    /// <summary>尝试应用挂起的条目选中：列表已是当前路径的最新结果时立即生效或清除。</summary>
    private void TryApplyPendingSelect()
    {
        string? want = this.pendingSelectPath;
        if (want == null)
        {
            return;
        }
        bool listIsCurrent = this.appliedGeneration == this.loadGeneration;
        foreach (FileRow row in this.allRows)
        {
            if (!string.Equals(row.FullPath, want, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            this.pendingSelectPath = null;
            this.SelectedPath = want;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedPath)));
            int visibleIndexBeforeFilter = IndexOfVisibleRow(row);
            if (visibleIndexBeforeFilter < 0 && this.SearchText.Length > 0)
            {
                // 外部定位不能被用户先前的搜索过滤挡住：清除过滤后目标才会出现在列表中。
                UiLogger.Log("文件标签", "定位目标被当前搜索条件过滤，已清除搜索文本：路径=" + want
                    + " 原搜索文本=" + this.SearchText);
                this.SearchText = string.Empty;
            }

            foreach (FileRow other in this.allRows)
            {
                other.IsSelected = object.ReferenceEquals(other, row);
            }
            this.SummaryText = "已选中 " + row.DisplayName;
            int visibleIndex = this.IndexOfVisibleRow(row);
            this.EntryRevealRequested?.Invoke(this, new RevealEntryEventArgs(want, visibleIndex));
            UiLogger.Log("文件标签", "系统唤起选中条目：路径=" + want + " 标签路径=" + this.currentPath
                + " 可见行序号=" + visibleIndex + " 滚动请求已发送=" + (visibleIndex >= 0));
            return;
        }
        if (listIsCurrent)
        {
            // 列表已是最新结果但没有该条目（文件已不在目录中）：清除挂起，避免污染下次加载
            this.pendingSelectPath = null;
            UiLogger.Log("文件标签", "系统唤起选中条目未找到，本次不选中：路径=" + want
                + " 标签路径=" + this.currentPath + " 当前行数=" + this.allRows.Count
                + " 前三行=" + string.Join(" ; ", SamplePaths(3)));
        }
    }

    /// <summary>查找行在当前过滤结果中的序号。</summary>
    private int IndexOfVisibleRow(FileRow row)
    {
        for (int i = 0; i < this.visibleRows.Count; i++)
        {
            if (object.ReferenceEquals(this.visibleRows[i], row))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>取前 N 行路径样本，供选中失败时的诊断日志定位路径不一致问题。</summary>
    private string SamplePaths(int count)
    {
        StringBuilder builder = new StringBuilder();
        for (int i = 0; i < this.allRows.Count && i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(" ; ");
            }
            builder.Append(this.allRows[i].FullPath);
        }
        return builder.ToString();
    }

    /// <summary>按当前勾选数量刷新摘要栏文字（键盘与鼠标选择后调用）。</summary>
    public void RefreshSelectionSummary()
    {
        int count = this.GetCheckedRows().Count;
        if (count == 0)
        {
            this.SummaryText = this.allRows.Count + " 个项目";
        }
        else
        {
            this.SummaryText = "已选择 " + count + " 个项目（共 " + this.allRows.Count + " 项）";
        }
    }

    /// <summary>全选当前目录全部条目。</summary>
    public void SelectAll()
    {
        foreach (FileRow row in this.allRows)
        {
            row.IsSelected = true;
        }
        if (this.allRows.Count > 0)
        {
            this.SummaryText = "已全选 " + this.allRows.Count + " 个项目";
        }
    }

    /// <summary>同步更新历史与标题，随后把目录枚举派发到后台线程。</summary>
    private void LoadCore(string path, bool recordHistory)
    {
        this.SelectedPath = null;
        if (recordHistory && path != this.currentPath)
        {
            this.backStack.Add(this.currentPath);
            this.forwardStack.Clear();
        }

        // 临时筛选不跨刷新与目录切换保留：每次加载（F5 / 地址栏跳转 / 返回上一级）都恢复全显示
        this.ClearColumnFilters(false);
        this.currentPath = path;
        this.title = GetTitleFor(path);
        this.CanGoBack = this.backStack.Count > 0;
        this.CanGoForward = this.forwardStack.Count > 0;
        this.SummaryText = "正在加载……";
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentPath)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanOpenLocalDevelopmentTools)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanOpenTerminal)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanOpenVsCode)));
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        this.PathChanged?.Invoke(this, path);

        this.fetchPath = path;
        this.CancelSizeBackfill();
        this.fetchGeneration = ++this.loadGeneration;
        Task.Run(new Action(this.FetchInBackground));
    }

    /// <summary>后台线程：枚举目录并排序，完成后回界面线程应用。</summary>
    private void FetchInBackground()
    {
        int generation = this.fetchGeneration;
        string path = this.fetchPath;

        List<FileRow> rows = new List<FileRow>();
        if (string.IsNullOrEmpty(path))
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                rows.Add(FileRow.ForDrive(drive));
            }
        }
        else
        {
            try
            {
                DirectoryListingOptions options = new DirectoryListingOptions();
                options.ShowHiddenFiles = this.appSettings.ShowHiddenFiles;
                foreach (FileEntry entry in this.fileSystemProvider.ListDirectory(path, options))
                {
                    rows.Add(FileRow.FromEntry(entry, this.appSettings.ShowFileExtensions,
                        this.fileSystemProvider is DefaultFileSystemProvider));
                }
            }
            catch (Exception error)
            {
                // 读取失败时展示空列表，界面线程上给出提示；同时把异常写入日志，避免认证/网络失败被静默吞掉
                UiLogger.LogError("文件标签", "读取目录失败：标签标题=" + this.title + " 路径=" + path
                    + " 文件系统提供者=" + this.fileSystemProvider.GetType().Name, error);
            }
        }

        rows.Sort(new Comparison<FileRow>(this.CompareRows));

        this.fetchedRows = rows;
        this.fetchedGeneration = generation;
        Dispatcher.UIThread.Post(new Action(this.ApplyFetchedRows));
    }

    /// <summary>在界面线程上应用后台加载结果；过期分代直接丢弃。</summary>
    private void ApplyFetchedRows()
    {
        if (this.fetchedGeneration != this.loadGeneration)
        {
            return;
        }

        this.allRows = new List<FileRow>(this.fetchedRows);
        this.appliedGeneration = this.loadGeneration;
        this.ApplyFilter();
        this.TryApplyPendingSelect();
        this.StartSizeBackfill();

        if (this.allRows.Count == 0 && !string.IsNullOrEmpty(this.currentPath))
        {
            this.SummaryText = "目录为空，或无法读取该目录";
        }
    }

    /// <summary>取消进行中的目录大小回填批次（切路径、刷新与关闭标签时调用）。</summary>
    private void CancelSizeBackfill()
    {
        CancellationTokenSource? source = this.sizeBackfillCancellation;
        if (source == null)
        {
            return;
        }
        this.sizeBackfillCancellation = null;
        // 只取消不释放：与磁盘视图一致，避免在途计算读取消令牌时撞上已释放的取消源
        source.Cancel();
    }

    /// <summary>
    /// 为当前可见的目录行启动大小回填：经扫描服务单飞共享计算，
    /// 同路径的多标签页与多视图只实际扫描一次，结果写回共享快照供复用。
    /// </summary>
    private void StartSizeBackfill()
    {
        if (this.scanService == null)
        {
            // 远程标签不做本机磁盘回填
            return;
        }
        if (string.IsNullOrEmpty(this.currentPath))
        {
            // 此电脑视图的驱动器行不回填，避免整盘递归统计
            return;
        }

        List<FileRow> targets = new List<FileRow>();
        foreach (FileRow row in this.visibleRows)
        {
            if (row.IsDirectory && string.IsNullOrEmpty(row.SizeText))
            {
                targets.Add(row);
            }
        }
        if (targets.Count == 0)
        {
            return;
        }

        this.CancelSizeBackfill();
        CancellationTokenSource source = new CancellationTokenSource();
        this.sizeBackfillCancellation = source;
        int generation = this.loadGeneration;
        SizeBackfillBatch batch = new SizeBackfillBatch(this, targets, generation, source);
        UiLogger.Log("文件标签", "开始目录大小回填：路径=" + this.currentPath
            + " 目录行数=" + targets.Count);
        Task.Run(batch.Execute);
    }

    /// <summary>关闭标签钩子：停止在途的目录大小回填，释放共享计算订阅。</summary>
    public virtual void Close()
    {
        this.CancelSizeBackfill();
        UiLogger.Log("文件标签", "关闭文件标签：路径=" + (string.IsNullOrEmpty(this.currentPath) ? "此电脑" : this.currentPath)
            + " 已停止目录大小回填");
    }

    /// <summary>排序比较器：文件夹始终在前。</summary>
    private int CompareRows(FileRow x, FileRow y)
    {
        int directoryCompare = y.IsDirectory.CompareTo(x.IsDirectory);
        if (directoryCompare != 0)
        {
            return directoryCompare;
        }

        int result = 0;
        if (this.sortField == "Size")
        {
            result = x.LengthBytes.CompareTo(y.LengthBytes);
        }
        else if (this.sortField == "Modified")
        {
            result = x.ModifiedTimeUtc.CompareTo(y.ModifiedTimeUtc);
        }
        else if (this.sortField == "Type")
        {
            result = string.Compare(x.TypeText, y.TypeText, StringComparison.OrdinalIgnoreCase);
        }
        else if (this.sortField == "Attributes")
        {
            result = x.AttributesOrder.CompareTo(y.AttributesOrder);
        }
        else
        {
            result = string.Compare(x.DisplayName, y.DisplayName, StringComparison.OrdinalIgnoreCase);
        }

        if (!this.sortAscending)
        {
            result = -result;
        }
        return result;
    }

    /// <summary>按搜索关键字重建可见列表（整表替换，一次绑定更新）。</summary>
    private void ApplyFilter()
    {
        List<FileRow> visible = new List<FileRow>();
        foreach (FileRow row in this.allRows)
        {
            if (this.MatchesSearch(row) && this.MatchesColumnFilters(row))
            {
                visible.Add(row);
            }
        }
        this.VisibleRows = visible;
        this.SummaryText = visible.Count + " 个项目" + (this.HasColumnFilter ? "（已筛选）" : string.Empty);
    }

    /// <summary>判断条目是否命中搜索关键字。</summary>
    private bool MatchesSearch(FileRow row)
    {
        if (string.IsNullOrEmpty(this.searchText))
        {
            return true;
        }
        return row.DisplayName.IndexOf(this.searchText, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>判断条目是否命中列头临时筛选：同列多选为或，跨列为且。</summary>
    private bool MatchesColumnFilters(FileRow row)
    {
        foreach (KeyValuePair<string, HashSet<string>> pair in this.columnFilters)
        {
            if (pair.Value.Count == 0)
            {
                continue;
            }
            bool matched = false;
            foreach (string optionId in pair.Value)
            {
                if (ColumnFilterOptions.Matches(row, pair.Key, optionId))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>根据路径计算标签标题：远程提供者的根路径用连接名，避免出现「本地磁盘 ()」。</summary>
    private string GetTitleFor(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "此电脑";
        }
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0 || trimmed == "/")
        {
            if (this.fileSystemProvider is not DefaultFileSystemProvider)
            {
                return this.remoteRootTitle.Length == 0 ? "远程根目录" : this.remoteRootTitle;
            }
            return "本地磁盘 (" + trimmed + ")";
        }
        string? name = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(name))
        {
            return "本地磁盘 (" + trimmed + ")";
        }
        return name;
    }

    /// <summary>
    /// 一次目录大小回填批次：并行经共享单飞计算各可见目录行的大小，
    /// 结果回界面线程写回行数据；分代不符的过期结果直接丢弃。
    /// </summary>
    private class SizeBackfillBatch
    {
        private readonly FileTabViewModel owner;
        private readonly List<FileRow> rows;
        private readonly int generation;
        private readonly CancellationTokenSource source;
        private int successCount;
        private int failureCount;

        /// <summary>创建回填批次。</summary>
        /// <param name="owner">所属文件标签。</param>
        /// <param name="rows">需要统计大小的可见目录行。</param>
        /// <param name="generation">启动时的加载分代，用于丢弃过期结果。</param>
        /// <param name="source">本批次的取消源：取消只让本订阅者退出共享计算。</param>
        public SizeBackfillBatch(FileTabViewModel owner, List<FileRow> rows, int generation, CancellationTokenSource source)
        {
            this.owner = owner;
            this.rows = rows;
            this.generation = generation;
            this.source = source;
        }

        /// <summary>批次入口：后台并行统计，全部结束后回界面线程收尾。</summary>
        public void Execute()
        {
            try
            {
                ParallelOptions options = new ParallelOptions();
                options.MaxDegreeOfParallelism = Environment.ProcessorCount;
                options.CancellationToken = this.source.Token;
                Parallel.ForEach(this.rows, options, this.ComputeOne);
            }
            catch (OperationCanceledException)
            {
                UiLogger.Log("文件标签", "目录大小回填已取消：路径=" + this.owner.currentPath
                    + " 目录行数=" + this.rows.Count);
                return;
            }
            catch (Exception exception)
            {
                UiLogger.LogError("文件标签", "目录大小回填批次失败：路径=" + this.owner.currentPath, exception);
                return;
            }
            Dispatcher.UIThread.Post(new Action(this.OnBatchFinished));
        }

        /// <summary>统计单个目录行的大小：经共享单飞计算，完成后回界面线程写回。</summary>
        /// <param name="row">待统计的目录行。</param>
        private void ComputeOne(FileRow row)
        {
            try
            {
                DiskScanService service = this.owner.scanService!;
                long sizeBytes = service.ComputeSizeShared(row.FullPath, this.source.Token);
                Interlocked.Increment(ref this.successCount);
                Dispatcher.UIThread.Post(delegate { this.ApplyOne(row, sizeBytes); });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref this.failureCount);
                UiLogger.LogError("文件标签", "目录大小回填失败：目录=" + row.FullPath, exception);
            }
        }

        /// <summary>在界面线程把统计结果写回行；分代已变（切路径或刷新）则丢弃。</summary>
        /// <param name="row">统计完成的目录行。</param>
        /// <param name="sizeBytes">目录总大小（字节）。</param>
        private void ApplyOne(FileRow row, long sizeBytes)
        {
            if (this.generation != this.owner.loadGeneration)
            {
                return;
            }
            row.UpdateSize(sizeBytes);
            if (this.owner.sortField == "Size")
            {
                // 按大小排序时新数据改变了次序，重新排一次
                this.owner.ApplyFilter();
            }
        }

        /// <summary>批次收尾（界面线程）：释放取消源、持久化快照并记录完成日志。</summary>
        private void OnBatchFinished()
        {
            if (this.generation != this.owner.loadGeneration)
            {
                return;
            }
            if (object.ReferenceEquals(this.owner.sizeBackfillCancellation, this.source))
            {
                this.owner.sizeBackfillCancellation = null;
            }
            this.owner.scanService!.SaveSnapshot();
            UiLogger.Log("文件标签", "目录大小回填完成：路径=" + this.owner.currentPath
                + " 成功行数=" + this.successCount + " 失败行数=" + this.failureCount);
        }
    }
}

/// <summary>
/// 文件列表中的一行显示数据。
/// </summary>
public class FileRow : INotifyPropertyChanged
{
    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>显示名称（受"显示扩展名"设置影响）。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>完整路径。</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>是否为文件夹。</summary>
    public bool IsDirectory { get; set; }

    /// <summary>类型文字：文件夹或扩展名描述。</summary>
    public string TypeText { get; set; } = string.Empty;

    private string sizeText = string.Empty;

    /// <summary>大小显示文字；目录行由回填任务异步补上，改动需通知界面。</summary>
    public string SizeText
    {
        get { return this.sizeText; }
        set
        {
            this.sizeText = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeText)));
        }
    }

    /// <summary>修改时间显示文字（本地时区）。</summary>
    public string ModifiedText { get; set; } = string.Empty;

    private bool isSelected;

    /// <summary>是否被勾选。</summary>
    public bool IsSelected
    {
        get { return this.isSelected; }
        set
        {
            this.isSelected = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    /// <summary>类型图标分类键（见 <see cref="FileIconCatalog"/>）。</summary>
    public string IconCategory { get; set; } = FileIconCatalog.File;

    /// <summary>类型图标颜色（十六进制）。</summary>
    public string IconColor { get; set; } = FileIconCatalog.GetAccent(FileIconCatalog.File);

    /// <summary>原始长度（字节），供排序使用。</summary>
    public long LengthBytes { get; set; }

    /// <summary>原始修改时间，供排序使用。</summary>
    public DateTime ModifiedTimeUtc { get; set; }

    /// <summary>属性列显示文字：只读、隐藏、系统、存档等；无属性时为空。</summary>
    public string AttributesText { get; set; } = string.Empty;

    /// <summary>属性排序权重：按只读、隐藏、系统、存档位组合计算。</summary>
    public int AttributesOrder { get; set; }

    /// <summary>从内核条目构建行数据。</summary>
    public static FileRow FromEntry(FileEntry entry, bool showFileExtensions, bool includeAttributes = false)
    {
        FileRow row = new FileRow();
        row.DisplayName = entry.Name;
        row.FullPath = entry.FullPath;
        row.IsDirectory = entry.IsDirectory;
        row.LengthBytes = entry.LengthBytes;
        row.ModifiedTimeUtc = entry.ModifiedTimeUtc;
        row.ModifiedText = entry.ModifiedTimeUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm");

        if (entry.IsDirectory)
        {
            row.TypeText = "文件夹";
            row.IconCategory = FileIconCatalog.Folder;
            row.IconColor = FileIconCatalog.GetAccent(FileIconCatalog.Folder);
        }
        else
        {
            string extension = Path.GetExtension(entry.Name);
            if (!showFileExtensions)
            {
                row.DisplayName = Path.GetFileNameWithoutExtension(entry.Name);
            }
            row.TypeText = extension.TrimStart('.').ToUpperInvariant() + " 文件";
            if (extension.Length == 0)
            {
                row.TypeText = "文件";
            }
            row.SizeText = FormatSize(entry.LengthBytes);
            string category = FileIconCatalog.GetCategoryForName(entry.Name);
            row.IconCategory = category;
            row.IconColor = FileIconCatalog.GetAccent(category);
        }
        if (includeAttributes)
        {
            FillAttributes(row);
        }
        return row;
    }

    /// <summary>从全局搜索结果构建行数据。</summary>
    public static FileRow FromSearchResult(FileSearchResult result, bool showFileExtensions, bool includeAttributes = true)
    {
        FileRow row = new FileRow();
        row.DisplayName = result.Name;
        row.FullPath = result.FullPath;
        row.IsDirectory = result.IsDirectory;
        row.LengthBytes = result.LengthBytes;
        row.ModifiedTimeUtc = result.ModifiedTimeUtc;
        row.ModifiedText = result.ModifiedTimeUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm");

        if (result.IsDirectory)
        {
            row.TypeText = "文件夹";
            row.IconCategory = FileIconCatalog.Folder;
            row.IconColor = FileIconCatalog.GetAccent(FileIconCatalog.Folder);
        }
        else
        {
            string extension = Path.GetExtension(result.Name);
            if (!showFileExtensions)
            {
                row.DisplayName = Path.GetFileNameWithoutExtension(result.Name);
            }
            row.TypeText = extension.TrimStart('.').ToUpperInvariant() + " 文件";
            if (extension.Length == 0)
            {
                row.TypeText = "文件";
            }
            row.SizeText = FormatSize(result.LengthBytes);
            string category = FileIconCatalog.GetCategoryForName(result.Name);
            row.IconCategory = category;
            row.IconColor = FileIconCatalog.GetAccent(category);
        }
        if (includeAttributes)
        {
            FillAttributes(row);
        }
        return row;
    }

    /// <summary>读取本机文件属性；远程/压缩包路径无法访问时保持空属性。</summary>
    private static void FillAttributes(FileRow row)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(row.FullPath);
            List<string> names = new List<string>();
            int order = 0;
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                names.Add("只读");
                order |= 1;
            }
            if ((attributes & FileAttributes.Hidden) != 0)
            {
                names.Add("隐藏");
                order |= 2;
            }
            if ((attributes & FileAttributes.System) != 0)
            {
                names.Add("系统");
                order |= 4;
            }
            if ((attributes & FileAttributes.Archive) != 0)
            {
                names.Add("存档");
                order |= 8;
            }
            row.AttributesText = string.Join("、", names);
            row.AttributesOrder = order;
        }
        catch (Exception)
        {
            row.AttributesText = string.Empty;
            row.AttributesOrder = 0;
        }
    }

    /// <summary>从磁盘分区构建行数据（用于此电脑视图）。</summary>
    public static FileRow ForDrive(DriveInfo drive)
    {
        FileRow row = new FileRow();
        row.DisplayName = drive.Name;
        row.FullPath = drive.Name;
        row.IsDirectory = true;
        row.TypeText = "本地磁盘";
        row.ModifiedText = string.Empty;
        row.IconCategory = FileIconCatalog.Drive;
        row.IconColor = FileIconCatalog.GetAccent(FileIconCatalog.Drive);
        return row;
    }

    /// <summary>回填目录统计结果：同时更新显示文字与排序用字节数。</summary>
    /// <param name="sizeBytes">目录总大小（字节）。</param>
    public void UpdateSize(long sizeBytes)
    {
        this.LengthBytes = sizeBytes;
        this.SizeText = FormatSize(sizeBytes);
    }

    /// <summary>把字节数格式化成易读文字。</summary>
    private static string FormatSize(long bytes)
    {
        double value = bytes;
        if (value < 1024)
        {
            return value + " B";
        }
        value = value / 1024;
        if (value < 1024)
        {
            return value.ToString("F1") + " KB";
        }
        value = value / 1024;
        if (value < 1024)
        {
            return value.ToString("F1") + " MB";
        }
        value = value / 1024;
        return value.ToString("F2") + " GB";
    }
}
