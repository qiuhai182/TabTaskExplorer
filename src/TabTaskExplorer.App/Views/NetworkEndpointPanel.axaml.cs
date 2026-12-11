using Avalonia.Controls;
using Avalonia.Interactivity;
using TabTaskExplorer.App.ViewModels;

namespace TabTaskExplorer.App.Views;

/// <summary>网络端点面板：筛选、分组、转到进程与断开连接。</summary>
public partial class NetworkEndpointPanel : UserControl
{
    /// <summary>初始化面板。</summary>
    public NetworkEndpointPanel()
    {
        this.InitializeComponent();
    }

    /// <summary>当前视图模型。</summary>
    private NetworkEndpointPanelViewModel? ViewModel { get { return this.DataContext as NetworkEndpointPanelViewModel; } }

    /// <summary>立即刷新。</summary>
    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        this.ViewModel?.StartRefresh();
    }

    /// <summary>端口搜索文本变化。</summary>
    private void OnPortTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (this.ViewModel != null && sender is TextBox box)
        {
            this.ViewModel.PortQuery = box.Text ?? string.Empty;
        }
    }

    /// <summary>状态筛选变化。</summary>
    private void OnStateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (this.ViewModel != null && sender is ComboBox box && box.SelectedIndex >= 0)
        {
            this.ViewModel.StateFilter = (Kernel.Services.NetworkEndpointStateFilter)box.SelectedIndex;
        }
    }

    /// <summary>协议筛选变化。</summary>
    private void OnProtocolChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (this.ViewModel != null && sender is ComboBox box && box.SelectedIndex >= 0)
        {
            this.ViewModel.ProtocolFilter = (Kernel.Services.NetworkEndpointProtocolFilter)box.SelectedIndex;
        }
    }

    /// <summary>隐藏无归属开关。</summary>
    private void OnHideUnownedClick(object? sender, RoutedEventArgs e)
    {
        if (this.ViewModel != null && sender is CheckBox box)
        {
            this.ViewModel.HideUnowned = box.IsChecked == true;
        }
    }

    /// <summary>按应用分组开关。</summary>
    private void OnGroupClick(object? sender, RoutedEventArgs e)
    {
        if (this.ViewModel != null && sender is CheckBox box)
        {
            this.ViewModel.GroupByApplication = box.IsChecked == true;
        }
    }

    /// <summary>双击端点转到所属进程；分组标题不处理。</summary>
    private void OnRowDoubleTapped(object? sender, RoutedEventArgs e)
    {
        NetworkEndpointRow? row = this.ViewModel?.SelectedRow;
        if (row != null && !row.IsGroup)
        {
            this.ViewModel?.LocateProcess(row.Token);
        }
    }

    /// <summary>断开前再次确认，成功与否以系统调用和下一轮刷新为准。</summary>
    private async void OnDisconnectClick(object? sender, RoutedEventArgs e)
    {
        NetworkEndpointPanelViewModel? viewModel = this.ViewModel;
        NetworkEndpointRow? row = viewModel?.SelectedRow;
        if (viewModel == null || row == null || row.IsGroup || row.Endpoint == null)
        {
            return;
        }
        if (!row.Endpoint.IsIPv4Tcp || !row.Endpoint.HasRemoteEndpoint)
        {
            viewModel.SummaryText = "只能断开已建立远程连接的 IPv4 TCP 端点；UDP、监听和 IPv6 不支持";
            return;
        }
        Window? owner = TopLevel.GetTopLevel(this) as Window;
        bool confirmed = owner == null || await MessageDialog.ConfirmAsync(owner, "断开网络连接",
            "确认断开进程 " + row.Name + "（PID " + row.ProcessId + "）的连接 " + row.Local + " → " + row.Remote + "？",
            "断开", "取消");
        if (!confirmed)
        {
            return;
        }
        viewModel.Disconnect(row.Token);
    }
}
