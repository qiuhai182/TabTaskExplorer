// WinRust Copyright (c) 2026 Lemxy, MIT OR Apache-2.0；已修改为 C#。
// 算法参考 WinRust plugins/wiztree/src/main.rs 中的 squarify，并补充 Top-N 聚合、边界保护和浮点误差处理。

using System;
using System.Collections.Generic;
using System.Linq;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>矩形图中的一个文件、目录或“其他”聚合项。</summary>
public sealed class TreemapItem
{
    /// <summary>创建未初始化的矩形图项，供对象初始化器使用。</summary>
    public TreemapItem()
    {
    }

    /// <summary>创建矩形图项。</summary>
    /// <param name="id">当前层级内的稳定标识。</param>
    /// <param name="fullPath">完整路径；聚合项可没有真实路径。</param>
    /// <param name="name">显示名称。</param>
    /// <param name="isDirectory">是否为目录。</param>
    /// <param name="size">占用大小（字节或其他统一度量单位）。</param>
    public TreemapItem(string id, string fullPath, string name, bool isDirectory, double size)
    {
        this.Id = id;
        this.FullPath = fullPath;
        this.Name = name;
        this.IsDirectory = isDirectory;
        this.Size = size;
    }

    /// <summary>当前层级内的稳定标识；需要关联扫描记录时可由调用方设置为记录编号或完整路径。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>完整路径；用于悬停提示、下钻和右键操作。</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>显示名称。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>是否为目录；“其他”聚合项固定为 false，调用方应结合 <see cref="IsOther"/> 禁止下钻。</summary>
    public bool IsDirectory { get; set; }

    /// <summary>占用大小。只有有限正数参与聚合和布局。</summary>
    public double Size { get; set; }

    /// <summary>是否为被省略项的“其他”聚合；不是真实文件系统节点。</summary>
    public bool IsOther { get; set; }

    /// <summary>当前项代表的原始节点数量；普通项为 1，“其他”项为被聚合的节点数。</summary>
    public int AggregatedCount { get; set; } = 1;
}

/// <summary>矩形图项的布局结果，坐标和尺寸均使用与传入画布相同的单位。</summary>
public sealed class TreemapRect
{
    /// <summary>创建一个矩形布局结果。</summary>
    /// <param name="x">左上角 X 坐标。</param>
    /// <param name="y">左上角 Y 坐标。</param>
    /// <param name="width">宽度。</param>
    /// <param name="height">高度。</param>
    /// <param name="item">对应的矩形图项。</param>
    public TreemapRect(double x, double y, double width, double height, TreemapItem item)
    {
        this.X = x;
        this.Y = y;
        this.Width = width;
        this.Height = height;
        this.Item = item ?? throw new ArgumentNullException(nameof(item));
    }

    /// <summary>左上角 X 坐标。</summary>
    public double X { get; }

    /// <summary>左上角 Y 坐标。</summary>
    public double Y { get; }

    /// <summary>矩形宽度。</summary>
    public double Width { get; }

    /// <summary>矩形高度。</summary>
    public double Height { get; }

    /// <summary>对应的矩形图项。</summary>
    public TreemapItem Item { get; }

    /// <summary>右边界。</summary>
    public double Right => this.X + this.Width;

    /// <summary>下边界。</summary>
    public double Bottom => this.Y + this.Height;

    /// <summary>矩形面积。</summary>
    public double Area => this.Width * this.Height;
}

/// <summary>与界面框架无关的 squarified treemap 算法；桌面端和 Web 端可共享同一结果。</summary>
public static class TreemapLayout
{
    /// <summary>默认保留的最大真实项数量；此外还可能有一个“其他”聚合项。</summary>
    public const int DefaultMaxVisible = 300;

    /// <summary>“其他”项的默认显示名称。</summary>
    public const string DefaultOtherName = "其他";

    /// <summary>“其他”项未指定标识时使用的默认标识。</summary>
    public const string OtherItemId = "__treemap_other__";

