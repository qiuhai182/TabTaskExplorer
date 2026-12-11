using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Views;

/// <summary>
/// 磁盘占用矩形图画布：使用共享 <see cref="TreemapLayout"/> 生成矩形，
/// 自行绘制最多 301 个节点。控件只负责显示与指针命中，扫描、聚合和下钻仍由视图模型完成。
/// </summary>
public sealed class DiskTreemapControl : Control
{
    private static readonly IBrush[] FillBrushes =
    {
        new SolidColorBrush(Color.Parse("#2F6FED")),
        new SolidColorBrush(Color.Parse("#168C88")),
        new SolidColorBrush(Color.Parse("#7357D9")),
        new SolidColorBrush(Color.Parse("#B7791F")),
        new SolidColorBrush(Color.Parse("#357A9E")),
        new SolidColorBrush(Color.Parse("#98518C")),
        new SolidColorBrush(Color.Parse("#3C8547")),
        new SolidColorBrush(Color.Parse("#B85A3C")),
    };

    private static readonly IBrush OtherFillBrush = new SolidColorBrush(Color.Parse("#6B7280"));
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.Parse("#F7FFFFFF"));
    private static readonly IBrush SecondaryLabelBrush = new SolidColorBrush(Color.Parse("#D8FFFFFF"));
    private static readonly Pen RectangleBorderPen = new Pen(new SolidColorBrush(Color.Parse("#45FFFFFF")), 1D);
    private static readonly Pen HoverBorderPen = new Pen(Brushes.White, 2D);

    private DiskViewPanelViewModel? subscribedViewModel;
    private IReadOnlyList<TreemapRect> rectangles = Array.Empty<TreemapRect>();
    private TreemapItem? hoveredItem;
    private Point lastPointerPosition;
    private bool hasLastPointerPosition;
    private TopLevel? attachedTopLevel;

    /// <summary>创建画布并绑定数据上下文变化。</summary>
    public DiskTreemapControl()
    {
        this.ClipToBounds = true;
        this.Focusable = true;
        this.DataContextChanged += this.OnDataContextChanged;
        this.PointerMoved += this.OnPointerMoved;
        this.PointerExited += this.OnPointerExited;
        this.Tapped += this.OnTapped;
    }

    /// <summary>左键单击真实节点时请求下钻；文件由视图模型拒绝并记录原因。</summary>
    public event EventHandler<TreemapItemEventArgs>? ItemActivated;

    /// <summary>当前悬停节点；右键菜单打开时用它找回现有磁盘行。</summary>
    public TreemapItem? HoveredItem
    {
        get { return this.hoveredItem; }
    }

    /// <summary>最近一次指针位置下的节点；供右键菜单在未产生悬停事件时使用。</summary>
    public TreemapItem? ItemAtLastPointer
    {
        get { return this.hasLastPointerPosition ? this.HitTest(this.lastPointerPosition) : null; }
    }

    /// <summary>重新计算布局；控件尺寸变化会触发。</summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        this.ReloadLayout();
    }

    /// <summary>挂到窗口后监听 DPI 缩放变化；Avalonia 布局使用 DIP，缩放变化时仍主动重绘。</summary>
    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        this.attachedTopLevel = TopLevel.GetTopLevel(this);
        if (this.attachedTopLevel != null)
        {
            this.attachedTopLevel.ScalingChanged += this.OnTopLevelScalingChanged;
        }
    }

    /// <summary>离开窗口时退订 DPI 事件，避免控件泄漏。</summary>
    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        if (this.attachedTopLevel != null)
        {
            this.attachedTopLevel.ScalingChanged -= this.OnTopLevelScalingChanged;
            this.attachedTopLevel = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e)
    {
        this.ReloadLayout();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (this.subscribedViewModel != null)
        {
            this.subscribedViewModel.PropertyChanged -= this.OnViewModelPropertyChanged;
        }
        this.subscribedViewModel = this.DataContext as DiskViewPanelViewModel;
        if (this.subscribedViewModel != null)
        {
            this.subscribedViewModel.PropertyChanged += this.OnViewModelPropertyChanged;
        }
        this.hoveredItem = null;
        this.ReloadLayout();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiskViewPanelViewModel.TreemapItems)
            || e.PropertyName == nameof(DiskViewPanelViewModel.TreemapTotalSize))
        {
            this.hoveredItem = null;
            this.ReloadLayout();
        }
    }

    private void ReloadLayout()
    {
        IReadOnlyList<TreemapItem> items = this.subscribedViewModel == null
            ? Array.Empty<TreemapItem>()
            : this.subscribedViewModel.TreemapItems;
        double width = this.Bounds.Width;
        double height = this.Bounds.Height;
        if (width <= 0D || height <= 0D)
        {
            this.rectangles = Array.Empty<TreemapRect>();
            return;
        }
        this.rectangles = TreemapLayout.Squarify(items, 0D, 0D, width, height);
        this.InvalidateVisual();
    }

    /// <summary>绘制矩形、名称/大小标签和悬停边框；极小矩形只保留色块。</summary>
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        for (int index = 0; index < this.rectangles.Count; index++)
        {
            TreemapRect rectangle = this.rectangles[index];
            Rect bounds = new Rect(rectangle.X + 0.5D, rectangle.Y + 0.5D,
                Math.Max(0D, rectangle.Width - 1D), Math.Max(0D, rectangle.Height - 1D));
            if (bounds.Width <= 0D || bounds.Height <= 0D)
            {
                continue;
            }
            IBrush fill = rectangle.Item.IsOther
                ? OtherFillBrush
                : FillBrushes[Math.Abs(StablePathHash(rectangle.Item.FullPath)) % FillBrushes.Length];
            context.DrawRectangle(fill, null, bounds, 2D, 2D);
            context.DrawRectangle(null, RectangleBorderPen, bounds, 2D, 2D);

            if (bounds.Width >= 46D && bounds.Height >= 27D)
            {
                using (context.PushClip(bounds))
                {
                    double maxTextWidth = Math.Max(8D, bounds.Width - 10D);
                    FormattedText name = MakeText(rectangle.Item.Name, 12D, LabelBrush);
                    name.MaxTextWidth = maxTextWidth;
                    name.MaxLineCount = 1;
                    name.Trimming = TextTrimming.CharacterEllipsis;
                    context.DrawText(name, new Point(bounds.X + 5D, bounds.Y + 4D));
                    if (bounds.Height >= 45D && bounds.Width >= 62D)
                    {
                        string sizeText = DiskScanService.FormatSize((long)Math.Round(rectangle.Item.Size));
                        FormattedText size = MakeText(sizeText, 10.5D, SecondaryLabelBrush);
                        size.MaxTextWidth = maxTextWidth;
                        size.MaxLineCount = 1;
                        size.Trimming = TextTrimming.CharacterEllipsis;
                        context.DrawText(size, new Point(bounds.X + 5D, bounds.Y + 21D));
                    }
                }
            }

            if (object.ReferenceEquals(rectangle.Item, this.hoveredItem))
            {
                context.DrawRectangle(null, HoverBorderPen, bounds, 2D, 2D);
            }
        }
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        Point position = e.GetPosition(this);
        this.lastPointerPosition = position;
        this.hasLastPointerPosition = true;
        this.UpdateHover(position);
    }

    private void OnPointerExited(object? sender, PointerEventArgs e)
    {
        this.SetHoveredItem(null);
        this.hasLastPointerPosition = false;
        ToolTip.SetIsOpen(this, false);
    }

    private void OnTapped(object? sender, TappedEventArgs e)
    {
        TreemapItem? item = this.HitTest(e.GetPosition(this));
        if (item == null)
        {
            return;
        }
        this.Focus();
        this.SetHoveredItem(item);
        this.ItemActivated?.Invoke(this, new TreemapItemEventArgs(item));
        e.Handled = true;
    }

    /// <summary>键盘 Enter 下钻当前悬停项，Backspace 返回上一级，F5 完全重扫。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || this.subscribedViewModel == null)
        {
            return;
        }
        if (e.Key == Key.Enter && this.hoveredItem != null)
        {
            this.subscribedViewModel.DrillIntoTreemapDirectory(this.hoveredItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Back)
        {
            this.subscribedViewModel.NavigateTreemapUp();
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            this.subscribedViewModel.StartFullRefresh();
            e.Handled = true;
        }
    }

    private void UpdateHover(Point position)
    {
        TreemapItem? item = this.HitTest(position);
        if (object.ReferenceEquals(item, this.hoveredItem))
        {
            return;
        }
        this.SetHoveredItem(item);
        if (item == null || this.subscribedViewModel == null)
        {
            ToolTip.SetIsOpen(this, false);
            return;
        }
        double total = this.subscribedViewModel.TreemapTotalSize;
        double percent = total > 0D ? item.Size * 100D / total : 0D;
        string size = DiskScanService.FormatSize((long)Math.Round(item.Size));
        string text;
        if (item.IsOther)
        {
            text = "其他：" + item.AggregatedCount + " 个较小项目" + Environment.NewLine
                + "合计 " + size + "（" + percent.ToString("F2", CultureInfo.CurrentCulture) + "%）"
                + Environment.NewLine + "聚合项不可下钻、打开或复制路径";
        }
        else
        {
            string kind = item.IsDirectory ? "目录" : "文件";
            text = item.FullPath + Environment.NewLine
                + kind + " · " + size + " · 占当前层 "
                + percent.ToString("F2", CultureInfo.CurrentCulture) + "%";
        }
        ToolTip.SetTip(this, text);
        ToolTip.SetPlacement(this, PlacementMode.Pointer);
        ToolTip.SetHorizontalOffset(this, 14D);
        ToolTip.SetVerticalOffset(this, 14D);
        ToolTip.SetIsOpen(this, true);
    }

    private void SetHoveredItem(TreemapItem? item)
    {
        this.hoveredItem = item;
        this.InvalidateVisual();
    }

    private TreemapItem? HitTest(Point position)
    {
        // 后绘制的矩形通常位于上层；从后向前命中可优先选择小矩形的可见边缘。
        for (int index = this.rectangles.Count - 1; index >= 0; index--)
        {
            TreemapRect rectangle = this.rectangles[index];
            if (position.X >= rectangle.X && position.X < rectangle.Right
                && position.Y >= rectangle.Y && position.Y < rectangle.Bottom)
            {
                return rectangle.Item;
            }
        }
        return null;
    }

    private static int StablePathHash(string path)
    {
        unchecked
        {
            int hash = 17;
            foreach (char character in path ?? string.Empty)
            {
                hash = (hash * 31) + character;
            }
            return hash;
        }
    }

    private static FormattedText MakeText(string text, double fontSize, IBrush brush)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default),
            fontSize,
            brush);
    }

}

/// <summary>携带被激活矩形图节点的事件参数。</summary>
public sealed class TreemapItemEventArgs : EventArgs
{
    public TreemapItemEventArgs(TreemapItem item)
    {
        this.Item = item ?? throw new ArgumentNullException(nameof(item));
    }

    /// <summary>当前节点；可能是不可下钻的“其他”聚合项。</summary>
    public TreemapItem Item { get; }
}
