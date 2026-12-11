using System;
using System.Collections.Generic;
using System.Linq;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>矩形布局与 Top-N 聚合测试，对应 TR-5.1、TR-5.2。</summary>
public class TreemapLayoutTests
{
    private static readonly double[] SampleSizes = { 600.0, 300.0, 200.0, 100.0, 100.0 };

    [Fact]
    public void Squarify_EmptyZeroNegativeAndNonFiniteSizes_ReturnEmpty()
    {
        Assert.Empty(TreemapLayout.Squarify(Array.Empty<TreemapItem>(), 0, 0, 400, 300));

        List<TreemapItem> invalid = new List<TreemapItem>
        {
            Item("zero", 0),
            Item("negative", -10),
            Item("nan", double.NaN),
            Item("positive-infinity", double.PositiveInfinity),
            Item("negative-infinity", double.NegativeInfinity),
        };

        Assert.Empty(TreemapLayout.Squarify(invalid, 0, 0, 400, 300));
        Assert.Empty(TreemapLayout.Squarify(new[] { Item("zero", 0) }, 0, 0, 400, 300));
    }

    [Fact]
    public void Squarify_InvalidCanvas_ReturnEmpty()
    {
        TreemapItem[] items = { Item("only", 100) };

        Assert.Empty(TreemapLayout.Squarify(items, 0, 0, 0, 300));
        Assert.Empty(TreemapLayout.Squarify(items, 0, 0, 400, -1));
        Assert.Empty(TreemapLayout.Squarify(items, double.NaN, 0, 400, 300));
        Assert.Empty(TreemapLayout.Squarify(items, 0, 0, double.PositiveInfinity, 300));
    }

    [Fact]
    public void Squarify_SingleItem_FillsGivenBoundsAndKeepsMetadata()
    {
        TreemapItem item = new TreemapItem("file-1", @"C:\data\big.bin", "big.bin", false, 123);

        List<TreemapRect> rectangles = TreemapLayout.Squarify(new[] { item }, 10, 20, 400, 300);

        TreemapRect rectangle = Assert.Single(rectangles);
        Assert.Same(item, rectangle.Item);
        Assert.Equal("file-1", rectangle.Item.Id);
        Assert.Equal(@"C:\data\big.bin", rectangle.Item.FullPath);
        Assert.Equal("big.bin", rectangle.Item.Name);
        Assert.False(rectangle.Item.IsDirectory);
        Assert.Equal(10, rectangle.X, 9);
        Assert.Equal(20, rectangle.Y, 9);
        Assert.Equal(400, rectangle.Width, 9);
        Assert.Equal(300, rectangle.Height, 9);
        Assert.Equal(410, rectangle.Right, 9);
        Assert.Equal(320, rectangle.Bottom, 9);
        Assert.Equal(120000, rectangle.Area, 6);
    }

    [Fact]
    public void Squarify_MultipleItems_SortsBySizeAndPreservesAreaRatios()
    {
        List<TreemapItem> items = SampleSizes
            .Select((size, index) => Item("item-" + index, size))
            .Reverse()
            .ToList();
        items.Add(Item("ignored-zero", 0));

        List<TreemapRect> rectangles = TreemapLayout.Squarify(items, 0, 0, 400, 300);

        Assert.Equal(SampleSizes.Length, rectangles.Count);
        Assert.Equal(
            new[] { "item-0", "item-1", "item-2" },
            rectangles.Take(3).Select(rectangle => rectangle.Item.Id).ToArray());
        Assert.Equal(
            new[] { "item-3", "item-4" },
            rectangles.Skip(3).Select(rectangle => rectangle.Item.Id).OrderBy(id => id).ToArray());
        AssertLayoutValid(rectangles, rectangles.Select(rectangle => rectangle.Item).ToList(), 0, 0, 400, 300);
    }

    [Theory]
    [InlineData(1_000_000.0, 1.0)]
    [InlineData(1.0, 1_000_000.0)]
    [InlineData(1_000_000_000.0, 0.001)]
    [InlineData(0.001, 1_000_000_000.0)]
    public void Squarify_ExtremelyWideOrNarrowCanvas_StaysInBoundsAndKeepsAreas(double width, double height)
    {
        List<TreemapItem> items = SampleSizes.Select((size, index) => Item("item-" + index, size)).ToList();
        double x = 13.0;
        double y = -7.0;

        List<TreemapRect> rectangles = TreemapLayout.Squarify(items, x, y, width, height);

        Assert.Equal(items.Count, rectangles.Count);
        AssertLayoutValid(rectangles, items, x, y, width, height, areaRelativeTolerance: 1e-7);
        Assert.All(rectangles, rectangle => Assert.True(rectangle.Width > 0 && rectangle.Height > 0));
    }

