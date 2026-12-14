using System.Runtime.Versioning;

namespace TabTaskExplorer.Platform.Windows;

/// <summary>
/// 原生外壳菜单的 QueryContextMenu 标志决策：独立出来便于回归测试，避免标志位被误删后
/// 扩展项、重命名或 Shift 扩展动词与资源管理器不一致。
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsShellMenuQueryFlags
{
    private const uint Normal = 0x00000000;
    private const uint Explore = 0x00000004;
    private const uint CanRename = 0x00000010;
    private const uint ItemMenu = 0x00000080;
    private const uint ExtendedVerbs = 0x00000100;

    /// <summary>按落点与修饰键计算 QueryContextMenu 标志。</summary>
    public static uint Resolve(bool isBackground, bool canRename, bool extendedVerbs)
    {
        uint flags = Normal | Explore;
        if (!isBackground)
        {
            flags |= ItemMenu;
            if (canRename)
            {
                flags |= CanRename;
            }
        }
        if (extendedVerbs)
        {
            flags |= ExtendedVerbs;
        }
        return flags;
    }
}
