using System;
using System.Collections.Generic;
using TabTaskExplorer.Platform.Windows;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>原生右键菜单分组自然排序测试：含义近似的项归为同组，并按资源管理器习惯排列。</summary>
public class NativeMenuGroupingTests
{
    [Fact]
    public void 常见菜单项按打开到属性的自然顺序分组()
    {
        Assert.True(NativeMenuGrouping.GetGroupOrder("通过 Code 打开")
            < NativeMenuGrouping.GetGroupOrder("新建文件夹(N)"));
        Assert.Equal(NativeMenuGrouping.GetGroupOrder("通过 Code 打开"),
            NativeMenuGrouping.GetGroupOrder("Open Git Bash here"));
        Assert.Equal(NativeMenuGrouping.GetGroupOrder("用 VS Code 打开"),
            NativeMenuGrouping.GetGroupOrder("Open Git Bash here"));
        Assert.True(NativeMenuGrouping.GetGroupOrder("Open Git Bash here")
            < NativeMenuGrouping.GetGroupOrder("TortoiseGit(C)"));
        Assert.True(NativeMenuGrouping.GetGroupOrder("TortoiseGit(C)")
            < NativeMenuGrouping.GetGroupOrder("WinMerge"));
        Assert.Equal(NativeMenuGrouping.GetGroupOrder("WinMerge"),
            NativeMenuGrouping.GetGroupOrder("WizTree"));
        Assert.True(NativeMenuGrouping.GetGroupOrder("WizTree")
            < NativeMenuGrouping.GetGroupOrder("新建文件夹(N)"));
        Assert.True(NativeMenuGrouping.GetGroupOrder("新建文件夹(N)")
            < NativeMenuGrouping.GetGroupOrder("授予访问权限"));
        Assert.Equal(NativeMenuGrouping.GetGroupOrder("授予访问权限"),
            NativeMenuGrouping.GetGroupOrder("属性"));
        Assert.Equal(NativeMenuGrouping.GetGroupOrder("授予访问权限"),
            NativeMenuGrouping.GetGroupOrder("属性"));
        Assert.True(NativeMenuGrouping.GetGroupOrder("右键菜单管理")
            < NativeMenuGrouping.GetGroupOrder("新建文件夹(N)"));
    }

    [Fact]
    public void 分组名称与日志描述一致()
    {
        Assert.Equal("打开类", NativeMenuGrouping.DescribeGroup(NativeMenuGrouping.GetGroupOrder("打开")));
        Assert.Equal("新建", NativeMenuGrouping.DescribeGroup(NativeMenuGrouping.GetGroupOrder("新建文件夹(N)")));
        Assert.Equal("权限/属性/管理", NativeMenuGrouping.DescribeGroup(NativeMenuGrouping.GetGroupOrder("属性")));
    }
}
