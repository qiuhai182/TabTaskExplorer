using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>主线接入命令面板所需的回调与动作清单；未提供的能力会明确降级，不会静默执行。</summary>
public sealed class CommandPaletteOptions
{
    /// <summary>普通运行回调：文件、目录、URL 或程序目标 + 已拆分参数字符串，由主线用系统 Shell/正确参数启动。</summary>
    public Func<string, string, CommandRunResult>? RunCommand { get; set; }

    /// <summary>按进程名查询匹配进程；通常在后台线程调用。</summary>
    public Func<string, IReadOnlyList<ProcessInfo>>? ProcessMatcher { get; set; }

    /// <summary>结束指定进程；主线应重新查询并用 PID + StartTime 核对后调用 IProcessControlService。</summary>
    public Func<ProcessInfo, Task<CommandRunResult>>? TerminateProcessAsync { get; set; }

    /// <summary>外部页面/动作清单。</summary>
    public IReadOnlyList<CommandAction> Actions { get; set; } = Array.Empty<CommandAction>();

    /// <summary>历史存储；为空时使用 %APPDATA%\TabTaskExplorer\command-history.json。</summary>
    public CommandHistoryStore? HistoryStore { get; set; }

    /// <summary>进程结束确认；为空时 ViewModel 默认取消，窗口会接入 MessageDialog。</summary>
    public Func<ProcessInfo, Task<bool>>? ConfirmProcessAsync { get; set; }

    /// <summary>清空历史确认；为空时默认不清空，避免无确认删除。</summary>
    public Func<Task<bool>>? ConfirmClearHistoryAsync { get; set; }

    /// <summary>文本复制回调；为空时窗口接入系统剪贴板。</summary>
    public Func<string, Task<bool>>? CopyTextAsync { get; set; }
}

/// <summary>命令面板中的一行候选；不同 Kind 决定显示细节和 Enter 行为。</summary>
public sealed class CommandPaletteItem : INotifyPropertyChanged
{
    private bool isSelected;

    /// <summary>创建候选行。</summary>
    public CommandPaletteItem(CommandPaletteItemKind kind, string title, string detail,
        string? query = null, CommandAction? action = null, ProcessInfo? process = null,
        CommandPathSuggestion? path = null, CommandHistoryEntry? history = null,
        string? expressionResult = null, bool isEnabled = true)
    {
        this.Kind = kind;
        this.Title = title;
        this.Detail = detail;
        this.Query = query ?? string.Empty;
        this.Action = action;
        this.Process = process;
        this.Path = path;
        this.History = history;
        this.ExpressionResult = expressionResult;
        this.IsEnabled = isEnabled;
    }

    /// <summary>候选类型。</summary>
    public CommandPaletteItemKind Kind { get; }

    /// <summary>主标题。</summary>
    public string Title { get; }

    /// <summary>第二行说明。</summary>
    public string Detail { get; }

    /// <summary>原始命令或回填文本。</summary>
    public string Query { get; }

    /// <summary>页面动作。</summary>
    public CommandAction? Action { get; }

    /// <summary>进程快照。</summary>
    public ProcessInfo? Process { get; }

    /// <summary>路径补全。</summary>
    public CommandPathSuggestion? Path { get; }

    /// <summary>历史记录。</summary>
    public CommandHistoryEntry? History { get; }

    /// <summary>表达式结果。</summary>
    public string? ExpressionResult { get; }

    /// <summary>是否可执行；错误与空结果提示行不可执行。</summary>
    public bool IsEnabled { get; }

    /// <summary>是否为表达式结果行。</summary>
    public bool IsExpression => this.Kind == CommandPaletteItemKind.Expression;

    /// <summary>是否为历史行。</summary>
    public bool IsHistory => this.Kind == CommandPaletteItemKind.History && this.History != null;

    /// <summary>是否为进程行。</summary>
    public bool IsProcess => this.Kind == CommandPaletteItemKind.Process && this.Process != null;

    /// <summary>类型徽标文字。</summary>
    public string KindText
    {
        get
        {
            switch (this.Kind)
            {
                case CommandPaletteItemKind.Expression:
                    return "计算";
                case CommandPaletteItemKind.Action:
                    return "动作";
                case CommandPaletteItemKind.Path:
                    return this.Path?.IsDirectory == true ? "目录" : "文件";
                case CommandPaletteItemKind.Process:
                    return "进程";
                case CommandPaletteItemKind.History:
                    return "历史";
                case CommandPaletteItemKind.HistoryDelete:
                    return "历史";
                default:
                    return "运行";
            }
        }
    }

    /// <summary>右侧操作提示。</summary>
    public string ActionHint
    {
        get
        {
            if (this.IsHistory)
            {
                return "Enter 复用";
            }

            if (this.Kind == CommandPaletteItemKind.Path)
            {
                return "Enter 补全";
            }

            if (this.IsProcess)
            {
                return "Enter 确认结束";
            }

            if (this.IsExpression)
            {
                return "Enter 复制";
            }

            return "Enter 执行";
        }
    }

