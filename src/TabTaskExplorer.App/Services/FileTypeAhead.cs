using System;
using System.Collections.Generic;

namespace TabTaskExplorer.App.Services;

/// <summary>
/// 文件夹列表首字母循环定位：按当前显示顺序从上往下找下一个名称开头字母或拼音首字母匹配的项，
/// 到末尾后回到头部继续；每次按键只推进一个匹配项。
/// </summary>
public static class FileTypeAhead
{
    /// <summary>
    /// 计算从当前行之后的下一个匹配项序号；currentIndex 小于 0 时从 0 开始。
    /// 找不到匹配项返回 -1。
    /// </summary>
    public static int FindNextMatch<T>(IReadOnlyList<T> items, int currentIndex, char letter,
        Func<T, string?> nameSelector)
    {
        if (items == null || items.Count == 0 || letter == '\0' || nameSelector == null)
        {
            return -1;
        }
        int count = items.Count;
        int start = currentIndex < 0 ? 0 : (currentIndex + 1) % count;
        for (int step = 0; step < count; step++)
        {
            int index = (start + step) % count;
            if (PinyinInitials.StartsWithInitial(nameSelector(items[index]), letter))
            {
                return index;
            }
        }
        return -1;
    }
}
