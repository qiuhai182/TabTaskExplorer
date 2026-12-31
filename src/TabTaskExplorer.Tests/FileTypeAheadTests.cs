using System;
using System.Collections.Generic;
using TabTaskExplorer.App.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>文件夹列表首字母循环定位：名称开头字母、汉字拼音首字母及末尾回绕。</summary>
public class FileTypeAheadTests
{
    [Fact]
    public void StartsWithInitial_DirectAsciiPrefix_IgnoresCaseAndLeadingSpaces()
    {
        Assert.True(PinyinInitials.StartsWithInitial("Alpha.txt", 'a'));
        Assert.True(PinyinInitials.StartsWithInitial("  Beta", 'B'));
        Assert.False(PinyinInitials.StartsWithInitial("Alpha.txt", 'b'));
        Assert.False(PinyinInitials.StartsWithInitial("My Alpha.txt", 'a'));
    }

    [Fact]
    public void StartsWithInitial_ChinesePinyin_PolyphoneAndNonPrefix()
    {
        Assert.True(PinyinInitials.StartsWithInitial("百度网盘", 'b'));
        Assert.True(PinyinInitials.StartsWithInitial("文档资料", 'w'));
        Assert.True(PinyinInitials.StartsWithInitial("重庆记录", 'c'));
        Assert.True(PinyinInitials.StartsWithInitial("重庆记录", 'z'));
        Assert.True(PinyinInitials.StartsWithInitial("我的文档", 'w'));
        Assert.False(PinyinInitials.StartsWithInitial("我的文档", 'd'));
    }

    [Fact]
    public void FindNextMatch_CyclesThroughMatchesInDisplayOrder()
    {
        List<string> names = new List<string> { "Alpha", "百度", "Beta", "笔记", "Gamma" };
        Assert.Equal(0, FileTypeAhead.FindNextMatch(names, -1, 'a', name => name));
        Assert.Equal(1, FileTypeAhead.FindNextMatch(names, 0, 'b', name => name));
        Assert.Equal(2, FileTypeAhead.FindNextMatch(names, 1, 'b', name => name));
        Assert.Equal(3, FileTypeAhead.FindNextMatch(names, 2, 'b', name => name));
        Assert.Equal(1, FileTypeAhead.FindNextMatch(names, 3, 'b', name => name));
        Assert.Equal(4, FileTypeAhead.FindNextMatch(names, 3, 'g', name => name));
        Assert.Equal(-1, FileTypeAhead.FindNextMatch(names, 0, 'x', name => name));
    }

    [Fact]
    public void FindNextMatch_EmptyList_ReturnsMinusOne()
    {
        Assert.Equal(-1, FileTypeAhead.FindNextMatch(new List<string>(), -1, 'a', name => name));
    }
}
