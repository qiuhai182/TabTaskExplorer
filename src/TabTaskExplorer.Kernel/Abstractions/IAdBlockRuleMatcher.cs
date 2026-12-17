namespace TabTaskExplorer.Kernel.Abstractions;

/// <summary>广告与元素隐藏规则匹配器：请求层拦截 + 页面元素隐藏。</summary>
public interface IAdBlockRuleMatcher
{
    /// <summary>已加载的规则数量。</summary>
    int RuleCount { get; }

    /// <summary>判断指定 URL 的指定资源类型是否应被拦截。</summary>
    /// <param name="url">完整请求地址。</param>
    /// <param name="resourceType">资源类型：image / script / stylesheet / xhr / sub_frame / media / font / other / document。</param>
    bool IsBlocked(string url, string resourceType);

    /// <summary>返回指定页面需要隐藏的元素选择器列表。</summary>
    /// <param name="pageUrl">当前页面地址。</param>
    IReadOnlyList<string> GetElementHideSelectors(string pageUrl);
}