    [Fact]
    public void AggregateTopItems_DefaultLimitKeeps300LargestAndAggregatesRemaining()
    {
        List<TreemapItem> items = Enumerable.Range(0, 305)
            .Select(index => Item("item-" + index, index + 1.0))
            .ToList();
        items.Add(Item("zero", 0));
        items.Add(Item("negative", -5));

        List<TreemapItem> aggregated = TreemapLayout.AggregateTopItems(items);

        Assert.Equal(TreemapLayout.DefaultMaxVisible, 300);
        Assert.Equal(301, aggregated.Count);
        Assert.Equal("item-304", aggregated[0].Id);
        Assert.Equal("item-5", aggregated[299].Id);
        Assert.Same(items[304], aggregated[0]);
        Assert.Same(items[5], aggregated[299]);

        TreemapItem other = aggregated[300];
        Assert.True(other.IsOther);
        Assert.False(other.IsDirectory);
        Assert.Equal(5, other.AggregatedCount);
        Assert.Equal(15.0, other.Size, 9);
        Assert.Equal(TreemapLayout.DefaultOtherName, other.Name);
        Assert.Equal(TreemapLayout.OtherItemId, other.Id);
        Assert.Equal(string.Empty, other.FullPath);

        double originalTotal = Enumerable.Range(1, 305).Sum(value => (double)value);
        AssertSizeTotalPreserved(items, aggregated, originalTotal);
    }

    [Fact]
    public void AggregateTopItems_CustomOtherMetadataAndLimit_AreApplied()
    {
        List<TreemapItem> items = new List<TreemapItem>
        {
            Item("small-1", 10),
            Item("large", 100),
            Item("small-2", 20),
            Item("small-3", 30),
        };

        List<TreemapItem> aggregated = TreemapLayout.AggregateTopItems(
            items,
            maxVisible: 2,
            otherName: "其余 2 项",
            otherFullPath: @"C:\root",
            otherId: "remaining");

        Assert.Equal(3, aggregated.Count);
        Assert.Equal("large", aggregated[0].Id);
        Assert.Equal("small-3", aggregated[1].Id);
        TreemapItem other = aggregated[2];
        Assert.Equal("remaining", other.Id);
        Assert.Equal("其余 2 项", other.Name);
        Assert.Equal(@"C:\root", other.FullPath);
        Assert.Equal(2, other.AggregatedCount);
        Assert.Equal(30.0, other.Size, 9);

        List<TreemapItem> atLimit = TreemapLayout.AggregateTopItems(items.Take(2), maxVisible: 2);
        Assert.Equal(2, atLimit.Count);
        Assert.DoesNotContain(atLimit, item => item.IsOther);
    }

    [Fact]
    public void AggregateTopItems_ManySmallItems_DoesNotLoseTotalSize()
    {
        List<TreemapItem> items = new List<TreemapItem> { Item("largest", 1_000_000_000_000.0) };
        for (int index = 0; index < 5000; index++)
        {
            items.Add(Item("small-" + index, (index % 97) + 1.0));
        }

        double expectedTotal = items.Sum(item => item.Size);
        List<TreemapItem> aggregated = TreemapLayout.AggregateTopItems(items, maxVisible: 300);

        Assert.Equal(301, aggregated.Count);
        AssertSizeTotalPreserved(items, aggregated, expectedTotal, relativeTolerance: 1e-12);
        Assert.Equal(
            aggregated.Skip(300).Sum(item => item.AggregatedCount),
            aggregated[300].AggregatedCount);
    }

    [Fact]
    public void AggregatedItems_Squarify_LaysOutTop300PlusOtherAndFillsCanvas()
    {
        List<TreemapItem> items = Enumerable.Range(0, 320)
            .Select(index => Item("item-" + index, 1000.0 + ((index * 37) % 1000)))
            .ToList();
        List<TreemapItem> aggregated = TreemapLayout.AggregateTopItems(items);

        List<TreemapRect> rectangles = TreemapLayout.Squarify(aggregated, 5, 8, 800, 600);

        Assert.Equal(301, rectangles.Count);
        Assert.Contains(rectangles, rectangle => ReferenceEquals(rectangle.Item, aggregated[0]));
        Assert.Contains(rectangles, rectangle => ReferenceEquals(rectangle.Item, aggregated[^1]) && rectangle.Item.IsOther);
        AssertLayoutValid(rectangles, aggregated, 5, 8, 800, 600, areaRelativeTolerance: 1e-8);
    }

