using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Views;

/// <summary>文件浏览面板：文件列表、视图切换、信息窗格（导航工具栏与地址栏在主窗口）。</summary>
public partial class FileListPanel : UserControl
{
    /// <summary>框选过程中记录的一个列表条目及其当前在列表面板坐标系中的矩形。</summary>
    private sealed class BandRowRect
    {
        /// <summary>对应的列表条目。</summary>
        public FileRow Row { get; }

        /// <summary>该条目当前占据的矩形（列表面板坐标系）。</summary>
        public Rect Rect { get; }

        public BandRowRect(FileRow row, Rect rect)
        {
            Row = row;
            Rect = rect;
        }
    }

    /// <summary>一次列表内拖放的评估结果：落点、源条目、允许效果与拒绝放置的原因。</summary>
    private sealed class ListDropDecision
    {
        /// <summary>落点类型：文件夹行、文件行或列表空白处。</summary>
        public string DropKind = string.Empty;

        /// <summary>落点对应的接收目录。</summary>
        public string TargetDirectory = string.Empty;

        /// <summary>拖放内容中的源条目路径列表。</summary>
        public List<string> SourcePaths = new List<string>();

        /// <summary>是否为本程序发起的拖拽。</summary>
        public bool IsInternalDrag;

        /// <summary>拖拽源声明的放置语义：目录标签页为移动或复制，产物历史为只读拷贝。</summary>
        public FileDragMode DragMode = FileDragMode.MoveOrCopy;

        /// <summary>该落点允许的拖放效果。</summary>
        public DragDropEffects Effects = DragDropEffects.None;

        /// <summary>拒绝放置的原因；为 null 表示允许放置。</summary>
        public string? RejectReason;

        /// <summary>落点所在的标签视图模型。</summary>
        public FileTabViewModel? TargetTab;

        /// <summary>落点所在的条目行容器（用于落点高亮）。</summary>
        public Border? RowBorder;
    }

    /// <summary>按下后等待发起系统拖拽的条目。</summary>
    private FileRow? dragRow;

    /// <summary>按下时的指针事件，发起系统拖拽时作为事件来源传入。</summary>
    private PointerPressedEventArgs? dragPressEvent;

    /// <summary>按下时指针相对本面板的位置，用于判断是否超过 6 像素拖拽阈值。</summary>
    private Point dragPressPoint;

    /// <summary>是否已越过阈值发起系统拖拽。</summary>
    private bool dragStarted;

    /// <summary>当前带落点高亮样式类的行容器。</summary>
    private Border? dropHighlight;

    /// <summary>拖拽经过日志的去重键：落点状态不变时不重复记日志。</summary>
    private string dropLogKey = string.Empty;

    /// <summary>空白处按下左键的位置，作为框选起点。</summary>
    private Point bandPressPoint;

    /// <summary>空白处已按下左键（尚未开始框选）。</summary>
    private bool bandPressActive;

    /// <summary>框选正在进行中。</summary>
    private bool bandActive;

    /// <summary>框选矩形的起点。</summary>
    private Point bandStartPoint;

    /// <summary>框选矩形的当前终点。</summary>
    private Point bandEndPoint;

    /// <summary>框选矩形的可视化元素。</summary>
    private Border? bandBorder;

    /// <summary>框选开始时收集到的可选条目矩形列表。</summary>
    private List<BandRowRect> bandRowRects = new List<BandRowRect>();

    /// <summary>条目与空白处右键菜单里系统菜单项占位子菜单的标记。</summary>
    private const string SystemMenuHostTag = "SystemMenuItemsHost";

    /// <summary>列头临时筛选对应的列标识与按钮名。</summary>
    private static readonly (string Field, string ButtonName)[] ColumnFilterFields = new (string, string)[]
    {
        ("Name", "FilterNameButton"),
        ("Modified", "FilterModifiedButton"),
        ("Type", "FilterTypeButton"),
        ("Size", "FilterSizeButton"),
        ("Attributes", "FilterAttributesButton")
    };

