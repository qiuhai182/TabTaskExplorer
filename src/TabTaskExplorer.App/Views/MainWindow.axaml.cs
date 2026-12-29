using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Views;

/// <summary>主窗口：自绘标题栏 + 标签条 + 工具栏 + 侧边栏，支持最小化到托盘常驻。</summary>
public partial class MainWindow : Window
{
    /// <summary>窗口级拖放的一次评估结果：落点类型、目标路径、允许效果与拒绝原因。</summary>
    private sealed class WindowDropDecision
    {
        /// <summary>落点类型（标签 / 左侧导航 / 书签 / 地址栏 / 无可识别落点）。</summary>
        public string DropKind = string.Empty;

        /// <summary>落点目标路径（导航目的地或移动 / 复制的接收目录）。</summary>
        public string TargetPath = string.Empty;

        /// <summary>是否为导航型落点（只切换目录，不移动也不复制）。</summary>
        public bool IsNavigate;

        /// <summary>导航型落点上承载该导航的文件标签。</summary>
        public FileTabViewModel? NavigateTab;

        /// <summary>移动 / 复制时用于解析文件系统提供者的文件标签。</summary>
        public FileTabViewModel? ProviderTab;

        /// <summary>拖放来源条目的路径列表。</summary>
        public List<string> SourcePaths = new List<string>();

        /// <summary>是否为本程序发起的内部拖拽（区别于外部程序拖入）。</summary>
        public bool IsInternalDrag;

        /// <summary>拖拽源声明的放置语义：目录标签页为移动或复制，产物历史为只读拷贝。</summary>
        public FileDragMode DragMode = FileDragMode.MoveOrCopy;

        /// <summary>该落点允许的拖放效果（移动 / 复制 / 导航）。</summary>
        public DragDropEffects Effects = DragDropEffects.None;

        /// <summary>拒绝放置的原因（null 表示允许在该落点放置）。</summary>
        public string? RejectReason;

        /// <summary>需要挂 droptarget 高亮样式类的落点控件。</summary>
        public Control? Highlight;
    }

    private readonly List<ListBoxItem> tabHooked = new List<ListBoxItem>();
    private readonly Dictionary<BrowserTabViewModel, BrowserPanel> browserPanels = new Dictionary<BrowserTabViewModel, BrowserPanel>();
    private INotifyPropertyChanged? breadcrumbTab;
    private TaskCenterWindow? taskCenterWindow;
    private bool navSyncing;
    private bool navSelectionChangedDuringPress;
    private bool forceClose;
    private bool ideCloseConfirmed;

    // ======== 标签拖动排序与拖出成新窗口的状态 ========
    /// <summary>按下的标签（null 表示当前没有可拖动的按下）。</summary>
    private object? dragTab;

    /// <summary>按下坐标（相对标签条），用于拖动阈值判定。</summary>
    private Point dragStartPoint;

    /// <summary>是否已进入拖动态（超过水平阈值）。</summary>
    private bool tabDragActive;

    /// <summary>拖动过程中是否发生过排序移动。</summary>
    private bool tabDragMoved;

    /// <summary>脱出候选：指针已越出标签条 / 窗口范围，释放时脱离为新窗口。</summary>
    private bool tabDetachCandidate;

    /// <summary>按下时标签的起始序号（排序日志用）。</summary>
    private int dragStartIndex = -1;

    /// <summary>拖拽结束后吞掉下一次按下，避免收尾点击误触发。</summary>
    private bool suppressNextTabPress;

    /// <summary>当前挂 droptarget 高亮的窗口级落点控件（null 表示没有高亮）。</summary>
    private Control? windowDropHighlight;

    /// <summary>窗口拖拽经过日志的去重键（落点类型 + 目标路径 + 拒绝原因 + 效果），相同则不重复记日志。</summary>
    private string windowDropLogKey = string.Empty;

    /// <summary>阅读/网页切换按钮当前挂接的浏览器会话（用于监听 IsReaderMode / ReaderAvailable 变化）。</summary>
    private BrowserTabViewModel? readerToggleBrowser;

    /// <summary>「复制」按钮的变体二级菜单：单击复制文件，单击与悬停都可展开。</summary>
    private MenuFlyout? copyVariantFlyout;

    /// <summary>复制变体菜单当前是否展开（避免悬停与单击重复 ShowAt）。</summary>
    private bool copyVariantFlyoutOpen;

    public MainWindow()
    {
        this.InitializeComponent();
        this.InitializeCopyVariantFlyout();
        UiLogger.AttachWindow(this);
        UiLogger.Log("程序行为", "主窗口创建完成");
        // 标签拖动排序与拖出成新窗口：按下 / 移动 / 释放三个阶段在标签条上统一处理
        this.TabStrip.AddHandler(InputElement.PointerPressedEvent,
            new EventHandler<PointerPressedEventArgs>(this.OnTabStripPointerPressed), RoutingStrategies.Bubble, true);
        this.TabStrip.AddHandler(InputElement.PointerMovedEvent,
            new EventHandler<PointerEventArgs>(this.OnTabStripPointerMoved), RoutingStrategies.Bubble, true);
        this.TabStrip.AddHandler(InputElement.PointerReleasedEvent,
            new EventHandler<PointerReleasedEventArgs>(this.OnTabStripPointerReleased), RoutingStrategies.Bubble, true);
        // 新建标签按钮紧跟最后一个标签：标签条宽度变化时重新计算可用宽度，保证按钮不被挤出
        this.TabStripHost.SizeChanged += this.OnTabStripHostSizeChanged;
        // 窗口级拖放：接收系统资源管理器等拖入的文件，按落点判定导航或移动 / 复制
        this.AddHandler(DragDrop.DragEnterEvent,
            new EventHandler<DragEventArgs>(this.OnWindowDragEnter), RoutingStrategies.Bubble, true);
        this.AddHandler(DragDrop.DragOverEvent,
            new EventHandler<DragEventArgs>(this.OnWindowDragOver), RoutingStrategies.Bubble, true);
        this.AddHandler(DragDrop.DragLeaveEvent,
            new EventHandler<DragEventArgs>(this.OnWindowDragLeave), RoutingStrategies.Bubble);
        this.AddHandler(DragDrop.DropEvent,
            new EventHandler<DragEventArgs>(this.OnWindowDrop), RoutingStrategies.Bubble);
        this.Closing += this.OnWindowClosing;
        this.DataContextChanged += this.OnDataContextChanged;
        // 右键菜单单例：失焦、移动窗口、最小化、点击窗口内其他位置、按 Esc 时立即关闭并释放菜单窗口
        this.Deactivated += this.OnWindowDeactivatedForContextMenu;
        this.PositionChanged += this.OnWindowPositionChangedForContextMenu;
        this.PropertyChanged += this.OnWindowPropertyChangedForContextMenu;
        this.AddHandler(InputElement.PointerPressedEvent,
            new EventHandler<PointerPressedEventArgs>(this.OnWindowPointerPressedForContextMenu),
            RoutingStrategies.Tunnel, true);
        this.AddHandler(InputElement.KeyDownEvent,
            new EventHandler<KeyEventArgs>(this.OnWindowKeyDownForContextMenu),
            RoutingStrategies.Tunnel, true);
    }

    /// <summary>主窗口视图模型。</summary>
    private MainWindowViewModel? ViewModel
    {
        get { return this.DataContext as MainWindowViewModel; }
    }

