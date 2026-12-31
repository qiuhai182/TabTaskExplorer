using System;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>
/// 原生资源管理器右键菜单的分组顺序判定：把含义近似的项排在一起，
/// 依次遵循「打开类 → Git/SVN/Tortoise → 工具类 → 新建 → 权限/属性/管理 → 其它」，
/// 本程序的 TabTaskExplorer 子菜单始终由弹窗层追加在最后。
/// 只按显示文字分类，不改动外壳分配的命令编号，保证选择后仍能唤起正确动词。
/// </summary>
internal static class NativeMenuGrouping
{
    /// <summary>打开类（含通过 … 打开、Open Git Bash here、用 VS Code 打开等）。</summary>
    private const int GroupOpen = 0;

    /// <summary>Git / SVN / Tortoise 等版本控制类。</summary>
    private const int GroupVersionControl = 1;

    /// <summary>WinMerge / WizTree / 右键菜单管理等第三方工具类。</summary>
    private const int GroupTools = 2;

    /// <summary>新建类。</summary>
    private const int GroupNew = 3;

    /// <summary>授予访问权限 / 属性 / 常规管理类。</summary>
    private const int GroupPermissionsAndProperties = 4;

    /// <summary>其余未分类项。</summary>
    private const int GroupOther = 5;

    /// <summary>返回菜单项所属分组序号（数字越小越靠前）。</summary>
    /// <param name="text">菜单项显示文字，可为空。</param>
    /// <returns>分组序号。</returns>
    public static int GetGroupOrder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return GroupOther;
        }
        string lower = text!.Trim().ToLowerInvariant();
        if (ContainsAny(lower, "打开", "open ", "open\t", "openfile", "opengitbash", "编辑", "edit",
            "预览", "preview", "播放", "play", "查看", "view"))
        {
            return GroupOpen;
        }
        if (ContainsAny(lower, "winmerge", "wiztree", "右键菜单管理", "contextmenu", "beyond compare",
            "7-zip", "winrar", "notepad++", "powershell", "cmd", "终端", "hash", "校验",
            "复制路径", "copy as path", "everything", "total commander", "directory opus"))
        {
            return GroupTools;
        }
        if (ContainsAny(lower, "git", "svn", "tortoise", "提交", "更新", "拉取", "推送", "差异",
            "版本库", "版本控制", "合并", "commit", "checkout", "pull", "push", "diff", "blame",
            "revert", "stash", "branch", "sync", "log"))
        {
            return GroupVersionControl;
        }
        if (ContainsAny(lower, "新建", "new"))
        {
            return GroupNew;
        }
        if (ContainsAny(lower, "授予访问权限", "属性", "properties", "权限", "管理", "重命名",
            "删除", "复制", "剪切", "粘贴", "压缩", "解压", "共享", "发送到", "固定", "快捷方式",
            "rename", "delete", "copy", "cut", "paste", "share", "pin", "compress", "extract"))
        {
            return GroupPermissionsAndProperties;
        }
        return GroupOther;
    }

    /// <summary>返回分组的自然中文名称，用于程序行为日志。</summary>
    /// <param name="group">分组序号。</param>
    /// <returns>分组名称。</returns>
    public static string DescribeGroup(int group)
    {
        if (group == GroupOpen) { return "打开类"; }
        if (group == GroupVersionControl) { return "Git/SVN/Tortoise"; }
        if (group == GroupTools) { return "工具类"; }
        if (group == GroupNew) { return "新建"; }
        if (group == GroupPermissionsAndProperties) { return "权限/属性/管理"; }
        return "其它";
    }

    /// <summary>忽略大小写判断是否包含任一关键词（统一去掉首尾空格后比较）。</summary>
    private static bool ContainsAny(string lower, params string[] keywords)
    {
        for (int index = 0; index < keywords.Length; index++)
        {
            if (lower.Contains(keywords[index], StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
