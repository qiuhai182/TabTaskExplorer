namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>
/// 地址栏执行宿主：BrowserAddressClassifier 给出分类结果后，宿主负责按自身产品形态落地。
/// 桌面端（带 WebView2，同标签目录↔网页切换）与独立工作区（无 WebView2，网页交给外部浏览器）
/// 各自实现本接口，共用 AddressDispatcher 的分类 + 分派主干。
/// </summary>
public interface IAddressHost
{
    /// <summary>搜索引擎模板（null 或空则用 BrowserAddressClassifier.DefaultSearchEngineUrl）。</summary>
    string? SearchEngineUrl { get; }

    /// <summary>
    /// 用于相对路径解析的当前目录（null 或空表示跳过相对路径解析、直接用分类器给出的路径）。
    /// </summary>
    string? CurrentBasePath { get; }

    /// <summary>FilePath 分类结果落地。</summary>
    /// <param name="normalizedPath">经 AddressDispatcher 规范化（含相对路径解析）后的路径。</param>
    /// <param name="newTab">true 表示新开标签，false 表示当前标签导航。</param>
    void NavigateFilePath(string normalizedPath, bool newTab);

    /// <summary>Command 分类结果落地：系统外壳启动，保持当前标签不变。</summary>
    /// <param name="rawInput">用户原始输入（命令可能含参数，如 "notepad D:\\file.txt"）。</param>
    void NavigateCommand(string rawInput);

    /// <summary>Url 分类结果落地。</summary>
    void NavigateUrl(string url, bool newTab);

    /// <summary>Search 分类结果落地（搜索 URL 已由分类器用搜索引擎模板拼好）。</summary>
    void NavigateSearch(string searchUrl, bool newTab);
}
