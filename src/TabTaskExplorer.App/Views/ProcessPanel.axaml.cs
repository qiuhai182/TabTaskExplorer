using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Views;

/// <summary>进程监控标签面板：资源摘要 + 进程树列表 + 走势图 + 详情与调节 + 刷新 / 结束进程。</summary>
public partial class ProcessPanel : UserControl
{
    public ProcessPanel()
    {
        this.InitializeComponent();
        this.DataContextChanged += this.OnDataContextChanged;
        this.Loaded += this.OnPanelLoaded;
        this.FillColumnChoices();
    }

    /// <summary>列标识与中文名称的对应关系，供桌面列设置下拉使用。</summary>
    private static readonly KeyValuePair<string, string>[] ColumnNames = new KeyValuePair<string, string>[]
    {
        new KeyValuePair<string, string>("Cpu", "处理器"),
        new KeyValuePair<string, string>("Name", "进程名称"),
        new KeyValuePair<string, string>("User", "用户名"),
        new KeyValuePair<string, string>("Pid", "编号"),
        new KeyValuePair<string, string>("Threads", "线程"),
        new KeyValuePair<string, string>("Handles", "句柄"),
        new KeyValuePair<string, string>("Priority", "优先级"),
        new KeyValuePair<string, string>("Memory", "内存"),
        new KeyValuePair<string, string>("Io", "I/O 读写"),
        new KeyValuePair<string, string>("Started", "启动时间"),
        new KeyValuePair<string, string>("CommandLine", "启动命令行"),
        new KeyValuePair<string, string>("Window", "窗口标题")
    };

