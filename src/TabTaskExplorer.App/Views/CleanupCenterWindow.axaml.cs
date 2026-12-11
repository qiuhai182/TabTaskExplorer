using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Views;

/// <summary>
/// 可独立打开的安全清理中心。主线通过 new CleanupCenterWindow().ShowFor(owner) 接入；
/// 默认只显示“尚未扫描”，只有用户点击扫描才访问默认白名单目录，任何时候都不会自动删除。
/// </summary>
public partial class CleanupCenterWindow : Window
{
    private readonly CleanupCenterViewModel viewModel;

    /// <summary>供主线和 Avalonia 创建默认规则、默认隔离区的窗口。</summary>
    public CleanupCenterWindow()
        : this(new CleanupCenterViewModel())
    {
    }

    /// <summary>注入视图模型，测试或其他宿主可使用临时规则和临时隔离目录。</summary>
    public CleanupCenterWindow(CleanupCenterViewModel viewModel)
    {
        this.InitializeComponent();
        this.viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        this.DataContext = this.viewModel;
        WindowHostStyler.MakeAuxiliary(this);
        this.Closed += this.OnWindowClosed;
    }

    /// <summary>当前视图模型，供主线读取扫描/批次状态或注入测试服务。</summary>
    public CleanupCenterViewModel ViewModel => this.viewModel;

    /// <summary>以非模态辅助工具窗口显示并挂到 owner；重复调用会激活已有窗口。</summary>
    public void ShowFor(Window? owner = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => this.ShowFor(owner));
            return;
        }

        if (this.IsVisible)
        {
            this.Activate();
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

        UiLogger.LogInfo(LogCategories.File, "打开安全清理中心",
            "方式=非模态 Show(owner)；归属=" + (owner == null ? "无" : owner.GetType().Name)
            + "；默认动作=仅等待用户扫描，不自动删除");
    }

    private async void OnScanClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await this.viewModel.ScanAsync();
        }
        catch (Exception error)
        {
            UiLogger.LogError(LogCategories.File, "安全清理界面", "点击扫描后发生未处理异常", error);
        }
    }

    private async void OnCleanSelectedClick(object? sender, RoutedEventArgs e)
    {
        int count = this.viewModel.Groups.SelectMany(group => group.Items)
            .Count(item => item.Selected && item.IsEligible);
        if (count == 0)
        {
            this.viewModel.StatusTextForUi = "没有勾选可清理项；请先勾选低风险项或点击“全选安全项”。";
            return;
        }

        try
        {
            await this.viewModel.CleanSelectedAsync();
        }
        catch (Exception error)
        {
            UiLogger.LogError(LogCategories.File, "安全清理界面", "清理选中项发生未处理异常", error);
        }
    }

    private async void OnRestoreSelectedClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await this.viewModel.RestoreSelectedAsync();
        }
        catch (Exception error)
        {
            UiLogger.LogError(LogCategories.File, "安全清理界面", "恢复选中记录发生未处理异常", error);
        }
    }

    private async void OnPurgeSelectedClick(object? sender, RoutedEventArgs e)
    {
        var selected = this.viewModel.Records
            .Where(record => record.IsSelected && record.Status == CleanupRecordStatus.Quarantined)
            .ToList();
        if (selected.Count == 0)
        {
            this.viewModel.StatusTextForUi = "没有勾选可清空的隔离中记录；未删除任何文件。";
            return;
        }

        long bytes = selected.Sum(record => record.SizeBytes);
        bool confirmed = await MessageDialog.ConfirmAsync(this, "确认永久清空选中的隔离文件",
            "即将永久删除 " + selected.Count + " 条隔离记录对应的文件（"
            + CleanupItem.FormatBytes(bytes) + "）。\n\n"
            + "清空后无法再从本程序恢复；未到 " + this.viewModel.QuarantineService.RetentionDays
            + " 天保留期的记录会被逐项跳过，不会删除。\n\n"
            + "此操作只处理你勾选的记录，不会清理系统目录。",
            "确认永久清空选中项", "取消，保留文件");

        try
        {
            // 即使用户取消也显式调用 confirmed=false，由内核返回 ConfirmationRequired 且不删除任何文件。
            await this.viewModel.PurgeSelectedAsync(confirmed);
        }
        catch (Exception error)
        {
            UiLogger.LogError(LogCategories.File, "安全清理界面", "清空选中记录发生未处理异常", error);
        }
    }

    private async void OnPurgeExpiredClick(object? sender, RoutedEventArgs e)
    {
        int due = this.viewModel.QuarantineService.GetRecords().Count(record =>
            record.Status == CleanupRecordStatus.Quarantined
            && this.viewModel.QuarantineService.IsPurgeDue(record));
        if (due == 0)
        {
            this.viewModel.StatusTextForUi = "当前没有已到保留期的隔离记录；未删除任何文件。";
            return;
        }

        bool confirmed = await MessageDialog.ConfirmAsync(this, "确认清空全部到期记录",
            "将永久删除 " + due + " 条已超过 " + this.viewModel.QuarantineService.RetentionDays
            + " 天保留期的隔离文件。\n\n该操作只处理到期的隔离中记录，不触碰原扫描目录或系统目录。",
            "确认清空到期记录", "取消");
        if (!confirmed)
        {
            this.viewModel.StatusTextForUi = "已取消清空到期记录；未删除任何文件。";
            return;
        }

        try
        {
            await this.viewModel.PurgeExpiredAsync(true);
        }
        catch (Exception error)
        {
            UiLogger.LogError(LogCategories.File, "安全清理界面", "清空到期记录发生未处理异常", error);
        }
    }

    private void OnSelectSafeClick(object? sender, RoutedEventArgs e)
    {
        this.viewModel.SelectSafeItems();
    }

    private void OnSelectNoneClick(object? sender, RoutedEventArgs e)
    {
        this.viewModel.SelectNone();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        this.viewModel.CancelCurrent();
    }

    private void OnRefreshRecordsClick(object? sender, RoutedEventArgs e)
    {
        this.viewModel.RefreshRecords(retryIndexLoad: true);
    }

    private void OnCleanupSelectionChanged(object? sender, RoutedEventArgs e)
    {
        this.viewModel.RefreshSelectionSummary();
    }

    private void OnRecordSelectionChanged(object? sender, RoutedEventArgs e)
    {
        this.viewModel.RefreshRecordSelectionSummary();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        this.viewModel.Dispose();
    }
}