    /// <summary>窗口关闭时：IDE 模式先确认未保存编辑器；默认最小化到托盘常驻；托盘菜单选择退出时才真正关闭并保存会话。</summary>
    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        if (viewModel.IsIdeMode && viewModel.IdeShell.HasDirtyEditors() && !this.ideCloseConfirmed)
        {
            e.Cancel = true;
            UiLogger.Log("程序行为", "关闭窗口：IDE 模式存在未保存的编辑器，先逐个确认，确认完成前不关闭");
            _ = this.ConfirmIdeEditorsAndCloseAsync(viewModel);
            return;
        }
        if (viewModel.Settings.CloseToTray && !this.forceClose && WindowRegistry.IsLastWindow(this))
        {
            e.Cancel = true;
            UiLogger.Log("程序行为", "关闭最后一个窗口：按设置最小化到托盘常驻");
            this.Hide();
            return;
        }
        if (viewModel.Settings.CloseToTray && !this.forceClose)
        {
            // 还有其他窗口时直接关闭本窗口（会话保存取全窗口并集，不丢其他窗口标签）
            UiLogger.Log("程序行为", "关闭非最后窗口：直接关闭该窗口，不进入托盘常驻");
        }
        UiLogger.Log("程序退出", "关闭窗口：保存会话（全窗口标签并集）后退出");
        viewModel.SaveOpenTabs();
    }

    /// <summary>关闭窗口前逐个确认 IDE 中未保存的编辑器：全部处理完毕后再真正关闭。</summary>
    private async Task ConfirmIdeEditorsAndCloseAsync(MainWindowViewModel viewModel)
    {
        foreach (IdeEditorTabViewModel editor in viewModel.IdeShell.Editors)
        {
            if (!editor.IsDirty)
            {
                continue;
            }
            SavePromptChoice choice = await MessageDialog.ConfirmSaveAsync(this, editor.Title);
            if (choice == SavePromptChoice.Cancel)
            {
                UiLogger.Log("程序行为", "关闭窗口保存确认：编辑器标题=" + editor.Title + " 选择=取消 结果=已取消本次关闭");
                return;
            }
            if (choice == SavePromptChoice.Save)
            {
                UiLogger.Log("程序行为", "关闭窗口保存确认：编辑器标题=" + editor.Title + " 选择=保存 结果=已保存该编辑器");
                editor.Save();
            }
            else
            {
                UiLogger.Log("程序行为", "关闭窗口保存确认：编辑器标题=" + editor.Title + " 选择=不保存 结果=保留未保存更改，继续关闭流程");
            }
        }
        this.ideCloseConfirmed = true;
        this.Close();
    }

    /// <summary>托盘菜单"退出"调用：跳过托盘常驻，真正关闭窗口。</summary>
    public void ForceClose()
    {
        UiLogger.Log("程序退出", "执行强制退出：跳过托盘常驻，直接关闭主窗口");
        this.forceClose = true;
        this.Close();
    }

    /// <summary>窗口失焦（切到其他应用、打开模态对话框等）：立即关闭右键菜单。</summary>
    private void OnWindowDeactivatedForContextMenu(object? sender, EventArgs e)
    {
        this.CloseContextMenuFor("窗口失焦");
    }

    /// <summary>窗口被拖动或位置改变：右键菜单立即关闭，避免菜单浮在移动后的旧位置。</summary>
    private void OnWindowPositionChangedForContextMenu(object? sender, PixelPointEventArgs e)
    {
        this.CloseContextMenuFor("窗口位置变化");
    }

    /// <summary>窗口最小化时关闭右键菜单（Avalonia 12 没有 WindowStateChanged 事件，改为监听 WindowState 属性变化）。</summary>
    private void OnWindowPropertyChangedForContextMenu(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty && this.WindowState == WindowState.Minimized)
        {
            this.CloseContextMenuFor("窗口最小化");
        }
    }

    /// <summary>窗口内按下鼠标（菜单弹出层之外的任何位置）：关闭右键菜单。</summary>
    private void OnWindowPointerPressedForContextMenu(object? sender, PointerPressedEventArgs e)
    {
        this.CloseContextMenuFor("点击窗口内其他位置");
    }

    /// <summary>按 Esc：关闭右键菜单并吞掉本次按键，避免同时触发其他快捷键。</summary>
    private void OnWindowKeyDownForContextMenu(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !ContextMenuSingleton.IsOpen)
        {
            return;
        }
        e.Handled = true;
        this.CloseContextMenuFor("按 Esc");
    }

    /// <summary>按原因关闭当前右键菜单；没有菜单打开时不做任何事，避免日志与窗口操作空转。</summary>
    private void CloseContextMenuFor(string reason)
    {
        // 原生菜单不属于 Avalonia 单例：无论自绘菜单是否打开，都向活动原生会话投递取消。
        this.ViewModel?.SystemContextMenus.CloseNativeShellMenu();
        if (!ContextMenuSingleton.IsOpen)
        {
            return;
        }
        UiLogger.Log("程序行为", "右键菜单关闭触发：原因=" + reason
            + " 关闭前打开菜单数=" + ContextMenuSingleton.OpenCount + " 结果=关闭并释放菜单窗口");
        ContextMenuSingleton.CloseCurrent();
    }

    /// <summary>DataContext 就绪后订阅视图模型变化，驱动标签条高亮。</summary>
    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (this.ViewModel != null)
        {
            this.ViewModel.OwnerWindow = this;
        }
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        this.ApplyTopWhiteStrip(viewModel.ShowTopWhiteStrip);
        viewModel.PropertyChanged -= this.OnViewModelPropertyChanged;
        viewModel.PropertyChanged += this.OnViewModelPropertyChanged;
        viewModel.Tabs.CollectionChanged -= this.OnTabsCollectionChanged;
        viewModel.Tabs.CollectionChanged += this.OnTabsCollectionChanged;
        this.UpdateTabStripHighlights();
        this.UpdateDefaultExplorerButtons();
        this.AttachSelectedTabListener();
        this.AttachReaderToggleListener();
        this.RefreshBreadcrumbAndStatus();
        this.UpdateNavSelection();
        viewModel.BrowserBookmarkStore.Changed -= this.OnBrowserBookmarkStoreChanged;
        viewModel.BrowserBookmarkStore.Changed += this.OnBrowserBookmarkStoreChanged;
        this.SyncBrowserPanels();
        this.UpdateAddressBarMode();
    }

    private void OnBrowserBookmarkStoreChanged(object? sender, EventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(this.UpdateBookmarkIndicator);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.ShowTopWhiteStrip))
        {
            MainWindowViewModel? current = this.ViewModel;
            if (current != null)
            {
                this.ApplyTopWhiteStrip(current.ShowTopWhiteStrip);
            }
            return;
        }
        if (e.PropertyName == nameof(MainWindowViewModel.SelectedTab))
        {
            this.CloseContextMenuFor("切换标签");
            // IDE 模式下点选资源管理器标签：自动切回资源管理器模式展示该标签内容
            MainWindowViewModel? viewModel = this.ViewModel;
            if (viewModel != null && viewModel.IsIdeMode && viewModel.SelectedTab != null)
            {
                viewModel.ExitIdeMode();
            }
            if (viewModel != null)
            {
                UiLogger.Log("程序行为", "切换标签：当前标签序号=" + viewModel.Tabs.IndexOf(viewModel.SelectedTab));
            }
            this.UpdateTabStripHighlights();
            this.AttachSelectedTabListener();
            this.AttachReaderToggleListener();
            this.RefreshBreadcrumbAndStatus();
            this.UpdateNavSelection();
            this.SyncBrowserPanels();
            this.UpdateAddressBarMode();
        }
    }

    private void OnTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        this.UpdateTabStripHighlights();
        this.UpdateTabStripMaxWidth();
        UiLogger.Log("程序行为", "标签数量变化：标签总数=" + (this.ViewModel?.Tabs.Count ?? 0)
            + " 标签条最大宽度=" + (int)this.TabStrip.MaxWidth + " 像素，新建标签按钮紧跟最后一个标签");
        this.RefreshBreadcrumbAndStatus();
        this.UpdateNavSelection();
        this.SyncBrowserPanels();
        this.UpdateAddressBarMode();
    }

    /// <summary>标签条宿主宽度变化时，限制标签条最大宽度，为紧跟其后的新建标签按钮预留位置。</summary>
    private void OnTabStripHostSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        this.UpdateTabStripMaxWidth();
    }

    /// <summary>按标签条宿主的实际宽度设置标签条最大宽度，预留新建标签按钮及其右边距。</summary>
    private void UpdateTabStripMaxWidth()
    {
        const double newTabButtonReservedWidth = 36;
        double availableWidth = this.TabStripHost.Bounds.Width;
        double maxWidth = Math.Max(0, availableWidth - newTabButtonReservedWidth);
        if (Math.Abs(this.TabStrip.MaxWidth - maxWidth) < 1)
        {
            return;
        }
        this.TabStrip.MaxWidth = maxWidth;
    }

    /// <summary>刷新标签条激活高亮，并为已实现容器挂接悬停事件。</summary>
    private void UpdateTabStripHighlights()
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        foreach (Control container in this.TabStrip.GetRealizedContainers())
        {
            if (container is not ListBoxItem item)
            {
                continue;
            }
            if (!this.tabHooked.Contains(item))
            {
                item.PointerEntered += this.OnTabPointerEntered;
                item.PointerExited += this.OnTabPointerExited;
                this.tabHooked.Add(item);
            }
            item.Classes.Remove("tabhover");
            if (object.ReferenceEquals(item.DataContext, viewModel.SelectedTab))
            {
                item.Classes.Add("tabactive");
            }
            else
            {
                item.Classes.Remove("tabactive");
            }
        }
    }

    private void OnTabPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is ListBoxItem item && !item.Classes.Contains("tabactive"))
        {
            item.Classes.Add("tabhover");
        }
    }

    private void OnTabPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is ListBoxItem item)
        {
            item.Classes.Remove("tabhover");
        }
    }

    /// <summary>在标题栏空白处按下左键：拖动窗口。</summary>
    private void OnCaptionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            UiLogger.Log("程序行为", "标题栏拖动：开始移动窗口");
            this.BeginMoveDrag(e);
        }
    }

    /// <summary>标题栏双击：最大化 / 还原。</summary>
    private void OnCaptionDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Button)
        {
            return;
        }
        if (this.WindowState == WindowState.Maximized)
        {
            this.WindowState = WindowState.Normal;
        }
        else
        {
            this.WindowState = WindowState.Maximized;
        }
        UiLogger.Log("程序行为", "标题栏双击：窗口状态切换为 " + this.WindowState);
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("程序行为", "点击最小化按钮");
        this.WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object? sender, RoutedEventArgs e)
    {
        if (this.WindowState == WindowState.Maximized)
        {
            this.WindowState = WindowState.Normal;
        }
        else
        {
            this.WindowState = WindowState.Maximized;
        }
        UiLogger.Log("程序行为", "点击最大化按钮：窗口状态切换为 " + this.WindowState);
    }

    private void OnCloseWindowClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("程序行为", "点击关闭按钮");
        this.Close();
    }

    /// <summary>窗口级快捷键：按统一快捷键配置匹配当前按键并执行对应功能。</summary>
    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("快捷键", "处理窗口快捷键：当前没有可用的主窗口视图模型，未处理任何快捷键");
            return;
        }
        HotkeySetting? matched = this.FindLocalShortcut(viewModel, e);
        if (matched == null)
        {
            return;
        }
        if (e.Source is TextBox && IsTextEditingSensitiveShortcut(matched.ActionName))
        {
            UiLogger.Log("快捷键", "快捷键在输入框内被忽略：功能=" + matched.DisplayName
                + " 主键=" + matched.KeyText + " 结果=保留给输入框处理");
            return;
        }
        UiLogger.Log("快捷键", "命中应用内快捷键：功能=" + matched.DisplayName
            + " 动作标识=" + matched.ActionName
            + " 主键=" + matched.KeyText
            + " 修饰键=" + DescribeModifiers(matched)
            + " 作用域=" + matched.Scope
            + " 结果=开始执行");
        this.ExecuteShortcutAction(matched.ActionName);
        e.Handled = true;
    }

    /// <summary>
    /// 在统一快捷键配置中查找与当前按键完全匹配的应用内快捷键。
    /// 当前平台不支持系统全局热键时，全局作用域配置也会在本程序前台生效，保证跨平台行为一致。
    /// </summary>
    private HotkeySetting? FindLocalShortcut(MainWindowViewModel viewModel, KeyEventArgs e)
    {
        if (viewModel.Settings.ShortcutsDisabled)
        {
            // 已一键停用全部快捷键：不再分派任何应用内快捷键，也不再触发全局钩子能力探测
            return null;
        }
        if (viewModel.Settings.Shortcuts == null)
        {
            return null;
        }
        bool includeGlobalFallback = !viewModel.IsGlobalHotkeySupported;
        foreach (HotkeySetting setting in viewModel.Settings.Shortcuts)
        {
            if (setting == null)
            {
                continue;
            }
            if (setting.IsGlobal && !includeGlobalFallback)
            {
                continue;
            }
            if (this.MatchesHotkey(setting, e))
            {
                return setting;
            }
        }
        return null;
    }

    /// <summary>判断按键事件是否命中一条快捷键配置（修饰键需完全一致）。</summary>
    private bool MatchesHotkey(HotkeySetting setting, KeyEventArgs e)
    {
        if (string.IsNullOrEmpty(setting.KeyText))
        {
            return false;
        }
        Key key;
        if (!Enum.TryParse(setting.KeyText, out key))
        {
            return false;
        }
        KeyModifiers required = KeyModifiers.None;
        if (setting.Ctrl)
        {
            required |= KeyModifiers.Control;
        }
        if (setting.Alt)
        {
            required |= KeyModifiers.Alt;
        }
        if (setting.Shift)
        {
            required |= KeyModifiers.Shift;
        }
        if (setting.Win)
        {
            required |= KeyModifiers.Meta;
        }
        return e.Key == key && e.KeyModifiers == required;
    }

    /// <summary>这些文件操作快捷键在输入框内不触发，避免误删误改名。</summary>
    private static bool IsTextEditingSensitiveShortcut(string actionName)
    {
        return string.Equals(actionName, "Copy", StringComparison.Ordinal)
            || string.Equals(actionName, "Cut", StringComparison.Ordinal)
            || string.Equals(actionName, "Paste", StringComparison.Ordinal)
            || string.Equals(actionName, "Rename", StringComparison.Ordinal)
            || string.Equals(actionName, "Delete", StringComparison.Ordinal)
            || string.Equals(actionName, "Refresh", StringComparison.Ordinal)
            || string.Equals(actionName, "Back", StringComparison.Ordinal)
            || string.Equals(actionName, "Forward", StringComparison.Ordinal)
            || string.Equals(actionName, "Up", StringComparison.Ordinal);
    }

    /// <summary>把修饰键组合转成日志文字。</summary>
    private static string DescribeModifiers(HotkeySetting setting)
    {
        string text = string.Empty;
        if (setting.Ctrl)
        {
            text = text.Length == 0 ? "Ctrl" : text + "+Ctrl";
        }
        if (setting.Alt)
        {
            text = text.Length == 0 ? "Alt" : text + "+Alt";
        }
        if (setting.Shift)
        {
            text = text.Length == 0 ? "Shift" : text + "+Shift";
        }
        if (setting.Win)
        {
            text = text.Length == 0 ? "Win" : text + "+Win";
        }
        return text.Length == 0 ? "无" : text;
    }

    /// <summary>
    /// 执行一条快捷键动作：应用内快捷键与系统全局快捷键共用同一套分派逻辑，
    /// 全局触发时会先把主窗口带到前台再调用本方法。
    /// </summary>
    public void ExecuteShortcutAction(string actionName)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("快捷键", "执行快捷键动作失败：主窗口视图模型未就绪 动作标识=" + actionName);
            return;
        }
        if (ShortcutActionCatalog.IsCaptureAction(actionName))
        {
            UiLogger.Log("快捷键", "执行截图录屏快捷键动作：功能=" + ShortcutActionCatalog.GetDisplayName(actionName));
            viewModel.ExecuteCaptureShortcut(actionName);
            return;
        }
        bool ideMode = viewModel.IsIdeMode;
        UiLogger.Log("快捷键", "执行快捷键动作：功能=" + ShortcutActionCatalog.GetDisplayName(actionName)
            + " 动作标识=" + actionName
            + " 当前模式=" + (ideMode ? "IDE 模式" : "资源管理器模式"));

        if (ShortcutActionCatalog.IsIdeAction(actionName))
        {
            this.ExecuteIdeShortcutAction(viewModel, actionName);
            return;
        }
        if (string.Equals(actionName, "ToggleIdeMode", StringComparison.Ordinal))
        {
            viewModel.ToggleIdeMode();
            return;
        }
        if (string.Equals(actionName, "CommandPalette", StringComparison.Ordinal))
        {
            this.OpenCommandPalette();
            return;
        }
        if (string.Equals(actionName, "ToggleTheme", StringComparison.Ordinal))
        {
            viewModel.ToggleTheme();
            UiLogger.Log("快捷键", "快捷键切换主题：当前主题=" + viewModel.Settings.Theme);
            return;
        }
        if (string.Equals(actionName, "TaskBoard", StringComparison.Ordinal))
        {
            this.EnsureExplorerModeForView(viewModel);
            viewModel.OpenTaskBoardTab();
            return;
        }
        if (string.Equals(actionName, "GlobalSearch", StringComparison.Ordinal))
        {
            this.EnsureExplorerModeForView(viewModel);
            viewModel.OpenSearchTab();
            return;
        }
        if (string.Equals(actionName, "Connections", StringComparison.Ordinal))
        {
            this.EnsureExplorerModeForView(viewModel);
            viewModel.OpenConnectionsTab();
            return;
        }
        if (string.Equals(actionName, "DiskView", StringComparison.Ordinal))
        {
            this.EnsureExplorerModeForView(viewModel);
            viewModel.OpenDiskViewTab();
            return;
        }
        if (string.Equals(actionName, "ProcessMonitor", StringComparison.Ordinal))
        {
            this.EnsureExplorerModeForView(viewModel);
            viewModel.OpenProcessMonitorTab();
            return;
        }
        if (string.Equals(actionName, "CaptureTab", StringComparison.Ordinal))
        {
            viewModel.OpenCaptureTab();
            return;
        }
        if (ideMode)
        {
            UiLogger.Log("快捷键", "快捷键动作在 IDE 模式下被忽略：功能=" + ShortcutActionCatalog.GetDisplayName(actionName)
                + " 原因=该动作属于资源管理器模式");
            return;
        }
        if (string.Equals(actionName, "NewTab", StringComparison.Ordinal))
        {
            viewModel.AddTab(string.Empty);
            return;
        }
        if (string.Equals(actionName, "CloseTab", StringComparison.Ordinal))
        {
            this.CloseCurrentTab();
            return;
        }
        if (string.Equals(actionName, "NextTab", StringComparison.Ordinal))
        {
            viewModel.CycleTab(1);
            return;
        }
        if (string.Equals(actionName, "PreviousTab", StringComparison.Ordinal))
        {
            viewModel.CycleTab(-1);
            return;
        }
        if (string.Equals(actionName, "ThisPc", StringComparison.Ordinal))
        {
            viewModel.AddTab(string.Empty);
            return;
        }
        FileTabViewModel? fileTab = viewModel.SelectedFileTab;
        if (string.Equals(actionName, "Refresh", StringComparison.Ordinal))
        {
            if (fileTab == null)
            {
                UiLogger.Log("快捷键", "快捷键刷新被忽略：当前没有文件标签");
                return;
            }
            fileTab.Refresh();
            return;
        }
        if (string.Equals(actionName, "Back", StringComparison.Ordinal))
        {
            if (fileTab == null)
            {
                UiLogger.Log("快捷键", "快捷键后退被忽略：当前没有文件标签");
                return;
            }
            fileTab.GoBack();
            return;
        }
        if (string.Equals(actionName, "Forward", StringComparison.Ordinal))
        {
            if (fileTab == null)
            {
                UiLogger.Log("快捷键", "快捷键前进被忽略：当前没有文件标签");
                return;
            }
            fileTab.GoForward();
            return;
        }
        if (string.Equals(actionName, "Up", StringComparison.Ordinal))
        {
            if (fileTab == null)
            {
                UiLogger.Log("快捷键", "快捷键上一级被忽略：当前没有文件标签");
                return;
            }
            fileTab.NavigateUp();
            return;
        }
        if (string.Equals(actionName, "ToggleHiddenFiles", StringComparison.Ordinal))
        {
            viewModel.Settings.ShowHiddenFiles = !viewModel.Settings.ShowHiddenFiles;
            viewModel.SaveSettingsAndApply();
            UiLogger.Log("快捷键", "快捷键切换隐藏文件显示：当前值=" + viewModel.Settings.ShowHiddenFiles);
            return;
        }
        if (string.Equals(actionName, "ToggleInfoPane", StringComparison.Ordinal))
        {
            if (viewModel.SelectedTab is CaptureTabViewModel captureTab)
            {
                captureTab.ShowInfoPane = !captureTab.ShowInfoPane;
                UiLogger.Log("快捷键", "快捷键切换详细信息窗格：目标=截图录屏产物历史 当前值=" + captureTab.ShowInfoPane);
                return;
            }
            if (fileTab == null)
            {
                UiLogger.Log("快捷键", "快捷键切换详细信息窗格被忽略：当前没有文件标签");
                return;
            }
            fileTab.ShowInfoPane = !fileTab.ShowInfoPane;
            UiLogger.Log("快捷键", "快捷键切换详细信息窗格：当前值=" + fileTab.ShowInfoPane);
            return;
        }
        if (string.Equals(actionName, "NewFolder", StringComparison.Ordinal))
        {
            this.OnToolbarNewFolderClick(null, new RoutedEventArgs());
            return;
        }
        if (string.Equals(actionName, "BatchRename", StringComparison.Ordinal))
        {
            this.OnToolbarBatchRenameClick(null, new RoutedEventArgs());
            return;
        }
        if (string.Equals(actionName, "EncodeConvert", StringComparison.Ordinal))
        {
            this.OnToolbarEncodeConvertClick(null, new RoutedEventArgs());
            return;
        }
        if (string.Equals(actionName, "AddBookmark", StringComparison.Ordinal))
        {
            this.OnPinClick(null, new RoutedEventArgs());
            return;
        }
        if (string.Equals(actionName, "ToggleDefaultFileManager", StringComparison.Ordinal))
        {
            this.OnDefaultExplorerClick(null, new RoutedEventArgs());
            return;
        }
        if (string.Equals(actionName, "CloseAllTabs", StringComparison.Ordinal))
        {
            viewModel.CloseAllTabs();
            return;
        }
        if (string.Equals(actionName, "Copy", StringComparison.Ordinal))
        {
            if (viewModel.SelectedTab is CaptureTabViewModel)
            {
                _ = this.CopySelectionAsync("files", "复制");
                return;
            }
            viewModel.CopyCheckedToClipboard();
            return;
        }
        if (string.Equals(actionName, "Cut", StringComparison.Ordinal))
        {
            if (viewModel.SelectedTab is CaptureTabViewModel)
            {
                this.OnToolbarCutClick(null, new RoutedEventArgs());
                return;
            }
            viewModel.CutCheckedToClipboard();
            return;
        }
        if (string.Equals(actionName, "Paste", StringComparison.Ordinal))
        {
            if (viewModel.SelectedTab is CaptureTabViewModel capturePasteTab)
            {
                _ = viewModel.PasteFromClipboardAsync(capturePasteTab.OutputDirectory);
                capturePasteTab.RefreshHistory();
                return;
            }
            _ = viewModel.PasteFromClipboardAsync(null);
            return;
        }
        if (string.Equals(actionName, "Rename", StringComparison.Ordinal))
        {
            _ = this.RenameCheckedAsync();
            return;
        }
        if (string.Equals(actionName, "Delete", StringComparison.Ordinal))
        {
            if (fileTab == null)
            {
                UiLogger.Log("快捷键", "快捷键删除被忽略：当前没有文件标签");
                return;
            }
            fileTab.DeleteChecked();
            return;
        }
        UiLogger.Log("快捷键", "快捷键动作无法执行：功能=" + ShortcutActionCatalog.GetDisplayName(actionName)
            + " 动作标识=" + actionName + " 结果=未找到执行分支");
    }

    /// <summary>执行 IDE 模式专属动作。</summary>
    private void ExecuteIdeShortcutAction(MainWindowViewModel viewModel, string actionName)
    {
        if (!viewModel.IsIdeMode)
        {
            UiLogger.Log("快捷键", "IDE 快捷键动作被忽略：功能=" + ShortcutActionCatalog.GetDisplayName(actionName)
                + " 原因=当前不是 IDE 模式");
            return;
        }
        IdeShellViewModel shell = viewModel.IdeShell;
        if (string.Equals(actionName, "Save", StringComparison.Ordinal))
        {
            shell.SaveActive();
            return;
        }
        if (string.Equals(actionName, "SaveAll", StringComparison.Ordinal))
        {
            shell.SaveAll();
            return;
        }
        if (string.Equals(actionName, "CloseEditor", StringComparison.Ordinal))
        {
            IdeEditorTabViewModel? editor = shell.SelectedEditor;
            if (editor == null)
            {
                UiLogger.Log("快捷键", "关闭编辑器被忽略：当前没有打开的编辑器");
                return;
            }
            _ = this.CloseIdeEditorAsync(shell, editor);
            return;
        }
        if (string.Equals(actionName, "QuickOpen", StringComparison.Ordinal))
        {
            shell.OpenQuickOpen();
            return;
        }
        if (string.Equals(actionName, "Find", StringComparison.Ordinal))
        {
            shell.ShowFindPanel = true;
            return;
        }
    }

    /// <summary>打开资源管理器视图前退出 IDE 模式，保证标签页可见。</summary>
    private void EnsureExplorerModeForView(MainWindowViewModel viewModel)
    {
        if (viewModel.IsIdeMode)
        {
            viewModel.ExitIdeMode();
        }
    }

    /// <summary>关闭 IDE 编辑器标签：脏内容先弹「保存 / 不保存 / 取消」确认框。</summary>
    public async Task CloseIdeEditorAsync(IdeShellViewModel shell, IdeEditorTabViewModel editor)
    {
        if (editor.IsDirty)
        {
            SavePromptChoice choice = await MessageDialog.ConfirmSaveAsync(this, editor.Title);
            if (choice == SavePromptChoice.Cancel)
            {
                UiLogger.Log("程序行为", "关闭编辑器确认：编辑器标题=" + editor.Title + " 选择=取消 结果=已取消关闭该编辑器");
                return;
            }
            if (choice == SavePromptChoice.Save)
            {
                UiLogger.Log("程序行为", "关闭编辑器确认：编辑器标题=" + editor.Title + " 选择=保存 结果=已保存并关闭该编辑器");
                editor.Save();
            }
            else
            {
                UiLogger.Log("程序行为", "关闭编辑器确认：编辑器标题=" + editor.Title + " 选择=不保存 结果=已不保存并关闭该编辑器");
            }
        }
        else
        {
            UiLogger.Log("程序行为", "关闭编辑器：编辑器标题=" + editor.Title + " 没有未保存的更改 结果=直接关闭该编辑器");
        }
        shell.CloseEditor(editor);
    }

    /// <summary>IDE 模式切换按钮：在资源管理器模式与 IDE 模式之间一键切换。</summary>
    private void OnToggleIdeModeClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击模式切换按钮：当前没有可用的主窗口视图模型，未切换");
            return;
        }
        bool willEnterIdeMode = !viewModel.IsIdeMode;
        viewModel.ToggleIdeMode();
        UiLogger.Log("程序行为", "点击模式切换按钮：结果=已切换到" + (willEnterIdeMode ? "IDE 模式" : "资源管理器模式"));
    }

    private void OnNewTabClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击新建标签按钮：当前没有可用的主窗口视图模型，未新建");
            return;
        }
        viewModel.AddTab(string.Empty);
        UiLogger.Log("程序行为", "点击新建标签按钮：新建起始位置=此电脑 结果=已新建标签，标签总数=" + viewModel.Tabs.Count);
    }

    private void OnTaskBoardClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击任务看板按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        viewModel.OpenTaskBoardTab();
        UiLogger.Log("程序行为", "点击任务看板按钮：结果=已打开任务看板标签 标签总数=" + viewModel.Tabs.Count);
    }

    private void OnGlobalSearchClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击全局搜索按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        viewModel.OpenSearchTab();
        UiLogger.Log("程序行为", "点击全局搜索按钮：结果=已打开全局搜索标签 标签总数=" + viewModel.Tabs.Count);
    }

    private void OnCloseTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is object tab)
        {
            UiLogger.Log("程序行为", "点击标签关闭按钮：" + this.DescribeTab(tab) + " 结果=已请求关闭该标签");
            this.CloseCurrentTab(tab);
        }
    }

    private void OnTabHeaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "双击标签头部：当前没有可用的主窗口视图模型，未关闭标签");
            return;
        }
        if (!viewModel.Settings.DoubleClickTabClose)
        {
            UiLogger.Log("程序行为", "双击标签头部：设置中未开启双击关闭标签，未关闭");
            return;
        }
        if (sender is Grid headerGrid && headerGrid.DataContext is object tab)
        {
            UiLogger.Log("程序行为", "双击标签头部：" + this.DescribeTab(tab) + " 结果=已请求关闭该标签");
            this.CloseCurrentTab(tab);
        }
    }

    // ======== 标签拖动排序与拖出成新窗口 ========

    /// <summary>标签条按下：记录按下标签并初始化拖拽状态；右键菜单、列表选中与关闭按钮保持原有行为。</summary>
    private void OnTabStripPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (this.suppressNextTabPress)
        {
            this.suppressNextTabPress = false;
            return;
        }
        if (!e.GetCurrentPoint(this.TabStrip).Properties.IsLeftButtonPressed)
        {
            // 右键按下不参与标签拖拽，交由右键菜单处理
            return;
        }
        Visual? source = e.Source as Visual;
        if (source == null || IsInsideButton(source))
        {
            // 关闭按钮等内部控件不参与拖拽
            return;
        }
        ListBoxItem? container = this.FindTabContainer(source);
        MainWindowViewModel? viewModel = this.ViewModel;
        if (container == null || viewModel == null)
        {
            return;
        }
        object? tab = container.DataContext;
        if (tab == null || !viewModel.Tabs.Contains(tab))
        {
            return;
        }
        this.dragTab = tab;
        this.dragStartPoint = e.GetPosition(this.TabStrip);
        this.tabDragActive = false;
        this.tabDragMoved = false;
        this.tabDetachCandidate = false;
        this.dragStartIndex = viewModel.Tabs.IndexOf(tab);
    }

    /// <summary>标签条移动：超过水平阈值进入拖拽，实时计算换位或判定已越出标签条与窗口边界。</summary>
    private void OnTabStripPointerMoved(object? sender, PointerEventArgs e)
    {
        if (this.dragTab == null)
        {
            return;
        }
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "标签拖动中止：标签=" + this.DescribeTab(this.dragTab) + " 结果=失败，主窗口视图模型为空，已重置拖动状态");
            this.ResetTabDrag();
            return;
        }
        Point stripPoint = e.GetPosition(this.TabStrip);
        if (!this.tabDragActive)
        {
            double horizontal = Math.Abs(stripPoint.X - this.dragStartPoint.X);
            double vertical = Math.Abs(stripPoint.Y - this.dragStartPoint.Y);
            if (horizontal < 6 && vertical < 6)
            {
                return;
            }
            if (horizontal < vertical)
            {
                // 以垂直为主的移动不视为标签拖动
                this.ResetTabDrag();
                return;
            }
            this.tabDragActive = true;
            e.Pointer.Capture(this.TabStrip);
            e.Handled = true;
            UiLogger.Log("程序行为", "标签拖动开始：" + this.DescribeTab(this.dragTab)
                + " 按下位置=横坐标" + this.dragStartPoint.X + "、纵坐标" + this.dragStartPoint.Y
                + " 当前位置=横坐标" + stripPoint.X + "、纵坐标" + stripPoint.Y
                + " 结果=已超过拖动阈值并进入拖动状态，随后按落点判定换位或拖出为新窗口");
        }

        // 越界判定：指针越过标签条上下各 12 像素，或越出窗口范围
        Point windowPoint = e.GetPosition(this);
        bool outsideStrip = stripPoint.Y < -12 || stripPoint.Y > this.TabStrip.Bounds.Height + 12;
        bool outsideWindow = windowPoint.X < 0 || windowPoint.X > this.Bounds.Width
            || windowPoint.Y < 0 || windowPoint.Y > this.Bounds.Height;
        if (outsideStrip || outsideWindow)
        {
            this.tabDetachCandidate = true;
        }
        if (this.tabDetachCandidate)
        {
            // 越界状态成立后停止换位移动，等待松开时判定为新窗口
            e.Handled = true;
            return;
        }

        int currentIndex = viewModel.Tabs.IndexOf(this.dragTab);
        if (currentIndex < 0)
        {
            UiLogger.Log("程序行为", "标签拖动中止：标签=" + this.DescribeTab(this.dragTab) + " 结果=失败，该标签已不在标签列表中，已重置拖动状态");
            this.ResetTabDrag();
            return;
        }
        int targetIndex = this.ComputeTabDropIndex(stripPoint, currentIndex);
        if (targetIndex >= 0 && targetIndex != currentIndex)
        {
            viewModel.Tabs.Move(currentIndex, targetIndex);
            this.tabDragMoved = true;
        }
        e.Handled = true;
    }

    /// <summary>标签条松开：按最终状态判定拖出为新窗口，或记录拖动排序日志，然后恢复正常状态。</summary>
    private void OnTabStripPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (this.dragTab == null)
        {
            return;
        }
        object tab = this.dragTab;
        bool wasActive = this.tabDragActive;
        bool detach = this.tabDetachCandidate;
        bool moved = this.tabDragMoved;
        int startIndex = this.dragStartIndex;
        this.ResetTabDrag();
        if (!wasActive)
        {
            return;
        }
        this.suppressNextTabPress = true;
        e.Pointer.Capture(null);

        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "标签拖动结束：标签=" + this.DescribeTab(tab) + " 结果=失败，主窗口视图模型为空，本次拖动结果未处理");
            return;
        }
        if (detach)
        {
            if (viewModel.Tabs.IndexOf(tab) < 0)
            {
                UiLogger.Log("程序行为", "标签拖动结束：标签=" + this.DescribeTab(tab) + " 判定结果=拖出为新窗口 结果=失败，该标签已不在标签列表中，未创建新窗口");
                return;
            }
            // 从原窗口移除（内部会先关闭标签页），再创建新窗口挂载该标签并选中
            viewModel.DetachTab(tab);
            MainWindow newWindow = WindowRegistry.CreateSecondaryWindow(viewModel.Settings, this);
            if (newWindow.DataContext is MainWindowViewModel newViewModel)
            {
                newViewModel.AttachTab(tab);
            }
            UiLogger.Log("程序行为", "标签拖出成为新窗口：" + this.DescribeTab(tab)
                + " 源窗口剩余标签数=" + viewModel.Tabs.Count);
            return;
        }
        if (moved)
        {
            UiLogger.Log("程序行为", "标签拖动排序：" + this.DescribeTab(tab)
                + " 开始序号=" + startIndex + " 结束序号=" + viewModel.Tabs.IndexOf(tab));
        }
        else
        {
            UiLogger.Log("程序行为", "标签拖动结束：" + this.DescribeTab(tab) + " 结果=本次拖动未发生换位也未拖出为新窗口，标签顺序保持不变");
        }
    }

    /// <summary>计算拖拽落点序号：按标签条上水平方向位于指针左侧的其他标签数目确定目标序号。</summary>
    private int ComputeTabDropIndex(Point stripPoint, int currentIndex)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return currentIndex;
        }
        int countLeft = 0;
        for (int i = 0; i < viewModel.Tabs.Count; i++)
        {
            if (i == currentIndex)
            {
                continue;
            }
            if (!(this.TabStrip.ContainerFromIndex(i) is Control container))
            {
                continue;
            }
            Point? origin = container.TranslatePoint(new Point(0, 0), this.TabStrip);
            if (origin == null)
            {
                continue;
            }
            double centerX = origin.Value.X + container.Bounds.Width / 2.0;
            if (stripPoint.X > centerX)
            {
                countLeft++;
            }
        }
        return countLeft;
    }

    /// <summary>清理拖动状态。</summary>
    private void ResetTabDrag()
    {
        this.dragTab = null;
        this.tabDragActive = false;
        this.tabDragMoved = false;
        this.tabDetachCandidate = false;
        this.dragStartIndex = -1;
    }

    /// <summary>从事件源向上层查找所在的标签容器。</summary>
    private ListBoxItem? FindTabContainer(Visual source)
    {
        Visual? current = source;
        while (current != null)
        {
            if (current is ListBoxItem item)
            {
                return item;
            }
            current = current.GetVisualParent();
        }
        return null;
    }

    /// <summary>判断事件源是否位于按钮内部（关闭按钮等不参与拖拽）。</summary>
    private static bool IsInsideButton(Visual source)
    {
        Visual? current = source;
        while (current != null)
        {
            if (current is Button)
            {
                return true;
            }
            current = current.GetVisualParent();
        }
        return false;
    }

    /// <summary>标签描述（日志用）：文件标签写路径，其他标签写类型名。</summary>
    private string DescribeTab(object tab)
    {
        if (tab is FileTabViewModel fileTab)
        {
            return "路径=" + fileTab.CurrentPath;
        }
        return "类型=" + tab.GetType().Name;
    }

    /// <summary>书签栏点击：在当前文件标签中打开目标路径（无文件标签时自动新建）。</summary>
    private void OnBookmarkItemClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("导航行为", "点击书签栏项目：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        if (sender is Button button && button.DataContext is QuickAccessItem item)
        {
            UiLogger.Log("导航行为", "点击书签栏项目：项目名=" + item.Name + " 书签路径=" + item.Path + " 结果=已在文件标签中打开（无文件标签时自动新建）");
            this.OpenInFileTab(item.Path);
        }
    }

    /// <summary>书签栏取消固定。</summary>
    private void OnBookmarkUnpinClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is QuickAccessItem item)
        {
            if (this.ViewModel == null)
            {
                UiLogger.Log("程序行为", "点击书签取消固定按钮：当前没有可用的主窗口视图模型，未取消固定");
                return;
            }
            this.ViewModel.Unpin(item.Path);
            UiLogger.Log("程序行为", "点击书签取消固定按钮：书签路径=" + item.Path + " 结果=已从书签栏移除");
        }
    }

    /// <summary>徽标点击：回到此电脑。</summary>
    private void OnLogoClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("导航行为", "点击徽标按钮：当前没有可用的主窗口视图模型，未跳转");
            return;
        }
        if (viewModel.SelectedFileTab != null)
        {
            viewModel.SelectedFileTab.OpenPath(string.Empty);
            UiLogger.Log("导航行为", "点击徽标按钮：结果=当前文件标签已回到此电脑");
        }
        else
        {
            viewModel.AddTab(string.Empty);
            UiLogger.Log("导航行为", "点击徽标按钮：当前没有文件标签 结果=已新建文件标签并打开此电脑");
        }
    }

    /// <summary>点击侧边栏「此电脑」标题：导航当前文件标签到此电脑根视图（无文件标签时自动新建）。</summary>
    private void OnThisPcHeaderClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("导航行为", "点击侧边栏此电脑标题：当前没有可用的主窗口视图模型 结果=失败，未导航");
            return;
        }
        FileTabViewModel? selectedFileTab = viewModel.SelectedFileTab;
        string originalTitle = selectedFileTab == null ? "无文件标签" : selectedFileTab.Title;
        string originalPath;
        if (selectedFileTab == null)
        {
            originalPath = "未取到";
        }
        else
        {
            originalPath = selectedFileTab.CurrentPath.Length == 0 ? "此电脑" : selectedFileTab.CurrentPath;
        }
        this.OpenInFileTab(string.Empty);
        FileTabViewModel? currentFileTab = this.ViewModel?.SelectedFileTab;
        if (currentFileTab == null)
        {
            UiLogger.Log("导航行为", "点击侧边栏此电脑标题：原标签=" + originalTitle + " 原路径=" + originalPath + " 结果=失败，导航后仍未取到文件标签");
        }
        else
        {
            UiLogger.Log("导航行为", "点击侧边栏此电脑标题：原标签=" + originalTitle + " 原路径=" + originalPath
                + " 现标签=" + currentFileTab.Title + " 现路径=此电脑 标签总数=" + this.ViewModel?.Tabs.Count
                + " 结果=成功，已导航到此电脑根视图");
        }
    }

    /// <summary>工具盒子按钮：打开任务看板标签页。</summary>
    private void OnToolboxClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击工具箱按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        viewModel.OpenTaskBoardTab();
        UiLogger.Log("程序行为", "点击工具箱按钮：结果=已打开任务看板标签 标签总数=" + viewModel.Tabs.Count);
    }

    /// <summary>主题切换按钮：深浅色互换并持久化。</summary>
    private void OnToggleThemeClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击主题切换按钮：当前没有可用的主窗口视图模型，未切换");
            return;
        }
        string previousTheme = viewModel.Settings.Theme;
        viewModel.ToggleTheme();
        UiLogger.Log("程序行为", "点击主题切换按钮：原主题=" + (previousTheme == "Light" ? "浅色" : "深色")
            + " 结果=已切换为" + (viewModel.Settings.Theme == "Light" ? "浅色" : "深色") + "并保存设置");
    }

    // ======== 面包屑地址栏 + 状态栏 + 侧边栏联动 ========

    /// <summary>挂接当前选中标签的属性监听（驱动地址栏、面包屑与状态栏联动，覆盖全部标签类型）。</summary>
    private void AttachSelectedTabListener()
    {
        INotifyPropertyChanged? current = this.ViewModel?.SelectedTab as INotifyPropertyChanged;
        if (object.ReferenceEquals(current, this.breadcrumbTab))
        {
            return;
        }
        if (this.breadcrumbTab != null)
        {
            this.breadcrumbTab.PropertyChanged -= this.OnTabPropertyChanged;
        }
        this.breadcrumbTab = current;
        if (this.breadcrumbTab != null)
        {
            this.breadcrumbTab.PropertyChanged += this.OnTabPropertyChanged;
        }
    }

    /// <summary>当前标签属性变化：地址 / 网址变化重建地址栏，列表变化刷新项目数。</summary>
    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileTabViewModel.CurrentPath)
            || e.PropertyName == nameof(MediaTabViewModel.CurrentDirectory)
            || e.PropertyName == nameof(CaptureTabViewModel.OutputDirectory)
            || e.PropertyName == nameof(DiskViewPanelViewModel.RootPathInput)
            || e.PropertyName == nameof(CompareTabViewModel.LeftPath)
            || e.PropertyName == nameof(CompareTabViewModel.RightPath)
            || e.PropertyName == nameof(EditorTabViewModel.RemotePath)
            || e.PropertyName == nameof(IdeEditorTabViewModel.LocationText)
            || e.PropertyName == nameof(TerminalTabViewModel.LogFilePath)
            || e.PropertyName == nameof(SearchTabViewModel.QueryText))
        {
            this.RebuildBreadcrumb();
            this.UpdateNavSelection();
            this.UpdateAddressBarMode();
        }
        else if (e.PropertyName == nameof(FileTabViewModel.VisibleRows))
        {
            this.UpdateStatusCount();
        }
        else if (e.PropertyName == nameof(LocationTabViewModel.IsWebMode)
            || e.PropertyName == nameof(LocationTabViewModel.DisplayTitle)
            || e.PropertyName == nameof(LocationTabViewModel.LocationText)
            || e.PropertyName == nameof(LocationTabViewModel.SummaryText)
            || e.PropertyName == nameof(LocationTabViewModel.Title)
            || e.PropertyName == nameof(MediaTabViewModel.Title)
            || e.PropertyName == nameof(BrowserTabViewModel.Url))
        {
            this.RebuildBreadcrumb();
            this.UpdateStatusCount();
            this.SyncBrowserPanels();
            this.UpdateAddressBarMode();
            // 网页↔目录模式切换后，重新挂接浏览器会话监听并刷新切换按钮
            this.AttachReaderToggleListener();
        }
    }

    /// <summary>刷新面包屑与状态栏项目数。</summary>
    private void RefreshBreadcrumbAndStatus()
    {
        this.RebuildBreadcrumb();
        this.UpdateStatusCount();
    }

    /// <summary>状态栏：显示当前标签的项目数。</summary>
    private void UpdateStatusCount()
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            if (this.ViewModel?.SelectedTab is MediaTabViewModel mediaTab)
            {
                this.StatusCountText.Text = mediaTab.Playlist.SummaryText;
            }
            else
            {
                this.StatusCountText.Text = "—";
            }
            return;
        }
        if (tab is LocationTabViewModel locationTab && locationTab.IsWebMode)
        {
            this.StatusCountText.Text = locationTab.SummaryText;
            return;
        }
        this.StatusCountText.Text = tab.VisibleRows.Count + " 个项目";
    }

    /// <summary>地址栏显示一整段文字（网页 URL、远程路径、比对路径或无路径标签标题）。</summary>
    private void AddAddressText(string text)
    {
        TextBlock addressText = new TextBlock
        {
            Text = text,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = this.FindResource("TextPrimaryBrush") as IBrush,
        };
        this.BreadcrumbPanel.Children.Add(addressText);
    }

    /// <summary>按当前选中标签重建地址栏：文件夹 / 播放列表 / 截图目录 / 磁盘视图走面包屑，网页与其他标签显示其当前地址或标题。</summary>
    private void RebuildBreadcrumb()
    {
        this.BreadcrumbPanel.Children.Clear();
        object? selected = this.ViewModel?.SelectedTab;
        if (selected is LocationTabViewModel webTab && webTab.IsWebMode)
        {
            // 网页模式：地址栏显示完整 URL（点击空白进入编辑并全选）
            this.AddAddressText(string.IsNullOrEmpty(webTab.LocationText) ? "输入网址或搜索词后按回车" : webTab.LocationText);
            return;
        }
        string? path = null;
        if (selected is FileTabViewModel fileTab)
        {
            path = fileTab.CurrentPath;
        }
        else if (selected is MediaTabViewModel mediaTab)
        {
            // 播放列表：显示当前媒体所在目录，而不是固定的「此电脑」
            path = mediaTab.CurrentDirectory;
        }
        else if (selected is CaptureTabViewModel captureTab)
        {
            path = captureTab.OutputDirectory;
        }
        else if (selected is DiskViewPanelViewModel diskTab)
        {
            path = diskTab.RootPathInput;
        }
        if (path != null && (path.Length == 0 || path.Contains('\\') || path.Contains(':')))
        {
            this.AddBreadcrumbSegment("此电脑", string.Empty);
            if (!string.IsNullOrEmpty(path))
            {
                string[] parts = path.TrimEnd('\\').Split('\\');
                string accumulated = string.Empty;
                foreach (string part in parts)
                {
                    if (part.Length == 0)
                    {
                        continue;
                    }
                    if (part.EndsWith(":", StringComparison.Ordinal))
                    {
                        accumulated = part + "\\";
                        this.AddBreadcrumbSegment(part + "\\", accumulated);
                        continue;
                    }
                    accumulated = accumulated.TrimEnd('\\') + "\\" + part;
                    this.AddBreadcrumbSegment(part, accumulated);
                }
            }
            return;
        }
        // 其他标签显示各自的地址或位置文字，不再一律显示「此电脑」
        string text = string.Empty;
        if (path != null) { text = path; }
        else if (selected is EditorTabViewModel editorTab) { text = editorTab.RemotePath; }
        else if (selected is IdeEditorTabViewModel ideTab) { text = ideTab.LocationText; }
        else if (selected is TerminalTabViewModel terminalTab) { text = terminalTab.LogFilePath; }
        else if (selected is SearchTabViewModel searchTab) { text = searchTab.QueryText; }
        else if (selected is CompareTabViewModel compareTab) { text = compareTab.LeftPath + " ↔ " + compareTab.RightPath; }
        else if (selected is ITabView tabView) { text = tabView.Title; }
        this.AddAddressText(string.IsNullOrEmpty(text) ? "此电脑" : text);
    }

    /// <summary>向面包屑追加一个分段（前面加分隔箭头）。</summary>
    private void AddBreadcrumbSegment(string name, string path)
    {
        if (this.BreadcrumbPanel.Children.Count > 0)
        {
            VectorIcon separator = new VectorIcon();
            separator.Kind = "chevronright";
            separator.Width = 10;
            separator.Height = 10;
            separator.Thickness = 1.4;
            separator.IconBrush = this.FindResource("TextMutedBrush") as IBrush;
            separator.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
            this.BreadcrumbPanel.Children.Add(separator);
        }
        Button segment = new Button
        {
            Content = name,
            Tag = path,
            Padding = new Thickness(6, 3, 6, 3),
        };
        segment.Classes.Add("nav");
        segment.Click += this.OnBreadcrumbSegmentClick;
        this.BreadcrumbPanel.Children.Add(segment);
    }

    /// <summary>点击面包屑分段：跳转到该路径。</summary>
    private void OnBreadcrumbSegmentClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string path)
        {
            string targetDirectory = string.IsNullOrEmpty(path) ? "此电脑" : path;
            FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
            if (tab != null)
            {
                tab.OpenPath(path);
                UiLogger.Log("导航行为", "点击面包屑分段：目标路径=" + targetDirectory + " 结果=已在当前标签打开");
                return;
            }
            if (string.IsNullOrEmpty(path))
            {
                UiLogger.Log("导航行为", "点击面包屑分段：目标路径=此电脑 当前标签不是文件夹视图，未跳转");
                return;
            }
            this.ViewModel?.OpenFolderTab(path);
            UiLogger.Log("导航行为", "点击面包屑分段：目标路径=" + targetDirectory + " 结果=已在新文件标签打开该目录");
        }
    }

    /// <summary>面包屑进入编辑模式：显示地址输入框（点击路径区空白即触发）。</summary>
    private void OnBreadcrumbEditClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? selectedTab = this.ViewModel?.SelectedFileTab;
        if (selectedTab == null)
        {
            UiLogger.Log("程序行为", "点击路径区空白进入地址编辑：当前标签不是可编辑路径的文件夹 / 网页标签，保持地址展示态");
            return;
        }
        bool webMode = selectedTab is LocationTabViewModel webTab && webTab.IsWebMode;
        string editText = webMode
            ? ((LocationTabViewModel)selectedTab).LocationText
            : (selectedTab.CurrentPath ?? string.Empty);
        UiLogger.Log("程序行为", "点击路径区空白进入地址编辑：" + (webMode ? "当前网址=" : "当前路径=")
            + (string.IsNullOrEmpty(editText) ? (webMode ? "空白起始页" : "此电脑") : editText)
            + " 结果=已显示地址输入框并全选内容");
        this.BreadcrumbPanel.IsVisible = false;
        this.AddressBox.IsVisible = true;
        this.AddressBox.Text = editText;
        this.AddressBox.Focus();
        this.AddressBox.SelectAll();
    }

    /// <summary>侧边栏选中变化：打开目标路径（当前不是文件标签时新建文件标签），并同步另一组列表的选中。</summary>
    private void OnNavSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (this.navSyncing)
        {
            return;
        }
        // 本次按下已改变选中：说明是新一次点击，选中变化流程已打开目标，松开时不再重复处理
        this.navSelectionChangedDuringPress = true;
        this.navSyncing = true;
        ListBox other = object.ReferenceEquals(sender, this.PinnedNavList) ? this.PcNavList : this.PinnedNavList;
        other.SelectedItem = null;
        this.navSyncing = false;
        if (sender is ListBox list && list.SelectedItem is QuickAccessItem item)
        {
            string listName = object.ReferenceEquals(list, this.PinnedNavList) ? "固定快捷访问列表" : "此电脑列表";
            this.OpenInFileTab(item.Path);
            UiLogger.Log("导航行为", "点击左侧导航项：列表名称=" + listName + " 项目名=" + item.Name + " 路径=" + item.Path + " 结果=已在文件标签中打开（无文件标签时自动新建）");
        }
    }

    /// <summary>快捷访问列表按下后松开：仅当本次按下没有改变选中（即重复点击当前选中项）时处理，
    /// 路径与当前相同则回到导航根目录（此电脑），否则按首次点击打开所选路径。</summary>
    private void OnNavPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        bool selectionChanged = this.navSelectionChangedDuringPress;
        this.navSelectionChangedDuringPress = false;
        if (selectionChanged || e.InitialPressMouseButton != MouseButton.Left || this.navSyncing)
        {
            return;
        }
        if (sender is not ListBox list)
        {
            return;
        }
        Visual? source = e.Source as Visual;
        ListBoxItem? container = null;
        while (source != null && container == null)
        {
            container = source as ListBoxItem;
            source = source.GetVisualParent();
        }
        if (container?.DataContext is not QuickAccessItem item || !object.ReferenceEquals(item, list.SelectedItem))
        {
            return;
        }
        string currentPath = this.ViewModel?.SelectedFileTab?.CurrentPath ?? string.Empty;
        if (string.Equals(currentPath, item.Path, StringComparison.OrdinalIgnoreCase))
        {
            UiLogger.Log("导航行为", "再次点击快捷访问：路径与当前目录相同，回到导航根目录（此电脑） 项目名=" + item.Name + " 路径=" + item.Path);
            this.OpenInFileTab(string.Empty);
            return;
        }
        UiLogger.Log("导航行为", "再次点击快捷访问：选中未变化，打开所选路径 项目名=" + item.Name + " 路径=" + item.Path);
        this.OpenInFileTab(item.Path);
    }

    /// <summary>地址栏失去焦点：退出编辑模式并恢复中间栏显示的当前路径（回车确认打开）。</summary>
    private void OnAddressBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        this.ExitAddressEditMode();
    }

    /// <summary>在文件标签中打开路径：当前没有文件标签时自动新建一个，避免导航失效。</summary>
    private void OpenInFileTab(string path)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        if (viewModel.SelectedFileTab == null)
        {
            viewModel.AddTab(path);
            return;
        }
        viewModel.SelectedFileTab.OpenPath(path);
    }

    // ======== 窗口级拖放（与系统资源管理器互拖） ========

    /// <summary>拖拽进入主窗口：立即按落点计算可放置效果并高亮。</summary>
    private void OnWindowDragEnter(object? sender, DragEventArgs e)
    {
        this.ApplyWindowDropEffect(e);
    }

    /// <summary>拖拽在主窗口内移动：随落点变化刷新可放置效果与高亮。</summary>
    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        this.ApplyWindowDropEffect(e);
    }

    /// <summary>拖拽离开主窗口：指针确已越出窗口边界时清除落点高亮与日志去重键。</summary>
    private void OnWindowDragLeave(object? sender, DragEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }
        Point position = e.GetPosition(this);
        if (position.X < 0 || position.Y < 0 || position.X > this.Bounds.Width || position.Y > this.Bounds.Height)
        {
            this.UpdateWindowDropHighlight(null);
            this.windowDropLogKey = string.Empty;
            UiLogger.Log("程序行为", "拖拽离开主窗口：离开位置=横坐标" + position.X + "、纵坐标" + position.Y + " 结果=已清除窗口级落点高亮与日志去重键");
        }
    }

    /// <summary>拖拽放置：按落点执行导航或移动 / 复制，执行前清理高亮与日志去重键。</summary>
    private void OnWindowDrop(object? sender, DragEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }
        e.Handled = true;
        WindowDropDecision decision = this.EvaluateWindowDrop(e);
        e.DragEffects = decision.Effects;
        this.UpdateWindowDropHighlight(null);
        this.windowDropLogKey = string.Empty;
        this.HandleWindowDrop(e, decision);
    }

    /// <summary>拖拽经过时统一处理：计算落点效果、刷新高亮，并按去重键记录落点经过日志。</summary>
    private void ApplyWindowDropEffect(DragEventArgs e)
    {
        if (e.Handled)
        {
            this.UpdateWindowDropHighlight(null);
            this.windowDropLogKey = string.Empty;
            return;
        }
        e.Handled = true;
        WindowDropDecision decision = this.EvaluateWindowDrop(e);
        e.DragEffects = decision.Effects;
        this.UpdateWindowDropHighlight(decision.RejectReason == null ? decision.Highlight : null);
        string logKey = decision.DropKind + "|" + decision.TargetPath + "|" + (decision.RejectReason ?? string.Empty)
            + "|" + FileDropPolicy.DescribeEffects(decision.Effects);
        if (!string.Equals(logKey, this.windowDropLogKey, StringComparison.Ordinal))
        {
            this.windowDropLogKey = logKey;
            UiLogger.Log("程序行为", "窗口拖拽经过落点：落点类型=" + decision.DropKind
                + " 目标路径=" + decision.TargetPath
                + " 拖放来源=" + (decision.IsInternalDrag ? "本程序发起" : "外部程序拖入")
                + " 拖拽源语义=" + FileDropPolicy.DescribeDragMode(decision.DragMode)
                + " 源条目数=" + decision.SourcePaths.Count
                + " 源条目=" + string.Join("、", decision.SourcePaths)
                + " 修饰键=" + FileDropPolicy.DescribeModifiers(e.KeyModifiers)
                + " 效果=" + FileDropPolicy.DescribeEffects(decision.Effects)
                + " 结果=" + (decision.RejectReason == null ? "允许在该落点放置" : "拒绝放置，原因：" + decision.RejectReason));
        }
    }

    /// <summary>评估当前拖拽落点：识别落点控件与目标路径，判定导航或移动 / 复制效果，不可放置时给出拒绝原因。</summary>
    private WindowDropDecision EvaluateWindowDrop(DragEventArgs e)
    {
        WindowDropDecision decision = new WindowDropDecision();
        decision.SourcePaths = FileDropPolicy.CollectSourcePaths(e.DataTransfer, out decision.IsInternalDrag,
            out decision.DragMode);
        Visual? current = e.Source as Visual;
        ListBoxItem? hitItem = null;
        Button? quickAccessButton = null;
        bool insideAddressBar = false;
        while (current != null)
        {
            if (hitItem == null && current is ListBoxItem item)
            {
                hitItem = item;
            }
            if (quickAccessButton == null && current is Button button && button.DataContext is QuickAccessItem)
            {
                quickAccessButton = button;
            }
            if (!insideAddressBar && current == this.AddressBarBorder)
            {
                insideAddressBar = true;
            }
            current = current.GetVisualParent();
        }
        if (hitItem != null && IsInsideVisual(hitItem, this.TabStrip))
        {
            decision.DropKind = "标签";
            decision.Highlight = hitItem;
            decision.IsNavigate = true;
            decision.NavigateTab = hitItem.DataContext as FileTabViewModel;
        }
        else if (hitItem != null && (IsInsideVisual(hitItem, this.PinnedNavList) || IsInsideVisual(hitItem, this.PcNavList)))
        {
            decision.DropKind = "左侧导航";
            decision.Highlight = hitItem;
            if (hitItem.DataContext is QuickAccessItem quickAccessItem)
            {
                decision.TargetPath = quickAccessItem.Path;
            }
        }
        else if (quickAccessButton != null)
        {
            decision.DropKind = "书签";
            decision.Highlight = quickAccessButton;
            if (quickAccessButton.DataContext is QuickAccessItem quickAccessItem)
            {
                decision.TargetPath = quickAccessItem.Path;
            }
        }
        else
        {
            if (!insideAddressBar)
            {
                decision.DropKind = "无可识别落点";
                decision.RejectReason = "指针不在标签条、左侧导航、书签栏或地址栏上";
                return decision;
            }
            decision.DropKind = "地址栏";
            decision.Highlight = this.AddressEditArea;
            decision.IsNavigate = true;
            decision.NavigateTab = this.ViewModel?.SelectedFileTab;
        }
        if (decision.SourcePaths.Count == 0)
        {
            decision.RejectReason = "拖放内容中没有可用的本机路径";
            return decision;
        }
        string localSourceError = FileDropPolicy.CheckLocalTargetSources(decision.SourcePaths);
        if (localSourceError.Length > 0)
        {
            decision.RejectReason = localSourceError;
            return decision;
        }
        if (decision.IsNavigate)
        {
            if (decision.NavigateTab == null)
            {
                decision.RejectReason = "当前没有可承载导航的文件标签";
                return decision;
            }
            if (decision.NavigateTab.FileSystemProvider is not DefaultFileSystemProvider)
            {
                decision.RejectReason = "目标标签是压缩包或远程连接，不接收拖放导航";
                return decision;
            }
            if (decision.DropKind == "标签")
            {
                // 只读拷贝源（产物历史）把文件拖到目录标签上时拷贝进该标签所在目录，仍不移动源文件；
                // 其余情况保持既有规则：标签落点只接收文件夹，拖文件夹时才切换该标签目录
                bool allSourcesAreFiles = true;
                foreach (string sourcePath in decision.SourcePaths)
                {
                    if (Directory.Exists(sourcePath))
                    {
                        allSourcesAreFiles = false;
                        break;
                    }
                }
                if (decision.DragMode == FileDragMode.CopyOnly && allSourcesAreFiles)
                {
                    return this.ResolveCopyOnlyTabHeaderDrop(decision);
                }
                // 标签落点只接收文件夹：逐个校验后取第一个源路径作为导航目标
                foreach (string sourcePath in decision.SourcePaths)
                {
                    if (!Directory.Exists(sourcePath))
                    {
                        decision.RejectReason = "标签落点只接收文件夹，文件不能拖到标签上：" + sourcePath;
                        return decision;
                    }
                }
                decision.TargetPath = decision.SourcePaths[0];
            }
            else
            {
                string firstSourcePath = decision.SourcePaths[0];
                if (Directory.Exists(firstSourcePath))
                {
                    decision.TargetPath = firstSourcePath;
                }
                else
                {
                    decision.TargetPath = Path.GetDirectoryName(firstSourcePath) ?? string.Empty;
                }
                if (string.IsNullOrEmpty(decision.TargetPath))
                {
                    decision.RejectReason = "取不到所拖条目所在的目录";
                    return decision;
                }
            }
            decision.Effects = DragDropEffects.Move;
            return decision;
        }
        if (string.IsNullOrEmpty(decision.TargetPath))
        {
            decision.RejectReason = "导航项没有可用的路径";
            return decision;
        }
        if (!Directory.Exists(decision.TargetPath))
        {
            decision.RejectReason = "目标目录不存在（此电脑等虚拟项、远程路径或文件书签）";
            return decision;
        }
        FileTabViewModel? providerTab = this.ViewModel?.SelectedFileTab;
        if (providerTab == null)
        {
            decision.RejectReason = "当前没有打开的文件标签，无法解析文件系统提供者";
            return decision;
        }
        if (providerTab.FileSystemProvider is not DefaultFileSystemProvider)
        {
            decision.RejectReason = "当前标签是压缩包或远程连接，不能把条目移入导航目标";
            return decision;
        }
        if (!FileDropPolicy.IsDropTargetValid(decision.SourcePaths, decision.TargetPath, true))
        {
            decision.RejectReason = "目标目录与源条目同目录，或位于源文件夹自身内部";
            return decision;
        }
        decision.ProviderTab = providerTab;
        decision.Effects = FileDropPolicy.ResolveEffects(decision.SourcePaths[0], decision.TargetPath,
            e.KeyModifiers, decision.DragMode);
        return decision;
    }

    /// <summary>
    /// 只读拷贝源（产物历史）把文件拖到目录标签上：拷贝进该标签当前所在目录，
    /// 既不切换该标签的目录，也不移动、改名或删除源产物。
    /// </summary>
    private WindowDropDecision ResolveCopyOnlyTabHeaderDrop(WindowDropDecision decision)
    {
        FileTabViewModel? targetTab = decision.NavigateTab;
        decision.IsNavigate = false;
        if (targetTab == null)
        {
            decision.RejectReason = "标签落点没有对应的文件标签，不能接收产物文件拷贝";
            return decision;
        }
        if (targetTab.FileSystemProvider is not DefaultFileSystemProvider)
        {
            decision.RejectReason = "目标标签是压缩包或远程连接，不能接收产物文件拷贝";
            return decision;
        }
        string directory = targetTab.CurrentPath;
        if (string.IsNullOrEmpty(directory))
        {
            decision.RejectReason = "目标标签当前在此电脑根视图，没有可用于拷贝的目录，请先在该标签打开具体文件夹";
            return decision;
        }
        if (!Directory.Exists(directory))
        {
            decision.RejectReason = "目标标签所在目录不存在：" + directory;
            return decision;
        }
        if (!FileDropPolicy.IsDropTargetValid(decision.SourcePaths, directory, true))
        {
            decision.RejectReason = "目标目录与源条目同目录，或位于源文件夹自身内部";
            return decision;
        }
        decision.TargetPath = directory;
        decision.ProviderTab = targetTab;
        decision.Effects = DragDropEffects.Copy;
        return decision;
    }

    /// <summary>执行窗口拖放：导航型直接在承载标签打开路径，其余按效果走共用的路径传输并刷新目标目录标签。</summary>
    private void HandleWindowDrop(DragEventArgs e, WindowDropDecision decision)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (decision.RejectReason != null || viewModel == null)
        {
            UiLogger.Log("程序行为", "窗口拖放执行：落点类型=" + decision.DropKind
                + " 目标路径=" + decision.TargetPath
                + " 拖放来源=" + (decision.IsInternalDrag ? "本程序发起" : "外部程序拖入")
                + " 源条目数=" + decision.SourcePaths.Count
                + " 源条目=" + string.Join("、", decision.SourcePaths)
                + " 修饰键=" + FileDropPolicy.DescribeModifiers(e.KeyModifiers)
                + " 效果=" + FileDropPolicy.DescribeEffects(decision.Effects)
                + " 结果=失败，本次拖放未执行，原因：" + (decision.RejectReason ?? "未找到主窗口视图模型"));
            return;
        }
        if (decision.IsNavigate)
        {
            if (decision.NavigateTab == null)
            {
                UiLogger.Log("程序行为", "窗口拖放执行：落点类型=" + decision.DropKind + " 结果=失败，当前没有可承载导航的文件标签，本次拖放未执行");
                return;
            }
            string targetPath = decision.TargetPath;
            decision.NavigateTab.OpenPath(targetPath);
            if (decision.IsInternalDrag)
            {
                FileDropPolicy.LastInternalDropAction = "导航";
            }
            UiLogger.Log("程序行为", "窗口拖放执行：落点类型=" + decision.DropKind
                + " 动作=导航（只切换目录，不移动也不复制） 导航路径=" + targetPath
                + " 承载标签=" + (decision.NavigateTab.Title.Length == 0 ? "此电脑" : decision.NavigateTab.Title)
                + " 拖放来源=" + (decision.IsInternalDrag ? "本程序发起" : "外部程序拖入")
                + " 源条目数=" + decision.SourcePaths.Count
                + " 源条目=" + string.Join("、", decision.SourcePaths)
                + " 结果=已在承载标签打开该路径，未移动或复制任何条目");
            return;
        }
        if (decision.ProviderTab == null)
        {
            UiLogger.Log("程序行为", "窗口拖放执行：落点类型=" + decision.DropKind + " 目标路径=" + decision.TargetPath + " 结果=失败，当前没有用于解析提供者的文件标签，本次拖放未执行");
            return;
        }
        bool isMove = (decision.Effects & DragDropEffects.Move) != 0;
        int successCount = viewModel.TransferPathsToDirectory(decision.ProviderTab, decision.TargetPath, decision.SourcePaths, isMove, out int failedCount);
        foreach (object tab in viewModel.Tabs)
        {
            if (tab is FileTabViewModel fileTab && FileDropPolicy.IsSameDirectory(fileTab.CurrentPath, decision.TargetPath))
            {
                fileTab.Refresh();
            }
        }
        string actionName = isMove ? "移动" : "复制";
        if (decision.IsInternalDrag)
        {
            FileDropPolicy.LastInternalDropAction = actionName;
        }
        decision.ProviderTab.ShowMessage("拖放完成（" + actionName + "）：目标=" + decision.TargetPath + " 成功 " + successCount + " 项，失败 " + failedCount + " 项");
        UiLogger.Log("程序行为", "窗口拖放执行：落点类型=" + decision.DropKind
            + " 动作=" + actionName
            + " 目标路径=" + decision.TargetPath
            + " 拖放来源=" + (decision.IsInternalDrag ? "本程序发起" : "外部程序拖入")
            + " 拖拽源语义=" + FileDropPolicy.DescribeDragMode(decision.DragMode)
            + " 源条目数=" + decision.SourcePaths.Count
            + " 源条目=" + string.Join("、", decision.SourcePaths)
            + " 修饰键=" + FileDropPolicy.DescribeModifiers(e.KeyModifiers)
            + " 效果=" + FileDropPolicy.DescribeEffects(decision.Effects)
            + " 成功条数=" + successCount + " 失败条数=" + failedCount
            + " 结果=已执行，已刷新位于目标目录的标签并提示用户");
    }

    /// <summary>判断控件是否位于指定容器内部（含容器自身）。</summary>
    private static bool IsInsideVisual(Visual source, Visual container)
    {
        Visual? current = source;
        while (current != null)
        {
            if (current == container)
            {
                return true;
            }
            current = current.GetVisualParent();
        }
        return false;
    }

    /// <summary>更新窗口级落点高亮：离开旧控件去掉 droptarget 样式，进入新控件挂上样式。</summary>
    private void UpdateWindowDropHighlight(Control? target)
    {
        if (this.windowDropHighlight != target)
        {
            if (this.windowDropHighlight != null)
            {
                this.windowDropHighlight.Classes.Remove("droptarget");
            }
            this.windowDropHighlight = target;
            target?.Classes.Add("droptarget");
        }
    }

    /// <summary>按当前路径同步侧边栏两组列表的选中高亮。</summary>
    private void UpdateNavSelection()
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        this.navSyncing = true;
        QuickAccessItem? match = viewModel.MatchNavByPath(viewModel.SelectedFileTab?.CurrentPath);
        this.PinnedNavList.SelectedItem = match != null && viewModel.QuickAccessItems.Contains(match) ? match : null;
        this.PcNavList.SelectedItem = match != null && viewModel.ThisPcItems.Contains(match) ? match : null;
        this.navSyncing = false;
    }

    // ======== 工具栏（TabX 同款按钮组） ========

    /// <summary>构建「复制」按钮的二级变体菜单（单击复制文件，悬停 / 单击均可展开）。</summary>
    private void InitializeCopyVariantFlyout()
    {
        MenuFlyout flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Opened += (_, _) => this.copyVariantFlyoutOpen = true;
        flyout.Closed += (_, _) => this.copyVariantFlyoutOpen = false;
        (string Header, string Tag)[] variants = new (string, string)[]
        {
            ("复制", "files"),
            ("复制文件所在路径", "dir"),
            ("复制文件完整路径", "full"),
            ("复制文件名称", "name"),
            ("复制文件名称（带扩展名）", "nameext"),
        };
        foreach ((string header, string tag) in variants)
        {
            MenuItem item = new MenuItem { Header = header, Tag = tag };
            item.Click += this.OnCopyVariantClick;
            flyout.Items.Add(item);
        }
        this.copyVariantFlyout = flyout;
    }

    /// <summary>鼠标悬停「复制」按钮：展开复制变体二级菜单。</summary>
    private void OnCopyToolButtonPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Button button && this.copyVariantFlyout != null && !this.copyVariantFlyoutOpen)
        {
            this.copyVariantFlyout.ShowAt(button);
            UiLogger.Log("程序行为", "悬停工具栏复制按钮：结果=已展开复制变体二级菜单");
        }
    }

    /// <summary>工具栏「复制」按钮单击：先执行默认复制文件，再展开复制变体二级菜单。</summary>
    private async void OnToolbarCopyClick(object? sender, RoutedEventArgs e)
    {
        await this.CopySelectionAsync("files", "复制");
        if (sender is Button button && this.copyVariantFlyout != null && !this.copyVariantFlyoutOpen)
        {
            this.copyVariantFlyout.ShowAt(button);
            UiLogger.Log("程序行为", "点击工具栏复制按钮：结果=已执行复制文件并展开复制变体二级菜单");
        }
    }

    /// <summary>查看菜单：切换到指定视图模式（文件标签与截图产物历史均适用）。</summary>
    private void OnViewModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string modeText
            && Enum.TryParse(modeText, out FileViewMode mode))
        {
            if (this.ViewModel?.SelectedTab is CaptureTabViewModel captureTab)
            {
                captureTab.SetViewMode(mode);
                return;
            }
            FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
            if (tab == null)
            {
                UiLogger.Log("程序行为", "点击查看菜单视图模式：当前没有文件标签，未切换");
                return;
            }
            tab.SetViewMode(mode);
            UiLogger.Log("程序行为", "点击查看菜单视图模式：视图模式=" + item.Header + " 结果=已切换当前标签视图");
        }
    }

    /// <summary>查看菜单：打开系统文件夹选项对话框。</summary>
    private void OnFolderOptionsClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("程序行为", "点击查看菜单文件夹选项：结果=已调起系统文件夹选项窗口");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control.exe", "folders")
        {
            UseShellExecute = true,
        });
    }

    /// <summary>复制菜单项：按变体复制勾选条目（文件 / 所在路径 / 完整路径 / 名称 / 带扩展名名称）。</summary>
    private async void OnCopyVariantClick(object? sender, RoutedEventArgs e)
    {
        string variant = sender is MenuItem item && item.Tag is string tag ? tag : "files";
        string header = sender is MenuItem menuItem ? (menuItem.Header?.ToString() ?? "复制") : "复制";
        await this.CopySelectionAsync(variant, header);
    }

    /// <summary>把当前文件标签勾选项或截图产物历史选中项按指定变体写入剪贴板。</summary>
    private async Task CopySelectionAsync(string variant, string header)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        // 截图与录屏的产物历史按文件夹视图处理：选中路径直接参与顶部复制命令
        if (viewModel.SelectedTab is CaptureTabViewModel captureTab)
        {
            List<string> paths = captureTab.SelectedHistoryPaths
                .Where(path => !string.IsNullOrEmpty(path)).ToList();
            if (paths.Count == 0)
            {
                captureTab.ShowStatus("请先勾选要复制的产物历史条目");
                UiLogger.Log("程序行为", "点击复制菜单项：目标=产物历史 复制方式=" + header + " 当前没有选中的条目，未复制");
                return;
            }
            if (variant == "files")
            {
                viewModel.CopyPathsToClipboard(paths);
                UiLogger.Log("程序行为", "点击复制菜单项：目标=产物历史 复制方式=" + header
                    + " 选中条目数=" + paths.Count + " 结果=已复制到内部剪贴板");
                return;
            }
            string capturePayload = string.Join(Environment.NewLine, paths.Select(path => variant switch
            {
                "dir" => Path.GetDirectoryName(path) ?? string.Empty,
                "full" => path,
                "name" => Path.GetFileNameWithoutExtension(path),
                "nameext" => Path.GetFileName(path),
                _ => path,
            }));
            await this.WriteTextToClipboardAsync(capturePayload);
            UiLogger.Log("程序行为", "点击复制菜单项：目标=产物历史 复制方式=" + header
                + " 选中条目数=" + paths.Count + " 结果=已写入系统剪贴板");
            return;
        }
        FileTabViewModel? tab = viewModel.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击复制菜单项：当前没有文件标签，未复制");
            return;
        }
        List<FileRow> rows = tab.GetCheckedRows();
        if (rows.Count == 0)
        {
            tab.ShowMessage("请先勾选要复制的条目");
            UiLogger.Log("程序行为", "点击复制菜单项：复制方式=" + header + " 当前没有勾选任何条目，未复制");
            return;
        }
        if (variant == "files")
        {
            viewModel.CopyPathsToClipboard(rows.Select(row => row.FullPath).ToList());
            UiLogger.Log("程序行为", "点击复制菜单项：复制方式=" + header + " 勾选条目数=" + rows.Count + " 结果=已复制到内部剪贴板");
            return;
        }
        IEnumerable<string> texts = rows.Select(row => variant switch
        {
            "dir" => Path.GetDirectoryName(row.FullPath) ?? string.Empty,
            "full" => row.FullPath,
            "name" => Path.GetFileNameWithoutExtension(row.FullPath),
            "nameext" => Path.GetFileName(row.FullPath),
            _ => row.FullPath,
        });
        string payload = string.Join(Environment.NewLine, texts);
        await this.WriteTextToClipboardAsync(payload);
        UiLogger.Log("程序行为", "点击复制菜单项：复制方式=" + header + " 勾选条目数=" + rows.Count + " 结果=已写入系统剪贴板");
    }

    private async Task WriteTextToClipboardAsync(string payload)
    {
        if (this.Clipboard == null)
        {
            return;
        }
        DataTransfer transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateText(payload));
        await this.Clipboard.SetDataAsync(transfer);
    }

    /// <summary>工具栏剪切：剪切文件标签勾选项或截图产物历史选中项。</summary>
    private void OnToolbarCutClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        if (viewModel.SelectedTab is CaptureTabViewModel captureTab)
        {
            List<string> paths = captureTab.SelectedHistoryPaths
                .Where(path => !string.IsNullOrEmpty(path)).ToList();
            if (paths.Count == 0)
            {
                captureTab.ShowStatus("请先勾选要剪切的产物历史条目");
                UiLogger.Log("程序行为", "点击工具栏剪切按钮：目标=产物历史 当前没有选中的条目，未剪切");
                return;
            }
            viewModel.CutPathsToClipboard(paths);
            captureTab.ShowStatus("已剪切 " + paths.Count + " 项，可粘贴到产物文件夹或其他目录");
            UiLogger.Log("程序行为", "点击工具栏剪切按钮：目标=产物历史 选中条目数=" + paths.Count
                + " 结果=已剪切到内部剪贴板，等待粘贴到目标文件夹");
            return;
        }
        FileTabViewModel? tab = viewModel.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击工具栏剪切按钮：当前没有文件标签，未剪切");
            return;
        }
        List<FileRow> rows = tab.GetCheckedRows();
        if (rows.Count == 0)
        {
            tab.ShowMessage("请先勾选要剪切的条目");
            UiLogger.Log("程序行为", "点击工具栏剪切按钮：当前没有勾选任何条目，未剪切");
            return;
        }
        viewModel.CutPathsToClipboard(rows.Select(row => row.FullPath).ToList());
        UiLogger.Log("程序行为", "点击工具栏剪切按钮：勾选条目数=" + rows.Count + " 结果=已剪切到内部剪贴板，等待粘贴到目标文件夹");
    }

    /// <summary>工具栏粘贴：粘贴剪贴板内容到当前目录（截图产物历史标签则粘贴到产物目录）。</summary>
    private async void OnToolbarPasteClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        if (viewModel.SelectedTab is CaptureTabViewModel captureTab)
        {
            string target = captureTab.OutputDirectory;
            UiLogger.Log("程序行为", "点击工具栏粘贴按钮：目标=截图产物目录=" + target
                + " 结果=已请求粘贴剪贴板内容并刷新产物历史");
            await viewModel.PasteFromClipboardAsync(target);
            captureTab.RefreshHistory();
            captureTab.ShowStatus("已把剪贴板中的文件粘贴到产物目录：" + target);
            return;
        }
        FileTabViewModel? tab = viewModel.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击工具栏粘贴按钮：当前没有文件标签，未粘贴");
            return;
        }
        UiLogger.Log("程序行为", "点击工具栏粘贴按钮：目标目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 结果=已请求粘贴剪贴板内容（剪贴板为空或目标目录不可写时由界面提示）");
        await viewModel.PasteFromClipboardAsync(null);
    }

    /// <summary>标签右键菜单"粘贴"：把剪贴板条目粘贴进该标签所在目录。</summary>
    private async void OnTabMenuPasteClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击标签菜单粘贴：当前没有可用的主窗口视图模型，未粘贴");
            return;
        }
        if (sender is not MenuItem menuItem || menuItem.DataContext is not FileTabViewModel tab)
        {
            UiLogger.Log("程序行为", "点击标签菜单粘贴：菜单项未关联标签 结果=失败，未粘贴");
            return;
        }
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        await viewModel.PasteFromClipboardAsync(tab.CurrentPath);
        UiLogger.Log("程序行为", "点击标签菜单粘贴：目标目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 结果=已请求把剪贴板条目粘贴到该目录（剪贴板为空或目录不可写时由界面提示）");
    }

    /// <summary>导航栏条目右键菜单"粘贴到该文件夹"：把剪贴板条目粘贴进该导航条目对应的目录。</summary>
    private async void OnNavMenuPasteClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击导航栏粘贴到该文件夹：当前没有可用的主窗口视图模型，未粘贴");
            return;
        }
        if (sender is not MenuItem menuItem || menuItem.DataContext is not QuickAccessItem item)
        {
            UiLogger.Log("程序行为", "点击导航栏粘贴到该文件夹：菜单项未关联导航条目 结果=失败，未粘贴");
            return;
        }
        if (string.IsNullOrEmpty(item.Path))
        {
            UiLogger.Log("程序行为", "点击导航栏粘贴到该文件夹：导航条目=" + item.Name + " 目标目录=空 结果=失败，该条目没有对应目录，未粘贴");
            return;
        }
        await viewModel.PasteFromClipboardAsync(item.Path);
        UiLogger.Log("程序行为", "点击导航栏粘贴到该文件夹：导航条目=" + item.Name + " 目标目录=" + item.Path
            + " 结果=已请求把剪贴板条目粘贴到该目录（剪贴板为空或目录不可写时由界面提示）");
    }

    /// <summary>书签栏条目右键菜单「粘贴到该文件夹」：书签必须是文件夹。</summary>
    private async void OnBookmarkMenuPasteClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击书签栏粘贴到该文件夹：主窗口视图模型=未取到 结果=失败，未粘贴");
            return;
        }
        if (sender is not MenuItem menuItem || menuItem.DataContext is not QuickAccessItem item)
        {
            UiLogger.Log("程序行为", "点击书签栏粘贴到该文件夹：菜单项未关联书签 结果=失败，未粘贴");
            return;
        }
        if (string.IsNullOrEmpty(item.Path))
        {
            UiLogger.Log("程序行为", "点击书签栏粘贴到该文件夹：书签=" + item.Name + " 目标=空 结果=失败，未粘贴");
            return;
        }
        if (!Directory.Exists(item.Path))
        {
            viewModel.SelectedFileTab?.ShowMessage("该书签不是文件夹，无法作为粘贴目标：" + item.Name);
            UiLogger.Log("程序行为", "点击书签栏粘贴到该文件夹：书签=" + item.Name + " 目标=" + item.Path
                + " 结果=不是文件夹，已提示不可用");
            return;
        }
        await viewModel.PasteFromClipboardAsync(item.Path);
        UiLogger.Log("程序行为", "点击书签栏粘贴到该文件夹：书签=" + item.Name + " 目标=" + item.Path
            + " 结果=已请求粘贴");
    }

    /// <summary>标签右键菜单：新建标签。</summary>
    private void OnTabMenuNewTab(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击标签菜单新建标签：当前没有可用的主窗口视图模型，未新建");
            return;
        }
        viewModel.AddTab(string.Empty);
        UiLogger.Log("程序行为", "点击标签菜单新建标签：新建起始位置=此电脑 结果=已新建标签，标签总数=" + viewModel.Tabs.Count);
    }

    /// <summary>标签右键菜单：复制当前标签（新标签打开同一目录）。</summary>
    private void OnTabMenuDuplicate(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is FileTabViewModel tab)
        {
            MainWindowViewModel? viewModel = this.ViewModel;
            if (viewModel == null)
            {
                UiLogger.Log("程序行为", "点击标签菜单复制当前标签：当前没有可用的主窗口视图模型，未复制");
                return;
            }
            if (tab is LocationTabViewModel webTab && webTab.IsWebMode && webTab.Browser != null && !string.IsNullOrWhiteSpace(webTab.Browser.Url))
            {
                viewModel.AddWebTab(webTab.Browser.Url);
                UiLogger.Log("程序行为", "点击标签菜单复制当前标签：源网页=" + webTab.Browser.Url
                    + " 结果=已新建同地址网页标签，标签总数=" + viewModel.Tabs.Count);
                return;
            }
            viewModel.AddTab(tab.CurrentPath);
            UiLogger.Log("程序行为", "点击标签菜单复制当前标签：源目录="
                + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
                + " 结果=已新建同目录标签，标签总数=" + viewModel.Tabs.Count);
        }
    }

    /// <summary>标签右键菜单：把该标签目录添加到书签栏。</summary>
    private void OnTabMenuAddToBookmarks(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is FileTabViewModel tab)
        {
            MainWindowViewModel? viewModel = this.ViewModel;
            if (viewModel == null)
            {
                UiLogger.Log("程序行为", "点击标签菜单添加到书签：当前没有可用的主窗口视图模型，未添加");
                return;
            }
            if (tab is LocationTabViewModel webTab && webTab.IsWebMode && webTab.Browser != null)
            {
                if (string.IsNullOrWhiteSpace(webTab.Browser.Url))
                {
                    UiLogger.Log("程序行为", "点击标签菜单添加到书签：网页标签尚无地址，未添加");
                    return;
                }
                bool added = viewModel.ToggleWebBookmark(webTab.Browser.Url, webTab.Browser.DisplayTitle);
                webTab.Browser.IsBookmarked = added;
                UiLogger.Log("程序行为", "点击标签菜单添加到书签：网页地址=" + webTab.Browser.Url
                    + " 结果=" + (added ? "已加入网页书签" : "已从网页书签移除"));
                return;
            }
            if (string.IsNullOrEmpty(tab.CurrentPath))
            {
                UiLogger.Log("程序行为", "点击标签菜单添加到书签：当前在此电脑视图，没有可收藏的路径，未添加");
                return;
            }
            string bookmarkPath = tab.CurrentPath;
            bool alreadyPinned = viewModel.Settings.PinnedPaths.Contains(tab.CurrentPath);
            viewModel.PinPath(tab.CurrentPath);
            UiLogger.Log("程序行为", "点击标签菜单添加到书签：书签路径=" + bookmarkPath
                + " 结果=" + (alreadyPinned ? "该路径已在书签栏中，未重复添加" : "已添加到书签栏"));
        }
    }

    /// <summary>标签右键菜单：关闭该标签。</summary>
    private void OnTabMenuClose(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is FileTabViewModel tab)
        {
            UiLogger.Log("程序行为", "点击标签菜单关闭标签：" + this.DescribeTab(tab) + " 结果=已请求关闭该标签");
            this.CloseCurrentTab(tab);
        }
    }

    /// <summary>标签右键菜单：关闭其他全部文件标签。</summary>
    private void OnTabMenuCloseOthers(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is FileTabViewModel tab)
        {
            MainWindowViewModel? viewModel = this.ViewModel;
            if (viewModel == null)
            {
                UiLogger.Log("程序行为", "点击标签菜单关闭其他标签：当前没有可用的主窗口视图模型，未关闭");
                return;
            }
            int closableCount = viewModel.Tabs.Count(item => item is FileTabViewModel file
                && !object.ReferenceEquals(file, tab));
            viewModel.CloseOtherTabs(tab);
            UiLogger.Log("程序行为", "点击标签菜单关闭其他标签：保留标签=" + this.DescribeTab(tab)
                + " 结果=" + (closableCount == 0 ? "没有其他文件标签，未关闭任何标签" : "已关闭其他文件标签数=" + closableCount));
        }
    }

    /// <summary>标签右键菜单：固定 / 取消固定该标签。</summary>
    private void OnTabMenuTogglePin(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.DataContext is FileTabViewModel tab)
        {
            this.ViewModel?.TogglePinTab(tab);
            UiLogger.Log("程序行为", "点击标签菜单固定标签：" + this.DescribeTab(tab)
                + " 结果=" + (tab.IsPinned ? "已固定并移动到标签条最前" : "已取消固定"));
        }
    }

    private void OnToolbarNewFolderClick(object? sender, RoutedEventArgs e)
    {
        this.OnNewFolderClick(sender, e);
    }

    private void OnToolbarBatchRenameClick(object? sender, RoutedEventArgs e)
    {
        this.OnBatchRenameClick(sender, e);
    }

    private void OnToolbarEncodeConvertClick(object? sender, RoutedEventArgs e)
    {
        this.OnEncodeConvertClick(sender, e);
    }

    private void OnToolbarDeleteClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击工具栏删除按钮：当前没有可用的文件标签，未删除");
            return;
        }
        int deleteCheckedCount = tab.GetCheckedRows().Count;
        UiLogger.Log("程序行为", "点击工具栏删除按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 勾选条目数=" + deleteCheckedCount
            + " 结果=" + (deleteCheckedCount == 0 ? "没有勾选任何条目，未删除" : "已执行删除并刷新列表"));
        tab.DeleteChecked();
    }

    private void OnToolbarHiddenClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击显示隐藏文件按钮：当前没有可用的主窗口视图模型，未切换");
            return;
        }
        viewModel.Settings.ShowHiddenFiles = !viewModel.Settings.ShowHiddenFiles;
        viewModel.SaveSettingsAndApply();
        UiLogger.Log("程序行为", "点击显示隐藏文件按钮：结果=隐藏文件切换为"
            + (viewModel.Settings.ShowHiddenFiles ? "显示" : "隐藏") + "，设置已保存并应用到全部标签");
    }

    private void OnToolbarInfoPaneClick(object? sender, RoutedEventArgs e)
    {
        if (this.ViewModel?.SelectedTab is CaptureTabViewModel captureTab)
        {
            captureTab.ShowInfoPane = !captureTab.ShowInfoPane;
            UiLogger.Log("程序行为", "点击信息面板按钮：目标=截图录屏产物历史 结果=详细信息窗格已"
                + (captureTab.ShowInfoPane ? "显示" : "隐藏"));
            return;
        }
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击信息面板按钮：当前没有文件标签，未切换");
            return;
        }
        tab.ShowInfoPane = !tab.ShowInfoPane;
        UiLogger.Log("程序行为", "点击信息面板按钮：结果=信息面板已" + (tab.ShowInfoPane ? "显示" : "隐藏"));
    }

    /// <summary>工具栏预览按钮：快速预览第一个勾选的文件（文件夹与无勾选给出中文提示）。</summary>
    private void OnToolbarPreviewClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击工具栏预览按钮：当前没有文件标签，未打开预览");
            return;
        }
        List<FileRow> checkedRows = tab.GetCheckedRows();
        if (checkedRows.Count == 0)
        {
            tab.ShowMessage("请先勾选要预览的文件");
            UiLogger.Log("程序行为", "点击工具栏预览按钮：勾选条目数=0，结果=提示先勾选");
            return;
        }
        FileRow row = checkedRows[0];
        if (row.IsDirectory || Directory.Exists(row.FullPath))
        {
            tab.ShowMessage("预览仅支持文件，文件夹请直接双击打开");
            UiLogger.Log("程序行为", "点击工具栏预览按钮：选中项为文件夹 " + row.FullPath + "，结果=不预览");
            return;
        }
        QuickLookWindow.ShowFor(this, row.FullPath);
        UiLogger.Log("程序行为", "点击工具栏预览按钮：预览文件=" + row.FullPath
            + " 勾选总数=" + checkedRows.Count + " 结果=已打开快速预览");
    }

    /// <summary>工具栏任务中心按钮：单实例打开桌面任务中心窗口。</summary>
    private void OnToolbarTaskCenterClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击工具栏任务中心按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        if (this.taskCenterWindow != null && this.taskCenterWindow.IsVisible)
        {
            this.taskCenterWindow.Activate();
            return;
        }
        this.taskCenterWindow = new TaskCenterWindow(viewModel);
        this.taskCenterWindow.Closed += delegate { this.taskCenterWindow = null; };
        this.taskCenterWindow.Show(this);
        UiLogger.Log("程序行为", "点击工具栏任务中心按钮：结果=已打开桌面任务中心");
    }

    private void OnToolbarRefreshClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击工具栏刷新按钮：当前没有文件标签，未刷新");
            return;
        }
        UiLogger.Log("程序行为", "点击工具栏刷新按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 结果=已重新加载当前目录");
        tab.Refresh();
    }

    /// <summary>接管 / 恢复默认资源管理器按钮：切换设置并应用。</summary>
    private void OnDefaultExplorerClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击默认资源管理器按钮：当前没有可用的主窗口视图模型，未切换");
            return;
        }
        viewModel.Settings.DefaultFileManager = !viewModel.Settings.DefaultFileManager;
        DefaultFileManagerManager.Apply(viewModel.Settings.DefaultFileManager);
        viewModel.SaveSettingsAndApply();
        this.UpdateDefaultExplorerButtons();
        UiLogger.Log("程序行为", "点击默认资源管理器按钮：结果="
            + (viewModel.Settings.DefaultFileManager ? "已接管为默认资源管理器" : "已恢复系统默认资源管理器"));
    }

    /// <summary>按设置切换「设为默认 / 恢复默认」按钮的显示。</summary>
    private void UpdateDefaultExplorerButtons()
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        bool isDefault = viewModel?.Settings.DefaultFileManager == true;
        this.DefaultExplorerBtn.IsVisible = !isDefault;
        this.RestoreExplorerBtn.IsVisible = isDefault;
    }

    private void OnConnectionsClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击连接按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        viewModel.OpenConnectionsTab();
        UiLogger.Log("程序行为", "点击连接按钮：结果=已打开连接管理标签 标签总数=" + viewModel.Tabs.Count);
    }

    private CommandPaletteWindow? commandPaletteWindow;
    private CleanupCenterWindow? cleanupCenterWindow;

    /// <summary>打开可恢复的安全清理中心；默认只扫描，不自动删除。</summary>
    private void OpenCleanupCenter()
    {
        if (this.cleanupCenterWindow != null && this.cleanupCenterWindow.IsVisible)
        {
            this.cleanupCenterWindow.Activate();
            return;
        }
        this.cleanupCenterWindow = new CleanupCenterWindow();
        this.cleanupCenterWindow.Closed += delegate { this.cleanupCenterWindow = null; };
        this.cleanupCenterWindow.ShowFor(this);
        UiLogger.Log("安全清理", "打开清理中心：默认只扫描，用户确认后才隔离文件");
    }

    /// <summary>打开快速运行 / 计算 / 页面动作 / 进程结束命令面板。</summary>
    private void OnCommandPaletteClick(object? sender, RoutedEventArgs e)
    {
        this.OpenCommandPalette();
    }

    /// <summary>构建当前主窗口的命令动作和真实进程回调；面板自身不执行未授权命令。</summary>
    private void OpenCommandPalette()
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }

        if (this.commandPaletteWindow != null && this.commandPaletteWindow.IsVisible)
        {
            this.commandPaletteWindow.Activate();
            return;
        }

        IProcessProvider? processProvider = viewModel.Services.GetService(typeof(IProcessProvider)) as IProcessProvider;
        IProcessControlService? processControl = viewModel.Services.GetService(typeof(IProcessControlService)) as IProcessControlService;
        List<CommandAction> actions = new List<CommandAction>
        {
            new CommandAction("open-files", "文件浏览", () => viewModel.OpenFolderTab(string.Empty), "打开此电脑与本地驱动器", "file explorer disk 此电脑", "页面"),
            new CommandAction("open-search", "全局搜索", viewModel.OpenSearchTab, "按名称搜索文件", "search everything 查找", "页面"),
            new CommandAction("open-disk", "磁盘占用", viewModel.OpenDiskViewTab, "查看目录大小与矩形图", "disk treemap wiztree", "页面"),
            new CommandAction("open-process", "进程监控", viewModel.OpenProcessMonitorTab, "查看和结束进程", "task manager process 任务管理器", "页面"),
            new CommandAction("open-startup", "启动项管理", viewModel.OpenStartupManagerTab, "管理开机启动与查看启动耗时", "startup boot 启动", "页面"),
            new CommandAction("open-network", "网络端点", viewModel.OpenNetworkTab, "查看 TCP/UDP 连接", "network tcp udp 端口", "页面"),
            new CommandAction("open-tasks", "任务看板", viewModel.OpenTaskBoardTab, "查看文件任务", "task board transfer 复制", "页面"),
            new CommandAction("open-capture", "截图与录屏", viewModel.OpenCaptureTab, "打开截图工具", "capture screenshot 截图", "动作"),
            new CommandAction("open-settings", "设置", () => _ = this.ShowSettingsWindowAsync(SettingsWindow.BasicSectionIndex), "打开应用设置", "settings 配置", "动作"),
            new CommandAction("open-cleanup", "安全清理", this.OpenCleanupCenter, "扫描并可恢复地清理临时文件", "cleanup disk temp garbage 垃圾 清理", "工具")
        };

        CommandPaletteOptions options = new CommandPaletteOptions
        {
            Actions = actions,
            RunCommand = this.RunCommandFromPalette
        };
        if (processProvider != null)
        {
            options.ProcessMatcher = CommandPaletteViewModel.CreateProcessMatcher(processProvider);
            if (processControl != null)
            {
                options.TerminateProcessAsync = CommandPaletteViewModel.CreateProcessTerminator(processProvider, processControl);
            }
        }

        this.commandPaletteWindow = new CommandPaletteWindow(options);
        this.commandPaletteWindow.Closed += delegate { this.commandPaletteWindow = null; };
        this.commandPaletteWindow.ShowFor(this);
    }

    /// <summary>由命令面板调用系统 Shell 打开文件、目录、URL，或启动程序；参数作为独立参数传递。</summary>
    private CommandRunResult RunCommandFromPalette(string target, string arguments)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return CommandRunResult.Fail("请输入要运行的程序、文件、文件夹或网址");
        }

        try
        {
            System.Diagnostics.ProcessStartInfo startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = target.Trim(),
                UseShellExecute = true,
                WorkingDirectory = this.ViewModel?.SelectedFileTab?.CurrentPath is { Length: > 0 } path
                    && Directory.Exists(path) ? path : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
            if (!string.IsNullOrWhiteSpace(arguments))
            {
                // ShellExecute 不提供 ArgumentList 的独立转义；仅对可执行文件保留用户输入的参数串，
                // 文件/文件夹/URL 不拼接参数，避免把不可信路径当成命令开关。
                bool isExecutable = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || target.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                    || target.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
                if (isExecutable)
                {
                    startInfo.Arguments = arguments;
                }
            }
            System.Diagnostics.Process.Start(startInfo);
            UiLogger.Log("命令面板", "运行命令：目标=" + target + " 是否带参数=" + (!string.IsNullOrWhiteSpace(arguments))
                + " 结果=已交给系统 Shell");
            return CommandRunResult.Ok();
        }
        catch (Exception error)
        {
            UiLogger.LogError("命令面板", "运行命令失败：目标=" + target, error);
            return CommandRunResult.Fail(error.Message);
        }
    }

    private void OnDiskViewClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击磁盘视图按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        viewModel.OpenDiskViewTab();
        UiLogger.Log("程序行为", "点击磁盘视图按钮：结果=已打开磁盘视图标签 标签总数=" + viewModel.Tabs.Count);
    }

    /// <summary>打开比对标签：优先使用当前文件标签中恰好勾选的两项，否则询问右侧路径。</summary>
    private async void OnCompareClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击文件比对按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        FileTabViewModel? fileTab = viewModel.SelectedFileTab;
        if (fileTab != null && fileTab.ContentAccess == null
            && fileTab.FileSystemProvider is not ArchiveFileSystemProvider)
        {
            List<FileRow> checkedRows = fileTab.GetCheckedRows();
            if (checkedRows.Count == 2)
            {
                viewModel.OpenCompareTab(checkedRows[0].FullPath, checkedRows[1].FullPath);
                UiLogger.Log("程序行为", "点击文件比对按钮：使用当前勾选的两项 左侧路径=" + checkedRows[0].FullPath
                    + " 右侧路径=" + checkedRows[1].FullPath + " 结果=已打开比对标签");
                return;
            }
        }

        string leftPath = fileTab == null ? string.Empty : fileTab.CurrentPath;
        if (string.IsNullOrEmpty(leftPath))
        {
            string? inputLeft = await InputDialog.Show(this, "目录 / 文件比对",
                "请输入左侧目录或文件路径：", string.Empty);
            if (string.IsNullOrWhiteSpace(inputLeft))
            {
                UiLogger.Log("程序行为", "点击文件比对按钮：左侧路径未输入 结果=本次比对取消");
                return;
            }
            leftPath = inputLeft.Trim();
        }
        string? inputRight = await InputDialog.Show(this, "目录 / 文件比对",
            "左侧路径：" + leftPath + "\n请输入右侧目录或文件路径：", string.Empty);
        if (string.IsNullOrWhiteSpace(inputRight))
        {
            UiLogger.Log("程序行为", "点击文件比对按钮：右侧路径未输入 左侧路径=" + leftPath + " 结果=本次比对取消");
            return;
        }
        viewModel.OpenCompareTab(leftPath, inputRight.Trim());
        UiLogger.Log("程序行为", "点击文件比对按钮：左侧路径=" + leftPath
            + " 右侧路径=" + inputRight.Trim() + " 结果=已打开比对标签");
    }

    private void OnCaptureClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击截图与录屏按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        viewModel.OpenCaptureTab();
        UiLogger.Log("程序行为", "点击截图与录屏按钮：结果=已打开截图录屏标签 标签总数=" + viewModel.Tabs.Count);
    }

    private async void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        await this.ShowSettingsWindowAsync(SettingsWindow.BasicSectionIndex);
    }

    /// <summary>侧边栏“右键管理”按钮：打开设置窗口并直接定位到「右键菜单」分页，与设置内入口共用同一管理界面。</summary>
    private async void OnRightMenuManagerClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("程序行为", "点击右键管理按钮：准备打开设置窗口并定位到右键菜单分页");
        await this.ShowSettingsWindowAsync(SettingsWindow.RightMenuSectionIndex);
    }

    /// <summary>显示设置窗口；关闭后统一应用开机自启、默认文件管理器、全局快捷键与其余设置。</summary>
    private async Task ShowSettingsWindowAsync(int initialSectionIndex)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "打开设置窗口失败：当前没有可用的主窗口视图模型 初始分页序号="
                + initialSectionIndex + " 结果=失败");
            return;
        }
        UiLogger.Log("程序行为", "打开设置窗口：初始分页序号=" + initialSectionIndex);
        SettingsWindow window = new SettingsWindow(viewModel.Settings, viewModel.SystemContextMenus,
            viewModel.CaptureEnvironmentText, initialSectionIndex, viewModel.OpenStartupManagerTab,
            () =>
            {
                // 设置窗口内「一键清空 / 恢复默认」需要立即生效：重新注册（或卸载）全局热键并立即落盘
                viewModel.ReloadGlobalHotkeys();
                viewModel.PersistSettings();
            },
            () =>
            {
                // 设置窗口内「立即应用」：把主窗口移动到当前所选屏幕，不必重启程序即可验证
                StartupScreenService.Apply(this, viewModel.Settings);
            });
        await window.ShowDialog(this);
        UiLogger.Log("程序行为", "设置窗口已关闭，开始应用设置");
        App current = (App)App.Current!;
        // 开机自启：写入后校验系统真实结果，未生效时把设置回退为关
        bool autoStartApplied = AutoStartManager.Apply(viewModel.Settings.AutoStart);
        if (viewModel.Settings.AutoStart && !autoStartApplied)
        {
            viewModel.Settings.AutoStart = false;
        }
        current.SyncTrayAutoStartState();
        DefaultFileManagerManager.Apply(viewModel.Settings.DefaultFileManager);
        // 先按最新按键重新注册全局快捷键，再保存并刷新界面，使截图录屏标签页显示最新的注册状态
        viewModel.ReloadGlobalHotkeys();
        viewModel.SaveSettingsAndApply();
    }

    /// <summary>按设置切换窗口装饰：显示白条时保留 Avalonia 绘制的窗口边框，隐藏时不绘制任何装饰。</summary>
    private void ApplyTopWhiteStrip(bool show)
    {
        if (show)
        {
            this.WindowDecorations = Avalonia.Controls.WindowDecorations.BorderOnly;
        }
        else
        {
            this.WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        }
        UiLogger.Log("程序行为", "应用顶部白色条设置：是否显示=" + show + " 当前窗口装饰=" + this.WindowDecorations);
    }

    /// <summary>侧边栏“启动项管理”按钮：打开启动项管理标签页。</summary>
    private void OnStartupManagerClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("启动项", "点击启动项管理按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        viewModel.OpenStartupManagerTab();
        UiLogger.Log("启动项", "点击启动项管理按钮：结果=已打开启动项管理标签 标签总数=" + viewModel.Tabs.Count);
    }

    /// <summary>工具栏“进程监控”按钮：打开进程监控标签页。</summary>
    private void OnProcessMonitorClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击进程监控按钮：当前没有可用的主窗口视图模型，未打开");
            return;
        }
        viewModel.OpenProcessMonitorTab();
        UiLogger.Log("程序行为", "点击进程监控按钮：结果=已打开进程监控标签 标签总数=" + viewModel.Tabs.Count);
    }

    /// <summary>打开性能监控页。</summary>
    private void OnPerformanceClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击性能监控按钮：主窗口视图模型为空，未打开");
            return;
        }
        viewModel.OpenPerformanceTab();
    }

    /// <summary>打开网络端点页。</summary>
    private void OnNetworkConnectionsClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击网络端点按钮：主窗口视图模型为空，未打开");
            return;
        }
        viewModel.OpenNetworkTab();
    }

    /// <summary>打开服务管理页。</summary>
    private void OnServicesClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击服务管理按钮：主窗口视图模型为空，未打开");
            return;
        }
        viewModel.OpenServicesTab();
    }

    /// <summary>打开资源历史页。</summary>
    private void OnHistoryClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击资源历史按钮：主窗口视图模型为空，未打开");
            return;
        }
        viewModel.OpenHistoryTab();
    }

    /// <summary>打开监控组件页。</summary>
    private void OnWidgetsClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击监控组件按钮：主窗口视图模型为空，未打开");
            return;
        }
        viewModel.OpenWidgetsTab();
    }

    private void OnInfoPaneClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("程序行为", "切换信息面板：当前没有文件标签，未切换");
            return;
        }
        tab.ShowInfoPane = !tab.ShowInfoPane;
        UiLogger.Log("程序行为", "切换信息面板：结果=信息面板已" + (tab.ShowInfoPane ? "显示" : "隐藏"));
    }

    private void OnSelectAllClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击全选按钮：当前没有文件标签，未执行");
            return;
        }
        tab.SelectAll();
        UiLogger.Log("程序行为", "点击全选按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 结果=已勾选当前目录全部条目");
    }

    private async void OnBatchRenameClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击批量重命名按钮：当前没有文件标签，未执行");
            return;
        }
        List<FileRow> checkedRows = tab.GetCheckedRows();
        if (checkedRows.Count == 0)
        {
            tab.ShowMessage("请先勾选要改名的条目");
            UiLogger.Log("程序行为", "点击批量重命名按钮：当前目录="
                + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
                + " 当前没有勾选任何条目，未执行");
            return;
        }
        UiLogger.Log("程序行为", "点击批量重命名按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 勾选条目数=" + checkedRows.Count + " 结果=已打开批量重命名对话框");
        BatchRenameDialog dialog = new BatchRenameDialog(checkedRows);
        await dialog.ShowDialog(this);
        if (dialog.RenamePlan.Count > 0)
        {
            tab.ApplyBatchRenames(dialog.RenamePlan);
            UiLogger.Log("程序行为", "批量重命名对话框确认：改名条目数=" + dialog.RenamePlan.Count + " 结果=已执行批量改名并刷新列表");
        }
        else
        {
            UiLogger.Log("程序行为", "批量重命名对话框关闭：未生成改名计划，未执行改名");
        }
    }

    /// <summary>编码转换：把勾选的条目作为选中项打开编码转换对话框并执行计划。</summary>
    private async void OnEncodeConvertClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击编码转换按钮：当前没有文件标签，未执行");
            return;
        }
        List<FileRow> checkedRows = tab.GetCheckedRows();
        if (checkedRows.Count == 0)
        {
            tab.ShowMessage("请先勾选要转换编码的条目");
            UiLogger.Log("程序行为", "点击编码转换按钮：当前目录="
                + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
                + " 当前没有勾选任何条目，未执行");
            return;
        }
        UiLogger.Log("程序行为", "点击编码转换按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 勾选条目数=" + checkedRows.Count + " 结果=已打开编码转换对话框");
        List<string> targetPaths = new List<string>();
        foreach (FileRow row in checkedRows)
        {
            targetPaths.Add(row.FullPath);
        }
        EncodeConvertDialog dialog = new EncodeConvertDialog(tab.FileSystemProvider, targetPaths);
        await dialog.ShowDialog(this);
        if (dialog.EncodeConvertPlan.Count > 0)
        {
            tab.ApplyBatchRenames(dialog.EncodeConvertPlan);
            UiLogger.Log("程序行为", "编码转换对话框确认：转换条目数=" + dialog.EncodeConvertPlan.Count + " 结果=已执行文件名编码转换并刷新列表");
        }
        else
        {
            UiLogger.Log("程序行为", "编码转换对话框关闭：未生成转换计划，未执行转换");
        }
    }

    private void OnNewFolderClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击新建文件夹按钮：当前没有文件标签，未新建");
            return;
        }
        UiLogger.Log("程序行为", "点击新建文件夹按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 结果=已弹出文件夹名称输入框");
        _ = this.CreateFolderAsync(tab);
    }

    private async Task CreateFolderAsync(FileTabViewModel tab)
    {
        string? folderName = await InputDialog.Show(this, "新建文件夹", "请输入文件夹名称：", "新建文件夹");
        if (string.IsNullOrWhiteSpace(folderName))
        {
            UiLogger.Log("程序行为", "新建文件夹：未输入名称或取消输入 当前目录="
                + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
                + " 结果=未创建");
            return;
        }
        UiLogger.Log("程序行为", "新建文件夹：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 文件夹名称=" + folderName + " 结果=已提交创建（创建失败时状态栏提示）");
        tab.CreateFolder(folderName);
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab is LocationTabViewModel webTabGuard && webTabGuard.IsWebMode)
        {
            tab.ShowMessage("网页标签不支持该文件操作");
            return;
        }
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击删除按钮：当前没有可用的文件标签，未删除");
            return;
        }
        int deleteCheckedCount = tab.GetCheckedRows().Count;
        UiLogger.Log("程序行为", "点击删除按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 勾选条目数=" + deleteCheckedCount
            + " 结果=" + (deleteCheckedCount == 0 ? "没有勾选任何条目，未删除" : "已执行删除并刷新列表"));
        tab.DeleteChecked();
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击刷新按钮：当前没有文件标签，未刷新");
            return;
        }
        UiLogger.Log("程序行为", "点击刷新按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 结果=已重新加载当前目录");
        tab.Refresh();
    }

    private void OnCloseAllTabsClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "点击关闭全部标签：当前没有可用的主窗口视图模型，未关闭");
            return;
        }
        int beforeCount = viewModel.Tabs.Count;
        viewModel.CloseAllTabs();
        if (viewModel.Tabs.Count == 0)
        {
            UiLogger.Log("程序行为", "点击关闭全部标签：关闭前标签数=" + beforeCount + " 结果=全部标签已关闭，随之关闭窗口");
            this.Close();
        }
        else
        {
            UiLogger.Log("程序行为", "点击关闭全部标签：关闭前标签数=" + beforeCount + " 结果=文件标签已全部关闭，保留非文件标签数=" + viewModel.Tabs.Count);
        }
    }

    // ======== 内置浏览器：面板保活、地址栏模式、显示菜单与书签导入 ========

    /// <summary>按当前选中标签同步网页宿主层：当前网页面板显示，后台面板隐藏保活，已关闭标签的面板释放。</summary>
    private void SyncBrowserPanels()
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        LocationTabViewModel? current = viewModel.SelectedTab as LocationTabViewModel;
        BrowserTabViewModel? currentBrowser = current != null && current.IsWebMode ? current.Browser : null;
        HashSet<BrowserTabViewModel> activeBrowsers = new HashSet<BrowserTabViewModel>();
        foreach (object tab in viewModel.Tabs)
        {
            if (tab is LocationTabViewModel locationTab && locationTab.Browser != null)
            {
                activeBrowsers.Add(locationTab.Browser);
            }
        }
        List<BrowserTabViewModel> stale = new List<BrowserTabViewModel>();
        foreach (BrowserTabViewModel key in this.browserPanels.Keys)
        {
            if (!activeBrowsers.Contains(key))
            {
                stale.Add(key);
            }
        }
        foreach (BrowserTabViewModel key in stale)
        {
            BrowserPanel stalePanel = this.browserPanels[key];
            this.browserPanels.Remove(key);
            this.BrowserLayer.Children.Remove(stalePanel);
            stalePanel.Dispose();
        }
        if (currentBrowser != null)
        {
            if (!this.browserPanels.TryGetValue(currentBrowser, out BrowserPanel? panel))
            {
                panel = new BrowserPanel { DataContext = currentBrowser };
                this.browserPanels[currentBrowser] = panel;
                this.BrowserLayer.Children.Add(panel);
            }
            this.BrowserLayer.IsVisible = true;
        }
        else
        {
            this.BrowserLayer.IsVisible = false;
        }
        foreach (KeyValuePair<BrowserTabViewModel, BrowserPanel> pair in this.browserPanels)
        {
            pair.Value.SetActive(object.ReferenceEquals(pair.Key, currentBrowser));
        }
        this.UpdateAddressBarMode();
    }

    /// <summary>按当前标签是否网页模式切换地址栏控件（隐藏上一级与目录搜索，显示 URL）。</summary>
    private void UpdateAddressBarMode()
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        LocationTabViewModel? tab = viewModel?.SelectedTab as LocationTabViewModel;
        bool web = tab != null && tab.IsWebMode;
        // 非文件标签（播放列表 / 截图与录屏等）只显示地址，隐藏无效的「上一级」与目录搜索
        bool hideFolderControls = web || viewModel?.SelectedFileTab == null;
        if (this.UpButton != null)
        {
            this.UpButton.IsVisible = !hideFolderControls;
        }
        if (this.SearchBox != null)
        {
            this.SearchBox.IsVisible = !hideFolderControls;
        }
        if (this.AddressRow != null && this.AddressRow.ColumnDefinitions.Count >= 3)
        {
            this.AddressRow.ColumnDefinitions[2].Width = hideFolderControls ? new GridLength(0) : new GridLength(240);
        }
        this.UpdateBookmarkIndicator();
    }

    /// <summary>刷新地址栏收藏星标状态（当前网页是否已在网页书签库）。</summary>
    private void UpdateBookmarkIndicator()
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        LocationTabViewModel? tab = viewModel?.SelectedTab as LocationTabViewModel;
        if (viewModel != null && tab != null && tab.Browser != null)
        {
            tab.Browser.IsBookmarked = viewModel.IsWebBookmarked(tab.Browser.Url);
        }
    }

    /// <summary>标签菜单 / 加号右键菜单：新建网页标签。</summary>
    private void OnTabMenuNewWebTab(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        viewModel.AddWebTab();
        UiLogger.Log("程序行为", "新建网页标签：结果=已新建空白网页标签 标签总数=" + viewModel.Tabs.Count);
    }

    /// <summary>显示模式菜单打开前按当前状态同步勾选与可用性。</summary>
    private void OnDisplayModeMenuOpening(object? sender, EventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        LocationTabViewModel? tab = viewModel?.SelectedTab as LocationTabViewModel;
        BrowserTabViewModel? browser = tab != null && tab.IsWebMode ? tab.Browser : null;
        bool web = browser != null;
        if (this.WebModeMenuItem != null)
        {
            this.WebModeMenuItem.IsEnabled = web;
            this.WebModeMenuItem.IsChecked = web && !browser!.IsReaderMode;
        }
        if (this.ReaderModeMenuItem != null)
        {
            this.ReaderModeMenuItem.IsEnabled = web && browser!.ReaderAvailable;
            this.ReaderModeMenuItem.IsChecked = web && browser!.IsReaderMode;
        }
        // 工具栏切换按钮与菜单共用同一份状态：菜单打开时也顺带刷新
        this.RefreshReaderToggleButton();
        if (this.RestoreColorsMenuItem != null)
        {
            this.RestoreColorsMenuItem.IsEnabled = web;
            this.RestoreColorsMenuItem.IsChecked = web && browser!.RestoreOriginalColors;
        }
        if (viewModel != null)
        {
            if (this.BlockImagesMenuItem != null)
            {
                this.BlockImagesMenuItem.IsChecked = viewModel.Settings.Browser.BlockImages;
            }
            if (this.BlockAdsMenuItem != null)
            {
                this.BlockAdsMenuItem.IsChecked = viewModel.Settings.Browser.BlockAds;
            }
            if (this.ShowBookmarkBarMenuItem != null)
            {
                this.ShowBookmarkBarMenuItem.IsChecked = viewModel.Settings.ShowBookmarkBar;
            }
        }
    }

    private void OnWebModeMenuItemClick(object? sender, RoutedEventArgs e)
    {
        this.GetCurrentBrowser()?.SetReaderMode(false);
    }

    private void OnReaderModeMenuItemClick(object? sender, RoutedEventArgs e)
    {
        BrowserTabViewModel? browser = this.GetCurrentBrowser();
        if (browser == null)
        {
            return;
        }
        browser.SetReaderMode(!browser.IsReaderMode);
    }

    /// <summary>地址栏右侧「网页/阅读模式」切换按钮点击：与 DisplayModeButton 菜单的阅读模式入口共用状态。</summary>
    private void OnReaderToggleClick(object? sender, RoutedEventArgs e)
    {
        BrowserTabViewModel? browser = this.GetCurrentBrowser();
        if (browser == null)
        {
            return;
        }
        browser.SetReaderMode(!browser.IsReaderMode);
    }

    /// <summary>按当前浏览器会话状态刷新切换按钮的 IsEnabled 与 ToolTip。</summary>
    private void RefreshReaderToggleButton()
    {
        if (this.ReaderToggleButton == null)
        {
            return;
        }
        BrowserTabViewModel? browser = this.GetCurrentBrowser();
        if (browser == null)
        {
            this.ReaderToggleButton.IsEnabled = false;
            ToolTip.SetTip(this.ReaderToggleButton, string.Empty);
            return;
        }
        if (browser.IsReaderMode)
        {
            // 处于阅读模式：点击可切回网页，始终可用
            this.ReaderToggleButton.IsEnabled = true;
            ToolTip.SetTip(this.ReaderToggleButton, "切回网页模式");
        }
        else
        {
            // 处于网页模式：点击进入阅读；需页面可读才可用
            this.ReaderToggleButton.IsEnabled = browser.ReaderAvailable;
            ToolTip.SetTip(this.ReaderToggleButton, browser.ReaderAvailable ? "进入阅读模式" : "此页面暂不适合阅读模式");
        }
    }

    /// <summary>挂接/解绑当前浏览器会话的属性监听，让按钮实时响应阅读状态变化。</summary>
    private void AttachReaderToggleListener()
    {
        if (this.readerToggleBrowser != null)
        {
            this.readerToggleBrowser.PropertyChanged -= this.OnReaderToggleBrowserPropertyChanged;
            this.readerToggleBrowser = null;
        }
        BrowserTabViewModel? browser = this.GetCurrentBrowser();
        if (browser != null)
        {
            this.readerToggleBrowser = browser;
            this.readerToggleBrowser.PropertyChanged += this.OnReaderToggleBrowserPropertyChanged;
        }
        this.RefreshReaderToggleButton();
    }

    private void OnReaderToggleBrowserPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BrowserTabViewModel.IsReaderMode)
            || e.PropertyName == nameof(BrowserTabViewModel.ReaderAvailable))
        {
            this.RefreshReaderToggleButton();
        }
    }

    private void OnRestoreColorsMenuItemClick(object? sender, RoutedEventArgs e)
    {
        BrowserTabViewModel? browser = this.GetCurrentBrowser();
        if (browser != null)
        {
            browser.SetRestoreOriginalColors(!browser.RestoreOriginalColors);
        }
    }

    private void OnBlockImagesMenuItemClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel != null)
        {
            viewModel.SetBlockImages(!viewModel.Settings.Browser.BlockImages);
        }
    }

    private void OnBlockAdsMenuItemClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel != null)
        {
            viewModel.SetBlockAds(!viewModel.Settings.Browser.BlockAds);
        }
    }

    private void OnShowBookmarkBarMenuItemClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel != null)
        {
            viewModel.ApplyShowBookmarkBar(!viewModel.Settings.ShowBookmarkBar);
        }
    }

    private async void OnImportBookmarksMenuItemClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        try
        {
            BrowserBookmarkImportDialog dialog = new BrowserBookmarkImportDialog(viewModel.BrowserBookmarkImporter, viewModel.BrowserBookmarkStore);
            await dialog.ShowDialog(this);
        }
        catch (Exception error)
        {
            UiLogger.Log("书签", "打开书签导入对话框失败：" + error.Message);
        }
    }

    /// <summary>顶部书签栏：点击网页书签打开；点击文件夹弹出层级菜单。</summary>
    private void OnWebBookmarkItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not BrowserBookmarkItemViewModel item)
        {
            return;
        }
        if (item.IsFolder)
        {
            MenuFlyout flyout = new MenuFlyout();
            this.PopulateBookmarkMenu(flyout.Items, item.Children);
            if (flyout.Items.Count == 0)
            {
                flyout.Items.Add(new MenuItem { Header = "（空文件夹）", IsEnabled = false });
            }
            flyout.ShowAt(button);
            return;
        }
        this.OpenWebUrlInCurrentTab(item.Url);
    }

    /// <summary>顶部书签栏：点击网页书签 / 导入文件夹右上角的叉号，从收藏或导入列表移除并持久化。</summary>
    private void OnWebBookmarkUnpinClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not BrowserBookmarkItemViewModel item)
        {
            return;
        }
        this.ViewModel?.RemoveWebBookmarkItem(item);
    }

    private void PopulateBookmarkMenu(Avalonia.Controls.ItemCollection items, IEnumerable<BrowserBookmarkItemViewModel> entries)
    {
        foreach (BrowserBookmarkItemViewModel entry in entries)
        {
            if (entry.IsFolder)
            {
                MenuItem folderItem = new MenuItem { Header = entry.Name };
                this.PopulateBookmarkMenu(folderItem.Items, entry.Children);
                if (folderItem.Items.Count == 0)
                {
                    folderItem.Items.Add(new MenuItem { Header = "（空文件夹）", IsEnabled = false });
                }
                items.Add(folderItem);
            }
            else
            {
                string targetUrl = entry.Url;
                MenuItem bookmarkItem = new MenuItem { Header = entry.Name };
                bookmarkItem.Click += (_, _) => this.OpenWebUrlInCurrentTab(targetUrl);
                items.Add(bookmarkItem);
            }
        }
    }

    private void OpenWebUrlInCurrentTab(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        if (viewModel.SelectedTab is LocationTabViewModel locationTab)
        {
            locationTab.EnterWebMode(url);
        }
        else
        {
            viewModel.AddWebTab(url);
        }
        UiLogger.Log("导航行为", "打开网页书签：地址=" + url + " 结果=已在当前窗口打开");
    }

    private BrowserTabViewModel? GetCurrentBrowser()
    {
        LocationTabViewModel? tab = this.ViewModel?.SelectedTab as LocationTabViewModel;
        return tab != null && tab.IsWebMode ? tab.Browser : null;
    }

    private void OnBackClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("导航行为", "点击后退按钮：当前没有文件标签，未后退");
            return;
        }
        bool canGoBack = tab.CanGoBack;
        string sourceDirectory = string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath;
        tab.GoBack();
        UiLogger.Log("导航行为", "点击后退按钮：出发目录=" + sourceDirectory
            + " 结果=" + (canGoBack ? "已后退到上一个访问的路径" : "没有后退历史，停留在当前目录"));
    }

    private void OnForwardClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("导航行为", "点击前进按钮：当前没有文件标签，未前进");
            return;
        }
        bool canGoForward = tab.CanGoForward;
        string sourceDirectory = string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath;
        tab.GoForward();
        UiLogger.Log("导航行为", "点击前进按钮：出发目录=" + sourceDirectory
            + " 结果=" + (canGoForward ? "已前进到下一个访问的路径" : "没有前进历史，停留在当前目录"));
    }

    private void OnUpClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("导航行为", "点击上一级按钮：当前没有文件标签，未返回上一级");
            return;
        }
        string sourceDirectory = string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath;
        tab.NavigateUp();
        UiLogger.Log("导航行为", "点击上一级按钮：出发目录=" + sourceDirectory
            + " 结果=已请求返回上一级目录（已在根视图或压缩包根时停留在原处）");
    }

    private void OnAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
            string? pathText = this.AddressBox.Text;
            if (tab != null && !string.IsNullOrWhiteSpace(pathText))
            {
                string input = pathText.Trim();
                MainWindowViewModel? viewModel = this.ViewModel;
                string searchTemplate = viewModel != null
                    ? viewModel.Settings.Browser.SearchEngineUrl
                    : BrowserAddressClassifier.DefaultSearchEngineUrl;
                BrowserAddressResult classified = BrowserAddressClassifier.Classify(input, searchTemplate);
                LocationTabViewModel? locationTab = tab as LocationTabViewModel;
                if (classified.Kind == BrowserAddressKind.Command)
                {
                    // 命令输入（cmd、powershell、notepad、xxx.exe 等）：交给系统外壳启动，不切换标签当前模式
                    if (tab.TryOpenAddressInput(input, out string commandMessage))
                    {
                        UiLogger.Log("导航行为", "地址栏回车：目标=" + input + " 类型=Command 结果=" + commandMessage);
                    }
                    else
                    {
                        UiLogger.Log("导航行为", "地址栏回车：目标=" + input + " 类型=Command 结果=未能启动命令，保持当前内容不变");
                    }
                }
                else if (locationTab != null && classified.Kind != BrowserAddressKind.FilePath)
                {
                    locationTab.NavigateInput(input, searchTemplate);
                    UiLogger.Log("导航行为", "地址栏回车：目标=" + input + " 类型=" + classified.Kind
                        + " 结果=" + (classified.Kind == BrowserAddressKind.Url ? "已在内置浏览器打开" : "已按搜索词打开"));
                }
                else
                {
                    // file:// 地址使用分类还原出的本地路径；其余输入保留原文，带引号的程序路径与参数由命令拆分逻辑处理
                    string targetInput = classified.Kind == BrowserAddressKind.FilePath
                        && !string.IsNullOrEmpty(classified.Target)
                        && input.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                        ? classified.Target
                        : input;
                    if (tab.TryOpenAddressInput(targetInput, out string launchMessage))
                    {
                        UiLogger.Log("导航行为", "地址栏回车：目标=" + targetInput + " 类型=" + classified.Kind + " 结果=" + launchMessage);
                    }
                    else
                    {
                        UiLogger.Log("导航行为", "地址栏回车：目标路径=" + targetInput + " 结果=已在当前标签打开");
                        tab.OpenPath(classified.Target.Length > 0 ? classified.Target : input);
                    }
                }
            }
            else
            {
                UiLogger.Log("导航行为", "地址栏回车：输入路径为空或当前没有文件标签，未跳转");
            }
            // 回车后退出编辑模式，恢复面包屑显示
            this.ExitAddressEditMode();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            // Esc 取消编辑，不跳转
            UiLogger.Log("导航行为", "地址栏按下退出键：已放弃本次路径输入，未跳转 结果=恢复面包屑显示");
            this.ExitAddressEditMode();
            e.Handled = true;
        }
    }

    /// <summary>退出地址编辑模式，恢复面包屑显示。</summary>
    private void ExitAddressEditMode()
    {
        this.AddressBox.IsVisible = false;
        this.BreadcrumbPanel.IsVisible = true;
        this.RefreshBreadcrumbAndStatus();
    }

    /// <summary>地址栏刷新按钮：刷新当前目录。</summary>
    private void OnAddressRefreshClick(object? sender, RoutedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("程序行为", "点击地址栏刷新按钮：当前没有文件标签，未刷新");
            return;
        }
        UiLogger.Log("程序行为", "点击地址栏刷新按钮：当前目录="
            + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
            + " 结果=已重新加载当前目录");
        tab.Refresh();
    }

    /// <summary>地址栏收藏按钮：把当前文件夹固定到书签。</summary>
    private void OnPinClick(object? sender, RoutedEventArgs e)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        FileTabViewModel? tab = viewModel?.SelectedFileTab;
        if (viewModel == null || tab == null)
        {
            UiLogger.Log("导航行为", "点击地址栏收藏按钮：当前没有文件标签，未收藏");
            return;
        }
        LocationTabViewModel? locationTab = tab as LocationTabViewModel;
        if (locationTab != null && locationTab.IsWebMode && locationTab.Browser != null)
        {
            string webUrl = locationTab.Browser.Url;
            if (string.IsNullOrWhiteSpace(webUrl))
            {
                UiLogger.Log("导航行为", "点击地址栏收藏按钮：网页标签尚无地址，未收藏");
                return;
            }
            bool nowBookmarked = viewModel.ToggleWebBookmark(webUrl, locationTab.Browser.DisplayTitle);
            locationTab.Browser.IsBookmarked = nowBookmarked;
            UiLogger.Log("导航行为", "点击地址栏收藏按钮：网页地址=" + webUrl
                + " 结果=" + (nowBookmarked ? "已加入网页书签" : "已从网页书签移除"));
            return;
        }
        if (string.IsNullOrEmpty(tab.CurrentPath))
        {
            UiLogger.Log("导航行为", "点击地址栏收藏按钮：当前在此电脑视图，没有可收藏的路径，未收藏");
            return;
        }
        string pinPath = tab.CurrentPath;
        bool alreadyPinned = viewModel.Settings.PinnedPaths.Contains(pinPath);
        viewModel.PinCurrentTab();
        UiLogger.Log("导航行为", "点击地址栏收藏按钮：路径=" + pinPath
            + " 结果=" + (alreadyPinned ? "该路径已在书签栏中，未重复添加" : "已加入书签栏"));
    }

    /// <summary>最近按钮：打开下拉列表（列表内容绑定 RecentPaths）。</summary>
    private void OnRecentClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("导航行为", "点击最近访问按钮：结果=已展开最近访问下拉列表");
    }

    /// <summary>最近列表选中项：跳转对应路径。</summary>
    private void OnRecentSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox list && list.SelectedItem is string path)
        {
            FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
            if (tab == null)
            {
                UiLogger.Log("导航行为", "选择最近访问项：目标路径=" + path + " 当前没有文件标签，未跳转");
            }
            else
            {
                tab.OpenPath(path);
                UiLogger.Log("导航行为", "选择最近访问项：目标路径=" + path + " 结果=已在当前标签打开");
            }
            if (this.RecentButton.Flyout is Flyout flyout)
            {
                flyout.Hide();
            }
            list.SelectedItem = null;
        }
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab != null)
        {
            string searchText = this.SearchBox.Text ?? string.Empty;
            tab.SearchText = searchText;
            UiLogger.Log("程序行为", "搜索框内容变化：搜索关键字=" + (searchText.Length == 0 ? "空" : searchText)
                + " 结果=" + (searchText.Length == 0 ? "已清除筛选，显示当前目录全部条目" : "已按关键字筛选当前目录列表"));
        }
    }

    /// <summary>关闭当前选中的标签页；最后一个标签关闭时同时关闭窗口。</summary>
    private void CloseCurrentTab()
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            UiLogger.Log("程序行为", "关闭当前标签：当前没有可用的主窗口视图模型，未执行");
            return;
        }
        if (viewModel.SelectedTab == null)
        {
            UiLogger.Log("程序行为", "关闭当前标签：当前没有选中标签，未执行");
            return;
        }
        this.CloseCurrentTab(viewModel.SelectedTab);
    }

    private void CloseCurrentTab(object tab)
    {
        MainWindowViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        viewModel.CloseTab(tab);
        if (viewModel.Tabs.Count == 0)
        {
            this.Close();
        }
    }

    /// <summary>对当前文件标签中唯一勾选的条目执行重命名流程。</summary>
    private async Task RenameCheckedAsync()
    {
        FileTabViewModel? tab = this.ViewModel?.SelectedFileTab;
        if (tab == null)
        {
            UiLogger.Log("程序行为", "快捷键功能键F2重命名：当前没有文件标签，未执行");
            return;
        }
        FileRow? row = tab.GetSingleCheckedRow();
        if (row == null)
        {
            UiLogger.Log("程序行为", "快捷键功能键F2重命名：当前目录="
                + (string.IsNullOrEmpty(tab.CurrentPath) ? "此电脑" : tab.CurrentPath)
                + " 没有唯一勾选的条目，未执行");
            return;
        }
        string originalName = row.DisplayName;
        string? newName = await InputDialog.Show(this, "重命名", "请输入新的名称：", originalName);
        if (!string.IsNullOrWhiteSpace(newName) && newName != originalName)
        {
            tab.RenameChecked(newName);
            UiLogger.Log("程序行为", "快捷键功能键F2重命名：原名称=" + originalName + " 新名称=" + newName + " 结果=已执行改名（失败时状态栏提示）");
        }
        else
        {
            UiLogger.Log("程序行为", "快捷键功能键F2重命名：原名称=" + originalName + " 未输入新名称或名称未变化，未改名");
        }
    }
}