    /// <summary>当前视图模型；切换标签时退订旧对象，避免重复布局。</summary>
    private ProcessPanelViewModel? subscribedViewModel;
    private ProcessWindowPicker? windowPicker;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (this.subscribedViewModel != null)
        {
            this.subscribedViewModel.PropertyChanged -= this.OnViewModelPropertyChanged;
        }
        this.subscribedViewModel = this.ViewModel;
        if (this.subscribedViewModel != null)
        {
            this.subscribedViewModel.PropertyChanged += this.OnViewModelPropertyChanged;
        }
        this.SyncColumnSelection();
    }

    private void OnPanelLoaded(object? sender, RoutedEventArgs e)
    {
        ProcessColumnLayout.Apply(this.ProcessHeaderGrid);
        this.SyncColumnSelection();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProcessPanelViewModel.ColumnLayoutVersion) && this.ViewModel != null)
        {
            ProcessColumnLayout.Apply(this.ProcessHeaderGrid);
            this.SyncColumnSelection();
        }
    }

    private void FillColumnChoices()
    {
        this.ColumnBox.Items.Clear();
        foreach (KeyValuePair<string, string> pair in ColumnNames)
        {
            ComboBoxItem item = new ComboBoxItem();
            item.Content = pair.Value;
            item.Tag = pair.Key;
            this.ColumnBox.Items.Add(item);
        }
        this.ColumnBox.SelectedIndex = 1;
    }

    private string SelectedColumn
    {
        get
        {
            if (this.ColumnBox.SelectedItem is ComboBoxItem item && item.Tag is string column)
            {
                return column;
            }
            return "Name";
        }
    }

    private void SyncColumnSelection()
    {
        foreach (object item in this.ColumnBox.Items)
        {
            if (item is ComboBoxItem comboItem && comboItem.Tag is string column)
            {
                bool visible = this.ViewModel?.IsColumnVisible(column) ?? true;
                comboItem.Content = ColumnDisplayName(column) + (visible ? string.Empty : "（已隐藏）");
            }
        }
    }

    private static string ColumnDisplayName(string column)
    {
        foreach (KeyValuePair<string, string> pair in ColumnNames)
        {
            if (pair.Key == column)
            {
                return pair.Value;
            }
        }
        return column;
    }

    private void OnColumnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // 选择项变化只更新后续按钮使用的列标识；具体操作由按钮显式触发并记录日志。
    }

    private void OnColumnUpClick(object? sender, RoutedEventArgs e)
    {
        string column = this.SelectedColumn;
        UiLogger.Log("进程监控", "界面操作：上移进程列 列=" + column);
        this.ViewModel?.MoveColumn(column, -1);
    }

    private void OnColumnDownClick(object? sender, RoutedEventArgs e)
    {
        string column = this.SelectedColumn;
        UiLogger.Log("进程监控", "界面操作：下移进程列 列=" + column);
        this.ViewModel?.MoveColumn(column, 1);
    }

    private void OnColumnToggleClick(object? sender, RoutedEventArgs e)
    {
        string column = this.SelectedColumn;
        UiLogger.Log("进程监控", "界面操作：切换进程列可见性 列=" + column);
        this.ViewModel?.ToggleColumn(column);
    }

    private void OnColumnResetClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("进程监控", "界面操作：恢复默认进程列");
        this.ViewModel?.ResetColumns();
    }

    /// <summary>进程监控标签视图模型。</summary>
    private ProcessPanelViewModel? ViewModel
    {
        get { return this.DataContext as ProcessPanelViewModel; }
    }

    /// <summary>刷新按钮：立即重新采样一次系统资源与进程列表。</summary>
    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        UiLogger.Log("进程监控", "界面操作：点击刷新按钮");
        viewModel.StartRefresh();
    }

    /// <summary>结束进程按钮：结束当前选中的进程。</summary>
    private void OnKillClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("进程监控", "界面操作：点击结束所选进程按钮");
        this.ViewModel?.TerminateChecked();
    }

    /// <summary>切换为进程树视图。</summary>
    private void OnTreeViewClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null) { return; }
        viewModel.ViewMode = ProcessViewMode.Tree;
    }

    /// <summary>切换为按可执行路径合并的应用视图。</summary>
    private void OnApplicationsViewClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null) { return; }
        viewModel.ViewMode = ProcessViewMode.Applications;
    }

    /// <summary>切换为平铺列表视图。</summary>
    private void OnListViewClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null) { return; }
        viewModel.ViewMode = ProcessViewMode.List;
    }

    /// <summary>复制按钮：把当前选中或勾选进程的常用字段写入系统剪贴板。</summary>
    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null) { return; }
        UiLogger.Log("进程监控", "界面操作：点击复制进程按钮");
        await viewModel.CopySelectedAsync("Details", "Name");
    }

    /// <summary>进程行右键：先选中右键目标，再打开完整复制菜单。</summary>
    private void OnProcessContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        ListBoxItem? container = (e.Source as Control)?.FindAncestorOfType<ListBoxItem>();
        if (container?.DataContext is ProcessRow row)
        {
            int index = viewModel.Rows.IndexOf(row);
            if (index >= 0 && !row.IsGroup)
            {
                viewModel.SelectRowAt(index, false, false);
            }
        }
        ContextMenu menu = new ContextMenu();
        menu.Items.Add(CreateCopyMenuItem("复制详情", "Details"));
        menu.Items.Add(CreateCopyMenuItem("复制名称", "Name"));
        menu.Items.Add(CreateCopyMenuItem("复制映像名", "ImageName"));
        menu.Items.Add(CreateCopyMenuItem("复制进程编号", "ProcessId"));
        menu.Items.Add(CreateCopyMenuItem("复制可执行文件路径", "ExecutablePath"));
        menu.Items.Add(CreateCopyMenuItem("复制启动命令行", "CommandLine"));
        menu.Items.Add(CreateCopyMenuItem("复制当前列（进程名称）", "CurrentColumn"));
        menu.Open(this.ProcessList);
        e.Handled = true;
        UiLogger.Log("进程监控", "打开进程复制右键菜单：目标进程编号=" + (viewModel.SelectedRow?.ProcessId ?? 0));
    }

    private MenuItem CreateCopyMenuItem(string header, string field)
    {
        MenuItem item = new MenuItem { Header = header, Tag = field };
        item.Click += async delegate
        {
            if (this.ViewModel != null)
            {
                await this.ViewModel.CopySelectedAsync(field, "Name");
            }
        };
        return item;
    }

    /// <summary>虚拟化行加载后应用当前列顺序，避免新创建的容器保留 XAML 默认列位置。</summary>
    private void OnProcessRowGridLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is Grid grid)
        {
            ProcessColumnLayout.Apply(grid);
        }
    }

    /// <summary>单击进程行：交给视图模型处理 Ctrl/Shift 多选；分组标题只更新展开状态。</summary>
    private void OnProcessPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (e.Source is Control source && source.FindAncestorOfType<CheckBox>() != null)
        {
            return;
        }
        ListBoxItem? container = (e.Source as Control)?.FindAncestorOfType<ListBoxItem>();
        if (container == null || container.DataContext is not ProcessRow row)
        {
            return;
        }
        int rowIndex = viewModel.Rows.IndexOf(row);
        if (rowIndex < 0)
        {
            return;
        }
        if (row.IsGroup)
        {
            viewModel.ToggleRowExpansion(rowIndex);
            e.Handled = true;
            return;
        }
        KeyModifiers modifiers = e.KeyModifiers;
        bool additive = (modifiers & KeyModifiers.Control) != 0 || (modifiers & KeyModifiers.Meta) != 0;
        bool range = (modifiers & KeyModifiers.Shift) != 0;
        viewModel.SelectRowAt(rowIndex, additive, range);
        e.Handled = true;
    }

    /// <summary>双击树节点或应用组时展开或折叠。</summary>
    private void OnProcessDoubleTapped(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        ListBoxItem? container = (e.Source as Control)?.FindAncestorOfType<ListBoxItem>();
        if (container?.DataContext is not ProcessRow row || !row.CanExpand)
        {
            return;
        }
        int rowIndex = viewModel.Rows.IndexOf(row);
        if (rowIndex >= 0)
        {
            viewModel.ToggleRowExpansion(rowIndex);
            e.Handled = true;
        }
    }

    /// <summary>键盘 Ctrl+A、方向键与空格：与网页端共用同一选择规则。</summary>
    private void OnProcessKeyDown(object? sender, KeyEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        bool control = (e.KeyModifiers & KeyModifiers.Control) != 0;
        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        if (control && e.Key == Key.A)
        {
            viewModel.CheckAllVisible(true);
            e.Handled = true;
            return;
        }
        int currentProcessId = viewModel.SelectedRow?.ProcessId ?? 0;
        if (e.Key == Key.Down)
        {
            viewModel.MoveSelection(currentProcessId, 1, shift);
            e.Handled = true;
        }
        else if (e.Key == Key.Up)
        {
            viewModel.MoveSelection(currentProcessId, -1, shift);
            e.Handled = true;
        }
        else if (e.Key == Key.Space && viewModel.SelectedRow != null)
        {
            viewModel.SetProcessChecked(viewModel.SelectedRow.ProcessId, !viewModel.SelectedRow.IsChecked);
            e.Handled = true;
        }
    }

    /// <summary>切换隐藏系统进程；复选框状态在点击后读取。</summary>
    private void OnHideSystemClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null || sender is not CheckBox checkBox) { return; }
        viewModel.HideSystemProcesses = checkBox.IsChecked == true;
    }

    /// <summary>搜索框文本变化：即时过滤名称、PID、路径、命令行与用户。</summary>
    private void OnProcessSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null || sender is not TextBox textBox) { return; }
        viewModel.SearchText = textBox.Text ?? string.Empty;
    }

    /// <summary>全选/取消全选当前可见进程。</summary>
    private void OnCheckAllProcessesClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null || sender is not CheckBox checkBox) { return; }
        viewModel.CheckAllVisible(checkBox.IsChecked == true);
    }

    /// <summary>单行勾选：阻止事件冒泡到 ListBox，避免改变主详情选中行，并同步到视图模型。</summary>
    private void OnProcessCheckClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox checkBox || checkBox.DataContext is not ProcessRow row) { return; }
        e.Handled = true;
        this.ViewModel?.SetProcessChecked(row.ProcessId, checkBox.IsChecked == true);
    }

    /// <summary>优先级"应用"按钮：把下拉框当前档位应用到选中进程。</summary>
    private void OnApplyPriorityClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        int priorityIndex = this.PriorityBox.SelectedIndex;
        UiLogger.Log("进程监控", "界面操作：点击优先级应用按钮 目标进程=" + ProcessPanelViewModel.DescribeSelected(viewModel)
            + " 档位下标=" + priorityIndex);
        viewModel.ApplyPrioritySelected(priorityIndex);
    }

    /// <summary>CPU 亲和性"应用"按钮：把输入框中的核心编号列表应用到选中进程。</summary>
    private void OnApplyAffinityClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        string processorIndexesText = this.AffinityBox.Text ?? string.Empty;
        UiLogger.Log("进程监控", "界面操作：点击处理器亲和性应用按钮 目标进程=" + ProcessPanelViewModel.DescribeSelected(viewModel)
            + " 核心编号输入=" + processorIndexesText);
        viewModel.ApplyAffinitySelected(processorIndexesText);
    }

    private void OnPickWindowClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        if (this.windowPicker == null)
        {
            IProcessWindowService? service = (TopLevel.GetTopLevel(this) as Window)?.DataContext is MainWindowViewModel mainViewModel
                ? mainViewModel.Services.GetService(typeof(IProcessWindowService)) as IProcessWindowService
                : null;
            if (service == null)
            {
                viewModel.OnWindowPicked(0, "窗口服务不可用");
                return;
            }
            this.windowPicker = new ProcessWindowPicker(service);
        }
        this.windowPicker.Start(delegate(int processId, string title)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(delegate
            {
                if (processId > 0)
                {
                    viewModel.OnWindowPicked(processId, title);
                }
                else
                {
                    UiLogger.Log("进程监控", "窗口拾取未定位进程：说明=" + title);
                }
            });
        });
    }

    private void OnBringWindowFrontClick(object? sender, RoutedEventArgs e)
    {
        this.ViewModel?.ControlSelectedWindow("bringfront");
    }

    private void OnRestoreWindowClick(object? sender, RoutedEventArgs e)
    {
        this.ViewModel?.ControlSelectedWindow("restore");
    }

    private void OnMinimizeWindowClick(object? sender, RoutedEventArgs e)
    {
        this.ViewModel?.ControlSelectedWindow("minimize");
    }

    private void OnMaximizeWindowClick(object? sender, RoutedEventArgs e)
    {
        this.ViewModel?.ControlSelectedWindow("maximize");
    }

    private async void OnCloseWindowClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        Window? owner = TopLevel.GetTopLevel(this) as Window;
        bool confirmed = await MessageDialog.ConfirmAsync(owner, "关闭进程窗口",
            "将向目标窗口发送关闭请求。未保存的工作可能丢失，是否继续？", "关闭窗口", "取消");
        UiLogger.Log("进程监控", "界面操作：关闭窗口确认结果=" + confirmed);
        if (confirmed)
        {
            viewModel.ControlSelectedWindow("close");
        }
    }

    private void OnOpenFileLocationClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("进程监控", "界面操作：点击打开文件位置");
        this.ViewModel?.OpenFileLocation(0);
    }

    private void OnLoadModulesClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("进程监控", "界面操作：点击读取进程模块");
        this.ViewModel?.LoadSelectedModules();
    }

    private async void OnCreateDumpClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        Window? owner = TopLevel.GetTopLevel(this) as Window;
        bool confirmed = await MessageDialog.ConfirmAsync(owner, "创建内存转储",
            "将把目标进程的完整内存、句柄和模块信息写入 output\\ProcessDumps。转储可能包含敏感数据，且大进程耗时较长。是否继续？",
            "创建转储", "取消");
        UiLogger.Log("进程监控", "界面操作：创建内存转储确认结果=" + confirmed);
        if (confirmed)
        {
            viewModel.CreateDump(0);
        }
    }

    private async void OnAttachDebuggerClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        Window? owner = TopLevel.GetTopLevel(this) as Window;
        bool confirmed = await MessageDialog.ConfirmAsync(owner, "附加调试器",
            "将启动系统注册的实时调试器。调试期间进程可能暂停，结束调试时进程可能退出，未保存的数据会丢失。是否继续？",
            "附加调试器", "取消");
        UiLogger.Log("进程监控", "界面操作：附加调试器确认结果=" + confirmed);
        if (confirmed)
        {
            viewModel.AttachDebugger(0);
        }
    }

    /// <summary>忽略当前选中程序的泄漏提示。</summary>
    private void OnIgnoreLeakClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("进程监控", "界面操作：点击忽略此程序泄漏提示");
        this.ViewModel?.IgnoreSelectedLeak();
    }

    /// <summary>恢复全部已忽略的泄漏规则。</summary>
    private void OnRestoreLeakIgnoreClick(object? sender, RoutedEventArgs e)
    {
        UiLogger.Log("进程监控", "界面操作：点击恢复全部泄漏忽略规则");
        this.ViewModel?.RestoreLeakIgnores();
    }

    /// <summary>点击表头：按该列排序（重复点击同一列切换升序降序），随后刷新表头箭头。</summary>
    private void OnSortClick(object? sender, RoutedEventArgs e)
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null || sender is not Button button || button.Tag is not string sortField)
        {
            return;
        }
        UiLogger.Log("进程监控", "界面操作：点击表头排序按钮 表头=" + sortField);
        viewModel.SetSortField(sortField);
        this.UpdateSortArrows();
    }

    /// <summary>按当前排序状态刷新五个表头的升序 / 降序箭头（未排序的列不显示箭头）。</summary>
    private void UpdateSortArrows()
    {
        ProcessPanelViewModel? viewModel = this.ViewModel;
        if (viewModel == null)
        {
            return;
        }
        string field = viewModel.SortField;
        string arrow = viewModel.SortAscending ? "▲" : "▼";
        this.ArrowCpu.Text = field == "Cpu" ? arrow : string.Empty;
        this.ArrowName.Text = field == "Name" ? arrow : string.Empty;
        this.ArrowMemory.Text = field == "Memory" ? arrow : string.Empty;
        this.ArrowProcessId.Text = field == "ProcessId" ? arrow : string.Empty;
        this.ArrowWindowTitle.Text = field == "WindowTitle" ? arrow : string.Empty;
    }
}
