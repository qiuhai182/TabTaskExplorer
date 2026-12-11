using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Models;

namespace TabTaskExplorer.App.Views;

/// <summary>
/// 可独立集成的快速运行与命令面板。主线只需构造回调/动作并调用 ShowFor(owner)，
/// 无需修改 Program、App 或 CompositionRoot。普通启动由外部回调完成；
/// 进程结束必须经过本窗口确认，并建议主线再次核对 PID + 启动时间。
/// </summary>
public partial class CommandPaletteWindow : Window
{
    private readonly CommandPaletteViewModel viewModel;
    private bool closeRequested;

    /// <summary>仅供 Avalonia 设计器使用；运行时请使用带选项的构造函数。</summary>
    public CommandPaletteWindow() : this(new CommandPaletteOptions())
    {
    }

    /// <summary>使用完整集成选项创建窗口。</summary>
    public CommandPaletteWindow(CommandPaletteOptions options)
        : this(new CommandPaletteViewModel(options))
    {
    }

    /// <summary>使用已创建的 ViewModel 创建窗口，便于测试或复用历史存储。</summary>
    public CommandPaletteWindow(CommandPaletteViewModel viewModel)
    {
        this.InitializeComponent();
        this.viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        this.DataContext = this.viewModel;
        this.viewModel.CloseRequested += this.OnViewModelCloseRequested;

        if (this.viewModel.ConfirmProcessAsync == null)
        {
            this.viewModel.ConfirmProcessAsync = this.ConfirmTerminateAsync;
        }

        if (this.viewModel.ConfirmClearHistoryAsync == null)
        {
            this.viewModel.ConfirmClearHistoryAsync = this.ConfirmClearHistoryAsync;
        }

        if (this.viewModel.CopyTextAsync == null)
        {
            this.viewModel.CopyTextAsync = this.CopyTextAsync;
        }

        WindowHostStyler.MakeAuxiliary(this);
        // 不挂接逐键输入日志：命令行可能含令牌；本窗口只主动记录查询长度、类型、路径与结果。
        this.Opened += this.OnWindowOpened;
    }

    /// <summary>当前视图模型，供主线读取状态或注入额外确认逻辑。</summary>
    public CommandPaletteViewModel ViewModel => this.viewModel;

