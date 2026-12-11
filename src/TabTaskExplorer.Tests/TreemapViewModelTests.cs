using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Abstractions;
using TabTaskExplorer.Kernel.Models;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>DiskRow 到矩形图节点的大小映射、Top-N 聚合与下钻/返回测试。</summary>
public class TreemapViewModelTests
{
    [Fact]
    public void BuildTreemapMapping_UsesSizeBytesNotDisplayTextAndKeepsDirectories()
    {
        DiskRow directory = Row(@"C:\root\dir", "dir", true, 2048);
        directory.SizeText = "9.99 GB / 10 GB";
        DiskRow file = Row(@"C:\root\file.bin", "file.bin", false, 512);
        file.SizeText = "错误的显示文本";
        DiskRow empty = Row(@"C:\root\empty", "empty", true, 0);
        empty.IsPendingSize = true;

        DiskViewPanelViewModel.DiskTreemapMapping mapping = DiskViewPanelViewModel.BuildTreemapMapping(
            new[] { directory, file, empty }, TreemapLayout.DefaultMaxVisible);

        Assert.Equal(3, mapping.SourceCount);
        Assert.Equal(2, mapping.PositiveCount);
        Assert.Equal(1, mapping.PendingCount);
        Assert.Equal(2560D, mapping.TotalSize, 9);
        Assert.Equal(2, mapping.Items.Count);
        TreemapItem mappedDirectory = Assert.Single(mapping.Items, item => item.FullPath == directory.FullPath);
        Assert.True(mappedDirectory.IsDirectory);
        Assert.Equal(2048D, mappedDirectory.Size);
        Assert.Equal(directory.FullPath, mappedDirectory.Id);
        Assert.Equal("dir", mappedDirectory.Name);
        TreemapItem mappedFile = Assert.Single(mapping.Items, item => item.FullPath == file.FullPath);
        Assert.False(mappedFile.IsDirectory);
        Assert.Equal(512D, mappedFile.Size);
        Assert.DoesNotContain(mapping.Items, item => item.FullPath == empty.FullPath);
    }

    [Fact]
    public void BuildTreemapMapping_MoreThan300_AggregatesRemainingWithoutLosingSize()
    {
        List<DiskRow> rows = Enumerable.Range(0, 305)
            .Select(index => Row(@"C:\root\item-" + index, "item-" + index, false, index + 1))
            .ToList();
        rows.Add(Row(@"C:\root\zero", "zero", false, 0));

        DiskViewPanelViewModel.DiskTreemapMapping mapping = DiskViewPanelViewModel.BuildTreemapMapping(rows);

        Assert.Equal(306, mapping.SourceCount);
        Assert.Equal(305, mapping.PositiveCount);
        Assert.Equal(301, mapping.Items.Count);
        Assert.Equal(300, mapping.Items.Count(item => !item.IsOther));
        TreemapItem other = mapping.Items[300];
        Assert.True(other.IsOther);
        Assert.Equal(5, other.AggregatedCount);
        Assert.Equal(15D, other.Size, 9);
        Assert.False(other.IsDirectory);
        Assert.Equal(
            rows.Where(row => row.SizeBytes > 0).Sum(row => (double)row.SizeBytes),
            mapping.Items.Sum(item => item.Size),
            6);
    }

    [Fact]
    public void DrillAndNavigateUp_FollowRealDirectoryAndRejectOtherAndFiles()
    {
        using TestContext context = new TestContext();
        DiskViewPanelViewModel viewModel = context.ViewModel;
        DiskRow rootDirectory = Row(@"C:\root\parent", "parent", true, 1000);
        DiskRow childFile = Row(@"C:\root\parent\child.bin", "child.bin", false, 400);
        rootDirectory.Children.Add(childFile);
        viewModel.Rows.Add(rootDirectory);
        viewModel.InitializeViewMode(true);

        TreemapItem other = new TreemapItem("other", @"C:\root\parent", "其他", false, 100)
        {
            IsOther = true,
            AggregatedCount = 4,
        };
        Assert.False(viewModel.DrillIntoTreemapDirectory(other, false));

        TreemapItem fileItem = new TreemapItem(childFile.FullPath, childFile.FullPath,
            childFile.Name, false, childFile.SizeBytes);
        Assert.False(viewModel.DrillIntoTreemapDirectory(fileItem, false));

        TreemapItem directoryItem = new TreemapItem(rootDirectory.FullPath, rootDirectory.FullPath,
            rootDirectory.Name, true, rootDirectory.SizeBytes);
        Assert.True(viewModel.DrillIntoTreemapDirectory(directoryItem, false));
        Assert.Equal(rootDirectory.FullPath, viewModel.TreemapDisplayPath);
        Assert.Equal(childFile.FullPath, Assert.Single(viewModel.TreemapItems).FullPath);
        Assert.True(viewModel.TreemapCanGoUp);

        viewModel.NavigateTreemapUp();
        Assert.Equal("此电脑", viewModel.TreemapDisplayPath);
        Assert.Equal(rootDirectory.FullPath, Assert.Single(viewModel.TreemapItems).FullPath);
        Assert.Empty(viewModel.Rows.Where(row => row.Level > 0));
        Assert.False(rootDirectory.IsExpanded);
    }

    [Fact]
    public void AppSettings_OldJsonWithoutDiskShowTreemap_DefaultsToList()
    {
        AppSettings settings = JsonSerializer.Deserialize<AppSettings>("{\"ShowFileExtensions\":false}")!;

        Assert.False(settings.DiskShowTreemap);
        Assert.False(new AppSettings().DiskShowTreemap);
    }

    private static DiskRow Row(string path, string name, bool isDirectory, long size)
    {
        return new DiskRow
        {
            FullPath = path,
            Name = name,
            IsDirectory = isDirectory,
            EntryTypeText = isDirectory ? "目录" : "文件",
            SizeBytes = size,
            SizeText = DiskScanService.FormatSize(size),
        };
    }

    private sealed class TestContext : IDisposable
    {
        public TestContext()
        {
            this.Provider = new EmptyDiskUsageProvider();
            this.ScanService = new DiskScanService(this.Provider);
            this.ViewModel = new DiskViewPanelViewModel(
                this.Provider,
                this.ScanService,
                new DefaultFileSystemProvider());
        }

        public EmptyDiskUsageProvider Provider { get; }

        public DiskScanService ScanService { get; }

        public DiskViewPanelViewModel ViewModel { get; }

        public void Dispose()
        {
            this.ViewModel.Close();
        }
    }

    private sealed class EmptyDiskUsageProvider : IDiskUsageProvider
    {
        public IReadOnlyList<DiskEntry> GetTopLevelEntries(string rootPath)
        {
            return Array.Empty<DiskEntry>();
        }

        public long ComputeSize(string path, CancellationToken cancellationToken,
            Action<long>? onProgress = null, DiskUsageSnapshot? snapshot = null, bool forceFull = false)
        {
            return 0;
        }
    }
}