    /// <summary>列头筛选下拉按钮（按列标识索引）。</summary>
    private readonly Dictionary<string, Button> columnFilterButtons =
        new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);

    /// <summary>列头筛选下拉浮层（按列标识索引）。</summary>
    private readonly Dictionary<string, Popup> columnFilterPopups =
        new Dictionary<string, Popup>(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前展开的列头筛选列标识。</summary>
    private string? activeColumnFilterField;

    /// <summary>本程序行菜单命令编号：原生菜单里用固定编号回传，避开外壳菜单 1 到 0x7FFF 的编号段。</summary>
    private const int RowCommandOpen = 0x8001;

    /// <summary>行菜单命令：在新标签打开。</summary>
    private const int RowCommandOpenInNewTab = 0x8002;

    /// <summary>行菜单命令：复制到剪贴板。</summary>
    private const int RowCommandCopy = 0x8003;

    /// <summary>行菜单命令：剪切到剪贴板。</summary>
    private const int RowCommandCut = 0x8004;

    /// <summary>行菜单命令：复制完整路径文本。</summary>
    private const int RowCommandCopyPath = 0x8005;

    /// <summary>行菜单命令：压缩为。</summary>
    private const int RowCommandCompress = 0x8006;

    /// <summary>行菜单命令：解压到。</summary>
    private const int RowCommandExtract = 0x8007;

    /// <summary>行菜单命令：重命名。</summary>
    private const int RowCommandRename = 0x8008;

    /// <summary>行菜单命令：删除。</summary>
    private const int RowCommandDelete = 0x8009;

    /// <summary>行菜单命令：粘贴到该文件夹。</summary>
    private const int RowCommandPasteToFolder = 0x800A;

    /// <summary>行菜单命令：比较所选两项。</summary>
    private const int RowCommandCompare = 0x800B;

    /// <summary>空白处菜单命令：刷新。</summary>
    private const int BackgroundCommandRefresh = 0x8101;

    /// <summary>空白处菜单命令：返回上一级。</summary>
    private const int BackgroundCommandNavigateUp = 0x8102;

    /// <summary>空白处菜单命令：粘贴。</summary>
    private const int BackgroundCommandPaste = 0x8103;

    /// <summary>空白处菜单命令：新建文件夹。</summary>
    private const int BackgroundCommandNewFolder = 0x8104;

    /// <summary>空白处菜单命令：按名称排序。</summary>
    private const int BackgroundCommandSortName = 0x8105;

    /// <summary>空白处菜单命令：按修改日期排序。</summary>
    private const int BackgroundCommandSortModified = 0x8106;

    /// <summary>空白处菜单命令：按类型排序。</summary>
    private const int BackgroundCommandSortType = 0x8107;

    /// <summary>空白处菜单命令：按大小排序。</summary>
    private const int BackgroundCommandSortSize = 0x8108;

    /// <summary>条目菜单命令：在当前目录打开终端。</summary>
    private const int RowCommandTerminal = 0x800C;

    /// <summary>条目菜单命令：用 VS Code 打开。</summary>
    private const int RowCommandVsCode = 0x800D;

    /// <summary>空白处菜单命令：在当前目录打开终端。</summary>
    private const int BackgroundCommandTerminal = 0x8109;

    /// <summary>空白处菜单命令：用 VS Code 打开当前目录。</summary>
    private const int BackgroundCommandVsCode = 0x810A;

    /// <summary>空白处菜单命令：在当前目录打开 Windows cmd。</summary>
    private const int BackgroundCommandCmd = 0x810B;

    /// <summary>条目菜单命令：在当前目录打开 Windows cmd。</summary>
    private const int RowCommandCmd = 0x810E;

    /// <summary>原生菜单正在构建或显示：重复右键直接忽略，防止多张菜单叠加。</summary>
    private bool nativeMenuActive;

    /// <summary>最近一次指针按下时是否按住 Shift：ContextRequested 事件本身不携带修饰键。</summary>
    private bool contextShiftPressed;

    /// <summary>解压菜单的适用扩展名（与压缩为菜单提供的压缩格式保持一致）。</summary>
    private static readonly string[] ArchiveExtensions = new string[]
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".zst",
    };


    /// <summary>条目右键菜单里「粘贴」菜单项的标记（只在文件夹条目上显示，粘贴进该文件夹）。</summary>
    private const string PasteToFolderTag = "MenuPasteToFolder";

    /// <summary>条目右键菜单里「比较所选两项」菜单项的标记（恰好勾选两项时显示）。</summary>
    private const string CompareSelectionTag = "MenuCompareSelection";

    /// <summary>条目右键菜单打开时记录的右键条目，供系统菜单项点击时兜底使用。</summary>
    private FileRow? systemMenuContextRow;

    /// <summary>上次实测到的纵向滚动条宽度，用于按实测值调整表头右边距并避免重复刷日志。</summary>
    private double lastScrollBarWidth = -1.0;

    /// <summary>正在应用自适应列宽时避免布局回调递归。</summary>
    private bool isApplyingAutoFitColumns;

    /// <summary>上次自适应列宽计算结果，用于避免重复写日志。</summary>
    private string lastAutoFitWidths = string.Empty;

    /// <summary>上次自适应列宽日志时间，用于节流。</summary>
    private DateTime lastAutoFitLogTime = DateTime.MinValue;

    /// <summary>上次自适应计算时表头可用宽度，避免同一宽度反复触发。</summary>
    private double lastAutoFitAvailableWidth = -1.0;

    /// <summary>多选锚点：Shift 连选从此行开始。</summary>
    private int selectionAnchorIndex = -1;

    /// <summary>键盘焦点行：方向键、F2、Delete 以此为起点。</summary>
    private int selectionFocusIndex = -1;

    public FileListPanel()
    {
        this.InitializeComponent();
        // 列表模板里的滚动条要等布局完成后才存在；图标视图的滚动条要等切换到图标视图后才创建，
        // 因此持续监听布局更新，把新出现的滚动条逐个改为常驻占位
        this.ListHost.LayoutUpdated += this.OnListHostLayoutUpdated;
        this.HeaderGrid.LayoutUpdated += this.OnHeaderGridLayoutUpdated;
        this.Focusable = true;
        this.DataContextChanged += this.OnFileListDataContextChanged;
        this.AttachedToVisualTree += this.OnFileListAttachedToVisualTree;
        this.AddHandler(InputElement.KeyDownEvent, this.OnFileViewKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        this.AddHandler(InputElement.PointerPressedEvent, this.OnPointerPressedForDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        this.AddHandler(InputElement.PointerMovedEvent, this.OnPointerMovedForDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        this.AddHandler(InputElement.PointerReleasedEvent, this.OnPointerReleasedForDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        DragDrop.AddDragEnterHandler(this, this.OnListDragEnter);
        DragDrop.AddDragOverHandler(this, this.OnListDragOver);
        DragDrop.AddDragLeaveHandler(this, this.OnListDragLeave);
        DragDrop.AddDropHandler(this, this.OnListDrop);
        // 在隧道阶段拦截右键：本机目录改弹 Windows 原生 Shell 菜单；
        // 远程、压缩包、此电脑根视图或原生构建失败时才放行/退回 Avalonia 菜单。
        this.AddHandler(InputElement.ContextRequestedEvent, this.OnListContextRequested,
            RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>文件视图键盘入口：快速预览、方向键、Home/End、F2、Delete、Ctrl+C/X/V/A；输入框内的按键不拦截。</summary>
    private void OnFileViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox)
        {
            return;
        }
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (QuickLookWindow.IsOpen)
            {
                QuickLookWindow.CloseCurrent();
                e.Handled = true;
                UiLogger.Log("程序行为", "快速预览关闭：触发方式=Esc 结果=已关闭预览窗");
            }
            return;
        }
        if (e.Key == Key.Space)
        {
            if (QuickLookWindow.IsOpen)
            {
                QuickLookWindow.CloseCurrent();
                e.Handled = true;
                UiLogger.Log("程序行为", "快速预览关闭：触发方式=空格 结果=已关闭预览窗");
                return;
            }
            FileRow? selected = this.FirstSelectedRow();
            if (selected == null)
            {
                return;
            }
            Window? owner = TopLevel.GetTopLevel(this) as Window;
            QuickLookWindow.ShowFor(owner, selected.FullPath);
            e.Handled = true;
            UiLogger.Log("程序行为", "快速预览打开：文件=" + selected.FullPath + " 条目标识=文件路径 结果=已打开预览窗");
            return;
        }
        // 已一键停用全部快捷键时，文件操作类组合键与单键全部不再触发；方向键与快速预览等导航操作保留
        bool shortcutsDisabled = this.MainViewModel != null && this.MainViewModel.Settings.ShortcutsDisabled;
        bool control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (!shortcutsDisabled && control && e.Key == Key.C)
        {
            MainWindowViewModel? main = this.MainViewModel;
            if (main != null)
            {
                main.CopyCheckedToClipboard();
                e.Handled = true;
                UiLogger.Log("程序行为", "键盘复制：组合键=Ctrl+C 结果=已把勾选条目放入剪贴板");
            }
            return;
        }
        if (!shortcutsDisabled && control && e.Key == Key.X)
        {
            MainWindowViewModel? main = this.MainViewModel;
            if (main != null)
            {
                main.CutCheckedToClipboard();
                e.Handled = true;
                UiLogger.Log("程序行为", "键盘剪切：组合键=Ctrl+X 结果=已把勾选条目放入剪贴板并标记剪切");
            }
            return;
        }
        if (!shortcutsDisabled && control && e.Key == Key.V)
        {
            this.PasteFromKeyboard();
            e.Handled = true;
            return;
        }
        if (!shortcutsDisabled && control && e.Key == Key.A)
        {
            viewModel.SelectAll();
            viewModel.RefreshSelectionSummary();
            this.UpdateInfoPane();
            e.Handled = true;
            UiLogger.Log("程序行为", "键盘全选：组合键=Ctrl+A 结果=已选中当前目录全部条目");
            return;
        }
        if (!shortcutsDisabled && e.Key == Key.F2)
        {
            this.RenameFocusedRow();
            e.Handled = true;
            return;
        }
        if (!shortcutsDisabled && e.Key == Key.Delete)
        {
            viewModel.DeleteChecked();
            viewModel.RefreshSelectionSummary();
            this.UpdateInfoPane();
            e.Handled = true;
            UiLogger.Log("程序行为", "键盘删除：按键=Delete 结果=已提交删除勾选条目");
            return;
        }
        if (e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Home || e.Key == Key.End)
        {
            int count = viewModel.VisibleRows.Count;
            if (count <= 0)
            {
                return;
            }
            int current = this.selectionFocusIndex;
            if (current < 0 || current >= count)
            {
                current = this.FirstSelectedIndex();
            }
            int target;
            if (e.Key == Key.Home)
            {
                target = 0;
            }
            else if (e.Key == Key.End)
            {
                target = count - 1;
            }
            else if (e.Key == Key.Up)
            {
                target = current < 0 ? 0 : Math.Max(0, current - 1);
            }
            else
            {
                target = current < 0 ? 0 : Math.Min(count - 1, current + 1);
            }
            this.SelectRowAt(target, control, shift);
            e.Handled = true;
            UiLogger.Log("程序行为", "键盘移动选择：按键=" + e.Key + " 目标行序号=" + target + " 结果=已更新选择");
            return;
        }
        this.TryHandleTypeAhead(viewModel, e);
    }

    /// <summary>
    /// 文件夹视图首字母循环定位（类似资源管理器 type-ahead）：按当前排序从当前行之后依次查找
    /// 名称开头字母（忽略大小写）或中文拼音首字母匹配的项，找到后选中并滚动到可见；
    /// 到达末尾后回到头部继续，一次按键前进一个匹配项。地址栏、搜索框等输入控件不受影响。
    /// </summary>
    private void TryHandleTypeAhead(FileTabViewModel viewModel, KeyEventArgs e)
    {
        if (e.Source is TextBox || e.Source is ComboBox || e.Source is Button || e.Source is MenuItem)
        {
            return;
        }
        KeyModifiers modifiers = e.KeyModifiers;
        if (modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Alt)
            || modifiers.HasFlag(KeyModifiers.Meta))
        {
            return;
        }
        char? letter = null;
        if (e.Key >= Key.A && e.Key <= Key.Z)
        {
            letter = (char)('a' + (e.Key - Key.A));
        }
        else if (e.Key >= Key.D0 && e.Key <= Key.D9)
        {
            letter = (char)('0' + (e.Key - Key.D0));
        }
        else if (e.Key >= Key.NumPad0 && e.Key <= Key.NumPad9)
        {
            letter = (char)('0' + (e.Key - Key.NumPad0));
        }
        if (letter == null)
        {
            return;
        }
        IReadOnlyList<FileRow> rows = viewModel.VisibleRows;
        if (rows.Count == 0)
        {
            return;
        }
        int current = this.selectionFocusIndex;
        if (current < 0 || current >= rows.Count)
        {
            current = this.FirstSelectedIndex();
        }
        int match = FileTypeAhead.FindNextMatch(rows, current, letter.Value, row => row.DisplayName);
        if (match < 0)
        {
            e.Handled = true;
            UiLogger.Log("程序行为", "首字母循环定位：按键=" + letter.Value
                + " 当前行序号=" + current + " 结果=无匹配项，保持当前选中");
            UserActionLog.NoChange("首字母循环定位", "文件列表", "按键=" + letter.Value,
                "无匹配项，保持当前选中", "当前行序号=" + current);
            return;
        }
        this.SelectRowAt(match, false, false);
        e.Handled = true;
        UiLogger.Log("程序行为", "首字母循环定位：按键=" + letter.Value
            + " 当前行序号=" + current + " 命中行序号=" + match
            + " 命中名称=" + rows[match].DisplayName + " 结果=已选中并高亮");
        UserActionLog.Success("首字母循环定位", "文件列表", "按键=" + letter.Value,
            "已选中并高亮匹配项", "命中行序号=" + match + " 命中名称=" + rows[match].DisplayName);
    }

    /// <summary>鼠标按下条目时按资源管理器习惯更新选择：普通单击单选、Ctrl 切换、Shift 连选。</summary>
    private void SelectRowOnPointer(FileRow row, KeyModifiers modifiers)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        IReadOnlyList<FileRow> rows = viewModel.VisibleRows;
        int index = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (object.ReferenceEquals(rows[i], row))
            {
                index = i;
                break;
            }
        }
        if (index < 0)
        {
            return;
        }
        bool control = modifiers.HasFlag(KeyModifiers.Control);
        bool shift = modifiers.HasFlag(KeyModifiers.Shift);
        this.SelectRowAt(index, control, shift);
    }

    /// <summary>按 Ctrl/Shift 语义选择指定行并刷新摘要、信息窗格与滚动位置。</summary>
    private void SelectRowAt(int index, bool control, bool shift)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        IReadOnlyList<FileRow> rows = viewModel.VisibleRows;
        if (index < 0 || index >= rows.Count)
        {
            return;
        }

        viewModel.ClearSelectedPath();
        if (shift && this.selectionAnchorIndex >= 0 && this.selectionAnchorIndex < rows.Count)
        {
            int start = Math.Min(this.selectionAnchorIndex, index);
            int end = Math.Max(this.selectionAnchorIndex, index);
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].IsSelected = i >= start && i <= end;
            }
        }
        else if (control)
        {
            rows[index].IsSelected = !rows[index].IsSelected;
            this.selectionAnchorIndex = index;
        }
        else
        {
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].IsSelected = i == index;
            }
            this.selectionAnchorIndex = index;
        }
        this.selectionFocusIndex = index;
        viewModel.RefreshSelectionSummary();
        this.UpdateInfoPane();
        this.ScrollRowIntoView(viewModel, index);
    }

    private void ScrollRowIntoView(FileTabViewModel viewModel, int index)
    {
        try
        {
            ListBox list = viewModel.IsRowStyleLayout ? this.RowList : this.TileList;
            list.ScrollIntoView(index);
            if (index >= 0 && index < viewModel.VisibleRows.Count
                && list.ContainerFromIndex(index) is ListBoxItem item)
            {
                item.BringIntoView();
            }
        }
        catch (Exception error)
        {
            // 虚拟化列表尚未创建容器时滚动请求失败可忽略，下次选择会重试。
            UiLogger.Log("文件列表", "滚动到指定行暂未完成：目标序号=" + index + " 原因=" + error.Message);
        }
    }

    /// <summary>
    /// 按表头列的实际宽度同步行内容总宽：行高亮与命中热区严格截止到最后一列右边缘，
    /// 列宽拖动、列显隐切换与窗口尺寸变化都会实时跟随，右侧留白始终保持背景色。
    /// </summary>
    private void OnHeaderGridLayoutUpdated(object? sender, EventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null || !viewModel.IsDetailsLayout)
        {
            return;
        }
        // 表头可用宽度变化（窗口缩放、信息窗格或滚动条占位变化）时再触发一次自适应，
        // 避免每个布局帧都重复计算列宽造成布局循环
        double width = this.HeaderGrid.Bounds.Width;
        if (viewModel.AutoFitColumns && width > 100.0 && Math.Abs(width - this.lastAutoFitAvailableWidth) > 2.0)
        {
            this.lastAutoFitAvailableWidth = width;
            Avalonia.Threading.Dispatcher.UIThread.Post(this.ApplyAutoFitColumnWidths,
                Avalonia.Threading.DispatcherPriority.Loaded);
        }
        double total = 0.0;
        foreach (ColumnDefinition column in this.HeaderGrid.ColumnDefinitions)
        {
            total += column.ActualWidth;
        }
        if (total > 0.0)
        {
            viewModel.ContentRowWidth = total;
        }
    }

    /// <summary>
    /// 按表头文字、排序箭头、筛选按钮与当前可见各行的实际内容计算各列不截断宽度；
    /// 用户手动拖动列宽后停止自动调整，双击列分隔线可恢复。
    /// </summary>
    private void ApplyAutoFitColumnWidths()
    {
        if (this.isApplyingAutoFitColumns)
        {
            return;
        }
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null || !viewModel.IsDetailsLayout || !viewModel.AutoFitColumns)
        {
            return;
        }
        double available = this.HeaderGrid.Bounds.Width;
        int count = this.HeaderGrid.ColumnDefinitions.Count;
        if (available <= 100 || count < 7)
        {
            return;
        }
        string[] fields = new string[] { "Name", "Modified", "Type", "Size", "Attributes" };
        string[] labels = new string[] { "名称", "修改日期", "类型", "大小", "属性" };
        TextBlock[] arrows = new TextBlock[] { this.ArrowName, this.ArrowModified, this.ArrowType, this.ArrowSize, this.ArrowAttributes };
        Button[] filters = new Button[] { this.FilterNameButton, this.FilterModifiedButton, this.FilterTypeButton, this.FilterSizeButton, this.FilterAttributesButton };
        bool[] visibles = new bool[] { viewModel.ShowNameColumn, viewModel.ShowModifiedColumn, viewModel.ShowTypeColumn,
            viewModel.ShowSizeColumn, viewModel.ShowAttributesColumn };
        double separatorWidth = 5.0;
        foreach (Control child in this.HeaderGrid.Children)
        {
            if (child is Border border && border.Width <= 2)
            {
                separatorWidth = border.Width + border.Margin.Right;
                break;
            }
        }
        FontFamily rowFontFamily = this.FontFamily;
        FontStyle rowFontStyle = this.FontStyle;
        FontWeight rowFontWeight = FontWeight.Normal;
        double rowFontSize = this.FontSize;
        IReadOnlyList<FileRow> rows = viewModel.VisibleRows;
        double[] widths = new double[count];
        widths[0] = 30.0;
        widths[1] = 26.0;
        for (int i = 0; i < fields.Length; i++)
        {
            int columnIndex = i + 2;
            if (!visibles[i])
            {
                widths[columnIndex] = 0.0;
                continue;
            }
            Button? headerButton = null;
            foreach (Control child in this.HeaderGrid.Children)
            {
                if (Grid.GetColumn(child) == columnIndex && child is Button button
                    && string.Equals(button.Tag as string, fields[i], StringComparison.OrdinalIgnoreCase))
                {
                    headerButton = button;
                    break;
                }
            }
            FontFamily headerFontFamily = headerButton != null ? headerButton.FontFamily : rowFontFamily;
            FontStyle headerFontStyle = headerButton != null ? headerButton.FontStyle : rowFontStyle;
            FontWeight headerFontWeight = headerButton != null ? headerButton.FontWeight : FontWeight.Medium;
            double headerFontSize = headerButton != null ? headerButton.FontSize : rowFontSize;
            Thickness headerPadding = headerButton != null ? headerButton.Padding : new Thickness(8);
            double headerTextWidth = FileListPanel.MeasureTextWidth(labels[i], headerFontFamily, headerFontStyle, headerFontWeight, headerFontSize);
            double arrowWidth = arrows[i] != null
                ? FileListPanel.MeasureTextWidth(arrows[i].Text ?? string.Empty, headerFontFamily, headerFontStyle, headerFontWeight, headerFontSize)
                    + arrows[i].Margin.Left
                : 0.0;
            double filterWidth = filters[i] != null ? filters[i].Width + filters[i].Margin.Right : 0.0;
            double headerRequired = headerPadding.Left + headerPadding.Right + headerTextWidth + arrowWidth
                + filterWidth + separatorWidth + 4.0;

            double maxRowTextWidth = 0.0;
            for (int r = 0; r < rows.Count; r++)
            {
                FileRow row = rows[r];
                string text = fields[i] switch
                {
                    "Name" => row.DisplayName,
                    "Modified" => row.ModifiedText,
                    "Type" => row.TypeText,
                    "Size" => row.SizeText,
                    _ => row.AttributesText
                };
                double measured = FileListPanel.MeasureTextWidth(text, rowFontFamily, rowFontStyle, rowFontWeight, rowFontSize);
                if (measured > maxRowTextWidth)
                {
                    maxRowTextWidth = measured;
                }
            }
            double rowRequired = maxRowTextWidth + 14.0 + separatorWidth;
            widths[columnIndex] = Math.Max(headerRequired, rowRequired);
        }
        // 名称列沿用原界面上限，避免过宽窗口中无限制拉伸；其余列按内容不截断优先
        widths[2] = Math.Min(Math.Max(widths[2], 150.0), Math.Min(560.0, available * 0.55));
        for (int i = 3; i < count; i++)
        {
            if (widths[i] > 0)
            {
                widths[i] = Math.Max(widths[i], 80.0);
            }
        }
        double total = 0.0;
        for (int i = 0; i < count; i++)
        {
            total += widths[i];
        }
        if (total > available)
        {
            // 窗口偏窄时先压缩名称列，再按需压缩其他列，表头文字始终保持完整
            double excess = total - available;
            double nameReduction = Math.Min(excess, Math.Max(0.0, widths[2] - 120.0));
            widths[2] -= nameReduction;
            excess -= nameReduction;
            if (excess > 0.0)
            {
                double shrinkable = 0.0;
                for (int i = 3; i < count; i++)
                {
                    shrinkable += Math.Max(0.0, widths[i] - 80.0);
                }
                if (shrinkable > 0.0)
                {
                    double ratio = Math.Min(1.0, excess / shrinkable);
                    for (int i = 3; i < count; i++)
                    {
                        widths[i] -= Math.Max(0.0, widths[i] - 80.0) * ratio;
                    }
                }
            }
        }
        this.lastAutoFitAvailableWidth = available;
        // 与视图模型保存的列宽字符串比较，避免布局取整造成的 ActualWidth 抖动引起反复回写
        double[] current = new double[count];
        string[] savedParts = (viewModel.ColumnWidths ?? string.Empty).Split(',');
        for (int i = 0; i < count; i++)
        {
            double parsed;
            current[i] = i < savedParts.Length && double.TryParse(savedParts[i],
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out parsed)
                ? parsed
                : this.HeaderGrid.ColumnDefinitions[i].ActualWidth;
        }
        bool changed = false;
        for (int i = 0; i < count; i++)
        {
            if (Math.Abs(current[i] - widths[i]) > 0.5)
            {
                changed = true;
                break;
            }
        }
        if (!changed)
        {
            return;
        }
        string formatted = ColumnResize.FormatWidths(widths);
        this.isApplyingAutoFitColumns = true;
        try
        {
            viewModel.ApplyAutoFitWidths(widths);
        }
        finally
        {
            this.isApplyingAutoFitColumns = false;
        }
        if (formatted != this.lastAutoFitWidths && (DateTime.Now - this.lastAutoFitLogTime).TotalSeconds >= 2.0)
        {
            this.lastAutoFitWidths = formatted;
            this.lastAutoFitLogTime = DateTime.Now;
            UiLogger.Log("文件列表", "列宽按内容自适应完成：可见行数=" + rows.Count
                + " 列宽=" + formatted + "像素 说明=按表头文字与当前可见行内容计算，不截断日期/类型/大小/属性");
        }
    }

    /// <summary>用与界面一致的字体测量文本宽度，作为列宽自适应依据。</summary>
    private static double MeasureTextWidth(string text, FontFamily fontFamily, FontStyle fontStyle,
        FontWeight fontWeight, double fontSize)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0.0;
        }
        TextBlock probe = new TextBlock
        {
            Text = text,
            FontFamily = fontFamily,
            FontStyle = fontStyle,
            FontWeight = fontWeight,
            FontSize = fontSize
        };
        probe.Measure(Size.Infinity);
        return probe.DesiredSize.Width;
    }

    /// <summary>订阅当前文件标签的定位请求；DataContext 在标签模板复用时会切换，必须先退订旧实例。</summary>
    private void OnFileListDataContextChanged(object? sender, EventArgs e)
    {
        if (this.attachedRevealTab != null)
        {
            this.attachedRevealTab.EntryRevealRequested -= this.OnEntryRevealRequested;
            this.attachedRevealTab.PropertyChanged -= this.OnAttachedTabPropertyChanged;
            this.attachedRevealTab = null;
        }

        this.lastRevealedPath = null;
        if (this.ViewModel != null)
        {
            this.attachedRevealTab = this.ViewModel;
            this.attachedRevealTab.PropertyChanged += this.OnAttachedTabPropertyChanged;
            this.attachedRevealTab.EntryRevealRequested += this.OnEntryRevealRequested;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(this.RevealSelectedPathIfNeeded, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnFileListAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(this.RevealSelectedPathIfNeeded, Avalonia.Threading.DispatcherPriority.Loaded);
        Avalonia.Threading.Dispatcher.UIThread.Post(this.ApplyAutoFitColumnWidths, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnAttachedTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileTabViewModel.SelectedPath))
        {
            this.lastRevealedPath = null;
            Avalonia.Threading.Dispatcher.UIThread.Post(this.RevealSelectedPathIfNeeded,
                Avalonia.Threading.DispatcherPriority.Loaded);
        }
        if (e.PropertyName == nameof(FileTabViewModel.AutoFitColumns)
            || e.PropertyName == nameof(FileTabViewModel.VisibleRows))
        {
            this.lastAutoFitAvailableWidth = -1.0;
            Avalonia.Threading.Dispatcher.UIThread.Post(this.ApplyAutoFitColumnWidths,
                Avalonia.Threading.DispatcherPriority.Loaded);
        }
    }

    private FileTabViewModel? attachedRevealTab;
    private string? lastRevealedPath;

    private void OnEntryRevealRequested(object? sender, RevealEntryEventArgs e)
    {
        if (sender is not FileTabViewModel tab || !object.ReferenceEquals(tab, this.ViewModel))
        {
            return;
        }

        if (string.Equals(this.lastRevealedPath, e.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(delegate
        {
            this.ScrollToSelectedPath(e.FullPath, e.VisibleIndex);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>标签切换到前台后，VM 只保留 SelectedPath，视图在此补做滚动并同步键盘焦点行。</summary>
    private void RevealSelectedPathIfNeeded()
    {
        FileTabViewModel? tab = this.ViewModel;
        if (tab?.SelectedPath == null || string.Equals(this.lastRevealedPath, tab.SelectedPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int index = FindVisibleRowIndex(tab, tab.SelectedPath);
        this.ScrollToSelectedPath(tab.SelectedPath, index);
    }

    private void ScrollToSelectedPath(string fullPath, int visibleIndex)
    {
        FileTabViewModel? tab = this.ViewModel;
        if (tab == null)
        {
            return;
        }

        int index = visibleIndex >= 0 && visibleIndex < tab.VisibleRows.Count
            && string.Equals(tab.VisibleRows[visibleIndex].FullPath, fullPath, StringComparison.OrdinalIgnoreCase)
                ? visibleIndex
                : FindVisibleRowIndex(tab, fullPath);
        if (index < 0)
        {
            UiLogger.Log("文件列表", "定位滚动未执行：目标不在当前搜索过滤结果中 路径=" + fullPath
                + " 当前可见行数=" + tab.VisibleRows.Count);
            return;
        }

        this.selectionFocusIndex = index;
        this.selectionAnchorIndex = index;
        this.ScrollRowIntoView(tab, index);
        this.lastRevealedPath = fullPath;
        this.UpdateInfoPane();
        UiLogger.Log("文件列表", "定位目标已滚动到可见区域：路径=" + fullPath + " 可见行序号=" + index
            + " 布局=" + (tab.IsRowStyleLayout ? "行式列表" : "图标列表"));

        // ListBox 虚拟化容器可能在本轮 Loaded 后才生成，下一帧再试一次确保目标行真正可见。
        Avalonia.Threading.Dispatcher.UIThread.Post(delegate
        {
            if (object.ReferenceEquals(tab, this.ViewModel))
            {
                this.ScrollRowIntoView(tab, index);
            }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private static int FindVisibleRowIndex(FileTabViewModel tab, string fullPath)
    {
        for (int i = 0; i < tab.VisibleRows.Count; i++)
        {
            if (string.Equals(tab.VisibleRows[i].FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private int FirstSelectedIndex()
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return -1;
        }
        IReadOnlyList<FileRow> rows = viewModel.VisibleRows;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSelected)
            {
                return i;
            }
        }
        return -1;
    }

    private FileRow? FocusedRow()
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return null;
        }
        IReadOnlyList<FileRow> rows = viewModel.VisibleRows;
        int index = this.selectionFocusIndex;
        if (index < 0 || index >= rows.Count)
        {
            int selected = this.FirstSelectedIndex();
            if (selected < 0)
            {
                return null;
            }
            index = selected;
        }
        return rows[index];
    }

    private async void RenameFocusedRow()
    {
        Window? owner = TopLevel.GetTopLevel(this) as Window;
        FileTabViewModel? viewModel = this.ViewModel;
        FileRow? row = this.FocusedRow();
        if (owner == null || viewModel == null || row == null)
        {
            UiLogger.Log("程序行为", "键盘重命名：缺少窗口、标签或选中行 结果=失败，本次重命名取消");
            return;
        }
        string? newName = await InputDialog.Show(owner, "重命名", "请输入新的名称：", row.DisplayName);
        if (!string.IsNullOrWhiteSpace(newName) && newName != row.DisplayName)
        {
            viewModel.RenameRow(row, newName);
            UiLogger.Log("程序行为", "键盘重命名：按键=F2 行路径=" + row.FullPath + " 新名称=" + newName + " 结果=已提交重命名请求");
        }
    }

    private async void PasteFromKeyboard()
    {
        MainWindowViewModel? main = this.MainViewModel;
        if (main == null)
        {
            return;
        }
        await main.PasteFromClipboardAsync(null);
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel != null)
        {
            viewModel.RefreshSelectionSummary();
        }
        UiLogger.Log("程序行为", "键盘粘贴：组合键=Ctrl+V 结果=已把剪贴板条目粘贴到当前目录");
    }

    /// <summary>取第一个勾选的条目；没有勾选返回空。</summary>
    private FileRow? FirstSelectedRow()
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return null;
        }
        foreach (FileRow row in viewModel.VisibleRows)
        {
            if (row.IsSelected)
            {
                return row;
            }
        }
        return null;
    }

    /// <summary>当前标签页视图模型。</summary>
    private FileTabViewModel? ViewModel
    {
        get { return this.DataContext as FileTabViewModel; }
    }

    /// <summary>主窗口视图模型（用于新标签打开、复制剪切到剪贴板）。</summary>
    private MainWindowViewModel? MainViewModel
    {
        get { return TopLevel.GetTopLevel(this)?.DataContext as MainWindowViewModel; }
    }

    /// <summary>按下的按键只用于日志说明：把当前按下的鼠标按键拼成中文描述。</summary>
    private static string DescribePressedButtons(PointerPointProperties properties)
    {
        List<string> pressed = new List<string>();
        if (properties.IsLeftButtonPressed)
        {
            pressed.Add("鼠标左键");
        }
        if (properties.IsRightButtonPressed)
        {
            pressed.Add("鼠标右键");
        }
        if (properties.IsMiddleButtonPressed)
        {
            pressed.Add("鼠标中键");
        }
        if (pressed.Count == 0)
        {
            return "无按键";
        }
        return string.Join("、", pressed);
    }

    /// <summary>指针按下：XButton1/2 优先执行与 Alt+Left/Right 相同的后退/前进；无历史时不处理，保留系统默认。</summary>
    private void OnPointerPressedForDrag(object? sender, PointerPressedEventArgs e)
    {
        this.contextShiftPressed = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        this.ClearDragPress();
        this.ClearBandPress();
        PointerPointProperties properties = e.GetCurrentPoint(this).Properties;
        PointerUpdateKind updateKind = properties.PointerUpdateKind;
        if (updateKind == PointerUpdateKind.XButton1Pressed || updateKind == PointerUpdateKind.XButton2Pressed)
        {
            FileTabViewModel? navigation = this.ViewModel;
            if (navigation == null)
            {
                UiLogger.Log("导航行为", "鼠标侧键按下：标签为空 结果=不处理，保留系统默认行为");
                return;
            }

            bool handled = updateKind == PointerUpdateKind.XButton1Pressed
                ? navigation.TryGoBack()
                : navigation.TryGoForward();
            e.Handled = handled;
            UiLogger.Log("导航行为", updateKind == PointerUpdateKind.XButton1Pressed ? "鼠标 XButton1 后退" : "鼠标 XButton2 前进"
                + " 当前目录=" + (string.IsNullOrEmpty(navigation.CurrentPath) ? "此电脑" : navigation.CurrentPath)
                + " 结果=" + (handled ? "已执行导航并标记事件已处理" : "CanExecute 不满足，未处理事件以保留系统默认行为"));
            return;
        }

        if (!properties.IsLeftButtonPressed)
        {
            UiLogger.Log("程序行为", "列表按下鼠标按键=" + DescribePressedButtons(properties) + " 结果=不是鼠标左键，不进入拖动与框选流程");
            return;
        }
        ScrollBar? pressedScrollBar = FindPressedScrollBar(e.Source as Visual);
        if (pressedScrollBar != null)
        {
            Point scrollBarPoint = e.GetPosition(this);
            UiLogger.Log("程序行为", "列表滚动条上按下左键：滚动条方向=" + (pressedScrollBar.Orientation == Avalonia.Layout.Orientation.Vertical ? "纵向" : "横向")
                + " 按下位置=横坐标" + scrollBarPoint.X + "、纵坐标" + scrollBarPoint.Y
                + " 结果=已忽略，不记录框选起点也不记录拖拽按下，避免拖动滚动条时触发表格行拖动选中");
            return;
        }
        Border? border = FindRowBorder(e.Source as Visual, out bool pressedOnCheckBox);
        if (border != null && pressedOnCheckBox)
        {
            if (border.DataContext is FileRow checkBoxRow)
            {
                UiLogger.Log("程序行为", "列表条目行首勾选框上按下左键：行路径=" + checkBoxRow.FullPath + " 结果=不进入拖动与框选流程，该点击交由勾选框处理");
            }
        }
        else if (border == null)
        {
            Point position = e.GetPosition(this.ListHost);
            if (position.X < 0.0 || position.Y < 0.0 || position.X > this.ListHost.Bounds.Width || position.Y > this.ListHost.Bounds.Height)
            {
                UiLogger.Log("程序行为", "列表面板按下左键：按下位置=横坐标" + position.X + "、纵坐标" + position.Y + " 结果=按下位置不在列表区域内，不进入拖动与框选流程");
            }
            else
            {
                this.bandPressPoint = position;
                this.bandPressActive = true;
                UiLogger.Log("程序行为", "列表空白处按下左键：按下位置=横坐标" + position.X + "、纵坐标" + position.Y + " 结果=已记录框选起点，拖动超过6像素后开始框选多选");
            }
        }
        else if (border.DataContext is FileRow pressedRow)
        {
            this.SelectRowOnPointer(pressedRow, e.KeyModifiers);
            this.dragRow = pressedRow;
            this.dragPressEvent = e;
            this.dragPressPoint = e.GetPosition(this);
            UiLogger.Log("程序行为", "列表条目上按下左键：行路径=" + pressedRow.FullPath + " 条目类型=" + (pressedRow.IsDirectory ? "目录" : "文件")
                + " 按下位置=横坐标" + this.dragPressPoint.X + "、纵坐标" + this.dragPressPoint.Y
                + " 结果=已记录按下状态，拖动超过6像素后发起系统拖拽");
        }
    }

    /// <summary>指针移动：超过 6 像素后开始或推进框选，或发起列表内条目拖拽。</summary>
    private void OnPointerMovedForDrag(object? sender, PointerEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (this.bandPressActive)
        {
            Point bandPoint = e.GetPosition(this.ListHost);
            if (!this.bandActive)
            {
                double offsetX = bandPoint.X - this.bandPressPoint.X;
                double offsetY = bandPoint.Y - this.bandPressPoint.Y;
                if (offsetX * offsetX + offsetY * offsetY <= 36.0)
                {
                    return;
                }
                this.BeginBand();
                if (!this.bandActive)
                {
                    return;
                }
                e.Pointer.Capture(this);
            }
            this.UpdateBand(bandPoint);
            return;
        }
        PointerPressedEventArgs? pressEvent = this.dragPressEvent;
        FileRow? pressedRow = this.dragRow;
        if (!this.dragStarted && pressEvent != null && pressedRow != null)
        {
            Point dragPoint = e.GetPosition(this);
            double offsetX = dragPoint.X - this.dragPressPoint.X;
            double offsetY = dragPoint.Y - this.dragPressPoint.Y;
            if (offsetX * offsetX + offsetY * offsetY > 36.0)
            {
                this.dragStarted = true;
                this.BeginFileDrag(pressEvent, pressedRow);
            }
        }
    }

    /// <summary>指针松开：结束框选或清掉本次按下的拖拽状态，并补记未达阈值的普通点击日志。</summary>
    private void OnPointerReleasedForDrag(object? sender, PointerReleasedEventArgs e)
    {
        bool wasBandActive = this.bandActive;
        bool wasBandPressActive = this.bandPressActive;
        FileRow? pressedRow = this.dragRow;
        bool wasDragStarted = this.dragStarted;
        if (wasBandActive)
        {
            e.Pointer.Capture(null);
            this.FinishBand();
        }
        else if (wasBandPressActive)
        {
            UiLogger.Log("程序行为", "列表空白处松开左键：按下位置=横坐标" + this.bandPressPoint.X + "、纵坐标" + this.bandPressPoint.Y
                + " 结果=未超过6像素阈值，未开始框选，本次为普通点击");
        }
        this.ClearBandPress();
        if (pressedRow != null)
        {
            if (!wasDragStarted)
            {
                UiLogger.Log("程序行为", "列表条目上松开左键：行路径=" + pressedRow.FullPath
                    + " 结果=未超过6像素阈值，未发起系统拖拽，本次为普通点击");
            }
            this.ClearDragPress();
        }
    }

    /// <summary>清掉条目拖拽的按下状态。</summary>
    private void ClearDragPress()
    {
        this.dragRow = null;
        this.dragPressEvent = null;
        this.dragStarted = false;
    }

    /// <summary>清掉空白处框选的按下状态（框选本身是否进行中由 bandActive 单独记录）。</summary>
    private void ClearBandPress()
    {
        this.bandPressActive = false;
    }

    /// <summary>开始框选：记录起点、收集可选条目矩形、清空原选中并显示框选矩形。</summary>
    private void BeginBand()
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "框选开始：标签视图模型为空 结果=失败，未显示框选矩形，本次框选取消");
            this.bandPressActive = false;
            return;
        }
        this.bandActive = true;
        this.bandStartPoint = this.bandPressPoint;
        this.bandEndPoint = this.bandPressPoint;
        this.bandRowRects = CollectBandRowRects(viewModel);
        this.RowList.SelectedItem = null;
        this.TileList.SelectedItem = null;
        Border band = new Border();
        band.IsHitTestVisible = false;
        band.ZIndex = 20;
        band.Background = new SolidColorBrush(Color.FromArgb(40, 76, 194, byte.MaxValue));
        band.BorderBrush = new SolidColorBrush(Color.FromArgb(180, 76, 194, byte.MaxValue));
        band.BorderThickness = new Thickness(1.0);
        band.CornerRadius = new CornerRadius(2.0);
        band.RenderTransform = new TranslateTransform();
        this.bandBorder = band;
        this.ListHost.Children.Add(band);
        UiLogger.Log("程序行为", "框选开始：起点=横坐标" + this.bandStartPoint.X + "、纵坐标" + this.bandStartPoint.Y
            + " 可选条目数=" + this.bandRowRects.Count + " 列表原选中=已清空 结果=已显示框选矩形并开始框选多选");
    }

    /// <summary>推进框选：把矩形限制在列表区域内移动与缩放，并按相交情况实时切换条目选中状态。</summary>
    private void UpdateBand(Point hostPoint)
    {
        double endX = Math.Max(0.0, Math.Min(hostPoint.X, this.ListHost.Bounds.Width));
        double endY = Math.Max(0.0, Math.Min(hostPoint.Y, this.ListHost.Bounds.Height));
        this.bandEndPoint = new Point(endX, endY);
        double left = Math.Min(this.bandStartPoint.X, endX);
        double top = Math.Min(this.bandStartPoint.Y, endY);
        double width = Math.Abs(endX - this.bandStartPoint.X);
        double height = Math.Abs(endY - this.bandStartPoint.Y);
        Border? band = this.bandBorder;
        if (band == null)
        {
            return;
        }
        if (band.RenderTransform is TranslateTransform translate)
        {
            translate.X = left;
            translate.Y = top;
        }
        band.Width = width;
        band.Height = height;
        foreach (BandRowRect rowRect in this.bandRowRects)
        {
            double overlapWidth = Math.Min(rowRect.Rect.Right, left + width) - Math.Max(rowRect.Rect.Left, left);
            double overlapHeight = Math.Min(rowRect.Rect.Bottom, top + height) - Math.Max(rowRect.Rect.Top, top);
            bool inside = overlapWidth > 0.0 && overlapHeight > 0.0;
            if (rowRect.Row.IsSelected != inside)
            {
                rowRect.Row.IsSelected = inside;
            }
        }
    }

    /// <summary>收集当前可见条目在列表面板坐标系中的矩形（框选开始时快照一次）。</summary>
    private List<BandRowRect> CollectBandRowRects(FileTabViewModel viewModel)
    {
        List<BandRowRect> rowRects = new List<BandRowRect>();
        ListBox list = viewModel.IsRowStyleLayout ? this.RowList : this.TileList;
        foreach (FileRow visibleRow in viewModel.VisibleRows)
        {
            Border? border = FindRowBorder(list, visibleRow);
            if (border != null)
            {
                Point? origin = border.TranslatePoint(new Point(0.0, 0.0), this.ListHost);
                if (origin.HasValue)
                {
                    rowRects.Add(new BandRowRect(visibleRow, new Rect(origin.Value, border.Bounds.Size)));
                }
            }
        }
        return rowRects;
    }

    /// <summary>结束框选：移除框选矩形，统计最终选中的条目并刷新右侧信息窗格。</summary>
    private void FinishBand()
    {
        Border? band = this.bandBorder;
        if (band != null)
        {
            this.ListHost.Children.Remove(band);
        }
        this.bandBorder = null;
        this.bandActive = false;
        double left = Math.Min(this.bandStartPoint.X, this.bandEndPoint.X);
        double top = Math.Min(this.bandStartPoint.Y, this.bandEndPoint.Y);
        double right = Math.Max(this.bandStartPoint.X, this.bandEndPoint.X);
        double bottom = Math.Max(this.bandStartPoint.Y, this.bandEndPoint.Y);
        int selectedCount = 0;
        List<string> selectedPaths = new List<string>();
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel != null)
        {
            foreach (FileRow visibleRow in viewModel.VisibleRows)
            {
                if (visibleRow.IsSelected)
                {
                    selectedCount++;
                    selectedPaths.Add(visibleRow.FullPath);
                }
            }
        }
        string resultText = selectedCount == 0
            ? "框选完成，矩形内没有条目被选中"
            : "成功，已完成框选多选并刷新信息窗格";
        UiLogger.Log("程序行为", "框选结束：矩形范围=左上角(横坐标" + left + "、纵坐标" + top + ")、右下角(横坐标" + right + "、纵坐标" + bottom + ")"
            + "、宽" + (right - left) + "、高" + (bottom - top)
            + " 选中条目数=" + selectedCount + " 选中条目=" + string.Join("、", selectedPaths) + " 结果=" + resultText);
        this.UpdateInfoPane();
    }

    /// <summary>按条目找它在列表里的行容器（框选收集矩形时用）。</summary>
    private static Border? FindRowBorder(ListBox list, FileRow row)
    {
        if (list.ContainerFromItem(row) is not ListBoxItem item)
        {
            return null;
        }
        foreach (Visual descendant in item.GetVisualDescendants())
        {
            if (descendant is Border border && border.DataContext == row)
            {
                return border;
            }
        }
        return null;
    }

    /// <summary>从命中的可视元素向上找条目行容器，并说明这次按下是否落在行首勾选框上。</summary>
    private static Border? FindRowBorder(Visual? source, out bool pressedOnCheckBox)
    {
        pressedOnCheckBox = false;
        bool passedCheckBox = false;
        for (Visual? current = source; current != null; current = current.GetVisualParent())
        {
            if (current is CheckBox)
            {
                passedCheckBox = true;
            }
            if (current is Border border && border.DataContext is FileRow)
            {
                pressedOnCheckBox = passedCheckBox;
                return border;
            }
        }
        return null;
    }

    /// <summary>拖拽事件的命中元素：事件来源不在本面板内时改用坐标命中测试兜底。</summary>
    private Visual? ResolveDragSource(DragEventArgs e)
    {
        Visual? source = e.Source as Visual;
        for (Visual? current = source; current != null; current = current.GetVisualParent())
        {
            if (current == this)
            {
                return source;
            }
        }
        return this.InputHitTest(e.GetPosition(this)) as Visual;
    }

    /// <summary>越过 6 像素阈值后发起系统拖拽：带上选中条目路径与本机文件项，结束后按实际效果刷新源标签。</summary>
    private async void BeginFileDrag(PointerPressedEventArgs pressEvent, FileRow pressedRow)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        TopLevel? owner = TopLevel.GetTopLevel(this);
        if (viewModel == null || owner == null)
        {
            UiLogger.Log("程序行为", "列表发起拖拽：标签视图模型或所属窗口为空 结果=失败，未发起拖拽");
            return;
        }
        if (!FileDropPolicy.CanDragFrom(viewModel.FileSystemProvider))
        {
            UiLogger.Log("程序行为", "列表发起拖拽：源目录=" + viewModel.CurrentPath + " 按下行=" + pressedRow.FullPath
                + " 结果=失败，压缩包虚拟目录不参与拖拽，未发起拖拽");
            viewModel.ShowMessage("压缩包内的条目不支持拖拽");
            return;
        }
        List<FileRow> rows = CollectTargetRows(viewModel, pressedRow);
        List<string> paths = new List<string>();
        foreach (FileRow row in rows)
        {
            paths.Add(row.FullPath);
        }
        bool carryFileItems = FileDropPolicy.CanDropToExternal(viewModel.FileSystemProvider);
        DataTransfer data = new DataTransfer();
        FileDragPayload payload = new FileDragPayload();
        payload.Paths.AddRange(paths);
        // 目录标签页内拖动按移动语义发起，可供内部移动、也可供外部程序按系统规则接收
        payload.Mode = FileDragMode.MoveOrCopy;
        data.Add(DataTransferItem.Create(FileDropPolicy.Format, payload));
        int fileItemCount = 0;
        if (carryFileItems)
        {
            foreach (string path in paths)
            {
                IStorageItem? item = await FileDropPolicy.TryCreateStorageItemAsync(owner, path);
                if (item != null)
                {
                    data.Add(DataTransferItem.CreateFile(item));
                    fileItemCount++;
                }
            }
        }
        UiLogger.Log("程序行为", "列表发起拖拽：源目录=" + viewModel.CurrentPath + " 按下行=" + pressedRow.FullPath
            + " 拖拽条目数=" + paths.Count + " 拖拽条目=" + string.Join("、", paths)
            + " 是否本机条目=" + (carryFileItems ? "是" : "否") + " 携带文件项数=" + fileItemCount
            + " 拖拽源语义=" + FileDropPolicy.DescribeDragMode(payload.Mode)
            + " 允许效果=移动或复制 发起时修饰键=" + FileDropPolicy.DescribeModifiers(pressEvent.KeyModifiers)
            + " 结果=成功，拖拽内容已交给系统拖放");
        FileDropPolicy.LastInternalDropAction = string.Empty;
        DragDropEffects applied;
        try
        {
            applied = await DragDrop.DoDragDropAsync(pressEvent, data, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch (Exception error)
        {
            UiLogger.LogError("程序行为", "列表拖拽结束：拖拽条目数=" + paths.Count + " 拖拽条目=" + string.Join("、", paths)
                + " 结果=失败，系统拖放过程中出错", error);
            return;
        }
        string internalAction = FileDropPolicy.LastInternalDropAction;
        FileDropPolicy.LastInternalDropAction = string.Empty;
        string appliedDescription = internalAction == "导航" ? "导航（不移动也不复制）" : FileDropPolicy.DescribeEffects(applied);
        string finishResult;
        if (internalAction == "导航")
        {
            finishResult = "目标为本程序的导航落点，只切换了目录，未移动或复制任何条目";
        }
        else if (applied == DragDropEffects.None)
        {
            finishResult = "目标未接收本次拖放，源标签内容保持不变";
        }
        else if ((applied & DragDropEffects.Move) != 0)
        {
            viewModel.Refresh();
            finishResult = "目标按移动接收，源标签已刷新";
        }
        else
        {
            finishResult = "目标按复制接收，源标签内容保持不变";
        }
        UiLogger.Log("程序行为", "列表拖拽结束：拖拽条目数=" + paths.Count + " 拖拽条目=" + string.Join("、", paths)
            + " 目标实际应用效果=" + appliedDescription + " 结果=" + finishResult);
    }

    /// <summary>拖拽进入列表：按落点决定本次拖放允许的效果。</summary>
    private void OnListDragEnter(object? sender, DragEventArgs e)
    {
        this.ApplyListDropEffect(e);
    }

    /// <summary>拖拽在列表内移动：随落点变化更新允许效果与落点高亮。</summary>
    private void OnListDragOver(object? sender, DragEventArgs e)
    {
        this.ApplyListDropEffect(e);
    }

    /// <summary>拖拽离开列表区域：清除落点高亮与日志去重键。</summary>
    private void OnListDragLeave(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        Point position = e.GetPosition(this);
        if (position.X < 0.0 || position.Y < 0.0 || position.X > this.Bounds.Width || position.Y > this.Bounds.Height)
        {
            this.UpdateDropHighlight(null);
            this.dropLogKey = string.Empty;
            UiLogger.Log("程序行为", "拖拽离开列表区域：离开位置=横坐标" + position.X + "、纵坐标" + position.Y
                + " 结果=已清除列表落点高亮与日志去重键");
        }
    }

    /// <summary>评估落点后设置允许效果与高亮，落点状态变化时记一次拖拽经过日志。</summary>
    private void ApplyListDropEffect(DragEventArgs e)
    {
        e.Handled = true;
        ListDropDecision decision = EvaluateListDrop(e);
        e.DragEffects = decision.Effects;
        this.UpdateDropHighlight(decision.RejectReason == null ? decision.RowBorder : null);
        string logKey = decision.DropKind + "|" + decision.TargetDirectory + "|" + (decision.RejectReason ?? string.Empty)
            + "|" + FileDropPolicy.DescribeEffects(decision.Effects);
        if (!string.Equals(logKey, this.dropLogKey, StringComparison.Ordinal))
        {
            this.dropLogKey = logKey;
            UiLogger.Log("程序行为", "列表拖拽经过落点：落点类型=" + decision.DropKind + " 目标目录=" + decision.TargetDirectory
                + " 拖放来源=" + (decision.IsInternalDrag ? "本程序发起" : "外部程序拖入")
                + " 拖拽源语义=" + FileDropPolicy.DescribeDragMode(decision.DragMode)
                + " 源条目数=" + decision.SourcePaths.Count + " 源条目=" + string.Join("、", decision.SourcePaths)
                + " 修饰键=" + FileDropPolicy.DescribeModifiers(e.KeyModifiers)
                + " 效果=" + FileDropPolicy.DescribeEffects(decision.Effects)
                + " 结果=" + (decision.RejectReason == null ? "允许在该落点放置" : "拒绝放置，原因：" + decision.RejectReason));
        }
    }

    /// <summary>执行列表内拖放：按允许效果移动或复制源条目，并刷新位于目标目录的标签。</summary>
    private void OnListDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        ListDropDecision decision = EvaluateListDrop(e);
        e.DragEffects = decision.Effects;
        this.UpdateDropHighlight(null);
        this.dropLogKey = string.Empty;
        if (decision.RejectReason != null || decision.TargetTab == null)
        {
            UiLogger.Log("程序行为", "列表拖放执行：落点类型=" + decision.DropKind + " 目标目录=" + decision.TargetDirectory
                + " 拖放来源=" + (decision.IsInternalDrag ? "本程序发起" : "外部程序拖入")
                + " 拖拽源语义=" + FileDropPolicy.DescribeDragMode(decision.DragMode)
                + " 源条目数=" + decision.SourcePaths.Count + " 源条目=" + string.Join("、", decision.SourcePaths)
                + " 修饰键=" + FileDropPolicy.DescribeModifiers(e.KeyModifiers)
                + " 效果=" + FileDropPolicy.DescribeEffects(decision.Effects)
                + " 结果=失败，本次拖放未执行，原因：" + (decision.RejectReason ?? "未找到标签视图模型"));
            return;
        }
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        if (mainViewModel == null)
        {
            UiLogger.Log("程序行为", "列表拖放执行：落点类型=" + decision.DropKind + " 目标目录=" + decision.TargetDirectory
                + " 结果=失败，未找到主窗口视图模型，本次拖放未执行");
            return;
        }
        bool isMove = (decision.Effects & DragDropEffects.Move) != 0;
        int successCount = mainViewModel.TransferPathsToDirectory(decision.TargetTab, decision.TargetDirectory, decision.SourcePaths, isMove, out int failedCount);
        foreach (object tab in mainViewModel.Tabs)
        {
            if (tab is FileTabViewModel fileTab && FileDropPolicy.IsSameDirectory(fileTab.CurrentPath, decision.TargetDirectory))
            {
                fileTab.Refresh();
            }
        }
        string actionText = isMove ? "移动" : "复制";
        if (decision.IsInternalDrag)
        {
            FileDropPolicy.LastInternalDropAction = actionText;
        }
        decision.TargetTab.ShowMessage("拖放完成（" + actionText + "）：目标=" + decision.TargetDirectory
            + " 成功 " + successCount + " 项，失败 " + failedCount + " 项");
        UiLogger.Log("程序行为", "列表拖放执行：落点类型=" + decision.DropKind + " 动作=" + actionText
            + " 拖放来源=" + (decision.IsInternalDrag ? "本程序发起" : "外部程序拖入")
            + " 拖拽源语义=" + FileDropPolicy.DescribeDragMode(decision.DragMode)
            + " 源条目数=" + decision.SourcePaths.Count + " 源条目=" + string.Join("、", decision.SourcePaths)
            + " 修饰键=" + FileDropPolicy.DescribeModifiers(e.KeyModifiers)
            + " 目标目录=" + decision.TargetDirectory
            + " 效果=" + FileDropPolicy.DescribeEffects(decision.Effects)
            + " 成功条数=" + successCount + " 失败条数=" + failedCount
            + " 结果=已执行，已刷新位于目标目录的标签并提示用户");
    }

    /// <summary>评估一次拖放：判定落点类型、目标目录与源条目是否匹配，得出允许效果或拒绝原因。</summary>
    private ListDropDecision EvaluateListDrop(DragEventArgs e)
    {
        ListDropDecision decision = new ListDropDecision();
        decision.TargetTab = this.ViewModel;
        if (decision.TargetTab == null)
        {
            decision.RejectReason = "未找到标签视图模型";
        }
        Visual? source = ResolveDragSource(e);
        decision.RowBorder = FindRowBorder(source, out _);
        if (decision.RowBorder != null && decision.RowBorder.DataContext is FileRow row)
        {
            decision.DropKind = row.IsDirectory ? "文件夹行" : "文件行";
            if (row.IsDirectory)
            {
                decision.TargetDirectory = row.FullPath;
            }
            else if (decision.RejectReason == null)
            {
                decision.RejectReason = "文件行不是容器，不能接收拖放";
            }
        }
        else
        {
            decision.DropKind = "列表空白处";
            if (decision.TargetTab != null)
            {
                decision.TargetDirectory = decision.TargetTab.CurrentPath;
            }
            if (decision.RejectReason == null && string.IsNullOrEmpty(decision.TargetDirectory))
            {
                decision.RejectReason = "当前没有打开的目录（此电脑根视图），不能接收拖放";
            }
        }
        decision.SourcePaths = FileDropPolicy.CollectSourcePaths(e.DataTransfer, out decision.IsInternalDrag,
            out decision.DragMode);
        if (decision.RejectReason == null && decision.SourcePaths.Count == 0)
        {
            decision.RejectReason = "拖放内容中没有可用的本机路径";
        }
        if (decision.RejectReason == null && decision.TargetTab != null)
        {
            string mismatchReason = FileDropPolicy.CheckSourceTargetMatch(decision.SourcePaths, decision.IsInternalDrag, decision.TargetTab.FileSystemProvider);
            if (mismatchReason.Length > 0)
            {
                decision.RejectReason = mismatchReason;
            }
            else if (!FileDropPolicy.IsDropTargetValid(decision.SourcePaths, decision.TargetDirectory, Directory.Exists(decision.TargetDirectory)))
            {
                decision.RejectReason = "目标目录不存在、与源条目同目录，或位于源文件夹自身内部";
            }
            else
            {
                decision.Effects = FileDropPolicy.ResolveEffects(decision.SourcePaths[0], decision.TargetDirectory,
                    e.KeyModifiers, decision.DragMode);
            }
        }
        return decision;
    }

    /// <summary>切换落点高亮：给目标行加上 droptarget 样式类，离开的行去掉该样式类。</summary>
    private void UpdateDropHighlight(Border? rowBorder)
    {
        if (this.dropHighlight != rowBorder)
        {
            if (this.dropHighlight != null)
            {
                this.dropHighlight.Classes.Remove("droptarget");
            }
            this.dropHighlight = rowBorder;
            rowBorder?.Classes.Add("droptarget");
        }
    }

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control control && control.DataContext is FileRow row)
        {
            this.ViewModel?.OpenEntry(row);
            UiLogger.Log("程序行为", "双击列表条目：行路径=" + row.FullPath + " 条目类型=" + (row.IsDirectory ? "目录" : "文件")
                + " 结果=" + (row.IsDirectory ? "成功，已进入该目录" : "已按标签页规则打开该条目"));
            e.Handled = true;
        }
    }

    /// <summary>双击列表空白处返回上一级。</summary>
    private void OnListBackgroundDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Handled)
        {
            UiLogger.Log("程序行为", "双击列表空白处：事件已由列表条目处理 结果=已忽略，未返回上一级");
            return;
        }
        FileTabViewModel? viewModel = this.ViewModel;
        string originalPath = viewModel == null ? string.Empty : viewModel.CurrentPath;
        viewModel?.NavigateUp();
        UiLogger.Log("程序行为", "双击列表空白处返回上一级：原路径=" + (originalPath.Length == 0 ? "此电脑" : originalPath)
            + " 结果=" + (originalPath.Length == 0 ? "失败，当前没有打开的目录，未返回上一级" : "成功，已执行返回上一级"));
        e.Handled = true;
    }

    private void OnRowCheckChanged(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        int checkedCount = viewModel == null ? 0 : viewModel.GetCheckedRows().Count;
        UiLogger.Log("程序行为", "列表勾选状态变化：已勾选条目数=" + checkedCount + " 结果=成功，已刷新右侧信息窗格");
        this.UpdateInfoPane();
    }

    /// <summary>空白处右键菜单打开前：按当前目录启用菜单项，并把适用的系统右键菜单项注入占位子菜单。</summary>
    private void OnBackgroundMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu)
        {
            UiLogger.Log("程序行为", "空白处右键菜单打开：事件来源不是右键菜单 结果=失败，未准备菜单项");
            return;
        }
        ContextMenuSingleton.PrepareOpen(menu);
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "空白处右键菜单打开：当前目录=未取到 结果=失败，未找到标签视图模型，未准备菜单项");
            return;
        }
        string currentPath = viewModel.CurrentPath;
        string directoryText = currentPath.Length == 0 ? "此电脑" : currentPath;
        bool hasDirectory = currentPath.Length > 0;
        MenuItem? navigateUpItem = FindMenuItemByTag(menu, "MenuNavigateUp");
        if (navigateUpItem != null)
        {
            navigateUpItem.IsEnabled = hasDirectory;
        }
        MenuItem? newFolderItem = FindMenuItemByTag(menu, "MenuNewFolder");
        if (newFolderItem != null)
        {
            newFolderItem.IsEnabled = hasDirectory;
        }
        UpdateDevelopmentToolMenuItems(menu, viewModel, null);
        MenuItem? systemMenuHost = FindSystemMenuHost(menu);
        if (systemMenuHost == null)
        {
            UiLogger.Log("程序行为", "空白处右键菜单打开：当前目录=" + directoryText + " 结果=失败，未找到系统菜单项占位子菜单，未添加系统菜单项");
            return;
        }
        systemMenuHost.Items.Clear();
        ISystemContextMenuService? systemContextMenuService = this.MainViewModel?.SystemContextMenus;
        if (viewModel.FileSystemProvider is not DefaultFileSystemProvider)
        {
            // 远程（SFTP / FTP）与压缩包标签没有本机目录，不塞入本地系统菜单项
            systemMenuHost.IsVisible = false;
            UiLogger.Log("程序行为", "空白处右键菜单打开：当前目录=" + directoryText
                + " 结果=远程或压缩包标签，保持本程序有限菜单，未加载本地系统菜单项");
            return;
        }
        if (!hasDirectory || systemContextMenuService == null || !systemContextMenuService.IsSupported)
        {
            systemMenuHost.IsVisible = false;
            UiLogger.Log("程序行为", "空白处右键菜单打开：当前目录=" + directoryText + " 适用条目数=0 结果="
                + (hasDirectory ? "当前系统不支持系统右键菜单管理，未添加系统菜单项" : "此电脑根视图没有具体目录，未添加系统菜单项"));
            return;
        }
        IReadOnlyList<SystemContextMenuEntry> entries;
        string menuSourceText = "系统外壳实时菜单";
        UiWatchdog.EnterStage("Shell 菜单枚举");
        try
        {
            entries = systemContextMenuService.EnumerateShellMenu(currentPath, true);
            if (entries.Count == 0)
            {
                entries = SystemContextMenuPolicy.SelectForBackground(systemContextMenuService.Enumerate(), currentPath);
                menuSourceText = "注册表静态菜单（外壳实时菜单不可用时回退）";
            }
        }
        finally
        {
            UiWatchdog.LeaveStage("Shell 菜单枚举");
        }
        if (entries.Count == 0)
        {
            systemMenuHost.IsVisible = false;
            UiLogger.Log("程序行为", "空白处右键菜单打开：当前目录=" + directoryText + " 适用条目数=0 结果=成功，没有适用的系统菜单项，已隐藏系统右键菜单子菜单");
            return;
        }
        AppendSystemMenuItems(systemMenuHost.Items, entries, this.OnBackgroundSystemMenuEntryClick);
        systemMenuHost.IsVisible = true;
        UiLogger.Log("程序行为", "空白处右键菜单打开：当前目录=" + directoryText + " 菜单来源=" + menuSourceText
            + " 顶层条目数=" + entries.Count + " 全部条目数=" + CountMenuEntries(entries)
            + " 结果=成功，已加载当前文件夹的全部已启用系统右键菜单");
    }

    /// <summary>把系统菜单项（含子菜单与分隔线）递归加入目标菜单集合。</summary>
    private static void AppendSystemMenuItems(ItemCollection target, IReadOnlyList<SystemContextMenuEntry> entries,
        EventHandler<RoutedEventArgs> clickHandler)
    {
        SystemMenuUiBuilder.Append(target, entries, clickHandler);
    }

    /// <summary>统计菜单项总数（不含分隔线，含子菜单）。</summary>
    private static int CountMenuEntries(IReadOnlyList<SystemContextMenuEntry> entries)
    {
        int count = 0;
        foreach (SystemContextMenuEntry entry in entries)
        {
            if (!entry.IsSeparator)
            {
                count++;
            }
            count += CountMenuEntries(entry.Children);
        }
        return count;
    }

    /// <summary>
    /// 右键请求：Windows 本地标签改弹原生外壳菜单——同一张原生菜单里先放本程序命令，
    /// 再插入系统静态动词与全部第三方 Shell 扩展（含级联子菜单、动态动词、图标与盾牌标识）。
    /// 非 Windows 平台、远程 / 压缩包标签、原生菜单构建失败或超时时不拦截，继续使用既有 Avalonia 菜单。
    /// </summary>
    private async void OnListContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        ISystemContextMenuService? service = mainViewModel == null ? null : mainViewModel.SystemContextMenus;
        if (viewModel == null || service == null || !service.SupportsNativeShellMenu)
        {
            // 非 Windows 平台或服务缺失：保持原有 Avalonia 菜单
            return;
        }

        // 表头右键由 HeaderGrid 自身的「显示列」复选框菜单接管，不进入文件列表的原生外壳菜单流程
        if (e.Source is Visual sourceVisual
            && (ReferenceEquals(sourceVisual, this.HeaderGrid) || this.HeaderGrid.IsVisualAncestorOf(sourceVisual)))
        {
            return;
        }
        if (this.nativeMenuActive)
        {
            e.Handled = true;
            UiLogger.Log("程序行为", "文件列表右键请求：已有原生菜单正在构建或显示，结果=忽略本次重复请求");
            return;
        }
        if (viewModel.FileSystemProvider is not DefaultFileSystemProvider)
        {
            UiLogger.Log("程序行为", "文件列表右键请求：当前目录=" + (viewModel.CurrentPath.Length == 0 ? "此电脑" : viewModel.CurrentPath)
                + " 结果=远程或压缩包标签，保持本程序有限菜单，不加载本地系统菜单项");
            return;
        }
        Border? rowBorder = FindRowBorder(e.Source as Visual, out _);
        FileRow? contextRow = rowBorder != null && rowBorder.DataContext is FileRow hitRow ? hitRow : null;
        bool isBackground = contextRow == null;
        if (isBackground && string.IsNullOrEmpty(viewModel.CurrentPath))
        {
            UiLogger.Log("程序行为", "文件列表右键请求：当前目录=此电脑 结果=根视图没有具体目录，保持本程序菜单，不加载系统菜单项");
            return;
        }
        List<FileRow> targets = isBackground
            ? new List<FileRow>()
            : CollectTargetRows(viewModel, contextRow!);
        Point point;
        if (!e.TryGetPosition(this, out point))
        {
            point = new Point(12.0, 12.0);
        }
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        PixelPoint screenPoint = topLevel == null
            ? new PixelPoint((int)point.X, (int)point.Y)
            : topLevel.PointToScreen(point);
        NativeContextMenuRequest request = new NativeContextMenuRequest();
        request.IsBackground = isBackground;
        request.ScreenX = screenPoint.X;
        request.ScreenY = screenPoint.Y;
        request.ExtendedVerbs = this.contextShiftPressed;
        request.CanRename = !isBackground;
        if (topLevel is Avalonia.Controls.Window ownerWindow)
        {
            request.OwnerWindow = ownerWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        }
        if (isBackground)
        {
            request.Paths.Add(viewModel.CurrentPath);
        }
        else
        {
            foreach (FileRow row in targets)
            {
                request.Paths.Add(row.FullPath);
            }
        }
        request.Commands.AddRange(this.BuildOwnContextCommands(viewModel, isBackground, contextRow, targets));
        this.systemMenuContextRow = contextRow;
        // 先关闭可能已打开的 Avalonia 菜单并标记已处理，避免两张菜单同时弹出。
        ContextMenuSingleton.CloseCurrent();
        this.nativeMenuActive = true;
        e.Handled = true;
        UiLogger.Log("程序行为", "文件列表右键请求：落点=" + (isBackground ? "列表空白处" : "列表条目")
            + " 右键条目=" + (contextRow == null ? "无" : contextRow.FullPath)
            + " 条目类型=" + (contextRow == null ? "无" : (contextRow.IsDirectory ? "目录" : "文件"))
            + " 操作目标数=" + targets.Count + " 操作目标=" + (targets.Count == 0 ? "无" : string.Join("、", targets.ConvertAll(delegate (FileRow row) { return row.FullPath; })))
            + " 本程序命令数=" + request.Commands.Count
            + " 弹出位置=横坐标" + screenPoint.X + "、纵坐标" + screenPoint.Y
            + " 结果=已请求原生外壳菜单（系统项与第三方扩展随外壳加载）");
        UserActionLog.Success("右键打开文件列表菜单", "文件列表",
            isBackground ? "列表空白处(" + viewModel.CurrentPath + ")" : (contextRow == null ? "列表条目" : contextRow.FullPath),
            "已弹出当前文件夹的原生右键菜单", "本程序命令数=" + request.Commands.Count + " 操作目标数=" + targets.Count);
        NativeContextMenuResult result;
        UiWatchdog.EnterStage("Shell 原生菜单");
        try
        {
            result = await service.ShowNativeShellMenuAsync(request);
        }
        catch (Exception error)
        {
            UiLogger.LogError("程序行为", "文件列表右键请求：落点=" + (isBackground ? "列表空白处" : "列表条目")
                + " 结果=失败，请求原生外壳菜单时出错，改为弹出本程序菜单", error);
            result = null;
        }
        finally
        {
            UiWatchdog.LeaveStage("Shell 原生菜单");
            this.nativeMenuActive = false;
        }
        if (result != null && result.SuppressFallback)
        {
            UiLogger.Log("程序行为", "文件列表右键请求：结果=忽略重复请求，不弹出降级菜单；说明=" + result.Message);
            return;
        }
        if (result == null || !result.MenuShown)
        {
            UiLogger.Log("程序行为", "文件列表右键请求：落点=" + (isBackground ? "列表空白处" : "列表条目")
                + " 结果=降级，原生外壳菜单未显示（原因：" + (result == null ? "请求出错" : result.Message)
                + "），改为弹出本程序菜单");
            this.OpenFallbackContextMenu(isBackground, rowBorder);
            return;
        }
        if (result.OwnCommandId >= 0)
        {
            this.ExecuteOwnContextCommand(result.OwnCommandId, contextRow, targets, isBackground);
        }
        else if (result.ShellCommandInvoked)
        {
            // 新建、删除、重命名、粘贴等命令可能改变磁盘；刷新所有显示同一目录的标签。
            this.RefreshTabsForShellCommand(viewModel.CurrentPath);
        }
        UiLogger.Log("程序行为", "文件列表右键请求结束：落点=" + (isBackground ? "列表空白处" : "列表条目")
            + " 原生菜单已显示=True 选择的本程序命令编号=" + result.OwnCommandId
            + " 系统或扩展命令已唤起=" + result.ShellCommandInvoked
            + " 说明=" + result.Message);
    }

    /// <summary>Shell 命令执行后刷新当前目录及其他同路径文件标签，保留远程与压缩包标签。</summary>
    private void RefreshTabsForShellCommand(string currentPath)
    {
        if (this.MainViewModel == null || string.IsNullOrWhiteSpace(currentPath))
        {
            return;
        }
        foreach (object item in this.MainViewModel.Tabs)
        {
            if (item is FileTabViewModel tab
                && tab.FileSystemProvider is DefaultFileSystemProvider
                && string.Equals(tab.CurrentPath, currentPath, StringComparison.OrdinalIgnoreCase))
            {
                tab.Refresh();
            }
        }
    }

    /// <summary>弹出既有的 Avalonia 右键菜单（原生外壳菜单降级时使用）。</summary>
    private void OpenFallbackContextMenu(bool isBackground, Border? rowBorder)
    {
        Control? target = isBackground ? this.ListAreaGrid : rowBorder;
        ContextMenu? menu = target == null ? null : target.ContextMenu;
        if (target == null || menu == null)
        {
            UiLogger.Log("程序行为", "弹出本程序右键菜单：落点=" + (isBackground ? "列表空白处" : "列表条目")
                + " 结果=失败，未找到可用的右键菜单实例");
            return;
        }
        menu.Open(target);
        UiLogger.Log("程序行为", "弹出本程序右键菜单：落点=" + (isBackground ? "列表空白处" : "列表条目")
            + " 结果=成功，已弹出本程序命令与系统菜单项子菜单");
    }

    /// <summary>按落点与多选情况生成本程序命令列表：单文件 / 文件夹 / 多选 / 空白处各有不同项。</summary>
    private List<NativeContextMenuCommand> BuildOwnContextCommands(FileTabViewModel viewModel, bool isBackground,
        FileRow? contextRow, List<FileRow> targets)
    {
        List<NativeContextMenuCommand> commands = new List<NativeContextMenuCommand>();
        if (isBackground)
        {
            // 打开类命令按自然语义聚在一起；导航类放在其后，以分隔线区分。
            if (viewModel.CanOpenTerminal)
            {
                AddNativeCommand(commands, BackgroundCommandTerminal,
                    string.IsNullOrWhiteSpace(viewModel.TerminalToolName)
                        ? "在此处打开终端" : "在此处打开 " + viewModel.TerminalToolName, true, false);
            }
            if (viewModel.CanOpenVsCode)
            {
                AddNativeCommand(commands, BackgroundCommandVsCode, "用 VS Code 打开当前目录", true, false);
            }
            if (viewModel.CanOpenLocalDevelopmentTools)
            {
                AddNativeCommand(commands, BackgroundCommandCmd, "在此打开 Windows cmd", true, false);
            }
            AddNativeSeparator(commands);
            AddNativeCommand(commands, BackgroundCommandNavigateUp, "返回上一级",
                viewModel.CurrentPath.Length > 0, false);
            return commands;
        }
        bool single = targets.Count == 1;
        bool multiple = targets.Count > 1;
        string countSuffix = multiple ? "（" + targets.Count + " 项）" : string.Empty;
        AddNativeCommand(commands, RowCommandOpenInNewTab, "在新标签打开",
            single && targets[0].IsDirectory, false);
        AddNativeCommand(commands, RowCommandCopyPath, "复制完整路径" + countSuffix,
            targets.Count > 0, false);
        AddNativeSeparator(commands);
        AddNativeCommand(commands, RowCommandCompress, "压缩为…" + countSuffix, targets.Count > 0, false);
        bool canExtract = single && !targets[0].IsDirectory && IsArchiveFilePath(targets[0].FullPath);
        AddNativeCommand(commands, RowCommandExtract, "解压到…", canExtract, false);
        if (single && targets[0].IsDirectory)
        {
            AddNativeCommand(commands, RowCommandPasteToFolder, "粘贴到该文件夹", true, false);
        }
        if (targets.Count == 2)
        {
            AddNativeCommand(commands, RowCommandCompare, "比较所选两项", true, false);
        }
        if (viewModel.CanOpenTerminal)
        {
            AddNativeCommand(commands, RowCommandTerminal,
                string.IsNullOrWhiteSpace(viewModel.TerminalToolName)
                    ? "在此处打开终端" : "在此处打开 " + viewModel.TerminalToolName, true, false);
        }
        if (viewModel.CanOpenVsCode)
        {
            AddNativeCommand(commands, RowCommandVsCode,
                single && !targets[0].IsDirectory ? "用 VS Code 打开此文件" : "用 VS Code 打开", true, false);
        }
        if (viewModel.CanOpenLocalDevelopmentTools)
        {
            AddNativeCommand(commands, RowCommandCmd, "在此打开 Windows cmd", true, false);
        }
        return commands;
    }

    /// <summary>把一条本程序命令加入原生菜单命令列表。</summary>
    private static void AddNativeCommand(List<NativeContextMenuCommand> commands, int commandId, string displayName,
        bool isEnabled, bool isDefault)
    {
        NativeContextMenuCommand command = new NativeContextMenuCommand();
        command.CommandId = commandId;
        command.DisplayName = displayName;
        command.IsEnabled = isEnabled;
        command.IsDefault = isDefault;
        commands.Add(command);
    }

    /// <summary>在原生菜单命令列表里插入一条分隔线。</summary>
    private static void AddNativeSeparator(List<NativeContextMenuCommand> commands)
    {
        NativeContextMenuCommand separator = new NativeContextMenuCommand();
        separator.IsSeparator = true;
        commands.Add(separator);
    }

    /// <summary>判断路径是否带常见压缩包扩展名（决定「解压到…」是否可用）。</summary>
    private static bool IsArchiveFilePath(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        foreach (string candidate in ArchiveExtensions)
        {
            if (string.Equals(extension, candidate, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>执行原生菜单里选择的本程序命令：复用既有右键菜单动作，多选时按全部操作目标处理。</summary>
    private void ExecuteOwnContextCommand(int commandId, FileRow? contextRow, List<FileRow> targets, bool isBackground)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        if (viewModel == null || mainViewModel == null)
        {
            UiLogger.Log("程序行为", "执行本程序右键命令：命令编号=" + commandId
                + " 结果=失败，视图模型为空，本次命令未执行");
            return;
        }
        List<string> paths = new List<string>();
        foreach (FileRow row in targets)
        {
            paths.Add(row.FullPath);
        }
        MenuItem senderItem = new MenuItem();
        senderItem.DataContext = contextRow;
        RoutedEventArgs routedEventArgs = new RoutedEventArgs();
        switch (commandId)
        {
            case RowCommandOpen:
                if (contextRow != null)
                {
                    viewModel.OpenEntry(contextRow);
                }
                break;
            case RowCommandOpenInNewTab:
                if (contextRow != null)
                {
                    if (contextRow.IsDirectory)
                    {
                        mainViewModel.AddTab(contextRow.FullPath);
                    }
                    else
                    {
                        viewModel.OpenEntry(contextRow);
                    }
                }
                break;
            case RowCommandCopy:
                mainViewModel.CopyPathsToClipboard(paths);
                break;
            case RowCommandCut:
                mainViewModel.CutPathsToClipboard(paths);
                break;
            case RowCommandCopyPath:
                _ = mainViewModel.CopyPathTextAsync(paths);
                break;
            case RowCommandCompress:
                this.OnMenuCompressClick(senderItem, routedEventArgs);
                break;
            case RowCommandExtract:
                this.OnMenuExtractClick(senderItem, routedEventArgs);
                break;
            case RowCommandRename:
                this.OnMenuRenameClick(senderItem, routedEventArgs);
                break;
            case RowCommandDelete:
                if (viewModel.GetCheckedRows().Count > 0)
                {
                    viewModel.DeleteChecked();
                }
                else if (contextRow != null)
                {
                    viewModel.DeleteRow(contextRow);
                }
                break;
            case RowCommandPasteToFolder:
                this.OnMenuPasteToFolderClick(senderItem, routedEventArgs);
                break;
            case RowCommandCompare:
                this.OnMenuCompareSelectionClick(senderItem, routedEventArgs);
                break;
            case RowCommandTerminal:
            case BackgroundCommandTerminal:
                this.OnMenuOpenTerminalClick(senderItem, routedEventArgs);
                break;
            case RowCommandVsCode:
            case BackgroundCommandVsCode:
                this.OnMenuOpenVsCodeClick(senderItem, routedEventArgs);
                break;
            case RowCommandCmd:
            case BackgroundCommandCmd:
                this.OnMenuOpenCmdClick(senderItem, routedEventArgs);
                break;
            case BackgroundCommandRefresh:
                this.OnBackgroundRefreshClick(null, routedEventArgs);
                break;
            case BackgroundCommandNavigateUp:
                this.OnBackgroundNavigateUpClick(null, routedEventArgs);
                break;
            case BackgroundCommandPaste:
                this.OnBackgroundPasteClick(null, routedEventArgs);
                break;
            case BackgroundCommandNewFolder:
                this.OnBackgroundNewFolderClick(null, routedEventArgs);
                break;
            case BackgroundCommandSortName:
                viewModel.SetSortField("Name");
                break;
            case BackgroundCommandSortModified:
                viewModel.SetSortField("Modified");
                break;
            case BackgroundCommandSortType:
                viewModel.SetSortField("Type");
                break;
            case BackgroundCommandSortSize:
                viewModel.SetSortField("Size");
                break;
            default:
                UiLogger.Log("程序行为", "执行本程序右键命令：命令编号=" + commandId
                    + " 结果=失败，未知的本程序命令编号，本次命令未执行");
                return;
        }
        UiLogger.Log("程序行为", "执行本程序右键命令：命令编号=" + commandId
            + " 落点=" + (isBackground ? "列表空白处" : "列表条目")
            + " 右键条目=" + (contextRow == null ? "无" : contextRow.FullPath)
            + " 操作目标数=" + targets.Count + " 操作目标=" + (targets.Count == 0 ? "无" : string.Join("、", paths))
            + " 结果=成功，已提交该命令对应的动作");
    }

    /// <summary>空白处右键菜单“刷新”：重新加载当前目录。</summary>
    private void OnBackgroundRefreshClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "空白处右键菜单刷新：未找到标签视图模型 结果=失败，本次刷新未执行");
            return;
        }
        string directoryText = viewModel.CurrentPath.Length == 0 ? "此电脑" : viewModel.CurrentPath;
        viewModel.Refresh();
        UiLogger.Log("程序行为", "空白处右键菜单刷新：当前目录=" + directoryText + " 结果=成功，已重新加载该目录");
    }

    /// <summary>空白处右键菜单“返回上一级”：已在最上级时不执行。</summary>
    private void OnBackgroundNavigateUpClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "空白处右键菜单返回上一级：未找到标签视图模型 结果=失败，本次返回未执行");
            return;
        }
        string currentPath = viewModel.CurrentPath;
        if (currentPath.Length == 0)
        {
            UiLogger.Log("程序行为", "空白处右键菜单返回上一级：当前目录=此电脑 结果=失败，已是最上级，未返回上一级");
            return;
        }
        viewModel.NavigateUp();
        UiLogger.Log("程序行为", "空白处右键菜单返回上一级：原路径=" + currentPath + " 结果=成功，已返回上一级");
    }

    /// <summary>空白处右键菜单“粘贴”：把剪贴板条目粘贴到当前目录。</summary>
    private async void OnBackgroundPasteClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        FileTabViewModel? viewModel = this.ViewModel;
        if (mainViewModel == null || viewModel == null)
        {
            UiLogger.Log("程序行为", "空白处右键菜单粘贴：主窗口或标签视图模型为空 结果=失败，本次粘贴未执行");
            return;
        }
        string directoryText = viewModel.CurrentPath.Length == 0 ? "此电脑" : viewModel.CurrentPath;
        await mainViewModel.PasteFromClipboardAsync(viewModel.CurrentPath);
        UiLogger.Log("程序行为", "空白处右键菜单粘贴：目标目录=" + directoryText
            + " 结果=已请求把剪贴板条目粘贴到该目录（剪贴板为空或目录不可写时由界面提示）");
    }

    /// <summary>空白处右键菜单“新建文件夹…”：输入名称后在当前目录创建文件夹。</summary>
    private async void OnBackgroundNewFolderClick(object? sender, RoutedEventArgs e)
    {
        Avalonia.Controls.Window? owner = TopLevel.GetTopLevel(this) as Avalonia.Controls.Window;
        FileTabViewModel? viewModel = this.ViewModel;
        if (owner == null || viewModel == null)
        {
            UiLogger.Log("程序行为", "空白处右键菜单新建文件夹：所属窗口或标签视图模型为空 结果=失败，本次新建未执行");
            return;
        }
        string currentPath = viewModel.CurrentPath;
        if (currentPath.Length == 0)
        {
            UiLogger.Log("程序行为", "空白处右键菜单新建文件夹：当前目录=此电脑 结果=失败，此电脑视图不能新建文件夹");
            return;
        }
        string? folderName = await InputDialog.Show(owner, "新建文件夹", "请输入文件夹名称：", "新建文件夹");
        if (string.IsNullOrWhiteSpace(folderName))
        {
            UiLogger.Log("程序行为", "空白处右键菜单新建文件夹：目标目录=" + currentPath + " 结果=用户取消，未输入名称，本次新建未执行");
            return;
        }
        string newName = folderName.Trim();
        viewModel.CreateFolder(newName);
        UiLogger.Log("程序行为", "空白处右键菜单新建文件夹：目标目录=" + currentPath + " 新文件夹名称=" + newName
            + " 结果=成功，已提交创建请求并刷新列表（创建失败时由摘要栏提示）");
    }

    /// <summary>空白处菜单里注入的系统菜单项被点击：以当前目录为目标唤起该系统菜单项命令。</summary>
    private void OnBackgroundSystemMenuEntryClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is SystemContextMenuEntry entry)
        {
            MainWindowViewModel? mainViewModel = this.MainViewModel;
            FileTabViewModel? viewModel = this.ViewModel;
            ISystemContextMenuService? systemContextMenuService = mainViewModel?.SystemContextMenus;
            string currentPath = viewModel == null ? string.Empty : viewModel.CurrentPath;
            if (currentPath.Length == 0 || systemContextMenuService == null)
            {
                UiLogger.Log("程序行为", "唤起空白处系统菜单项：条目名称=" + entry.DisplayName + " 注册表完整路径=" + entry.RegistryPath
                    + " 目标目录=未取到 结果=失败，未找到当前目录或系统右键菜单服务，本次唤起未执行");
                return;
            }
            bool succeeded = entry.IsShellMenuEntry
                ? systemContextMenuService.ExecuteShellMenuEntry(entry, currentPath, true)
                : systemContextMenuService.Execute(entry, currentPath);
            UiLogger.Log("程序行为", "唤起空白处系统菜单项：条目名称=" + entry.DisplayName
                + " 菜单来源=" + (entry.IsShellMenuEntry ? "系统外壳实时菜单" : "注册表静态菜单")
                + " 注册表完整路径=" + entry.RegistryPath + " 目标目录=" + currentPath
                + " 结果=" + (succeeded ? "成功，已唤起该系统菜单项命令" : "失败，唤起该系统菜单项命令未成功"));
            if (!succeeded)
            {
                viewModel?.ShowMessage("唤起系统菜单项失败：" + entry.DisplayName);
            }
        }
        else
        {
            UiLogger.Log("程序行为", "唤起空白处系统菜单项：菜单项未关联系统菜单条目 结果=失败，本次唤起未执行");
        }
    }

    private void OnMenuOpenClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is FileRow row)
        {
            this.ViewModel?.OpenEntry(row);
            UiLogger.Log("程序行为", "右键菜单打开：行路径=" + row.FullPath + " 条目类型=" + (row.IsDirectory ? "目录" : "文件")
                + " 结果=" + (row.IsDirectory ? "成功，已进入该目录" : "已按标签页规则打开该条目"));
        }
    }

    private void OnMenuOpenInNewTabClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        FileTabViewModel? viewModel = this.ViewModel;
        if (mainViewModel == null || viewModel == null)
        {
            UiLogger.Log("程序行为", "右键菜单在新标签打开：主窗口或标签视图模型为空 结果=失败，本次操作取消");
            return;
        }
        if (sender is MenuItem menuItem && menuItem.DataContext is FileRow row)
        {
            if (row.IsDirectory)
            {
                mainViewModel.AddTab(row.FullPath);
            }
            else
            {
                viewModel.OpenEntry(row);
            }
            UiLogger.Log("程序行为", "右键菜单在新标签打开：行路径=" + row.FullPath + " 条目类型=" + (row.IsDirectory ? "目录" : "文件")
                + " 结果=" + (row.IsDirectory ? "成功，已新建标签打开该目录" : "已按标签页规则打开该文件"));
        }
    }

    /// <summary>右键菜单「比较所选两项」：按勾选的两个条目打开目录比对或文件比对标签。</summary>
    private void OnMenuCompareSelectionClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        FileTabViewModel? viewModel = this.ViewModel;
        if (mainViewModel == null || viewModel == null)
        {
            UiLogger.Log("程序行为", "右键菜单比较所选两项：主窗口或标签视图模型为空 结果=失败，本次操作取消");
            return;
        }
        if (viewModel.ContentAccess != null || viewModel.FileSystemProvider is ArchiveFileSystemProvider)
        {
            viewModel.ShowMessage("远程连接或压缩包内的条目暂不支持比对");
            UiLogger.Log("程序行为", "右键菜单比较所选两项：路径=" + viewModel.CurrentPath
                + " 结果=失败，远程或压缩包内条目暂不支持比对");
            return;
        }
        List<FileRow> rows = viewModel.GetCheckedRows();
        if (rows.Count != 2)
        {
            viewModel.ShowMessage("请先勾选恰好两项（两个文件夹或两个文件）再开始比对");
            UiLogger.Log("程序行为", "右键菜单比较所选两项：已勾选条目数=" + rows.Count
                + " 结果=失败，需要恰好勾选两项");
            return;
        }
        mainViewModel.OpenCompareTab(rows[0].FullPath, rows[1].FullPath);
        UiLogger.Log("程序行为", "右键菜单比较所选两项：左侧路径=" + rows[0].FullPath
            + " 右侧路径=" + rows[1].FullPath
            + " 左侧类型=" + (rows[0].IsDirectory ? "目录" : "文件")
            + " 右侧类型=" + (rows[1].IsDirectory ? "目录" : "文件")
            + " 结果=成功，已打开比对标签");
    }

    private void OnMenuCopyClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        if (mainViewModel == null)
        {
            UiLogger.Log("程序行为", "右键菜单复制：未找到主窗口视图模型 结果=失败，本次复制取消");
            return;
        }
        if (sender is MenuItem menuItem && menuItem.DataContext is FileRow row)
        {
            mainViewModel.CopyPathsToClipboard(new List<string> { row.FullPath });
            UiLogger.Log("程序行为", "右键菜单复制：行路径=" + row.FullPath
                + " 结果=成功，已把该路径放入剪贴板，粘贴时生效");
        }
    }

    private void OnMenuCutClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        if (mainViewModel == null)
        {
            UiLogger.Log("程序行为", "右键菜单剪切：未找到主窗口视图模型 结果=失败，本次剪切取消");
            return;
        }
        if (sender is MenuItem menuItem && menuItem.DataContext is FileRow row)
        {
            mainViewModel.CutPathsToClipboard(new List<string> { row.FullPath });
            UiLogger.Log("程序行为", "右键菜单剪切：行路径=" + row.FullPath
                + " 结果=成功，已把该路径放入剪贴板，粘贴时将移动该条目");
        }
    }

    /// <summary>右键菜单"粘贴"：把剪贴板条目粘贴进该文件夹。</summary>
    private async void OnMenuPasteToFolderClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? mainViewModel = this.MainViewModel;
        if (mainViewModel == null)
        {
            UiLogger.Log("程序行为", "右键菜单粘贴到该文件夹：未找到主窗口视图模型 结果=失败，本次粘贴取消");
            return;
        }
        if (sender is not MenuItem menuItem || menuItem.DataContext is not FileRow row)
        {
            UiLogger.Log("程序行为", "右键菜单粘贴到该文件夹：菜单项未关联列表条目 结果=失败，本次粘贴取消");
            return;
        }
        if (!row.IsDirectory)
        {
            UiLogger.Log("程序行为", "右键菜单粘贴到该文件夹：行路径=" + row.FullPath + " 条目类型=文件 结果=失败，文件不能作为粘贴目标，本次粘贴取消");
            return;
        }
        await mainViewModel.PasteFromClipboardAsync(row.FullPath);
        UiLogger.Log("程序行为", "右键菜单粘贴到该文件夹：目标目录=" + row.FullPath
            + " 结果=已请求把剪贴板条目粘贴到该目录（剪贴板为空或目录不可写时由界面提示）");
    }

    /// <summary>右键"压缩为…"：选择保存位置后把选中（或右键）条目压缩为新压缩包。</summary>
    private async void OnMenuCompressClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        TopLevel? owner = TopLevel.GetTopLevel(this);
        if (viewModel == null || owner == null)
        {
            UiLogger.Log("程序行为", "右键菜单压缩为：标签视图模型或所属窗口为空 结果=失败，本次压缩取消");
            return;
        }
        if (sender is not MenuItem menuItem || menuItem.DataContext is not FileRow row)
        {
            UiLogger.Log("程序行为", "右键菜单压缩为：菜单项未关联列表条目 结果=失败，本次压缩取消");
            return;
        }
        List<FileRow> rows = CollectTargetRows(viewModel, row);
        UiLogger.Log("程序行为", "右键菜单压缩为：右键行路径=" + row.FullPath + " 操作条目数=" + rows.Count
            + " 结果=成功，已弹出保存位置选择对话框");

        string suggestedName = rows.Count == 1
            ? Path.GetFileNameWithoutExtension(rows[0].DisplayName)
            : "新建压缩包";
        if (string.IsNullOrWhiteSpace(suggestedName))
        {
            suggestedName = "新建压缩包";
        }
        FilePickerSaveOptions options = new FilePickerSaveOptions();
        options.Title = "压缩为";
        options.SuggestedFileName = suggestedName;
        options.DefaultExtension = "zip";
        options.FileTypeChoices = new List<FilePickerFileType>
        {
            new FilePickerFileType("压缩包（ZIP）") { Patterns = new List<string> { "*.zip" } },
            new FilePickerFileType("7z 压缩包") { Patterns = new List<string> { "*.7z" } },
            new FilePickerFileType("tar 归档（含 gzip / bzip2 外层压缩）")
            {
                Patterns = new List<string> { "*.tar", "*.tar.gz", "*.tgz", "*.tar.bz2", "*.tbz2" },
            },
            new FilePickerFileType("单文件压缩流（gzip / bzip2 / xz / zstd）")
            {
                Patterns = new List<string> { "*.gz", "*.bz2", "*.xz", "*.zst" },
            },
        };
        IStorageFile? file = await owner.StorageProvider.SaveFilePickerAsync(options);
        if (file == null)
        {
            UiLogger.Log("程序行为", "右键菜单压缩为：右键行路径=" + row.FullPath
                + " 结果=用户取消，未选择保存位置，本次压缩未执行");
            return;
        }
        string? archivePath = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(archivePath))
        {
            UiLogger.Log("程序行为", "右键菜单压缩为：右键行路径=" + row.FullPath
                + " 结果=失败，所选保存位置不是本地路径，本次压缩未执行");
            return;
        }
        if (string.IsNullOrEmpty(Path.GetExtension(archivePath)))
        {
            archivePath = archivePath + ".zip";
        }
        viewModel.CompressSelection(rows, archivePath);
    }

    /// <summary>右键"解压到…"：选择目标文件夹后解压压缩包，或把包内条目解出到该文件夹。</summary>
    private async void OnMenuExtractClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        TopLevel? owner = TopLevel.GetTopLevel(this);
        if (viewModel == null || owner == null)
        {
            UiLogger.Log("程序行为", "右键菜单解压到：标签视图模型或所属窗口为空 结果=失败，本次解压取消");
            return;
        }
        if (sender is not MenuItem menuItem || menuItem.DataContext is not FileRow row)
        {
            UiLogger.Log("程序行为", "右键菜单解压到：菜单项未关联列表条目 结果=失败，本次解压取消");
            return;
        }
        if (!viewModel.IsExtractableRow(row))
        {
            UiLogger.Log("程序行为", "右键菜单解压到：行路径=" + row.FullPath
                + " 结果=失败，该条目不是压缩包，已提示用户");
            viewModel.ShowMessage("请右键压缩包条目使用「解压到…」");
            return;
        }
        List<FileRow> rows = CollectTargetRows(viewModel, row);
        UiLogger.Log("程序行为", "右键菜单解压到：右键行路径=" + row.FullPath + " 操作条目数=" + rows.Count
            + " 结果=成功，已弹出目标文件夹选择对话框");

        FolderPickerOpenOptions options = new FolderPickerOpenOptions();
        options.Title = "解压到";
        options.AllowMultiple = false;
        IReadOnlyList<IStorageFolder> folders = await owner.StorageProvider.OpenFolderPickerAsync(options);
        if (folders.Count == 0)
        {
            UiLogger.Log("程序行为", "右键菜单解压到：右键行路径=" + row.FullPath
                + " 结果=用户取消，未选择目标文件夹，本次解压未执行");
            return;
        }
        string? targetDirectory = folders[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(targetDirectory))
        {
            UiLogger.Log("程序行为", "右键菜单解压到：右键行路径=" + row.FullPath
                + " 结果=失败，所选目标文件夹不是本地路径，本次解压未执行");
            return;
        }
        viewModel.ExtractSelectionTo(rows, targetDirectory);
    }

    /// <summary>操作目标行：有勾选条目时用全部勾选行，否则用右键所在行。</summary>
    private static List<FileRow> CollectTargetRows(FileTabViewModel viewModel, FileRow contextRow)
    {
        List<FileRow> checkedRows = viewModel.GetCheckedRows();
        if (checkedRows.Count > 0)
        {
            return checkedRows;
        }
        List<FileRow> rows = new List<FileRow>();
        rows.Add(contextRow);
        return rows;
    }

    /// <summary>修改远程文件权限（仅远程连接支持，输入八进制权限如 644）。</summary>
    private async void OnMenuChangePermissionsClick(object? sender, RoutedEventArgs e)
    {
        Avalonia.Controls.Window? owner = TopLevel.GetTopLevel(this) as Avalonia.Controls.Window;
        FileTabViewModel? viewModel = this.ViewModel;
        if (owner == null || viewModel == null)
        {
            UiLogger.Log("程序行为", "右键菜单修改权限：所属窗口或标签视图模型为空 结果=失败，本次修改取消");
            return;
        }
        if (viewModel.PermissionChanger == null)
        {
            UiLogger.Log("程序行为", "右键菜单修改权限：当前标签不是远程连接 结果=失败，无法修改权限");
            viewModel.ShowMessage("当前标签不是远程连接，无法修改权限");
            return;
        }
        if (sender is MenuItem menuItem && menuItem.DataContext is FileRow row)
        {
            string? modeText = await InputDialog.Show(owner, "修改权限", "请输入八进制权限（如 644、755）：", "644");
            if (string.IsNullOrWhiteSpace(modeText))
            {
                UiLogger.Log("程序行为", "右键菜单修改权限：行路径=" + row.FullPath
                    + " 结果=用户取消，未输入权限，本次修改未执行");
                return;
            }
            if (!TabTaskExplorer.App.Services.WebWorkspace.TryParseOctalMode(modeText.Trim(), out int octalMode))
            {
                UiLogger.Log("程序行为", "右键菜单修改权限：行路径=" + row.FullPath + " 权限输入=" + modeText.Trim()
                    + " 结果=失败，权限格式无效，本次修改未执行");
                viewModel.ShowMessage("权限格式无效（0~777 八进制）");
                return;
            }
            string targetPath = row.FullPath;
            try
            {
                await System.Threading.Tasks.Task.Run(delegate
                {
                    viewModel.PermissionChanger.ChangePermissions(targetPath, octalMode);
                });
                viewModel.ShowMessage("权限已修改：" + row.DisplayName + " → " + modeText.Trim());
                UiLogger.Log("程序行为", "右键菜单修改权限：行路径=" + targetPath + " 新权限=" + modeText.Trim()
                    + " 结果=成功，已修改远程文件权限");
            }
            catch (Exception error)
            {
                viewModel.ShowMessage("修改权限失败：" + error.Message);
                UiLogger.LogError("程序行为", "右键菜单修改权限：行路径=" + targetPath + " 新权限=" + modeText.Trim()
                    + " 结果=失败", error);
            }
        }
    }

    private async void OnMenuRenameClick(object? sender, RoutedEventArgs e)
    {
        Avalonia.Controls.Window? owner = TopLevel.GetTopLevel(this) as Avalonia.Controls.Window;
        FileTabViewModel? viewModel = this.ViewModel;
        if (owner == null || viewModel == null)
        {
            UiLogger.Log("程序行为", "右键菜单重命名：所属窗口或标签视图模型为空 结果=失败，本次重命名取消");
            return;
        }
        if (sender is MenuItem menuItem && menuItem.DataContext is FileRow row)
        {
            string? newName = await InputDialog.Show(owner, "重命名", "请输入新的名称：", row.DisplayName);
            if (!string.IsNullOrWhiteSpace(newName) && newName != row.DisplayName)
            {
                viewModel.RenameRow(row, newName);
                UiLogger.Log("程序行为", "右键菜单重命名：行路径=" + row.FullPath + " 新名称=" + newName
                    + " 结果=成功，已提交重命名请求");
            }
            else
            {
                UiLogger.Log("程序行为", "右键菜单重命名：行路径=" + row.FullPath
                    + " 新名称=" + (string.IsNullOrWhiteSpace(newName) ? "未输入" : newName)
                    + " 结果=未执行重命名，新名称为空或与原名称相同");
            }
        }
    }

    private void OnMenuDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is FileRow row)
        {
            FileTabViewModel? viewModel = this.ViewModel;
            if (viewModel == null)
            {
                UiLogger.Log("程序行为", "右键菜单删除：未找到标签视图模型 结果=失败，本次删除取消");
                return;
            }
            viewModel.DeleteRow(row);
            UiLogger.Log("程序行为", "右键菜单删除：行路径=" + row.FullPath
                + " 结果=成功，已提交删除请求");
        }
    }

    /// <summary>仅在本机目录且检测到程序时显示终端 / VS Code 入口；远程和压缩包不显示。</summary>
    private static void UpdateDevelopmentToolMenuItems(ContextMenu menu, FileTabViewModel? viewModel, FileRow? row)
    {
        MenuItem? terminal = FindMenuItemByTag(menu, "MenuOpenTerminal");
        MenuItem? vsCode = FindMenuItemByTag(menu, "MenuOpenVsCode");
        MenuItem? cmd = FindMenuItemByTag(menu, "MenuOpenCmd");
        bool local = viewModel?.FileSystemProvider is Kernel.Services.DefaultFileSystemProvider
            && !string.IsNullOrWhiteSpace(viewModel.CurrentPath);
        if (terminal != null)
        {
            terminal.IsVisible = local && viewModel!.CanOpenTerminal;
            terminal.Header = string.IsNullOrWhiteSpace(viewModel.TerminalToolName)
                ? "在此处打开终端" : "在此处打开 " + viewModel.TerminalToolName;
        }
        if (vsCode != null)
        {
            vsCode.IsVisible = local && viewModel!.CanOpenVsCode;
            vsCode.Header = row == null || row.IsDirectory ? "用 VS Code 打开" : "用 VS Code 打开此文件";
        }
        if (cmd != null)
        {
            cmd.IsVisible = local;
            cmd.Header = "在此打开 Windows cmd";
        }
    }

    /// <summary>终端菜单：空白处使用当前目录，条目上使用文件夹或文件所在目录。</summary>
    private void OnMenuOpenTerminalClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        DevelopmentToolLaunchResult result = viewModel.OpenTerminal();
        if (!result.Success)
        {
            viewModel.ShowMessage(result.Message);
        }
    }

    /// <summary>Windows cmd 菜单：在当前目录启动系统 cmd 窗口。</summary>
    private void OnMenuOpenCmdClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        DevelopmentToolLaunchResult result = viewModel.OpenCmd();
        if (result.Success)
        {
            UserActionLog.Success("在此打开 Windows cmd", "文件列表右键菜单",
                viewModel.CurrentPath, "已在当前目录启动系统 cmd 窗口", "程序=" + result.ExecutablePath);
        }
        else
        {
            UserActionLog.Failure("在此打开 Windows cmd", "文件列表右键菜单",
                viewModel.CurrentPath, result.Message);
            viewModel.ShowMessage(result.Message);
        }
    }

    /// <summary>VS Code 菜单：条目打开该路径，空白处打开当前目录。</summary>
    private void OnMenuOpenVsCodeClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        string? target = this.systemMenuContextRow?.FullPath;
        if (sender is MenuItem menuItem && menuItem.DataContext is FileRow row)
        {
            target = row.FullPath;
        }
        DevelopmentToolLaunchResult result = viewModel.OpenVsCode(target);
        if (!result.Success)
        {
            viewModel.ShowMessage(result.Message);
        }
    }

    /// <summary>条目右键菜单打开前：按右键条目筛选系统右键菜单项并注入占位子菜单。</summary>
    private void OnSystemMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu)
        {
            UiLogger.Log("程序行为", "右键菜单打开：事件来源不是右键菜单 结果=失败，未添加系统菜单项");
            return;
        }
        ContextMenuSingleton.PrepareOpen(menu);
        if (menu.DataContext is not FileRow row)
        {
            UiLogger.Log("程序行为", "右键菜单打开：行路径=未取到 条目类型=未知 结果=失败，菜单未关联列表条目，未添加系统菜单项");
            return;
        }
        UpdateDevelopmentToolMenuItems(menu, this.ViewModel, row);
        // 「粘贴」只在文件夹条目上显示：粘贴目标是该文件夹本身
        MenuItem? pasteToFolderItem = FindMenuItemByTag(menu, PasteToFolderTag);
        if (pasteToFolderItem != null)
        {
            pasteToFolderItem.IsVisible = row.IsDirectory;
            UiLogger.Log("程序行为", "右键菜单打开：行路径=" + row.FullPath + " 条目类型=" + (row.IsDirectory ? "目录" : "文件")
                + " 粘贴菜单项=" + (row.IsDirectory ? "显示，点击后粘贴进该文件夹" : "隐藏，文件不能作为粘贴目标") + " 结果=成功");
        }
        // 「比较所选两项」只在恰好勾选两项时显示：两个文件夹进入目录比对，两个文件进入文本比对
        MenuItem? compareItem = FindMenuItemByTag(menu, FileListPanel.CompareSelectionTag);
        if (compareItem != null)
        {
            FileTabViewModel? viewModel = this.ViewModel;
            int checkedCount = viewModel == null ? 0 : viewModel.GetCheckedRows().Count;
            compareItem.IsVisible = checkedCount == 2;
            UiLogger.Log("程序行为", "右键菜单打开：行路径=" + row.FullPath + " 已勾选条目数=" + checkedCount
                + " 比较菜单项=" + (checkedCount == 2 ? "显示，点击后按类型打开目录或文件比对" : "隐藏，需恰好勾选两项"));
        }
        MenuItem? systemMenuHost = FindSystemMenuHost(menu);
        if (systemMenuHost == null)
        {
            UiLogger.Log("程序行为", "右键菜单打开：行路径=" + row.FullPath + " 条目类型=" + (row.IsDirectory ? "目录" : "文件")
                + " 结果=失败，未找到系统菜单项占位子菜单，未添加系统菜单项");
            return;
        }
        this.systemMenuContextRow = row;
        ISystemContextMenuService? systemContextMenuService = this.MainViewModel?.SystemContextMenus;
        FileTabViewModel? currentTab = this.ViewModel;
        if (currentTab != null && currentTab.FileSystemProvider is not DefaultFileSystemProvider)
        {
            // 远程（SFTP / FTP）与压缩包标签的条目不是本机路径，不塞入本地系统菜单项
            systemMenuHost.Items.Clear();
            systemMenuHost.IsVisible = false;
            UiLogger.Log("程序行为", "右键菜单打开：行路径=" + row.FullPath
                + " 结果=远程或压缩包标签，保持本程序有限菜单，未加载本地系统菜单项");
            return;
        }
        if (systemContextMenuService == null || !systemContextMenuService.IsSupported)
        {
            systemMenuHost.Items.Clear();
            systemMenuHost.IsVisible = false;
            UiLogger.Log("程序行为", "右键菜单打开：行路径=" + row.FullPath + " 条目类型=" + (row.IsDirectory ? "目录" : "文件")
                + " 适用条目数=0 结果=当前系统不支持系统右键菜单管理，未添加系统菜单项");
            return;
        }
        IReadOnlyList<SystemContextMenuEntry> entries;
        string menuSourceText = "系统外壳实时菜单";
        UiWatchdog.EnterStage("Shell 菜单枚举");
        try
        {
            entries = systemContextMenuService.EnumerateShellMenu(row.FullPath, false);
            if (entries.Count == 0)
            {
                entries = SystemContextMenuPolicy.SelectForTarget(systemContextMenuService.Enumerate(), row.FullPath, row.IsDirectory);
                menuSourceText = "注册表静态菜单（外壳实时菜单不可用时回退）";
            }
        }
        finally
        {
            UiWatchdog.LeaveStage("Shell 菜单枚举");
        }
        systemMenuHost.Items.Clear();
        if (entries.Count == 0)
        {
            systemMenuHost.IsVisible = false;
            UiLogger.Log("程序行为", "右键菜单打开：行路径=" + row.FullPath + " 条目类型=" + (row.IsDirectory ? "目录" : "文件")
                + " 适用条目数=0 结果=成功，没有适用的系统菜单项，已隐藏系统右键菜单子菜单");
            return;
        }
        AppendSystemMenuItems(systemMenuHost.Items, entries, this.OnSystemMenuEntryClick);
        systemMenuHost.IsVisible = true;
        UiLogger.Log("程序行为", "右键菜单打开：行路径=" + row.FullPath + " 条目类型=" + (row.IsDirectory ? "目录" : "文件")
            + " 菜单来源=" + menuSourceText + " 顶层条目数=" + entries.Count + " 全部条目数=" + CountMenuEntries(entries)
            + " 目标路径=" + row.FullPath + " 结果=成功，已加载当前文件的全部已启用系统右键菜单");
    }

    /// <summary>找到右键菜单里承载系统菜单项的占位子菜单。</summary>
    private MenuItem? FindSystemMenuHost(ContextMenu menu)
    {
        return FindMenuItemByTag(menu, SystemMenuHostTag);
    }

    /// <summary>按标记在菜单顶层项里找指定菜单项。</summary>
    private static MenuItem? FindMenuItemByTag(ContextMenu menu, string tag)
    {
        foreach (object item in menu.Items)
        {
            if (item is MenuItem menuItem && menuItem.Tag is string itemTag && string.Equals(itemTag, tag, StringComparison.Ordinal))
            {
                return menuItem;
            }
        }
        return null;
    }

    /// <summary>条目右键菜单里注入的系统菜单项被点击：以该条目为目标唤起系统菜单项命令。</summary>
    private void OnSystemMenuEntryClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is SystemContextMenuEntry entry)
        {
            FileRow? row = FindContextRow(menuItem) ?? this.systemMenuContextRow;
            ISystemContextMenuService? systemContextMenuService = this.MainViewModel?.SystemContextMenus;
            FileTabViewModel? viewModel = this.ViewModel;
            if (row == null || systemContextMenuService == null)
            {
                UiLogger.Log("程序行为", "唤起系统菜单项：条目名称=" + entry.DisplayName + " 注册表完整路径=" + entry.RegistryPath
                    + " 目标路径=未取到 结果=失败，未找到列表条目或系统右键菜单服务，本次唤起未执行");
                return;
            }
            bool succeeded = entry.IsShellMenuEntry
                ? systemContextMenuService.ExecuteShellMenuEntry(entry, row.FullPath, false)
                : systemContextMenuService.Execute(entry, row.FullPath);
            UiLogger.Log("程序行为", "唤起系统菜单项：条目名称=" + entry.DisplayName
                + " 菜单来源=" + (entry.IsShellMenuEntry ? "系统外壳实时菜单" : "注册表静态菜单")
                + " 注册表完整路径=" + entry.RegistryPath + " 目标路径=" + row.FullPath
                + " 结果=" + (succeeded ? "成功，已唤起该系统菜单项命令" : "失败，唤起该系统菜单项命令未成功"));
            if (!succeeded)
            {
                viewModel?.ShowMessage("唤起系统菜单项失败：" + entry.DisplayName);
            }
        }
        else
        {
            UiLogger.Log("程序行为", "唤起系统菜单项：菜单项未关联系统菜单条目 结果=失败，本次唤起未执行");
        }
    }

    /// <summary>沿逻辑树向上找到挂了列表条目的右键菜单，用于系统菜单项点击时取右键条目。</summary>
    private static FileRow? FindContextRow(MenuItem start)
    {
        for (ILogical? current = start; current != null; current = current.GetLogicalParent())
        {
            if (current is ContextMenu menu && menu.DataContext is FileRow row)
            {
                return row;
            }
        }
        return null;
    }

    private void OnSortClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null || sender is not Button button || button.Tag is not string sortField)
        {
            UiLogger.Log("程序行为", "列表排序切换：视图模型或表头参数缺失 结果=失败，本次排序未执行");
            UserActionLog.Failure("列表排序切换", "文件列表表头", "未知列", "视图模型或表头参数缺失，未执行排序");
            return;
        }
        viewModel.SetSortField(sortField);
        this.UpdateSortArrows();
        UiLogger.Log("程序行为", "列表排序切换：排序字段=" + sortField
            + " 排序方向=" + (viewModel.SortAscending ? "升序" : "降序")
            + " 结果=成功，已按该字段重排列表并刷新表头箭头");
        UserActionLog.Success("列表排序切换", "文件列表表头", sortField,
            "已重排列表并刷新表头箭头", "排序方向=" + (viewModel.SortAscending ? "升序" : "降序"));
    }

    /// <summary>列头右侧筛选箭头点击：展开/收起带复选框的临时筛选列表。</summary>
    private void OnColumnFilterButtonClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null || sender is not Button button || button.Tag is not string field)
        {
            return;
        }
        this.EnsureColumnFilterControls();
        if (!this.columnFilterPopups.TryGetValue(field, out Popup? popup))
        {
            return;
        }
        if (string.Equals(this.activeColumnFilterField, field, StringComparison.OrdinalIgnoreCase) && popup.IsOpen)
        {
            popup.Close();
            return;
        }
        this.PopulateColumnFilterOptions(field, popup, viewModel);
        popup.PlacementTarget = button;
        popup.IsOpen = true;
        this.activeColumnFilterField = field;
        string label = DescribeColumnFilterField(field);
        UiLogger.Log("程序行为", "展开列头筛选下拉：列=" + label
            + " 当前筛选=" + viewModel.DescribeColumnFilters()
            + " 结果=已显示带复选框的临时筛选列表");
        UserActionLog.Record("展开列筛选下拉", "详细信息表头", label, "成功",
            "已展开带复选框的筛选列表", "当前筛选=" + viewModel.DescribeColumnFilters());
    }

    /// <summary>首次使用时把五列的筛选按钮与浮层建立映射。</summary>
    private void EnsureColumnFilterControls()
    {
        if (this.columnFilterButtons.Count > 0)
        {
            return;
        }
        foreach ((string field, string buttonName) in ColumnFilterFields)
        {
            Button? button = this.FindControl<Button>(buttonName);
            if (button == null)
            {
                continue;
            }
            this.columnFilterButtons[field] = button;
            Popup popup = new Popup
            {
                Placement = PlacementMode.BottomEdgeAlignedLeft,
                IsLightDismissEnabled = true,
                Width = 220
            };
            popup.VerticalOffset = 4;
            popup.Closed += (_, _) =>
            {
                if (string.Equals(this.activeColumnFilterField, field, StringComparison.OrdinalIgnoreCase))
                {
                    this.activeColumnFilterField = null;
                }
            };
            this.HeaderGrid.Children.Add(popup);
            this.columnFilterPopups[field] = popup;
        }
    }

    /// <summary>按当前目录条目重建某一列筛选浮层的复选框列表。</summary>
    private void PopulateColumnFilterOptions(string field, Popup popup, FileTabViewModel viewModel)
    {
        List<ColumnFilterOption> options = ColumnFilterOptions.GetOptions(field, viewModel.AllRows);
        HashSet<string> selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 类型列选项随目录变化，仅保留当前目录仍存在的勾选项
        HashSet<string> available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ColumnFilterOption option in options)
        {
            available.Add(option.Id);
        }
        string? saved = viewModel.GetColumnFilterSelection(field);
        if (saved != null)
        {
            foreach (string id in saved.Split('\n'))
            {
                string key = id.Trim();
                if (key.Length > 0 && available.Contains(key))
                {
                    selected.Add(key);
                }
            }
        }

        Border panelBorder = new Border
        {
            Background = ResolveFilterPopupBrush("SubtleBorderBrush", "#2B2B2B"),
            BorderBrush = ResolveFilterPopupBrush("AccentGlyphBrush", "#505050"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8)
        };
        StackPanel root = new StackPanel { Spacing = 4 };
        StackPanel actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6 };
        Button selectAll = new Button { Content = "全选", FontSize = 11, Padding = new Thickness(8, 2) };
        Button clearAll = new Button { Content = "清除筛选", FontSize = 11, Padding = new Thickness(8, 2) };
        actions.Children.Add(selectAll);
        actions.Children.Add(clearAll);
        root.Children.Add(actions);

        ScrollViewer scroll = new ScrollViewer
        {
            MaxHeight = 320,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        StackPanel optionsPanel = new StackPanel { Spacing = 2 };
        foreach (ColumnFilterOption option in options)
        {
            CheckBox box = new CheckBox
            {
                Content = option.Label,
                Tag = option.Id,
                IsChecked = selected.Contains(option.Id),
                FontSize = 12,
                Padding = new Thickness(4, 2)
            };
            box.Click += (_, _) => this.ApplyColumnFilterChecks(field, popup, optionsPanel, viewModel);
            optionsPanel.Children.Add(box);
        }
        scroll.Content = optionsPanel;
        root.Children.Add(scroll);
        panelBorder.Child = root;
        popup.Child = panelBorder;

        selectAll.Click += (_, _) =>
        {
            foreach (CheckBox box in optionsPanel.Children.OfType<CheckBox>())
            {
                box.IsChecked = true;
            }
            this.ApplyColumnFilterChecks(field, popup, optionsPanel, viewModel, "全选本列筛选项");
        };
        clearAll.Click += (_, _) =>
        {
            bool hadFilter = viewModel.HasColumnFilter;
            viewModel.ClearColumnFilters();
            foreach ((string otherField, _) in ColumnFilterFields)
            {
                this.RefreshColumnFilterIndicator(otherField, viewModel);
            }
            popup.Close();
            UiLogger.Log("程序行为", "清除列头临时筛选：结果=已恢复全显示");
            UserActionLog.Success("清除列筛选", "详细信息表头", "全部列",
                hadFilter ? "已清除全部列筛选并恢复全显示" : "当前无筛选，列表保持全显示",
                "总项目数=" + viewModel.AllRows.Count);
        };
    }

    /// <summary>把浮层里的勾选状态应用到标签页的临时筛选。</summary>
    private void ApplyColumnFilterChecks(string field, Popup popup, StackPanel optionsPanel,
        FileTabViewModel viewModel, string? selectAllNote = null)
    {
        List<string> selected = new List<string>();
        foreach (CheckBox box in optionsPanel.Children.OfType<CheckBox>())
        {
            if (box.IsChecked == true && box.Tag is string id)
            {
                selected.Add(id);
            }
        }
        viewModel.SetColumnFilterOptions(field, selected);
        this.RefreshColumnFilterIndicator(field, viewModel);
        string label = DescribeColumnFilterField(field);
        string chosen = selected.Count == 0 ? "无" : string.Join("/", selected);
        string detail = "勾选=" + chosen + " 可见行数=" + viewModel.VisibleRows.Count
            + " 总项目数=" + viewModel.AllRows.Count
            + " 筛选状态=" + viewModel.DescribeColumnFilters();
        if (selectAllNote != null)
        {
            UiLogger.Log("程序行为", "列头筛选全选：列=" + label + " " + detail);
        }
        else
        {
            UiLogger.Log("程序行为", "列头临时筛选变化：列=" + label + " " + detail);
        }
        UserActionLog.Success("列头筛选", "详细信息表头", label,
            selected.Count == 0 ? "已清除该列筛选，恢复全显示" : "已按勾选条件过滤列表",
            detail);
    }

    /// <summary>按是否存在生效筛选更新列头下拉箭头的高亮色。</summary>
    private void RefreshColumnFilterIndicator(string field, FileTabViewModel viewModel)
    {
        if (!this.columnFilterButtons.TryGetValue(field, out Button? button))
        {
            return;
        }
        bool active = false;
        string? selection = viewModel.GetColumnFilterSelection(field);
        if (!string.IsNullOrEmpty(selection))
        {
            active = true;
        }
        IBrush? muted = this.TryFindResource("TextMutedBrush", out object? mutedValue) ? mutedValue as IBrush : null;
        IBrush? accent = this.TryFindResource("AccentGlyphBrush", out object? accentValue) ? accentValue as IBrush : null;
        button.Foreground = active ? (accent ?? Brushes.CornflowerBlue) : (muted ?? Brushes.Gray);
        button.Content = active ? "▼" : "▾";
    }

    /// <summary>解析浮层背景/边框画刷：优先取主题资源，缺失时用相近的固定色。</summary>
    private IBrush ResolveFilterPopupBrush(string resourceKey, string fallbackHex)
    {
        object? value;
        if (this.TryFindResource(resourceKey, out value) && value is IBrush brush)
        {
            return brush;
        }
        return new SolidColorBrush(Color.Parse(fallbackHex));
    }

    /// <summary>按列标识给出中文列名，用于日志描述。</summary>
    private static string DescribeColumnFilterField(string field)
    {
        if (field == "Name") { return "名称"; }
        if (field == "Modified") { return "修改日期"; }
        if (field == "Type") { return "类型"; }
        if (field == "Size") { return "大小"; }
        if (field == "Attributes") { return "属性"; }
        return field;
    }

    /// <summary>列设置菜单点击：按列标识切换显示状态并持久化；名称列始终保留。</summary>
    private void OnToggleColumnClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null || sender is not MenuItem item || item.Tag is not string columnName)
        {
            UiLogger.Log("程序行为", "列设置切换：视图模型或列标识缺失 结果=失败，本次未切换");
            return;
        }
        bool current;
        if (columnName == "Name")
        {
            current = viewModel.ShowNameColumn;
        }
        else if (columnName == "Modified")
        {
            current = viewModel.ShowModifiedColumn;
        }
        else if (columnName == "Type")
        {
            current = viewModel.ShowTypeColumn;
        }
        else if (columnName == "Size")
        {
            current = viewModel.ShowSizeColumn;
        }
        else if (columnName == "Attributes")
        {
            current = viewModel.ShowAttributesColumn;
        }
        else
        {
            return;
        }
        bool target = !current;
        if (columnName == "Name" && !target)
        {
            item.IsChecked = true;
            UserActionLog.Failure("切换列显示", "文件列表列头", "名称", "名称列必须保留，不能隐藏");
            return;
        }
        viewModel.SetColumnVisible(columnName, target);
        item.IsChecked = target;
        this.RefreshColumnMenuChecks();
        UserActionLog.Success("切换列显示", "文件列表列头", DescribeColumnFilterField(columnName),
            "已" + (target ? "显示" : "隐藏") + "该列并即时生效",
            "可见列=" + this.DescribeVisibleColumns(viewModel));
    }

    /// <summary>列设置按钮点击：在弹出菜单前按当前配置刷新勾选态（Flyout 不继承按钮的数据上下文）。</summary>
    private void OnColumnMenuButtonClick(object? sender, RoutedEventArgs e)
    {
        this.RefreshColumnMenuChecks();
    }

    /// <summary>表头右键菜单打开前刷新两处列清单的勾选状态，保证与当前可见列一致。</summary>
    private void OnColumnMenuOpening(object? sender, EventArgs e)
    {
        this.RefreshColumnMenuChecks();
    }

    /// <summary>表头右键：确保弹出的只是「显示列」复选框菜单，不会落到列表空白处菜单。</summary>
    private void OnHeaderContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        ContextMenuSingleton.CloseCurrent();
        this.RefreshColumnMenuChecks();
        if (this.HeaderGrid.ContextFlyout is MenuFlyout headerMenu)
        {
            headerMenu.ShowAt(this.HeaderGrid);
        }
        e.Handled = true;
        UiLogger.Log("程序行为", "表头右键：弹出显示列复选框菜单 结果=已接管，不落到列表空白处菜单");
    }

    /// <summary>摘要栏「重试失败项」：交给标签所属窗口重新提交失败任务。</summary>
    private void OnRetryFailedTaskClick(object? sender, RoutedEventArgs e)
    {
        this.ViewModel?.RetryFailedTask();
    }

    /// <summary>把当前列的显示状态写入摘要栏和表头两处列设置菜单的勾选态。</summary>
    private void RefreshColumnMenuChecks()
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        this.ColumnNameItem.IsChecked = viewModel.ShowNameColumn;
        this.ColumnModifiedItem.IsChecked = viewModel.ShowModifiedColumn;
        this.ColumnTypeItem.IsChecked = viewModel.ShowTypeColumn;
        this.ColumnSizeItem.IsChecked = viewModel.ShowSizeColumn;
        this.ColumnAttributesItem.IsChecked = viewModel.ShowAttributesColumn;
        this.HeaderColumnNameItem.IsChecked = viewModel.ShowNameColumn;
        this.HeaderColumnModifiedItem.IsChecked = viewModel.ShowModifiedColumn;
        this.HeaderColumnTypeItem.IsChecked = viewModel.ShowTypeColumn;
        this.HeaderColumnSizeItem.IsChecked = viewModel.ShowSizeColumn;
        this.HeaderColumnAttributesItem.IsChecked = viewModel.ShowAttributesColumn;
    }

    /// <summary>拼出当前可见列清单，供操作日志核对。</summary>
    private string DescribeVisibleColumns(FileTabViewModel viewModel)
    {
        List<string> names = new List<string>();
        if (viewModel.ShowNameColumn) { names.Add("名称"); }
        if (viewModel.ShowModifiedColumn) { names.Add("修改日期"); }
        if (viewModel.ShowTypeColumn) { names.Add("类型"); }
        if (viewModel.ShowSizeColumn) { names.Add("大小"); }
        if (viewModel.ShowAttributesColumn) { names.Add("属性"); }
        return string.Join("、", names);
    }

    /// <summary>面板加载后按默认排序状态刷新表头箭头（默认按名称升序）。</summary>
    private void OnPanelLoaded(object? sender, RoutedEventArgs e)
    {
        this.UpdateSortArrows();
        this.RefreshColumnMenuChecks();
    }

    /// <summary>布局更新时把列表内部的滚动条改为常驻占位，并按实测滚动条宽度对齐表头右边距：
    /// 滚动条自动隐藏时模板会让内容跨到滚动条所在列、把表格压在滚动条下面，
    /// 关闭自动隐藏后滚动条独占右侧所需宽度，表格内容不再与滚动条重叠；
    /// 图标视图的滚动条在切换到图标视图后才创建，因此这里持续监听、逐个处理。</summary>
    private void OnListHostLayoutUpdated(object? sender, EventArgs e)
    {
        int foundCount = 0;
        int reservedCount = 0;
        double verticalScrollBarWidth = 0.0;
        foreach (ScrollViewer viewer in this.ListHost.GetVisualDescendants().OfType<ScrollViewer>())
        {
            foundCount++;
            if (viewer.AllowAutoHide)
            {
                viewer.AllowAutoHide = false;
                reservedCount++;
                UiLogger.Log("程序行为", "列表滚动条关闭自动隐藏：所在列表=" + DescribeOwnerList(viewer)
                    + " 结果=滚动条改为常驻占位，独占右侧所需宽度，不再与表格内容重叠");
            }
            foreach (ScrollBar scrollBar in viewer.GetVisualDescendants().OfType<ScrollBar>())
            {
                if (scrollBar.Orientation == Avalonia.Layout.Orientation.Vertical && scrollBar.Bounds.Width > verticalScrollBarWidth)
                {
                    verticalScrollBarWidth = scrollBar.Bounds.Width;
                }
            }
        }
        if (verticalScrollBarWidth <= 0.0 || verticalScrollBarWidth == this.lastScrollBarWidth)
        {
            return;
        }
        // 表头右边距按实测滚动条宽度设置：滚动条占多宽，表头就让多宽，保证表头与表格右边缘对齐；
        // 列表不出现滚动条时实测宽度为 0，表头右边距也回到 0
        this.lastScrollBarWidth = verticalScrollBarWidth;
        this.HeaderGrid.Margin = new Thickness(0.0, 0.0, verticalScrollBarWidth, 4.0);
        UiLogger.Log("程序行为", "列表滚动条宽度实测：纵向滚动条宽度=" + verticalScrollBarWidth + "像素"
            + " 已发现内部滚动条数量=" + foundCount + " 本轮新占位滚动条数量=" + reservedCount
            + " 结果=表头右边距已按该宽度设置，表头与表格右边缘对齐");
    }

    /// <summary>给出滚动条所在的列表名称，用于日志说明。</summary>
    private static string DescribeOwnerList(ScrollViewer viewer)
    {
        for (Control? current = viewer; current != null; current = current.Parent as Control)
        {
            if (current.Name == "RowList")
            {
                return "详细信息视图列表";
            }
            if (current.Name == "TileList")
            {
                return "图标视图列表";
            }
        }
        return "未知列表";
    }

    /// <summary>沿可视化树向上找按下目标所属的滚动条（含滑块与轨道），找不到返回空。</summary>
    private static ScrollBar? FindPressedScrollBar(Visual? source)
    {
        for (Visual? current = source; current != null; current = current.GetVisualParent())
        {
            if (current is ScrollBar scrollBar)
            {
                return scrollBar;
            }
        }
        return null;
    }

    /// <summary>按当前排序状态刷新四个表头的升序 / 降序箭头（未排序的列不显示箭头）。</summary>
    private void UpdateSortArrows()
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        string field = viewModel.SortField;
        string arrow = viewModel.SortAscending ? "▲" : "▼";
        this.ArrowName.Text = field == "Name" ? arrow : string.Empty;
        this.ArrowModified.Text = field == "Modified" ? arrow : string.Empty;
        this.ArrowType.Text = field == "Type" ? arrow : string.Empty;
        this.ArrowSize.Text = field == "Size" ? arrow : string.Empty;
        this.ArrowAttributes.Text = field == "Attributes" ? arrow : string.Empty;
    }

    /// <summary>刷新右侧信息窗格内容。</summary>
    private void UpdateInfoPane()
    {
        FileTabViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        FileRow? row = viewModel.FindSingleCheckedRow();
        if (row == null)
        {
            this.InfoNameText.Text = "未勾选条目";
            this.InfoTypeText.Text = string.Empty;
            this.InfoSizeText.Text = string.Empty;
            this.InfoModifiedText.Text = string.Empty;
            this.InfoPathText.Text = string.Empty;
            return;
        }
        this.InfoNameText.Text = row.DisplayName;
        this.InfoTypeText.Text = row.TypeText;
        this.InfoSizeText.Text = row.SizeText;
        this.InfoModifiedText.Text = row.ModifiedText;
        this.InfoPathText.Text = row.FullPath;
    }
}
