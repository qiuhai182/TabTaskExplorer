using System.ComponentModel;
using System.Runtime.CompilerServices;
using TabTaskExplorer.App.Services;

namespace TabTaskExplorer.App.ViewModels;

/// <summary>
/// 任务管理器新增页面的统一占位/基础视图模型。
/// 后续性能、服务、历史等任务会在此基础上增加真实数据与命令；
/// 占位状态明确显示“正在建设”和计划能力，不提供假数据或无效按钮。
/// </summary>
public class WorkspacePageViewModel : INotifyPropertyChanged, ITabView
{
    /// <summary>页面状态文本。</summary>
    private string statusText = string.Empty;

    /// <summary>创建页面。</summary>
    /// <param name="kind">标签类型标识。</param>
    /// <param name="title">标签标题。</param>
    /// <param name="description">页面用途说明。</param>
    /// <param name="plannedFeatures">后续将提供的能力说明。</param>
    public WorkspacePageViewModel(string kind, string title, string description, string plannedFeatures)
    {
        this.Kind = kind;
        this.Title = title;
        this.Description = description;
        this.PlannedFeatures = plannedFeatures;
        this.statusText = "页面骨架已接入，数据采集与操作将按 Argus 吸收计划的后续任务提供。";
    }

    /// <summary>属性变化事件。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>标签类型标识。</summary>
    public string Kind { get; private set; }

    /// <summary>标签标题。</summary>
    public string Title { get; private set; }

    /// <summary>页面用途说明。</summary>
    public string Description { get; private set; }

    /// <summary>计划能力说明。</summary>
    public string PlannedFeatures { get; private set; }

    /// <summary>当前状态文本。</summary>
    public string StatusText
    {
        get { return this.statusText; }
        set
        {
            if (this.statusText == value)
            {
                return;
            }
            this.statusText = value;
            this.OnPropertyChanged();
        }
    }

    /// <summary>写入网页端快照。</summary>
    /// <param name="tabState">标签快照。</param>
    public void FillSnapshot(DebugTabState tabState)
    {
        tabState.SummaryText = this.StatusText;
        tabState.DetailText = this.Description + "\n" + this.PlannedFeatures;
    }

    /// <summary>触发属性变化通知。</summary>
    /// <param name="propertyName">属性名。</param>
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChangedEventHandler? handler = this.PropertyChanged;
        if (handler != null)
        {
            handler(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
