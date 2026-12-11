using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using TabTaskExplorer.Kernel.Services;

namespace TabTaskExplorer.App.Services;

/// <summary>
/// 将 Kernel 解析出的 JPEG EXIF Orientation 接入 Avalonia 显示。
/// 所有方法都不修改源文件；损坏、缺失或无法读取的元数据均降级为正常方向。
/// </summary>
public static class ImageDisplayOrientation
{
    private static readonly ImageOrientationTransform Identity = new ImageOrientationTransform(0, false, false);

    /// <summary>从文件头读取方向；文件被占用、路径无效或读取失败时返回单位变换。</summary>
    public static ImageOrientationTransform ReadFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Identity;
        }

        try
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return ReadStream(stream);
        }
        catch (Exception ex) when (IsMetadataFailure(ex))
        {
            return Identity;
        }
    }

    /// <summary>从可定位的图片流读取方向；任何元数据异常都降级为单位变换。</summary>
    public static ImageOrientationTransform ReadStream(Stream? stream)
    {
        try
        {
            return ImageOrientation.Normalize(ImageOrientation.ReadOrientation(stream));
        }
        catch (Exception ex) when (IsMetadataFailure(ex))
        {
            return Identity;
        }
    }

    private static bool IsMetadataFailure(Exception ex)
    {
        return ex is IOException or UnauthorizedAccessException or NotSupportedException
            or ArgumentException or OverflowException or IndexOutOfRangeException
            or System.Security.SecurityException or InvalidOperationException or ObjectDisposedException;
    }

    /// <summary>方向是否无需额外变换。</summary>
    public static bool IsIdentity(ImageOrientationTransform transform)
    {
        return transform.RotationDegrees == 0 && !transform.FlipHorizontal;
    }

    /// <summary>
    /// 创建把原图坐标映射到方向校正后图像坐标的矩阵。
    /// 顺序与 <see cref="ImageOrientationTransform"/> 的约定一致：先顺时针旋转，再在旋转后的坐标系水平翻转。
    /// </summary>
    public static Matrix CreateMatrix(ImageOrientationTransform transform, int sourceWidth, int sourceHeight)
    {
        return CreateMatrix(transform, new Size(sourceWidth, sourceHeight));
    }

    /// <summary>
    /// 以与布局一致的设备无关单位创建变换。Avalonia 的 Image 使用 <see cref="Bitmap.Size"/> 测量，
    /// 因此非 96 DPI 位图不能直接把 <see cref="Bitmap.PixelSize"/> 当作布局宽高。
    /// </summary>
    public static Matrix CreateMatrix(ImageOrientationTransform transform, Size sourceSize)
    {
        double sourceWidth = sourceSize.Width;
        double sourceHeight = sourceSize.Height;
        if (sourceWidth <= 0 || sourceHeight <= 0 || IsIdentity(transform))
        {
            return Matrix.Identity;
        }

        double destinationWidth = transform.SwapDimensions ? sourceHeight : sourceWidth;
        double destinationHeight = transform.SwapDimensions ? sourceWidth : sourceHeight;

        // 先把原图中心移到原点，按约定先旋转、再在旋转后的坐标系水平翻转，
        // 最后平移到校正后图像的中心。90/270 度时目标中心使用交换后的宽高，
        // 确保输出外接矩形从 (0,0) 开始。Avalonia 点按行向量连续乘矩阵。
        Matrix matrix = Matrix.CreateTranslation(-sourceWidth / 2.0, -sourceHeight / 2.0);
        if (transform.RotationDegrees != 0)
        {
            double radians = transform.RotationDegrees * Math.PI / 180.0;
            matrix *= Matrix.CreateRotation(radians);
        }

        if (transform.FlipHorizontal)
        {
            matrix *= Matrix.CreateScale(-1.0, 1.0);
        }

        matrix *= Matrix.CreateTranslation(destinationWidth / 2.0, destinationHeight / 2.0);
        return matrix;
    }

    /// <summary>
    /// 生成已经应用自动方向的像素位图，供缩略图等后续按普通 PNG 读取的链路使用。
    /// 只进行 CPU 像素复制与重排，不创建 DrawingContext / RenderTarget，因此可在后台线程执行。
    /// 目前支持 Avalonia Skia 解码常见的 BGRA/RGBA 32 位位图；其他格式抛出 NotSupportedException，
    /// 由缩略图调用方降级保留原图，而不是阻断整个文件列表。
    /// </summary>
    public static Bitmap NormalizePixels(Bitmap source, ImageOrientationTransform transform)
    {
        ArgumentNullException.ThrowIfNull(source);

        int sourceWidth = source.PixelSize.Width;
        int sourceHeight = source.PixelSize.Height;
        int destinationWidth = transform.SwapDimensions ? sourceHeight : sourceWidth;
        int destinationHeight = transform.SwapDimensions ? sourceWidth : sourceHeight;
        if (sourceWidth <= 0 || sourceHeight <= 0 || destinationWidth <= 0 || destinationHeight <= 0)
        {
            throw new ArgumentException("位图尺寸无效", nameof(source));
        }

        PixelFormat? format = source.Format;
        if (format != PixelFormat.Bgra8888 && format != PixelFormat.Rgba8888)
        {
            throw new NotSupportedException("EXIF 像素归一化仅支持 32 位 BGRA/RGBA 位图：" + format);
        }

        // CopyPixels 会在格式不一致时转码到目标 framebuffer，因此先明确请求与源一致的格式；
        // 对不支持直接读取的位图，这里会失败并由调用方降级。
        var destination = new WriteableBitmap(new PixelSize(destinationWidth, destinationHeight),
            new Vector(96, 96), format, source.AlphaFormat ?? AlphaFormat.Premul);
        try
        {
            int sourceStride = checked(sourceWidth * 4);
            int destinationStride = checked(destinationWidth * 4);
            byte[] sourcePixels = new byte[checked(sourceStride * sourceHeight)];
            GCHandle sourceHandle = GCHandle.Alloc(sourcePixels, GCHandleType.Pinned);
            try
            {
                source.CopyPixels(new PixelRect(0, 0, sourceWidth, sourceHeight),
                    sourceHandle.AddrOfPinnedObject(), sourcePixels.Length, sourceStride);
            }
            finally
            {
                sourceHandle.Free();
            }

            byte[] destinationPixels = new byte[checked(destinationStride * destinationHeight)];

            for (int y = 0; y < sourceHeight; y++)
            {
                for (int x = 0; x < sourceWidth; x++)
                {
                    MapPixel(transform, sourceWidth, sourceHeight, x, y,
                        out int destinationX, out int destinationY);
                    int sourceOffset = checked(y * sourceStride + x * 4);
                    int destinationOffset = checked(destinationY * destinationStride + destinationX * 4);
                    uint pixel = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                        sourcePixels.AsSpan(sourceOffset, 4));
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(
                        destinationPixels.AsSpan(destinationOffset, 4), pixel);
                }
            }

            using (ILockedFramebuffer framebuffer = destination.Lock())
            {
                for (int y = 0; y < destinationHeight; y++)
                {
                    IntPtr target = framebuffer.Address + y * framebuffer.RowBytes;
                    Marshal.Copy(destinationPixels, y * destinationStride, target, destinationStride);
                }
            }

            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 把源像素坐标映射到校正后坐标。先顺时针旋转，再在旋转后的坐标系水平翻转；
    /// 与 <see cref="CreateMatrix"/> 的几何约定保持一致。
    /// </summary>
    private static void MapPixel(ImageOrientationTransform transform, int width, int height,
        int x, int y, out int destinationX, out int destinationY)
    {
        int rotatedX;
        int rotatedY;
        int rotatedWidth;
        switch (transform.RotationDegrees)
        {
            case 90:
                rotatedX = height - 1 - y;
                rotatedY = x;
                rotatedWidth = height;
                break;
            case 180:
                rotatedX = width - 1 - x;
                rotatedY = height - 1 - y;
                rotatedWidth = width;
                break;
            case 270:
                rotatedX = y;
                rotatedY = width - 1 - x;
                rotatedWidth = height;
                break;
            default:
                rotatedX = x;
                rotatedY = y;
                rotatedWidth = width;
                break;
        }

        destinationX = transform.FlipHorizontal ? rotatedWidth - 1 - rotatedX : rotatedX;
        destinationY = rotatedY;
    }
}