    /// <summary>
    /// 按大小降序保留最多 <paramref name="maxVisible"/> 个真实项，并把其余正大小项聚合为一个“其他”项。
    /// 非有限、零和负数大小会被丢弃；返回的顶层大小总和保持不变（仅受浮点求和误差影响）。
    /// </summary>
    /// <param name="items">原始同级项。</param>
    /// <param name="maxVisible">保留的最大真实项数量；0 表示全部聚合到“其他”。</param>
    /// <param name="otherName">“其他”项名称。</param>
    /// <param name="otherFullPath">“其他”项完整路径；默认空字符串，表示没有可导航的真实路径。</param>
    /// <param name="otherId">“其他”项标识；为 null 或空白时使用 <see cref="OtherItemId"/>。若与保留项冲突会自动追加序号。</param>
    /// <returns>按大小降序排列的保留项；存在省略项时最后一项为“其他”。</returns>
    public static List<TreemapItem> AggregateTopItems(
        IEnumerable<TreemapItem> items,
        int maxVisible = DefaultMaxVisible,
        string otherName = DefaultOtherName,
        string? otherFullPath = null,
        string? otherId = null)
    {
        if (items == null)
        {
            throw new ArgumentNullException(nameof(items));
        }
        if (maxVisible < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxVisible), "保留项数量不能为负数。");
        }

        List<TreemapItem> sorted = items
            .Where(item => item != null && IsPositiveFinite(item.Size))
            .OrderByDescending(item => item.Size)
            .ToList();

        if (sorted.Count == 0)
        {
            return new List<TreemapItem>();
        }

        int retainedCount = Math.Min(maxVisible, sorted.Count);
        List<TreemapItem> result = sorted.Take(retainedCount).ToList();
        if (retainedCount == sorted.Count)
        {
            return result;
        }

        double otherSize = 0.0;
        double compensation = 0.0;
        int aggregatedCount = 0;

        // Kahan 求和：大量小文件合并成“其他”时减少累计误差。
        for (int index = retainedCount; index < sorted.Count; index++)
        {
            double value = sorted[index].Size;
            double adjusted = value - compensation;
            double next = otherSize + adjusted;
            compensation = (next - otherSize) - adjusted;
            otherSize = next;
            aggregatedCount++;
        }

        string desiredId = string.IsNullOrWhiteSpace(otherId) ? OtherItemId : otherId;
        string uniqueId = EnsureUniqueOtherId(desiredId, result);
        TreemapItem other = new TreemapItem(
            uniqueId,
            otherFullPath ?? string.Empty,
            string.IsNullOrWhiteSpace(otherName) ? DefaultOtherName : otherName,
            false,
            otherSize)
        {
            IsOther = true,
            AggregatedCount = aggregatedCount,
        };
        result.Add(other);
        return result;
    }

    /// <summary>
    /// 对正大小项执行 squarified treemap 布局。输入会按大小降序稳定排序，零、负数和非有限大小被忽略。
    /// </summary>
    /// <param name="items">待布局项；通常已由 <see cref="AggregateTopItems"/> 限制数量。</param>
    /// <param name="x">画布左上角 X。</param>
    /// <param name="y">画布左上角 Y。</param>
    /// <param name="width">画布宽度。</param>
    /// <param name="height">画布高度。</param>
    /// <returns>与输入项对应的矩形；空集合、总大小为零或画布无效时返回空列表。</returns>
    public static List<TreemapRect> Squarify(
        IEnumerable<TreemapItem> items,
        double x,
        double y,
        double width,
        double height)
    {
        if (items == null)
        {
            throw new ArgumentNullException(nameof(items));
        }

        List<TreemapItem> sorted = items
            .Where(item => item != null && IsPositiveFinite(item.Size))
            .OrderByDescending(item => item.Size)
            .ToList();

        if (sorted.Count == 0 || !IsFiniteRectangle(x, y, width, height))
        {
            return new List<TreemapRect>();
        }

        // 原点加宽高若超出 double 可表示范围，无法返回满足边界约束的坐标。
        double rightBoundary = x + width;
        double bottomBoundary = y + height;
        if (!double.IsFinite(rightBoundary) || !double.IsFinite(bottomBoundary))
        {
            return new List<TreemapRect>();
        }

        double maxSize = sorted[0].Size;
        double[] weights = new double[sorted.Count];
        double totalWeight = 0.0;
        double compensation = 0.0;

        for (int index = 0; index < sorted.Count; index++)
        {
            // 先除以最大项，避免总大小或画布面积在极端数量下溢出。
            double weight = sorted[index].Size / maxSize;
            if (weight <= 0.0 || !double.IsFinite(weight))
            {
                weight = double.Epsilon;
            }
            weights[index] = weight;

            double adjusted = weight - compensation;
            double next = totalWeight + adjusted;
            compensation = (next - totalWeight) - adjusted;
            totalWeight = next;
        }

        if (!double.IsFinite(totalWeight) || totalWeight <= 0.0)
        {
            return new List<TreemapRect>();
        }

        double maxDimension = Math.Max(width, height);
        double initialWidth = width / maxDimension;
        double initialHeight = height / maxDimension;
        double initialArea = initialWidth * initialHeight;

        // 极端长宽比可能使归一化面积下溢。此时直接按大小比例切分长条，
        // 仍是无重叠、等面积比例且填满画布的合法布局。
        if (initialArea <= 0.0 || !double.IsFinite(initialArea))
        {
            return LayoutSlices(sorted, weights, totalWeight, x, y, width, height);
        }

        List<TreemapRect> result = new List<TreemapRect>(sorted.Count);
        double remainingX = 0.0;
        double remainingY = 0.0;
        double remainingWidth = initialWidth;
        double remainingHeight = initialHeight;
        double remainingRight = initialWidth;
        double remainingBottom = initialHeight;
        double logAreaScale = Math.Log(initialArea) - Math.Log(totalWeight);
        int itemIndex = 0;

        while (itemIndex < sorted.Count)
        {
            if (remainingWidth <= 0.0 || remainingHeight <= 0.0 ||
                !double.IsFinite(remainingWidth) || !double.IsFinite(remainingHeight))
            {
                break;
            }

            bool wide = remainingWidth >= remainingHeight;
            double side = Math.Min(remainingWidth, remainingHeight);
            int rowEnd = SelectRowEnd(
                weights,
                itemIndex,
                totalWeight,
                logAreaScale,
                side);

            double rowWeight = SumWeights(weights, itemIndex, rowEnd);
            bool finalRow = rowEnd == sorted.Count;
            double stripThickness;

            if (wide)
            {
                stripThickness = finalRow
                    ? remainingWidth
                    : initialArea * (rowWeight / totalWeight) / remainingHeight;

                if (!finalRow &&
                    (!double.IsFinite(stripThickness) || stripThickness <= 0.0 || stripThickness >= remainingWidth))
                {
                    // 浮点精度导致计算出的条带无法推进时，把剩余项并入当前条带并收尾。
                    rowEnd = sorted.Count;
                    rowWeight = SumWeights(weights, itemIndex, rowEnd);
                    finalRow = true;
                    stripThickness = remainingWidth;
                }
            }
            else
            {
                stripThickness = finalRow
                    ? remainingHeight
                    : initialArea * (rowWeight / totalWeight) / remainingWidth;

                if (!finalRow &&
                    (!double.IsFinite(stripThickness) || stripThickness <= 0.0 || stripThickness >= remainingHeight))
                {
                    rowEnd = sorted.Count;
                    rowWeight = SumWeights(weights, itemIndex, rowEnd);
                    finalRow = true;
                    stripThickness = remainingHeight;
                }
            }

            if (stripThickness <= 0.0 || !double.IsFinite(stripThickness))
            {
                break;
            }

            if (wide)
            {
                double stripRight = remainingX + stripThickness;
                if (stripRight > remainingRight)
                {
                    stripRight = remainingRight;
                    stripThickness = stripRight - remainingX;
                }

                double before = 0.0;
                for (int index = itemIndex; index < rowEnd; index++)
                {
                    double after = before + weights[index];
                    double topFraction = before / rowWeight;
                    double bottomFraction = index == rowEnd - 1 ? 1.0 : after / rowWeight;
                    double itemTop = remainingY + remainingHeight * topFraction;
                    double itemBottom = remainingY + remainingHeight * bottomFraction;

                    AddRect(
                        result,
                        sorted[index],
                        MapX(remainingX, initialWidth, x, width),
                        MapY(itemTop, initialHeight, y, height),
                        MapX(stripRight, initialWidth, x, width),
                        MapY(itemBottom, initialHeight, y, height));
                    before = after;
                }

                remainingX = stripRight;
                remainingWidth = Math.Max(0.0, remainingRight - remainingX);
            }
            else
            {
                double stripBottom = remainingY + stripThickness;
                if (stripBottom > remainingBottom)
                {
                    stripBottom = remainingBottom;
                    stripThickness = stripBottom - remainingY;
                }

                double before = 0.0;
                for (int index = itemIndex; index < rowEnd; index++)
                {
                    double after = before + weights[index];
                    double leftFraction = before / rowWeight;
                    double rightFraction = index == rowEnd - 1 ? 1.0 : after / rowWeight;
                    double itemLeft = remainingX + remainingWidth * leftFraction;
                    double itemRight = remainingX + remainingWidth * rightFraction;

                    AddRect(
                        result,
                        sorted[index],
                        MapX(itemLeft, initialWidth, x, width),
                        MapY(remainingY, initialHeight, y, height),
                        MapX(itemRight, initialWidth, x, width),
                        MapY(stripBottom, initialHeight, y, height));
                    before = after;
                }

                remainingY = stripBottom;
                remainingHeight = Math.Max(0.0, remainingBottom - remainingY);
            }

            itemIndex = rowEnd;
        }

        // 正常路径会为每个项生成矩形；若极端数值仍使剩余空间失效，使用顺序条带重新布局，保证不丢项。
        if (result.Count != sorted.Count)
        {
            return LayoutSlices(sorted, weights, totalWeight, x, y, width, height);
        }

        return result;
    }

    /// <summary><see cref="Squarify"/> 的语义化别名。</summary>
    public static List<TreemapRect> Layout(
        IEnumerable<TreemapItem> items,
        double x,
        double y,
        double width,
        double height)
    {
        return Squarify(items, x, y, width, height);
    }

    private static int SelectRowEnd(
        IReadOnlyList<double> weights,
        int start,
        double totalWeight,
        double logAreaScale,
        double side)
    {
        int end = start + 1;
        double rowWeight = weights[start];
        double maxWeight = weights[start];
        double minWeight = weights[start];
        double currentWorst = WorstLog(side, logAreaScale, rowWeight, maxWeight, minWeight);

        while (end < weights.Count)
        {
            double nextRowWeight = rowWeight + weights[end];
            double nextMax = Math.Max(maxWeight, weights[end]);
            double nextMin = Math.Min(minWeight, weights[end]);
            double nextWorst = WorstLog(side, logAreaScale, nextRowWeight, nextMax, nextMin);

            if (nextWorst > currentWorst)
            {
                break;
            }

            rowWeight = nextRowWeight;
            maxWeight = nextMax;
            minWeight = nextMin;
            currentWorst = nextWorst;
            end++;
        }

        return end;
    }

    private static double WorstLog(
        double side,
        double logAreaScale,
        double rowWeight,
        double maxWeight,
        double minWeight)
    {
        // 与参考实现等价，但全程比较对数，避免 side²、面积平方在极宽/极窄区域溢出或下溢。
        // first  = log(side² * maxArea / rowArea²)
        // second = log(rowArea² / (side² * minArea))
        double logSide = Math.Log(side);
        double logRowWeight = Math.Log(rowWeight);
        double first = (2.0 * logSide) - logAreaScale + Math.Log(maxWeight) - (2.0 * logRowWeight);
        double second = logAreaScale + (2.0 * logRowWeight) - (2.0 * logSide) - Math.Log(minWeight);
        return Math.Max(first, second);
    }

    private static double SumWeights(IReadOnlyList<double> weights, int start, int end)
    {
        double sum = 0.0;
        for (int index = start; index < end; index++)
        {
            sum += weights[index];
        }
        return sum;
    }

    private static List<TreemapRect> LayoutSlices(
        IReadOnlyList<TreemapItem> items,
        IReadOnlyList<double> weights,
        double totalWeight,
        double x,
        double y,
        double width,
        double height)
    {
        List<TreemapRect> result = new List<TreemapRect>(items.Count);
        bool columns = width >= height;
        double before = 0.0;

        for (int index = 0; index < items.Count; index++)
        {
            double after = before + weights[index];
            double startFraction = before / totalWeight;
            double endFraction = index == items.Count - 1 ? 1.0 : after / totalWeight;

            if (columns)
            {
                double left = x + width * startFraction;
                double right = x + width * endFraction;
                AddRect(result, items[index], left, y, right, y + height);
            }
            else
            {
                double top = y + height * startFraction;
                double bottom = y + height * endFraction;
                AddRect(result, items[index], x, top, x + width, bottom);
            }

            before = after;
        }

        return result;
    }

    private static void AddRect(
        ICollection<TreemapRect> result,
        TreemapItem item,
        double left,
        double top,
        double right,
        double bottom)
    {
        if (right < left)
        {
            right = left;
        }
        if (bottom < top)
        {
            bottom = top;
        }

        result.Add(new TreemapRect(left, top, right - left, bottom - top, item));
    }

    private static double MapX(double normalizedX, double initialWidth, double originX, double width)
    {
        double fraction = initialWidth > 0.0 ? normalizedX / initialWidth : 0.0;
        fraction = Math.Clamp(fraction, 0.0, 1.0);
        return originX + width * fraction;
    }

    private static double MapY(double normalizedY, double initialHeight, double originY, double height)
    {
        double fraction = initialHeight > 0.0 ? normalizedY / initialHeight : 0.0;
        fraction = Math.Clamp(fraction, 0.0, 1.0);
        return originY + height * fraction;
    }

    private static string EnsureUniqueOtherId(string desiredId, List<TreemapItem> retained)
    {
        HashSet<string> existing = new HashSet<string>(
            retained.Select(item => item.Id),
            StringComparer.Ordinal);

        if (existing.Add(desiredId))
        {
            return desiredId;
        }

        for (int suffix = 2; suffix < int.MaxValue; suffix++)
        {
            string candidate = desiredId + "_" + suffix.ToString();
            if (existing.Add(candidate))
            {
                return candidate;
            }
        }

        return Guid.NewGuid().ToString("N");
    }

    private static bool IsPositiveFinite(double value)
    {
        return value > 0.0 && double.IsFinite(value);
    }

    private static bool IsFiniteRectangle(double x, double y, double width, double height)
    {
        return double.IsFinite(x) && double.IsFinite(y) &&
            double.IsFinite(width) && double.IsFinite(height) &&
            width > 0.0 && height > 0.0;
    }
}
