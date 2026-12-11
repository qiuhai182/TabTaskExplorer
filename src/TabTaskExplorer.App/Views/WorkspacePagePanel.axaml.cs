using Avalonia.Controls;

namespace TabTaskExplorer.App.Views;

/// <summary>新增任务管理器页面的统一骨架面板；具体页面完成后由独立面板替换。</summary>
public partial class WorkspacePagePanel : UserControl
{
    /// <summary>初始化面板。</summary>
    public WorkspacePagePanel()
    {
        this.InitializeComponent();
    }
}