    /// <summary>列表选中状态，仅用于界面样式。</summary>
    public bool IsSelected
    {
        get { return this.isSelected; }
        set
        {
            if (this.isSelected == value)
            {
                return;
            }

            this.isSelected = value;
            this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    /// <summary>属性变化事件。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 命令面板状态与键盘流程。所有外部副作用均通过回调传入；本类不直接启动进程、
/// 不引用 WinRust 历史，也不会在未确认时结束进程。
/// </summary>
public sealed class CommandPaletteViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly CommandHistoryStore historyStore;
    private readonly IReadOnlyList<CommandAction> actions;
    private readonly Func<string, IReadOnlyList<ProcessInfo>>? processMatcher;
    private readonly Func<ProcessInfo, Task<CommandRunResult>>? terminateProcessAsync;
    private readonly Func<string, string, CommandRunResult>? runCommand;
    private Func<string, Task<bool>>? copyTextAsync;

    /// <summary>文本复制回调；窗口构造时会接入系统剪贴板。</summary>
    public Func<string, Task<bool>>? CopyTextAsync
    {
        get { return this.copyTextAsync; }
        set { this.copyTextAsync = value; }
    }

    private string queryText = string.Empty;
    private string statusText = "输入路径、程序、网址或算式；输入 > 搜索页面动作。";
    private string errorText = string.Empty;
    private string emptyText = "暂无历史。输入命令后按 Enter 运行；输入 > 可搜索本项目页面动作。";
    private bool hasError;
    private bool isSearching;
    private bool isBusy;
    private bool hasItems;
    private CommandPaletteItem? selectedItem;
    private CancellationTokenSource refreshCancellation = new CancellationTokenSource();
    private int refreshGeneration;
    private bool disposed;

    /// <summary>从现有进程服务创建“按名称查询”回调；名称匹配不区分大小写，可带 .exe。</summary>
    public static Func<string, IReadOnlyList<ProcessInfo>> CreateProcessMatcher(IProcessProvider provider)
    {
        if (provider == null)
        {
            throw new ArgumentNullException(nameof(provider));
        }

        return name =>
        {
            string normalized = NormalizeProcessName(name);
            return provider.ListProcesses()
                .Where(p => NormalizeProcessName(p.Name).Contains(normalized, StringComparison.OrdinalIgnoreCase))
                .Take(50)
                .ToList();
        };
    }

    /// <summary>
    /// 从现有进程控制服务创建结束回调：先重新查询当前进程并强制核对 PID + 启动时间，
    /// 再以 tree=false 调用服务。启动时间未知或实例已变化时拒绝结束。
    /// </summary>
    public static Func<ProcessInfo, Task<CommandRunResult>> CreateProcessTerminator(
        IProcessProvider provider, IProcessControlService control)
    {
        if (provider == null)
        {
            throw new ArgumentNullException(nameof(provider));
        }

        if (control == null)
        {
            throw new ArgumentNullException(nameof(control));
        }

        return process =>
        {
            string? guardError = ProcessInstanceGuard.Verify(
                provider.FindProcess(process.ProcessId), process.ProcessId, process.StartTime, true);
            if (guardError != null)
            {
                return Task.FromResult(CommandRunResult.Fail(guardError));
            }

            ProcessOperationResult result = control.Terminate(process.ProcessId, process.StartTime, false);
            return Task.FromResult(CommandRunResult.FromProcessOperationResult(result));
        };
    }

    /// <summary>兼容只返回布尔值的普通运行回调；失败时显示通用中文原因，输入不会清空。</summary>
    public CommandPaletteViewModel(
        Func<string, string, bool> runCommand,
        Func<string, IReadOnlyList<ProcessInfo>>? processMatcher = null,
        Func<ProcessInfo, Task<bool>>? terminateProcessAsync = null,
        IReadOnlyList<CommandAction>? actions = null,
        CommandHistoryStore? historyStore = null)
        : this(
            runCommand == null ? null : (file, args) => CommandRunResult.FromBoolean(runCommand(file, args)),
            processMatcher,
            terminateProcessAsync == null
                ? null
                : new Func<ProcessInfo, Task<CommandRunResult>>(async process =>
                    CommandRunResult.FromBoolean(await terminateProcessAsync(process))),
            actions,
            historyStore)
    {
    }

    /// <summary>通过集成选项创建视图模型，便于主线一次性接线。</summary>
    public CommandPaletteViewModel(CommandPaletteOptions options)
        : this(
            (options ?? throw new ArgumentNullException(nameof(options))).RunCommand,
            options.ProcessMatcher,
            options.TerminateProcessAsync,
            options.Actions,
            options.HistoryStore,
            options.CopyTextAsync)
    {
        this.ConfirmProcessAsync = options.ConfirmProcessAsync;
        this.ConfirmClearHistoryAsync = options.ConfirmClearHistoryAsync;
    }

    /// <summary>创建视图模型。所有回调均可为空，空回调会明确提示“主线尚未接线”。</summary>
    public CommandPaletteViewModel(
        Func<string, string, CommandRunResult>? runCommand = null,
        Func<string, IReadOnlyList<ProcessInfo>>? processMatcher = null,
        Func<ProcessInfo, Task<CommandRunResult>>? terminateProcessAsync = null,
        IReadOnlyList<CommandAction>? actions = null,
        CommandHistoryStore? historyStore = null,
        Func<string, Task<bool>>? copyTextAsync = null)
    {
        this.runCommand = runCommand;
        this.processMatcher = processMatcher;
        this.terminateProcessAsync = terminateProcessAsync;
        this.actions = actions ?? Array.Empty<CommandAction>();
        this.historyStore = historyStore ?? new CommandHistoryStore();
        this.copyTextAsync = copyTextAsync;
        if (!string.IsNullOrEmpty(this.historyStore.LoadWarning))
        {
            UiLogger.LogWarn("命令面板", "历史读取警告", this.historyStore.LoadWarning);
        }
    }

    /// <summary>输入文本；每次变化自动刷新候选，旧查询的迟到结果会被丢弃。</summary>
    public string QueryText
    {
        get { return this.queryText; }
        set
        {
            string next = value ?? string.Empty;
            if (this.queryText == next)
            {
                return;
            }

            this.queryText = next;
            this.OnPropertyChanged();
            _ = this.RefreshAsync();
        }
    }

    /// <summary>状态行文本。</summary>
    public string StatusText
    {
        get { return this.statusText; }
        private set
        {
            this.statusText = value;
            this.OnPropertyChanged();
        }
    }

    /// <summary>错误文本；空字符串表示无错误。</summary>
    public string ErrorText
    {
        get { return this.errorText; }
        private set
        {
            this.errorText = value;
            this.HasError = !string.IsNullOrEmpty(value);
            this.OnPropertyChanged();
        }
    }

    /// <summary>是否显示错误。</summary>
    public bool HasError
    {
        get { return this.hasError; }
        private set
        {
            this.hasError = value;
            this.OnPropertyChanged();
        }
    }

    /// <summary>是否正在后台查询进程或补全路径。</summary>
    public bool IsSearching
    {
        get { return this.isSearching; }
        private set
        {
            this.isSearching = value;
            this.OnPropertyChanged();
            this.OnPropertyChanged(nameof(ShowEmptyState));
        }
    }

    /// <summary>是否正在运行或结束进程；执行期间禁止重复提交。</summary>
    public bool IsBusy
    {
        get { return this.isBusy; }
        private set
        {
            this.isBusy = value;
            this.OnPropertyChanged();
            this.OnPropertyChanged(nameof(CanSubmit));
        }
    }

    /// <summary>是否允许提交。</summary>
    public bool CanSubmit => !this.IsBusy;

    /// <summary>当前是否有候选。</summary>
    public bool HasItems
    {
        get { return this.hasItems; }
        private set
        {
            this.hasItems = value;
            this.OnPropertyChanged();
            this.OnPropertyChanged(nameof(ShowEmptyState));
        }
    }

    /// <summary>是否显示空状态。</summary>
    public bool ShowEmptyState => !this.HasItems && !this.IsSearching;

    /// <summary>空状态说明。</summary>
    public string EmptyText
    {
        get { return this.emptyText; }
        private set
        {
            this.emptyText = value;
            this.OnPropertyChanged();
        }
    }

    /// <summary>候选集合。</summary>
    public ObservableCollection<CommandPaletteItem> Items { get; } =
        new ObservableCollection<CommandPaletteItem>();

    /// <summary>当前选中项。</summary>
    public CommandPaletteItem? SelectedItem
    {
        get { return this.selectedItem; }
        set
        {
            if (this.selectedItem == value)
            {
                return;
            }

            if (this.selectedItem != null)
            {
                this.selectedItem.IsSelected = false;
            }

            this.selectedItem = value;
            if (this.selectedItem != null)
            {
                this.selectedItem.IsSelected = true;
            }

            this.OnPropertyChanged();
        }
    }

    /// <summary>进程二次确认回调；窗口会接入 MessageDialog。测试可注入 false 验证不终止。</summary>
    public Func<ProcessInfo, Task<bool>>? ConfirmProcessAsync { get; set; }

    /// <summary>清空历史前的可选确认；为空时直接执行清空。</summary>
    public Func<Task<bool>>? ConfirmClearHistoryAsync { get; set; }

    /// <summary>请求关闭窗口；普通运行或动作成功后触发。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>属性变化事件。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>显式刷新候选；测试和窗口打开时使用。</summary>
    public async Task RefreshAsync()
    {
        if (this.disposed)
        {
            return;
        }

        int generation = Interlocked.Increment(ref this.refreshGeneration);
        CancellationTokenSource previous = this.refreshCancellation;
        CancellationTokenSource current = new CancellationTokenSource();
        this.refreshCancellation = current;
        try
        {
            previous.Cancel();
            previous.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 上一轮已结束并释放，不影响本轮刷新。
        }

        CancellationToken token = current.Token;
        string query = this.QueryText;
        string trimmed = query.Trim();
        this.ErrorText = string.Empty;
        this.IsSearching = true;
        this.EmptyText = "正在匹配命令与本地路径…";

        try
        {
            // 短暂合并连续输入，避免 kill 名称或路径前缀每次按键都全量枚举。
            if (trimmed.Length > 0)
            {
                await Task.Delay(160, token);
            }

            token.ThrowIfCancellationRequested();
            RefreshData data = await Task.Run(() => this.BuildRefreshData(trimmed, token), token);
            token.ThrowIfCancellationRequested();
            if (generation != this.refreshGeneration || this.disposed)
            {
                return;
            }

            this.ApplyRefreshData(trimmed, data);
        }
        catch (OperationCanceledException)
        {
            // 新输入已取消旧查询，不覆盖新状态。
        }
        catch (Exception error)
        {
            if (generation == this.refreshGeneration && !this.disposed)
            {
                this.Items.Clear();
                this.HasItems = false;
                this.ErrorText = "命令匹配失败：" + error.Message;
                this.StatusText = "匹配失败，输入已保留";
                this.EmptyText = "命令匹配失败，请检查输入后重试。";
                UiLogger.LogError("命令面板", "刷新候选失败", "查询长度=" + trimmed.Length, error);
            }
        }
        finally
        {
            if (generation == this.refreshGeneration && !this.disposed)
            {
                this.IsSearching = false;
                this.OnPropertyChanged(nameof(ShowEmptyState));
            }
        }
    }

    /// <summary>上下移动选择；到达边界时停在首末项。</summary>
    public void MoveSelection(int delta)
    {
        if (this.Items.Count == 0 || delta == 0)
        {
            return;
        }

        int index = this.SelectedItem == null ? -1 : this.Items.IndexOf(this.SelectedItem);
        index += delta;
        if (index < 0)
        {
            index = 0;
        }

        if (index >= this.Items.Count)
        {
            index = this.Items.Count - 1;
        }

        this.SelectedItem = this.Items[index];
        UiLogger.LogDebug("命令面板", "移动候选选择", "序号=" + (index + 1) + " 总数=" + this.Items.Count);
    }

    /// <summary>执行当前选中项；没有选中项时尝试执行当前普通命令。</summary>
    public async Task ExecuteSelectedAsync()
    {
        if (!this.CanSubmit)
        {
            return;
        }

        CommandPaletteItem? item = this.SelectedItem;
        if (item == null && this.Items.Count > 0)
        {
            item = this.Items[0];
        }

        if (item != null && !item.IsEnabled)
        {
            this.ErrorText = string.IsNullOrEmpty(item.Detail) ? "当前候选项不可执行" : item.Detail;
            return;
        }

        if (item == null)
        {
            if (string.IsNullOrWhiteSpace(this.QueryText))
            {
                this.StatusText = "请先输入命令，或选择一条历史记录";
                return;
            }

            await this.ExecuteRunAsync(this.QueryText);
            return;
        }

        switch (item.Kind)
        {
            case CommandPaletteItemKind.Path:
                this.ApplyPathCompletion(item.Path);
                return;
            case CommandPaletteItemKind.Expression:
                await this.CopyExpressionAsync(item.ExpressionResult);
                return;
            case CommandPaletteItemKind.Action:
                await this.ExecuteActionAsync(item.Action);
                return;
            case CommandPaletteItemKind.Process:
                await this.ConfirmAndTerminateAsync(item.Process);
                return;
            case CommandPaletteItemKind.History:
                await this.ReuseHistoryAsync(item.History);
                return;
            default:
                await this.ExecuteRunAsync(item.Query);
                return;
        }
    }

    /// <summary>复制当前表达式结果；供复制按钮和 Enter 使用。</summary>
    public async Task CopyExpressionAsync(string? result = null)
    {
        string? text = result;
        if (string.IsNullOrEmpty(text))
        {
            string? error = CommandExpressionEvaluator.TryEvaluate(this.QueryText, out double value);
            if (error != null)
            {
                this.ErrorText = error;
                return;
            }

            text = CommandExpressionEvaluator.FormatResult(value);
        }

        bool copied = false;
        try
        {
            if (this.copyTextAsync == null)
            {
                this.ErrorText = "剪贴板尚未接线，无法复制计算结果";
                return;
            }

            copied = await this.copyTextAsync(text);
        }
        catch (Exception error)
        {
            this.ErrorText = "复制结果失败：" + error.Message;
        }

        if (copied)
        {
            this.ErrorText = string.Empty;
            this.StatusText = "计算结果已复制：" + text;
            UiLogger.LogInfo("命令面板", "复制计算结果", "结果长度=" + text.Length + " 结果=成功");
            this.RecordHistory(this.QueryText, "expression");
        }
        else
        {
            this.ErrorText = "复制结果失败：系统剪贴板不可用或被其他程序占用";
        }
    }

    /// <summary>删除一条历史；由视图按钮调用。</summary>
    public async Task DeleteHistoryAsync(CommandHistoryEntry? history)
    {
        if (history == null)
        {
            return;
        }

        string id = history.Id;
        DeleteHistoryResult result = await Task.Run(() =>
        {
            bool success = this.historyStore.Delete(id, out string? error);
            return new DeleteHistoryResult(success, error);
        });
        if (!result.Success)
        {
            this.ErrorText = result.Error ?? "删除历史失败";
            UiLogger.LogWarn("命令面板", "删除单条历史失败", result.Error ?? "未知原因");
            return;
        }

        this.ErrorText = string.Empty;
        this.StatusText = "已删除一条历史记录";
        UiLogger.LogInfo("命令面板", "删除单条历史", "记录标识=" + id + " 结果=成功");
        await this.RefreshAsync();
    }

    /// <summary>清空历史；调用前可通过 ConfirmClearHistoryAsync 二次确认。</summary>
    public async Task ClearHistoryAsync()
    {
        if (this.ConfirmClearHistoryAsync == null)
        {
            this.ErrorText = "清空历史需要二次确认；当前未接入确认对话框，历史未清空";
            this.StatusText = "已取消清空历史";
            return;
        }

        bool confirmed = await this.ConfirmClearHistoryAsync();
        if (!confirmed)
        {
            this.StatusText = "已取消清空历史";
            return;
        }

        ClearResult result = await Task.Run(() =>
        {
            bool ok = this.historyStore.Clear(out string? error);
            return new ClearResult(ok, error);
        });
        if (!result.Success)
        {
            this.ErrorText = result.Error ?? "清空历史失败";
            UiLogger.LogWarn("命令面板", "清空历史失败", result.Error ?? "未知原因");
            return;
        }

        this.ErrorText = string.Empty;
        this.StatusText = "运行历史已清空";
        UiLogger.LogInfo("命令面板", "清空历史", "结果=成功");
        await this.RefreshAsync();
    }

    /// <summary>释放刷新取消令牌；窗口关闭时调用。</summary>
    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        this.refreshCancellation.Cancel();
        this.refreshCancellation.Dispose();
    }

    private RefreshData BuildRefreshData(string query, CancellationToken token)
    {
        List<CommandPaletteItem> items = new List<CommandPaletteItem>();
        string error = string.Empty;
        string emptyText = "没有匹配项。";
        string status;
        bool queryEmpty = query.Length == 0;

        if (queryEmpty)
        {
            List<CommandHistoryEntry> history = this.historyStore.GetRecent(100).ToList();
            foreach (CommandHistoryEntry entry in history)
            {
                items.Add(CreateHistoryItem(entry));
            }

            if (history.Count == 0)
            {
                foreach (CommandAction action in this.actions.Take(12))
                {
                    items.Add(CreateActionItem(action));
                }
            }

            status = history.Count > 0
                ? "最近运行历史 " + history.Count + " 条；输入 > 搜索页面动作。"
                : "输入路径、程序、网址或算式；输入 > 搜索页面动作。";
            emptyText = "暂无历史。输入命令后按 Enter 运行；输入 > 可搜索本项目页面动作。";
            return new RefreshData(items, error, status, emptyText);
        }

        CommandParseResult parsed = CommandParser.Parse(query, this.actions, this.processMatcher);
        token.ThrowIfCancellationRequested();

        if (parsed.Kind == CommandPaletteItemKind.Process)
        {
            if (parsed.Processes.Count == 0)
            {
                items.Add(new CommandPaletteItem(CommandPaletteItemKind.Process,
                    "没有找到名称匹配的进程", "请检查进程名；本操作不会结束任何进程", query,
                    isEnabled: false));
                status = "进程匹配数=0；未执行结束操作。";
            }
            else
            {
                foreach (ProcessInfo process in parsed.Processes.Take(50))
                {
                    items.Add(CreateProcessItem(query, process));
                }

                status = "匹配进程 " + parsed.Processes.Count + " 个；选择后按 Enter，确认前不会结束。";
            }

            emptyText = "没有匹配进程。";
            return new RefreshData(items, error, status, emptyText);
        }

        if (query.StartsWith(">", StringComparison.Ordinal))
        {
            foreach (CommandAction action in parsed.Actions.Take(30))
            {
                items.Add(CreateActionItem(action));
            }

            status = parsed.Actions.Count == 0
                ? "没有匹配的页面或动作。"
                : "页面与动作匹配 " + parsed.Actions.Count + " 项。";
            emptyText = "没有匹配的页面或动作；可尝试名称、英文名或功能关键字。";
            return new RefreshData(items, error, status, emptyText);
        }

        if (parsed.Kind == CommandPaletteItemKind.Expression)
        {
            if (!parsed.IsValid)
            {
                error = parsed.Error ?? "表达式无效";
                items.Add(new CommandPaletteItem(CommandPaletteItemKind.Expression,
                    "无法计算", error, query, isEnabled: false));
                status = "表达式有误，输入已保留。";
            }
            else
            {
                items.Add(new CommandPaletteItem(CommandPaletteItemKind.Expression,
                    parsed.ResultText ?? string.Empty,
                    parsed.Query + " = " + parsed.ResultText,
                    query, expressionResult: parsed.ResultText));
                status = "计算完成；Enter 或点击“复制”复制结果。";
            }

            emptyText = error;
            return new RefreshData(items, error, status, emptyText);
        }

        // 普通命令：第一项始终是运行，随后是最多 20 个路径补全、动作和匹配历史。
        items.Add(new CommandPaletteItem(CommandPaletteItemKind.Run,
            "运行 " + parsed.Target,
            DescribeRunTarget(parsed), query));

        IReadOnlyList<CommandPathSuggestion> paths = CommandPathSuggestion.Search(query, 20);
        token.ThrowIfCancellationRequested();
        foreach (CommandPathSuggestion path in paths)
        {
            items.Add(new CommandPaletteItem(CommandPaletteItemKind.Path,
                path.Name, path.FullPath, query, path: path));
        }

        foreach (CommandAction action in parsed.Actions.Take(8))
        {
            items.Add(CreateActionItem(action));
        }

        List<CommandHistoryEntry> matchingHistory = this.historyStore.GetRecent(100)
            .Where(h => h.CommandText.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(5)
            .ToList();
        foreach (CommandHistoryEntry entry in matchingHistory)
        {
            items.Add(CreateHistoryItem(entry));
        }

        status = "Enter 运行；路径候选 " + paths.Count + " 项，页面动作 "
            + Math.Min(parsed.Actions.Count, 8) + " 项。";
        emptyText = "没有额外匹配；可直接按 Enter 运行当前命令。";
        return new RefreshData(items, error, status, emptyText);
    }

    private void ApplyRefreshData(string query, RefreshData data)
    {
        this.Items.Clear();
        foreach (CommandPaletteItem item in data.Items)
        {
            this.Items.Add(item);
        }

        this.HasItems = this.Items.Count > 0;
        this.EmptyText = data.EmptyText;
        this.StatusText = data.Status;
        this.ErrorText = data.Error;
        this.SelectedItem = this.Items.Count > 0 ? this.Items[0] : null;
        UiLogger.LogDebug("命令面板", "刷新候选完成", "查询长度=" + query.Length
            + " 候选数=" + this.Items.Count + " 错误=" + (string.IsNullOrEmpty(data.Error) ? "无" : "有"));
    }

    private static CommandPaletteItem CreateActionItem(CommandAction action)
    {
        string detail = action.Group + (string.IsNullOrWhiteSpace(action.Description)
            ? string.Empty : " · " + action.Description);
        return new CommandPaletteItem(CommandPaletteItemKind.Action,
            action.Title, detail, ">" + action.Title, action: action);
    }

    private static CommandPaletteItem CreateProcessItem(string query, ProcessInfo process)
    {
        string startTime = process.StartTime.HasValue
            ? process.StartTime.Value.ToString("yyyy-MM-dd HH:mm:ss")
            : "启动时间未知";
        string path = string.IsNullOrWhiteSpace(process.ExecutablePath)
            ? "路径不可读"
            : process.ExecutablePath;
        string detail = "PID=" + process.ProcessId + " 启动时间=" + startTime + " 路径=" + path;
        return new CommandPaletteItem(CommandPaletteItemKind.Process,
            process.Name, detail, query, process: process);
    }

    private static CommandPaletteItem CreateHistoryItem(CommandHistoryEntry entry)
    {
        string detail = "最近使用=" + entry.LastUsedAt.ToString("yyyy-MM-dd HH:mm")
            + " 次数=" + entry.UseCount + " 类型=" + entry.Kind;
        return new CommandPaletteItem(CommandPaletteItemKind.History,
            entry.CommandText, detail, entry.CommandText, history: entry);
    }

    private static string NormalizeProcessName(string name)
    {
        string normalized = (name ?? string.Empty).Trim().Trim('"');
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized.Substring(0, normalized.Length - 4);
        }

        return normalized;
    }

    private static string DescribeRunTarget(CommandParseResult parsed)
    {
        if (CommandParser.LooksLikeUrl(parsed.Target ?? string.Empty))
        {
            return "使用系统默认浏览器或关联程序打开网址";
        }

        if (!string.IsNullOrEmpty(parsed.Arguments))
        {
            // 参数可能包含令牌，界面只显示长度，不回显完整参数。
            return "程序或路径；参数长度=" + parsed.Arguments.Length + "（日志与历史会避开敏感参数）";
        }

        return "由主线程使用系统 Shell 打开，不经过命令行拼接";
    }

    private void ApplyPathCompletion(CommandPathSuggestion? path)
    {
        if (path == null)
        {
            return;
        }

        this.QueryText = CommandPathSuggestion.BuildCompletionText(this.QueryText,
            path.FullPath, path.IsDirectory);
        this.StatusText = "已补全" + path.KindText + "：" + path.FullPath
            + (path.IsDirectory ? "；可继续选择子项，或再次 Enter 运行。" : "；再次 Enter 运行。");
        UiLogger.LogInfo("命令面板", "路径补全", "类型=" + path.KindText + " 路径=" + path.FullPath);
    }

    private async Task ExecuteRunAsync(string query)
    {
        string command = (query ?? string.Empty).Trim();
        if (command.Length == 0)
        {
            this.ErrorText = "请输入要运行的路径、程序、网址或算式";
            return;
        }

        if (command.Length > CommandParser.MaxQueryLength)
        {
            this.ErrorText = "命令过长：最多允许 " + CommandParser.MaxQueryLength + " 个字符";
            return;
        }

        if (CommandParser.TryParseKill(command, out string? processName))
        {
            this.QueryText = "kill " + processName;
            this.StatusText = "已刷新进程匹配；请选择 PID 并在确认后结束。";
            return;
        }

        if (CommandParser.LooksLikeExpression(command) || CommandParser.LooksLikeMalformedExpression(command))
        {
            string? error = CommandExpressionEvaluator.TryEvaluate(command, out double value);
            if (error != null)
            {
                this.ErrorText = error;
                return;
            }

            await this.CopyExpressionAsync(CommandExpressionEvaluator.FormatResult(value));
            return;
        }

        if (this.runCommand == null)
        {
            this.ErrorText = "普通运行回调尚未由主线程接线，未启动任何程序";
            UiLogger.LogWarn("命令面板", "普通运行未执行", "原因=运行回调为空");
            return;
        }

        CommandRunTarget target = CommandParser.SplitRunTarget(command);
        if (string.IsNullOrWhiteSpace(target.FileName))
        {
            this.ErrorText = "无法识别要运行的目标";
            return;
        }

        this.IsBusy = true;
        this.ErrorText = string.Empty;
        this.StatusText = "正在交给主线程启动…";
        try
        {
            CommandRunResult result = this.runCommand(target.FileName, target.Arguments)
                ?? CommandRunResult.Fail("运行回调未返回结果");
            if (!result.Success)
            {
                this.ErrorText = result.ErrorMessage ?? "启动失败";
                this.StatusText = "运行失败，输入已保留";
                UiLogger.LogWarn("命令面板", "普通运行失败", "目标=" + target.FileName
                    + " 参数长度=" + target.Arguments.Length + " 原因=" + this.ErrorText);
                return;
            }

            CommandHistoryWriteResult historyResult = this.RecordHistory(command, "run");
            this.StatusText = "已启动：" + target.FileName;
            UiLogger.LogInfo("命令面板", "普通运行成功", "目标=" + target.FileName
                + " 参数长度=" + target.Arguments.Length + " 历史=" + historyResult.Status);
            this.CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            this.ErrorText = "运行失败：" + error.Message;
            this.StatusText = "运行异常，输入已保留";
            UiLogger.LogWarn("命令面板", "普通运行异常", "目标=" + target.FileName
                + " 参数长度=" + target.Arguments.Length
                + " 异常类型=" + error.GetType().Name + " 异常全文=已省略，避免记录命令行参数");
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    private async Task ExecuteActionAsync(CommandAction? action)
    {
        if (action == null)
        {
            this.ErrorText = "动作不可用";
            return;
        }

        this.IsBusy = true;
        try
        {
            action.Execute();
            this.RecordHistory(">" + action.Title, "action");
            UiLogger.LogInfo("命令面板", "执行页面动作", "动作标识=" + action.Id + " 结果=成功");
            this.CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            this.ErrorText = "动作执行失败：" + error.Message;
            this.StatusText = "动作失败，输入已保留";
            UiLogger.LogError("命令面板", "执行页面动作失败", "动作标识=" + action.Id, error);
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    private async Task ConfirmAndTerminateAsync(ProcessInfo? process)
    {
        if (process == null)
        {
            this.ErrorText = "请选择一个进程";
            return;
        }

        if (this.terminateProcessAsync == null)
        {
            this.ErrorText = "进程结束回调尚未由主线程接线；为避免误操作，本次未结束进程";
            return;
        }

        if (this.ConfirmProcessAsync == null)
        {
            this.ErrorText = "进程结束尚未接入二次确认；为避免误操作，本次未结束进程";
            return;
        }

        this.IsBusy = true;
        bool confirmed;
        try
        {
            confirmed = await this.ConfirmProcessAsync(process);
        }
        finally
        {
            this.IsBusy = false;
        }

        if (!confirmed)
        {
            this.StatusText = "已取消结束进程；未执行终止操作：PID=" + process.ProcessId;
            UiLogger.LogInfo("命令面板", "结束进程确认取消", "进程编号=" + process.ProcessId
                + " 进程名=" + process.Name);
            return;
        }

        this.IsBusy = true;
        this.ErrorText = string.Empty;
        this.StatusText = "正在核对进程实例并结束…";
        try
        {
            CommandRunResult result = await Task.Run(
                async () => await this.terminateProcessAsync(process).ConfigureAwait(false));
            if (result == null)
            {
                result = CommandRunResult.Fail("进程结束回调未返回结果");
            }

            if (!result.Success)
            {
                this.ErrorText = result.ErrorMessage ?? "结束进程失败";
                this.StatusText = "结束失败；请核对 PID、启动时间和权限";
                UiLogger.LogWarn("命令面板", "结束进程失败", "进程编号=" + process.ProcessId
                    + " 进程名=" + process.Name + " 原因=" + this.ErrorText);
            }
            else
            {
                this.StatusText = "结束进程操作已完成：PID=" + process.ProcessId;
                UiLogger.LogInfo("命令面板", "结束进程成功", "进程编号=" + process.ProcessId
                    + " 进程名=" + process.Name + " 启动时间="
                    + (process.StartTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "未知"));
                await this.RefreshAsync();
            }
        }
        catch (Exception error)
        {
            this.ErrorText = "结束进程异常：" + error.Message;
            this.StatusText = "结束异常，输入与进程匹配条件已保留";
            UiLogger.LogError("命令面板", "结束进程异常", "进程编号=" + process.ProcessId, error);
        }
        finally
        {
            this.IsBusy = false;
        }
    }

    private async Task ReuseHistoryAsync(CommandHistoryEntry? history)
    {
        if (history == null)
        {
            return;
        }

        this.QueryText = history.CommandText;
        if (string.Equals(history.Kind, "run", StringComparison.OrdinalIgnoreCase))
        {
            await this.ExecuteRunAsync(history.CommandText);
            return;
        }

        if (string.Equals(history.Kind, "expression", StringComparison.OrdinalIgnoreCase))
        {
            await this.CopyExpressionAsync();
            return;
        }

        this.StatusText = "已载入历史命令；再次 Enter 执行或选择候选。";
    }

    private CommandHistoryWriteResult RecordHistory(string command, string kind)
    {
        try
        {
            CommandHistoryWriteResult result = this.historyStore.Record(command, kind);
            if (result.Status == CommandHistoryWriteStatus.SkippedSensitive)
            {
                UiLogger.LogInfo("命令面板", "历史保存跳过", "原因=检测到可能的敏感参数");
            }
            else if (result.Status == CommandHistoryWriteStatus.Failed)
            {
                UiLogger.LogWarn("命令面板", "历史保存失败", result.Message ?? "未知原因");
            }

            return result;
        }
        catch (Exception error)
        {
            UiLogger.LogError("命令面板", "历史保存异常", "命令长度=" + (command?.Length ?? 0), error);
            return CommandHistoryWriteResult.Fail(error.Message);
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed class RefreshData
    {
        public RefreshData(List<CommandPaletteItem> items, string error, string status, string emptyText)
        {
            this.Items = items;
            this.Error = error;
            this.Status = status;
            this.EmptyText = emptyText;
        }

        public List<CommandPaletteItem> Items { get; }

        public string Error { get; }

        public string Status { get; }

        public string EmptyText { get; }
    }

    private sealed class ClearResult
    {
        public ClearResult(bool success, string? error)
        {
            this.Success = success;
            this.Error = error;
        }

        public bool Success { get; }

        public string? Error { get; }
    }

    private sealed class DeleteHistoryResult
    {
        public DeleteHistoryResult(bool success, string? error)
        {
            this.Success = success;
            this.Error = error;
        }

        public bool Success { get; }

        public string? Error { get; }
    }
}