    /// <summary>以非模态工具窗口显示并设置 Owner；同一实例重复调用时激活已有窗口。</summary>
    public void ShowFor(Window? owner)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => this.ShowFor(owner));
            return;
        }

        if (this.IsVisible)
        {
            this.Activate();
            this.FocusInput();
            return;
        }

        if (owner != null)
        {
            this.Show(owner);
        }
        else
        {
            this.Show();
        }

        UiLogger.LogInfo("命令面板", "打开窗口", "归属窗口="
            + (owner == null ? "无" : owner.GetType().Name) + " 方式=非模态 Show(owner)");
    }

    /// <summary>以模态对话框显示；等价于直接调用 ShowDialog(owner)，保留便捷的异步签名。</summary>
    public Task ShowDialogForAsync(Window owner)
    {
        if (owner == null)
        {
            throw new ArgumentNullException(nameof(owner));
        }

        return this.ShowDialog(owner);
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        this.FocusInput();
        try
        {
            await this.viewModel.RefreshAsync();
        }
        catch (Exception error)
        {
            UiLogger.LogError("命令面板", "打开后刷新历史失败", error);
        }
    }

    private void FocusInput()
    {
        this.QueryBox.Focus();
        this.QueryBox.CaretIndex = Math.Max(0, this.QueryBox.Text?.Length ?? 0);
        if (this.CandidateList.ItemCount > 0 && this.viewModel.SelectedItem == null)
        {
            this.viewModel.SelectedItem = this.CandidateList.Items[0] as CommandPaletteItem;
        }
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down)
        {
            this.viewModel.MoveSelection(1);
            this.CandidateList.Focus();
            this.CandidateList.SelectedItem = this.viewModel.SelectedItem;
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up)
        {
            this.viewModel.MoveSelection(-1);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = this.ExecuteSelectedAsync("输入框 Enter");
        }
    }

    private void OnCandidateListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = this.ExecuteSelectedAsync("候选列表 Enter");
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            this.Close();
            return;
        }

        if (e.Key == Key.Up && this.CandidateList.SelectedIndex == 0)
        {
            this.QueryBox.Focus();
            this.QueryBox.CaretIndex = this.QueryBox.Text?.Length ?? 0;
            e.Handled = true;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !e.Handled)
        {
            e.Handled = true;
            this.Close();
            UiLogger.LogInfo("命令面板", "Esc 关闭窗口", "结果=已关闭，未执行命令");
        }
    }

    private void OnExecuteClick(object? sender, RoutedEventArgs e)
    {
        _ = this.ExecuteSelectedAsync("运行按钮");
    }

    private void OnCandidateDoubleTapped(object? sender, RoutedEventArgs e)
    {
        _ = this.ExecuteSelectedAsync("双击候选");
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is CommandPaletteItem item)
        {
            e.Handled = true;
            await this.viewModel.CopyExpressionAsync(item.ExpressionResult);
        }
    }

    private async void OnDeleteHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is CommandPaletteItem item)
        {
            e.Handled = true;
            bool confirmed = await MessageDialog.ConfirmAsync(this, "删除单条历史",
                "确定删除这条运行历史吗？\n" + item.Title, "删除", "取消");
            if (confirmed)
            {
                await this.viewModel.DeleteHistoryAsync(item.History);
            }
        }
    }

    private async void OnClearHistoryClick(object? sender, RoutedEventArgs e)
    {
        await this.viewModel.ClearHistoryAsync();
    }

    private async Task ExecuteSelectedAsync(string source)
    {
        UiLogger.LogDebug("命令面板", "提交当前候选", "来源=" + source
            + " 候选类型=" + (this.viewModel.SelectedItem?.KindText ?? "直接运行输入文本"));
        await this.viewModel.ExecuteSelectedAsync();
    }

    private async Task<bool> ConfirmTerminateAsync(ProcessInfo process)
    {
        string startTime = process.StartTime.HasValue
            ? process.StartTime.Value.ToString("yyyy-MM-dd HH:mm:ss")
            : "未知（主线必须再次核对，无法核对时应拒绝结束）";
        string path = string.IsNullOrWhiteSpace(process.ExecutablePath)
            ? "路径不可读"
            : process.ExecutablePath;
        string message = "确定结束以下进程吗？此操作不会默认结束进程树。\n\n"
            + "名称：" + process.Name + "\n"
            + "PID：" + process.ProcessId + "\n"
            + "启动时间：" + startTime + "\n"
            + "路径：" + path + "\n\n"
            + "主线程将在执行前再次核对 PID 与启动时间；若实例已变化或无法核对，应取消操作。";
        return await MessageDialog.ConfirmAsync(this, "确认结束进程", message,
            "结束进程", "取消");
    }

    private async Task<bool> ConfirmClearHistoryAsync()
    {
        return await MessageDialog.ConfirmAsync(this, "清空运行历史",
            "确定清空本程序的全部命令运行历史吗？此操作不影响其他程序，也不可撤销。",
            "清空", "取消");
    }

    private async Task<bool> CopyTextAsync(string text)
    {
        try
        {
            if (this.Clipboard == null)
            {
                return false;
            }

            await this.Clipboard.SetTextAsync(text);
            await this.Clipboard.FlushAsync();
            return true;
        }
        catch (Exception error)
        {
            UiLogger.LogWarn("命令面板", "写入系统剪贴板失败", error.Message);
            return false;
        }
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e)
    {
        if (this.closeRequested)
        {
            return;
        }

        this.closeRequested = true;
        this.Close();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        this.viewModel.CloseRequested -= this.OnViewModelCloseRequested;
        this.viewModel.Dispose();
        UiLogger.LogInfo("命令面板", "窗口已关闭", "结果=刷新任务已取消，窗口资源已释放");
    }
}
