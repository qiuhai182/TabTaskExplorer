// 参考 WinRust photoview（Copyright (c) 2026 Lemxy, MIT OR Apache-2.0）的 EXIF 方向思路。
// Based on the EXIF orientation idea in WinRust photoview; modified and implemented in C#.

using System.Buffers.Binary;
using System.IO;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// EXIF Orientation 归一化后的显示变换。
/// 变换顺序固定为：先顺时针旋转 <see cref="RotationDegrees"/>，再在旋转后的输出坐标系水平翻转。
/// </summary>
public readonly record struct ImageOrientationTransform(
    int RotationDegrees,
    bool FlipHorizontal,
    bool SwapDimensions)
{
    /// <summary>旋转角度（0、90、180 或 270）。</summary>
    public int Rotation => this.RotationDegrees;

    /// <summary>是否水平翻转，语义同 <see cref="FlipHorizontal"/>。</summary>
    public bool HorizontalFlip => this.FlipHorizontal;

    /// <summary>是否需要交换原图的宽高，语义同 <see cref="SwapDimensions"/>。</summary>
    public bool SwapWidthHeight => this.SwapDimensions;
}

/// <summary>
/// JPEG EXIF Orientation（IFD0 tag 0x0112）解析及 1–8 方向映射。
/// 本类只读取文件头，不解码图片、不修改流内容；所有缺失或损坏情况均降级为方向 1。
/// </summary>
public static class ImageOrientation
{
    /// <summary>允许检查的最大 JPEG 头部字节数（1 MiB），避免异常段导致无限读取。</summary>
    public const int MaxHeaderBytes = 1024 * 1024;

    private const ushort OrientationTag = 0x0112;
    private const ushort TiffMagic = 42;
    private const ushort TypeShort = 3;
    private const ushort TypeLong = 4;

