using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.App.ViewModels;

namespace TabTaskExplorer.App.Views;

/// <summary>
/// 文件缩略图显示控件：命中缓存或异步生成成功时显示真实缩略图，
/// 未命中、目录、远程文件或生成失败时回退到原有的类型图标，保证列表滚动时布局不跳动。
/// </summary>
public class ThumbnailView : Panel
{
    /// <summary>图标分类键，取值见 <see cref="FileIconCatalog"/>。</summary>
    public static readonly StyledProperty<string> CategoryProperty =
        AvaloniaProperty.Register<ThumbnailView, string>(nameof(Category), FileIconCatalog.File);

    /// <summary>强调色（十六进制）；留空时使用分类默认色。</summary>
    public static readonly StyledProperty<string> AccentColorProperty =
        AvaloniaProperty.Register<ThumbnailView, string>(nameof(AccentColor), string.Empty);

    private readonly Image image;

    private readonly FileTypeIcon icon;

    private CancellationTokenSource? loadCancellation;

    private Bitmap? currentBitmap;

    private string currentPath = string.Empty;

    private int generation;

    private int requestedTier;

    private double measuredSize;

    public ThumbnailView()
    {
        this.image = new Image();
        this.image.Stretch = Avalonia.Media.Stretch.Uniform;
        this.image.IsVisible = false;
        this.icon = new FileTypeIcon();
        this.Children.Add(this.image);
        this.Children.Add(this.icon);
        this.DataContextChanged += delegate
        {
            this.RequestThumbnail();
        };
        this.AttachedToVisualTree += delegate
        {
            this.RequestThumbnail();
        };
        this.DetachedFromVisualTree += delegate
        {
            this.Release();
        };
        this.LayoutUpdated += delegate
        {
            this.CheckSize();
        };
    }

    /// <summary>图标分类键。</summary>
    public string Category
    {
        get { return this.GetValue(CategoryProperty); }
        set { this.SetValue(CategoryProperty, value); }
    }

    /// <summary>强调色。</summary>
    public string AccentColor
    {
        get { return this.GetValue(AccentColorProperty); }
        set { this.SetValue(AccentColorProperty, value); }
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CategoryProperty)
        {
            this.icon.Category = this.Category;
        }
        else if (change.Property == AccentColorProperty)
        {
            this.icon.AccentColor = this.AccentColor;
        }
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsNaN(this.Width) || this.Width <= 0 ? 16.0 : this.Width;
        double height = double.IsNaN(this.Height) || this.Height <= 0 ? 16.0 : this.Height;
        double maxSide = Math.Max(width, height);
        Size size = new Size(maxSide, maxSide);
        // 按缩略图真实宽高比收紧控件占位：图片按原比例填满格子，不留大块空白，也不裁切
        if (this.currentBitmap != null)
        {
            PixelSize pixelSize = this.currentBitmap.PixelSize;
            if (pixelSize.Width > 0 && pixelSize.Height > 0)
            {
                double ratio = (double)pixelSize.Width / pixelSize.Height;
                size = ratio >= 1.0
                    ? new Size(maxSide, maxSide / ratio)
                    : new Size(maxSide * ratio, maxSide);
            }
        }
        this.image.Measure(size);
        this.icon.Measure(size);
        return size;
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        Rect rect = new Rect(0, 0, finalSize.Width, finalSize.Height);
        this.image.Arrange(rect);
        this.icon.Arrange(rect);
        return finalSize;
    }

    private void CheckSize()
    {
        // 以 Width/Height 名义尺寸为准：位图按宽高比收紧 Bounds 后，侧长不应随之变小而降级到低清档
        double width = double.IsNaN(this.Width) || this.Width <= 0 ? this.Bounds.Width : this.Width;
        double height = double.IsNaN(this.Height) || this.Height <= 0 ? this.Bounds.Height : this.Height;
        double side = Math.Max(width, height);
        if (side <= 0)
        {
            return;
        }
        if (Math.Abs(side - this.measuredSize) < 0.5)
        {
            return;
        }
        this.measuredSize = side;
        int tier = ThumbnailService.ResolveTier(side);
        if (tier != this.requestedTier)
        {
            this.RequestThumbnail();
        }
    }

    private void RequestThumbnail()
    {
        FileRow? row = this.DataContext as FileRow;
        this.loadCancellation?.Cancel();
        this.loadCancellation = null;
        if (row == null || row.IsDirectory || string.IsNullOrEmpty(row.FullPath))
        {
            this.ShowIcon();
            return;
        }
        double side = this.measuredSize;
        if (side <= 0)
        {
            side = Math.Max(
                double.IsNaN(this.Width) || this.Width <= 0 ? 0.0 : this.Width,
                double.IsNaN(this.Height) || this.Height <= 0 ? 0.0 : this.Height);
        }
        if (side <= 0)
        {
            side = this.Bounds.Width > 0 ? this.Bounds.Width : 96.0;
        }
        int tier = ThumbnailService.ResolveTier(side);
        this.requestedTier = tier;
        if (string.Equals(this.currentPath, row.FullPath, StringComparison.Ordinal) && this.currentBitmap != null)
        {
            this.InvalidateMeasure();
            return;
        }
        string? cached;
        if (ThumbnailService.TryGetCachedPath(row.FullPath, side, out cached))
        {
            this.ApplyCached(row.FullPath, cached);
            return;
        }
        if (this.currentBitmap == null)
        {
            this.ShowIcon();
        }
        this.currentPath = row.FullPath;
        CancellationTokenSource source = new CancellationTokenSource();
        this.loadCancellation = source;
        int requestGeneration = ++this.generation;
        string path = row.FullPath;
        _ = this.LoadAsync(path, side, requestGeneration, source.Token);
    }

    private async Task LoadAsync(string path, double side, int requestGeneration, CancellationToken cancellationToken)
    {
        string? thumbnailPath = await ThumbnailService.GetThumbnailPathAsync(path, side, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        Dispatcher.UIThread.Post(delegate
        {
            if (requestGeneration != this.generation || cancellationToken.IsCancellationRequested)
            {
                return;
            }
            if (string.IsNullOrEmpty(thumbnailPath))
            {
                this.ShowIcon();
                return;
            }
            this.ApplyCached(path, thumbnailPath);
        });
    }

    private void ApplyCached(string path, string thumbnailPath)
    {
        try
        {
            using FileStream stream = File.OpenRead(thumbnailPath);
            Bitmap bitmap = new Bitmap(stream);
            this.image.Source = bitmap;
            this.currentBitmap?.Dispose();
            this.currentBitmap = bitmap;
            this.currentPath = path;
            this.image.IsVisible = true;
            this.icon.IsVisible = false;
            this.InvalidateMeasure();
        }
        catch (Exception error)
        {
            UiLogger.Log("缩略图", "读取缓存失败：文件=" + path + " 缓存=" + thumbnailPath + " 原因=" + error.Message);
            this.ShowIcon();
        }
    }

    private void ShowIcon()
    {
        this.image.IsVisible = false;
        this.image.Source = null;
        this.currentBitmap?.Dispose();
        this.currentBitmap = null;
        this.currentPath = string.Empty;
        this.icon.IsVisible = true;
        this.InvalidateMeasure();
    }

    private void Release()
    {
        this.loadCancellation?.Cancel();
        this.loadCancellation = null;
        this.ShowIcon();
    }
}
