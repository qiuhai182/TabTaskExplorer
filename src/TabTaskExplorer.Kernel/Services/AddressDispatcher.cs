using System.IO;
using TabTaskExplorer.Kernel.Abstractions;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 地址栏统一分派：BrowserAddressClassifier 给出分类结果后，按 IAddressHost 实现落地。
/// 把原先在 MainWindowViewModel / WebWorkspace / LocationTabViewModel 里各写一份的 switch 合并为一处。
/// </summary>
public static class AddressDispatcher
{
    /// <summary>
    /// 分类 + 分派主流程：调用 BrowserAddressClassifier.Classify，再根据 BrowserAddressKind
    /// 走 switch 到 IAddressHost 各分支。FilePath 分支在此处统一做相对路径解析。
    /// </summary>
    /// <param name="host">宿主实现，决定各类别的最终落地行为。</param>
    /// <param name="input">地址栏原始输入。</param>
    /// <param name="newTab">true 表示"新开标签"语义；宿主可忽略（例如不支持 newTab 的 LocationTab）。</param>
    /// <returns>分类结果（与宿主拿到的是同一个 BrowserAddressResult 实例）。</returns>
    public static BrowserAddressResult Dispatch(IAddressHost host, string input, bool newTab)
    {
        ArgumentNullException.ThrowIfNull(host);

        string template = string.IsNullOrWhiteSpace(host.SearchEngineUrl)
            ? BrowserAddressClassifier.DefaultSearchEngineUrl
            : host.SearchEngineUrl;

        BrowserAddressResult classified = BrowserAddressClassifier.Classify(input, template);

        switch (classified.Kind)
        {
            case BrowserAddressKind.Command:
                host.NavigateCommand(input);
                break;

            case BrowserAddressKind.FilePath:
                string targetPath = classified.Target;
                string? basePath = host.CurrentBasePath;
                if (!string.IsNullOrEmpty(targetPath)
                    && !Path.IsPathFullyQualified(targetPath)
                    && !string.IsNullOrEmpty(basePath)
                    && Directory.Exists(basePath))
                {
                    try
                    {
                        targetPath = Path.GetFullPath(Path.Combine(basePath, targetPath));
                    }
                    catch (ArgumentException)
                    {
                        // 保持分类器给出的原始路径，由宿主的目录加载逻辑提示失败
                    }
                }
                host.NavigateFilePath(targetPath, newTab);
                break;

            case BrowserAddressKind.Url:
                if (string.IsNullOrEmpty(classified.Target)) { break; }
                host.NavigateUrl(classified.Target, newTab);
                break;

            case BrowserAddressKind.Search:
                if (string.IsNullOrEmpty(classified.Target)) { break; }
                host.NavigateSearch(classified.Target, newTab);
                break;
        }

        return classified;
    }
}