    private static readonly byte[] ExifMarker = { (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0 };

    /// <summary>
    /// 将 EXIF Orientation 1–8 映射为顺时针旋转、旋转后水平翻转及宽高交换。
    /// 缺失（0）和其他非法值均按 1（正常方向）处理，不抛异常。
    /// </summary>
    public static ImageOrientationTransform Normalize(int orientation)
    {
        return orientation switch
        {
            2 => new ImageOrientationTransform(0, true, false),
            3 => new ImageOrientationTransform(180, false, false),
            4 => new ImageOrientationTransform(180, true, false),
            5 => new ImageOrientationTransform(90, true, true),
            6 => new ImageOrientationTransform(90, false, true),
            7 => new ImageOrientationTransform(270, true, true),
            8 => new ImageOrientationTransform(270, false, true),
            _ => new ImageOrientationTransform(0, false, false),
        };
    }

    /// <summary>
    /// 从位于 JPEG 起始位置的流读取 Orientation；失败、缺失或值不在 1–8 时返回 1。
    /// 可定位流会在读取后恢复原位置；不可定位流会被顺序消费到停止解析的位置。
    /// </summary>
    public static int ReadOrientation(Stream? stream)
    {
        return TryReadOrientation(stream, out int orientation) ? orientation : 1;
    }

    /// <summary>
    /// 尝试读取有效的 EXIF Orientation（1–8）。
    /// 返回 false 时 <paramref name="orientation"/> 为 1；损坏 EXIF、非 JPEG 和截断数据均不抛出格式异常。
    /// </summary>
    public static bool TryReadOrientation(Stream? stream, out int orientation)
    {
        orientation = 1;
        if (stream is null)
        {
            return false;
        }

        long originalPosition = 0;
        bool restorePosition = false;
        try
        {
            if (!stream.CanRead)
            {
                return false;
            }

            if (stream.CanSeek)
            {
                originalPosition = stream.Position;
                restorePosition = true;
            }

            var reader = new HeaderReader(stream);
            if (!reader.TryReadUInt16(out ushort soi) || soi != 0xFFD8)
            {
                return false;
            }

            while (reader.Remaining > 0)
            {
                if (!reader.TryReadByte(out int markerPrefix) || markerPrefix != 0xFF)
                {
                    return false;
                }

                int marker;
                do
                {
                    if (!reader.TryReadByte(out marker))
                    {
                        return false;
                    }
                }
                while (marker == 0xFF);

                // 扫描数据从 SOS 开始，Orientation 只在头部 APP1 中查找；EOI 后也无需继续。
                if (marker == 0x00 || marker == 0xD9 || marker == 0xDA)
                {
                    return false;
                }

                // TEM 和 RSTn 是不带长度字段的独立标记。
                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    continue;
                }

                if (!reader.TryReadUInt16(out ushort segmentLength) || segmentLength < 2)
                {
                    return false;
                }

                int payloadLength = segmentLength - 2;
                if (payloadLength > reader.Remaining)
                {
                    return false;
                }

                if (marker == 0xE1)
                {
                    byte[] payload = new byte[payloadLength];
                    if (!reader.TryReadExactly(payload))
                    {
                        return false;
                    }

                    if (TryParseExifOrientation(payload, out uint rawOrientation))
                    {
                        if (rawOrientation is < 1 or > 8)
                        {
                            return false;
                        }

                        orientation = (int)rawOrientation;
                        return true;
                    }
                }
                else if (!reader.TryDiscard(payloadLength))
                {
                    return false;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ObjectDisposedException or InvalidOperationException)
        {
            // 图片解码不应因元数据流读取失败而失败，调用方按方向 1 显示即可。
            return false;
        }
        finally
        {
            if (restorePosition)
            {
                try
                {
                    if (stream.CanSeek)
                    {
                        stream.Position = originalPosition;
                    }
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException or UnauthorizedAccessException)
                {
                    // 恢复位置失败不能影响原始图片打开流程。
                }
            }
        }
    }

    private static bool TryParseExifOrientation(byte[] payload, out uint orientation)
    {
        orientation = 1;
        if (payload.Length < ExifMarker.Length + 8 ||
            !payload.AsSpan(0, ExifMarker.Length).SequenceEqual(ExifMarker))
        {
            return false;
        }

        ReadOnlySpan<byte> tiff = payload.AsSpan(ExifMarker.Length);
        bool littleEndian;
        if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I')
        {
            littleEndian = true;
        }
        else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M')
        {
            littleEndian = false;
        }
        else
        {
            return false;
        }

        if (ReadUInt16(tiff, 0, littleEndian) != (littleEndian ? (ushort)0x4949 : (ushort)0x4D4D) ||
            ReadUInt16(tiff, 2, littleEndian) != TiffMagic)
        {
            return false;
        }

        uint ifdOffset = ReadUInt32(tiff, 4, littleEndian);
        if (ifdOffset < 8 || ifdOffset > (uint)tiff.Length)
        {
            return false;
        }

        long ifdStart = ifdOffset;
        if (ifdStart > tiff.Length - 2)
        {
            return false;
        }

        ushort entryCount = ReadUInt16(tiff, checked((int)ifdStart), littleEndian);
        long entriesStart = ifdStart + 2;
        long entriesEnd = entriesStart + (long)entryCount * 12;

        // 完整 IFD 还包括 4 字节 next-IFD 偏移；同时确保所有 entry 都在本 APP1 内。
        if (entriesEnd > tiff.Length - 4L)
        {
            return false;
        }

        for (int index = 0; index < entryCount; index++)
        {
            int entryOffset = checked((int)(entriesStart + index * 12L));
            ushort tag = ReadUInt16(tiff, entryOffset, littleEndian);
            if (tag != OrientationTag)
            {
                continue;
            }

            ushort type = ReadUInt16(tiff, entryOffset + 2, littleEndian);
            uint count = ReadUInt32(tiff, entryOffset + 4, littleEndian);
            if (count != 1)
            {
                return false;
            }

            // SHORT 的两字节值位于 4 字节 value/offset 字段开头；LONG 占满四字节。
            if (type == TypeShort)
            {
                orientation = ReadUInt16(tiff, entryOffset + 8, littleEndian);
                return true;
            }

            if (type == TypeLong)
            {
                orientation = ReadUInt32(tiff, entryOffset + 8, littleEndian);
                return true;
            }

            return false;
        }

        return false;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset, bool littleEndian)
    {
        return littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool littleEndian)
    {
        return littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
    }

    private sealed class HeaderReader
    {
        private readonly Stream _stream;
        private long _consumed;

        public HeaderReader(Stream stream)
        {
            this._stream = stream;
        }

        public long Remaining => MaxHeaderBytes - this._consumed;

        public bool TryReadByte(out int value)
        {
            Span<byte> buffer = stackalloc byte[1];
            if (!this.TryReadExactly(buffer))
            {
                value = -1;
                return false;
            }

            value = buffer[0];
            return true;
        }

        public bool TryReadUInt16(out ushort value)
        {
            Span<byte> buffer = stackalloc byte[2];
            if (!this.TryReadExactly(buffer))
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadUInt16BigEndian(buffer);
            return true;
        }

        public bool TryReadExactly(Span<byte> destination)
        {
            if (destination.Length > this.Remaining)
            {
                return false;
            }

            int offset = 0;
            while (offset < destination.Length)
            {
                int maxCount = (int)Math.Min(destination.Length - offset, this.Remaining);
                int read = this._stream.Read(destination.Slice(offset, maxCount));
                if (read <= 0)
                {
                    return false;
                }

                offset += read;
                this._consumed += read;
            }

            return true;
        }

        public bool TryDiscard(int count)
        {
            Span<byte> buffer = stackalloc byte[256];
            int remaining = count;
            while (remaining > 0)
            {
                int chunkSize = Math.Min(remaining, buffer.Length);
                if (!this.TryReadExactly(buffer.Slice(0, chunkSize)))
                {
                    return false;
                }

                remaining -= chunkSize;
            }

            return true;
        }
    }
}
