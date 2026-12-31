using System;
using System.Collections.Generic;
using System.Linq;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>列头临时筛选选项与匹配规则测试。</summary>
public class ColumnFilterOptionsTests
{
    [Fact]
    public void 名称列选项包含数字英文字母与拼音分组()
    {
        List<ColumnFilterOption> options = ColumnFilterOptions.GetOptions("Name", new List<FileRow>());
        Assert.Equal(new[] { "0-9", "A-H", "I-P", "Q-Z", "拼音 A-F", "拼音 G-L", "拼音 M-S", "拼音 T-Z" },
            options.Select(o => o.Label).ToArray());
    }

    [Fact]
    public void 名称区间与拼音区间匹配正确()
    {
        FileRow digit = new FileRow { DisplayName = "1num.txt" };
        FileRow alpha = new FileRow { DisplayName = "Alpha.txt" };
        FileRow baidu = new FileRow { DisplayName = "百度.txt" };
        FileRow biji = new FileRow { DisplayName = "笔记.txt" };
        Assert.True(ColumnFilterOptions.Matches(digit, "Name", "0-9"));
        Assert.False(ColumnFilterOptions.Matches(digit, "Name", "A-H"));
        Assert.True(ColumnFilterOptions.Matches(alpha, "Name", "A-H"));
        Assert.True(ColumnFilterOptions.Matches(baidu, "Name", "PyA-F"));
        Assert.True(ColumnFilterOptions.Matches(biji, "Name", "PyA-F"));
        Assert.False(ColumnFilterOptions.Matches(biji, "Name", "PyG-L"));
    }

    [Fact]
    public void 大小与类型列筛选项按维度匹配()
    {
        FileRow small = new FileRow { DisplayName = "a.txt", TypeText = "TXT 文件", LengthBytes = 12 };
        FileRow folder = new FileRow { DisplayName = "dir", TypeText = "文件夹", IsDirectory = true };
        Assert.True(ColumnFilterOptions.Matches(small, "Size", "Lt1K"));
        Assert.False(ColumnFilterOptions.Matches(small, "Size", "1K-1M"));
        Assert.False(ColumnFilterOptions.Matches(folder, "Size", "Zero"));
        Assert.True(ColumnFilterOptions.Matches(small, "Type", "TXT 文件"));
        Assert.False(ColumnFilterOptions.Matches(small, "Type", "文件夹"));
        List<ColumnFilterOption> types = ColumnFilterOptions.GetOptions("Type", new List<FileRow> { small, folder });
        Assert.Contains(types, o => o.Id == "TXT 文件");
        Assert.Contains(types, o => o.Id == "文件夹");
    }
}
