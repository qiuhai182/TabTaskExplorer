using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>
/// TCP/UDP 网络端点页：每两秒读取系统端点，支持端口、状态、协议筛选和隐藏无归属；
/// 按应用分组与端点平铺共用同一份筛选结果。断开操作必须由界面二次确认。
/// </summary>
public sealed class NetworkEndpointPanelViewModel : INotifyPropertyChanged, ITabView
{
    /// <summary>网络端点提供者。</summary>
    private readonly INetworkEndpointProvider endpointProvider;

    /// <summary>进程提供者，用于双击转到进程前的实例核对。</summary>
    private readonly IProcessProvider processProvider;

    /// <summary>界面线程定时器。</summary>
    private readonly DispatcherTimer refreshTimer;

    /// <summary>原始端点快照。</summary>
    private IReadOnlyList<NetworkEndpoint> allEndpoints = Array.Empty<NetworkEndpoint>();

    private string portQuery = string.Empty;
    private NetworkEndpointStateFilter stateFilter;
    private NetworkEndpointProtocolFilter protocolFilter;
    private bool hideUnowned;
    private bool groupByApplication;
    private bool isForeground;
    private bool refreshing;
    private string summaryText = "正在读取网络端点……";
    private NetworkEndpointRow? selectedRow;

    /// <summary>构造端点页。</summary>
    /// <param name="endpointProvider">平台端点提供者。</param>
    /// <param name="processProvider">进程提供者。</param>
    public NetworkEndpointPanelViewModel(INetworkEndpointProvider endpointProvider, IProcessProvider processProvider)
    {
        this.endpointProvider = endpointProvider;
        this.processProvider = processProvider;
        this.refreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.UIThread);
        this.refreshTimer.Interval = TimeSpan.FromSeconds(2);
        this.refreshTimer.Tick += delegate { this.StartRefresh(); };
        this.StartRefresh();
    }

    /// <summary>属性变化事件。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>标签类型。</summary>
    public string Kind { get { return TabKinds.Network; } }

    /// <summary>标签标题。</summary>
    public string Title { get { return "网络端点"; } }

    /// <summary>当前可见行（端点或应用组标题）。</summary>
    public ObservableCollection<NetworkEndpointRow> Rows { get; } = new ObservableCollection<NetworkEndpointRow>();

    /// <summary>端口精确搜索文本。</summary>
    public string PortQuery
    {
        get { return this.portQuery; }
        set { this.portQuery = value ?? string.Empty; this.ApplyFilter(); this.OnPropertyChanged(); }
    }

    /// <summary>状态筛选。</summary>
    public NetworkEndpointStateFilter StateFilter
    {
        get { return this.stateFilter; }
        set { this.stateFilter = value; this.ApplyFilter(); this.OnPropertyChanged(); }
    }

    /// <summary>协议筛选。</summary>
    public NetworkEndpointProtocolFilter ProtocolFilter
    {
        get { return this.protocolFilter; }
        set { this.protocolFilter = value; this.ApplyFilter(); this.OnPropertyChanged(); }
    }

    /// <summary>是否隐藏 PID 0 的无归属记录。</summary>
    public bool HideUnowned
    {
        get { return this.hideUnowned; }
        set { this.hideUnowned = value; this.ApplyFilter(); this.OnPropertyChanged(); }
    }

    /// <summary>是否按应用分组。</summary>
    public bool GroupByApplication
    {
        get { return this.groupByApplication; }
        set { this.groupByApplication = value; this.ApplyFilter(); this.OnPropertyChanged(); }
    }

    /// <summary>摘要文本。</summary>
    public string SummaryText
    {
        get { return this.summaryText; }
        set { this.summaryText = value; this.OnPropertyChanged(); }
    }

    /// <summary>当前选中行。</summary>
    public NetworkEndpointRow? SelectedRow
    {
        get { return this.selectedRow; }
        set { this.selectedRow = value; this.OnPropertyChanged(); }
    }

    /// <summary>平台能力说明。</summary>
    public string CapabilityText { get { return this.endpointProvider.CapabilityDescription; } }

    /// <summary>是否允许断开 IPv4 TCP。</summary>
    public bool CanDisconnect { get { return this.endpointProvider.CanDisconnectIPv4Tcp; } }

    /// <summary>设置标签是否在台前；离开台前停止定时刷新。</summary>
    /// <param name="foreground">是否选中。</param>
    public void SetForeground(bool foreground)
    {
        this.isForeground = foreground;
        if (foreground)
        {
            this.refreshTimer.Start();
            this.StartRefresh();
        }
        else
        {
            this.refreshTimer.Stop();
        }
    }

    /// <summary>关闭标签并停止计时。</summary>
    public void Close()
    {
        this.refreshTimer.Stop();
    }

    /// <summary>触发一次后台读取；正在读取时跳过，避免慢请求堆积。</summary>
    public void StartRefresh()
    {
        if (!this.isForeground || this.refreshing)
        {
            return;
        }
        this.refreshing = true;
        Task.Run(new Action(this.RefreshInBackground));
    }

    /// <summary>断开指定显示行的端点；调用前界面必须已确认。</summary>
    /// <param name="rowToken">当前显示行令牌（重复端点键也能唯一定位）。</param>
    public void Disconnect(string rowToken)
    {
        NetworkEndpointRow? row = FindVisibleRow(rowToken);
        NetworkEndpoint? target = row == null ? null : row.Endpoint;
        if (target == null)
        {
            this.SummaryText = "断开失败：端点已不存在，请刷新后重试";
            UiLogger.Log("网络端点", "断开连接失败：显示行不存在 行令牌=" + rowToken);
            return;
        }
        bool success = this.endpointProvider.DisconnectTcp(target, out string message);
        this.SummaryText = message;
        UiLogger.Log("网络端点", "断开连接结束：协议=" + target.Protocol + " 本地地址=" + target.LocalAddress
            + " 本地端口=" + target.LocalPort + " 远程地址=" + (target.RemoteAddress ?? "无")
            + " 远程端口=" + (target.RemotePort.HasValue ? target.RemotePort.Value.ToString() : "无")
            + " 进程编号=" + target.ProcessId + " 结果=" + message + " 成功=" + success);
        this.StartRefresh();
    }

    /// <summary>双击端点：核对进程实例后请求主窗口转到进程页。</summary>
    /// <param name="rowToken">当前显示行令牌。</param>
    public void LocateProcess(string rowToken)
    {
        NetworkEndpoint? target = FindVisibleRow(rowToken)?.Endpoint;
        if (target == null || !target.CanLocateProcess)
        {
            this.SummaryText = "该端点没有可定位的所属进程";
            return;
        }
        ProcessInfo? current = this.processProvider.FindProcess(target.ProcessId);
        if (current != null)
        {
            DateTime? expectedLocal = target.ProcessStartTimeUtc?.ToLocalTime();
            string? error = ProcessInstanceGuard.Verify(current, target.ProcessId, expectedLocal, false);
            if (error != null)
            {
                this.SummaryText = error;
                UiLogger.Log("网络端点", "转到进程被取消：" + error);
                return;
            }
        }
        else if (target.ProcessStartTimeUtc.HasValue)
        {
            this.SummaryText = "无法复核进程实例，已取消转到进程：进程编号=" + target.ProcessId;
            UiLogger.Log("网络端点", "转到进程被取消：当前读取不到该进程，且端点记录了启动时间，无法排除编号复用");
            return;
        }
        else
        {
            UiLogger.Log("网络端点", "转到进程实例核对不完整：当前无法读取进程详情，端点也没有启动时间；本次仅按进程编号选中，不执行任何变更操作 进程编号=" + target.ProcessId);
        }
        this.LocateProcessRequested?.Invoke(this, target.ProcessId);
        UiLogger.Log("网络端点", "转到进程：进程编号=" + target.ProcessId + " 进程名称=" + target.ProcessName);
    }

    /// <summary>请求主窗口切换到进程页并选中指定 PID。</summary>
    public event EventHandler<int>? LocateProcessRequested;

    /// <summary>写入网页快照。</summary>
    /// <param name="tabState">标签状态。</param>
    public void FillSnapshot(DebugTabState tabState)
    {
        tabState.SummaryText = this.SummaryText;
        tabState.DetailText = this.CapabilityText;
        tabState.NetworkPortQuery = this.PortQuery;
        tabState.NetworkStateFilter = (int)this.StateFilter;
        tabState.NetworkProtocolFilter = (int)this.ProtocolFilter;
        tabState.NetworkHideUnowned = this.HideUnowned;
        tabState.NetworkGroupByApplication = this.GroupByApplication;
        tabState.NetworkRows.Clear();
        foreach (NetworkEndpointRow row in this.Rows)
        {
            DebugNetworkRow debug = new DebugNetworkRow();
            debug.Key = row.Token;
            debug.IsGroup = row.IsGroup;
            debug.Name = row.Name;
            debug.Protocol = row.Protocol;
            debug.Local = row.Local;
            debug.Remote = row.Remote;
            debug.StateText = row.StateText;
            debug.ProcessId = row.ProcessId;
            debug.Count = row.Count;
            debug.CanDisconnect = row.Endpoint != null && this.endpointProvider.CanDisconnectIPv4Tcp;
            tabState.NetworkRows.Add(debug);
        }
    }

    /// <summary>后台读取后回到界面线程。</summary>
    private void RefreshInBackground()
    {
        try
        {
            IReadOnlyList<NetworkEndpoint> endpoints = this.endpointProvider.ListEndpoints();
            Dispatcher.UIThread.Post(new Action(delegate
            {
                this.allEndpoints = endpoints;
                this.ApplyFilter();
                this.refreshing = false;
            }));
        }
        catch (Exception exception)
        {
            Dispatcher.UIThread.Post(new Action(delegate
            {
                this.refreshing = false;
                this.SummaryText = "网络端点读取失败：" + exception.Message;
                UiLogger.LogError("网络端点", "刷新网络端点失败", exception);
            }));
        }
    }

    /// <summary>按筛选条件重建行；分组模式插入组标题，组内端点平铺。</summary>
    private void ApplyFilter()
    {
        IReadOnlyList<NetworkEndpoint> filtered = NetworkEndpointFilter.Filter(
            this.allEndpoints, this.portQuery, this.stateFilter, this.protocolFilter, this.hideUnowned);
        this.Rows.Clear();
        if (this.groupByApplication)
        {
            IReadOnlyList<NetworkEndpointApplicationGroup> groups = NetworkEndpointFilter.GroupByApplication(filtered);
            foreach (NetworkEndpointApplicationGroup group in groups)
            {
                this.Rows.Add(new NetworkEndpointRow
                {
                    Key = "group:" + group.Key,
                    IsGroup = true,
                    Name = group.DisplayName,
                    Count = group.Count,
                    Protocol = "分组",
                    StateText = "监听 " + group.ListeningCount + " / 已连接 " + group.EstablishedCount
                });
                foreach (NetworkEndpoint endpoint in group.Endpoints)
                {
                    this.Rows.Add(NetworkEndpointRow.FromEndpoint(endpoint));
                }
            }
        }
        else
        {
            foreach (NetworkEndpoint endpoint in filtered)
            {
                this.Rows.Add(NetworkEndpointRow.FromEndpoint(endpoint));
            }
        }
        int unowned = 0;
        foreach (NetworkEndpoint endpoint in filtered)
        {
            if (endpoint.IsUnowned) { unowned++; }
        }
        this.SummaryText = "共 " + filtered.Count + " 个端点，无所属进程 " + unowned + " 个；每 2 秒刷新。"
            + (filtered.Count == 0 ? " 没有匹配记录，可调整端口、状态、协议或隐藏无归属筛选。" : string.Empty);
    }

    /// <summary>按当前显示行令牌查找行；每次筛选/刷新后旧令牌自然失效，避免误操作已变化的行。</summary>
    /// <param name="rowToken">行令牌。</param>
    /// <returns>显示行；不存在为 null。</returns>
    private NetworkEndpointRow? FindVisibleRow(string rowToken)
    {
        foreach (NetworkEndpointRow row in this.Rows)
        {
            if (row.Token == rowToken)
            {
                return row;
            }
        }
        return null;
    }

    /// <summary>属性变化通知。</summary>
    /// <param name="name">属性名。</param>
    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>端点页显示行：普通端点或应用组标题。</summary>