    [Fact]
    public void AggregateTopItems_ZeroLimit_AggregatesEverything()
    {
        List<TreemapItem> items = new List<TreemapItem>
        {
            Item("a", 10),
            Item("b", 20),
            Item("zero", 0),
        };

        List<TreemapItem> aggregated = TreemapLayout.AggregateTopItems(items, maxVisible: 0);

        TreemapItem other = Assert.Single(aggregated);
        Assert.True(other.IsOther);
        Assert.Equal(2, other.AggregatedCount);
        Assert.Equal(30.0, other.Size, 9);
    }

    private static TreemapItem Item(string id, double size)
    {
        return new TreemapItem(id, "C:\\" + id, id, false, size);
    }

    private static void AssertSizeTotalPreserved(
        IEnumerable<TreemapItem> original,
        IReadOnlyList<TreemapItem> aggregated,
        double? expectedTotal = null,
        double relativeTolerance = 1e-12)
    {
        double expected = expectedTotal ?? original
            .Where(item => item.Size > 0 && double.IsFinite(item.Size))
            .Sum(item => item.Size);
        double actual = aggregated.Sum(item => item.Size);
        double tolerance = Math.Max(1e-9, Math.Abs(expected) * relativeTolerance);

        Assert.True(
            Math.Abs(expected - actual) <= tolerance,
            $"聚合前后总大小不一致：expected={expected:R}, actual={actual:R}, tolerance={tolerance:R}");
    }

    private static void AssertLayoutValid(
        IReadOnlyList<TreemapRect> rectangles,
        IReadOnlyList<TreemapItem> expectedItems,
        double x,
        double y,
        double width,
        double height,
        double areaRelativeTolerance = 1e-7)
    {
        const double geometryTolerance = 1e-7;
        double expectedRight = x + width;
        double expectedBottom = y + height;
        double totalSize = expectedItems.Sum(item => item.Size);
        double canvasArea = width * height;

        Assert.Equal(expectedItems.Count, rectangles.Count);
        Assert.Equal(
            expectedItems.Select(item => item.Id).OrderBy(id => id, StringComparer.Ordinal),
            rectangles.Select(rectangle => rectangle.Item.Id).OrderBy(id => id, StringComparer.Ordinal));

        foreach (TreemapRect rectangle in rectangles)
        {
            Assert.True(double.IsFinite(rectangle.X) && double.IsFinite(rectangle.Y));
            Assert.True(double.IsFinite(rectangle.Width) && double.IsFinite(rectangle.Height));
            Assert.True(rectangle.Width >= 0 && rectangle.Height >= 0);
            Assert.True(rectangle.X >= x - geometryTolerance, $"左边界越界：{rectangle.X} < {x}");
            Assert.True(rectangle.Y >= y - geometryTolerance, $"上边界越界：{rectangle.Y} < {y}");
            Assert.True(rectangle.Right <= expectedRight + geometryTolerance, $"右边界越界：{rectangle.Right} > {expectedRight}");
            Assert.True(rectangle.Bottom <= expectedBottom + geometryTolerance, $"下边界越界：{rectangle.Bottom} > {expectedBottom}");

            double expectedArea = canvasArea * rectangle.Item.Size / totalSize;
            double areaTolerance = Math.Max(1e-6, Math.Abs(expectedArea) * areaRelativeTolerance);
            Assert.True(
                Math.Abs(rectangle.Area - expectedArea) <= areaTolerance,
                $"项 {rectangle.Item.Id} 的面积比例错误：expected={expectedArea:R}, actual={rectangle.Area:R}, tolerance={areaTolerance:R}");
        }

        double actualArea = rectangles.Sum(rectangle => rectangle.Area);
        double totalAreaTolerance = Math.Max(1e-5, canvasArea * 1e-9);
        Assert.True(
            Math.Abs(actualArea - canvasArea) <= totalAreaTolerance,
            $"矩形总面积应等于画布面积：expected={canvasArea:R}, actual={actualArea:R}, tolerance={totalAreaTolerance:R}");

        for (int first = 0; first < rectangles.Count; first++)
        {
            for (int second = first + 1; second < rectangles.Count; second++)
            {
                TreemapRect a = rectangles[first];
                TreemapRect b = rectangles[second];
                double overlapWidth = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
                double overlapHeight = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);

                Assert.False(
                    overlapWidth > geometryTolerance && overlapHeight > geometryTolerance,
                    $"矩形 {a.Item.Id} 与 {b.Item.Id} 重叠：overlapWidth={overlapWidth:R}, overlapHeight={overlapHeight:R}");
            }
        }
    }
}