public sealed class NetworkEndpointRow
{
    /// <summary>本次界面重建生成的唯一行令牌；用于区分稳定键相同的重复 UDP 行。</summary>
    public string Token { get; private set; } = Guid.NewGuid().ToString("N");

    /// <summary>端点稳定键，仅用于诊断。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>是否为分组标题。</summary>
    public bool IsGroup { get; set; }

    /// <summary>名称/进程/分组标题。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>协议。</summary>
    public string Protocol { get; set; } = string.Empty;

    /// <summary>本地地址与端口。</summary>
    public string Local { get; set; } = string.Empty;

    /// <summary>远程地址与端口。</summary>
    public string Remote { get; set; } = string.Empty;

    /// <summary>状态文本。</summary>
    public string StateText { get; set; } = string.Empty;

    /// <summary>进程编号；分组行为 0。</summary>
    public int ProcessId { get; set; }

    /// <summary>组内数量。</summary>
    public int Count { get; set; }

    /// <summary>原始端点；分组行为 null。</summary>
    public NetworkEndpoint? Endpoint { get; set; }

    /// <summary>从端点构造显示行。</summary>
    /// <param name="endpoint">端点。</param>
    /// <returns>显示行。</returns>
    public static NetworkEndpointRow FromEndpoint(NetworkEndpoint endpoint)
    {
        string processName = string.IsNullOrWhiteSpace(endpoint.ProcessName)
            ? (endpoint.IsUnowned ? "无所属进程" : "归属未知")
            : endpoint.ProcessName;
        return new NetworkEndpointRow
        {
            Key = endpoint.Key,
            Name = processName,
            Protocol = endpoint.Protocol,
            Local = endpoint.LocalAddress + ":" + endpoint.LocalPort,
            Remote = endpoint.HasRemoteEndpoint ? endpoint.RemoteAddress + ":" + endpoint.RemotePort : "—",
            StateText = endpoint.StateText,
            ProcessId = endpoint.ProcessId,
            Endpoint = endpoint
        };
    }
}
