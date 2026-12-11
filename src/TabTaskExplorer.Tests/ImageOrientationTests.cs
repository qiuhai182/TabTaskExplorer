using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Media;
using TabTaskExplorer.App.Services;
using TabTaskExplorer.Kernel.Services;
using Xunit;

namespace TabTaskExplorer.Tests;

/// <summary>EXIF 方向映射、JPEG APP1/TIFF 解析和损坏数据降级测试。</summary>
public class ImageOrientationTests
{
    private static readonly byte[] ExifMarker = { (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0 };

    public static TheoryData<int, int, bool, bool> ValidOrientations => new()
    {
        { 1, 0, false, false },
        { 2, 0, true, false },
        { 3, 180, false, false },
        { 4, 180, true, false },
        { 5, 90, true, true },
        { 6, 90, false, true },
        { 7, 270, true, true },
        { 8, 270, false, true },
    };

    [Theory]
    [MemberData(nameof(ValidOrientations))]
    public void Normalize_MapsOneToEight(int orientation, int rotation, bool flip, bool swap)
    {
        ImageOrientationTransform actual = ImageOrientation.Normalize(orientation);

        Assert.Equal(rotation, actual.RotationDegrees);
        Assert.Equal(flip, actual.FlipHorizontal);
        Assert.Equal(swap, actual.SwapDimensions);
        Assert.Equal(rotation, actual.Rotation);
        Assert.Equal(flip, actual.HorizontalFlip);
        Assert.Equal(swap, actual.SwapWidthHeight);

        int originalWidth = 6;
        int originalHeight = 4;
        int displayWidth = swap ? originalHeight : originalWidth;
        int displayHeight = swap ? originalWidth : originalHeight;
        Assert.Equal(swap ? 4 : 6, displayWidth);
        Assert.Equal(swap ? 6 : 4, displayHeight);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(9)]
    [InlineData(42)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Normalize_MissingOrIllegalValue_DegradesToIdentity(int orientation)
    {
        ImageOrientationTransform actual = ImageOrientation.Normalize(orientation);

        Assert.Equal(new ImageOrientationTransform(0, false, false), actual);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryReadOrientation_ReadsShortInBothByteOrders(bool littleEndian)
    {
        for (int orientation = 1; orientation <= 8; orientation++)
        {
            byte[] jpeg = CreateExifJpeg((uint)orientation, littleEndian, 3);
            using var stream = new MemoryStream(jpeg, writable: false);

            Assert.True(ImageOrientation.TryReadOrientation(stream, out int actual), $"orientation={orientation}, endian={littleEndian}");
            Assert.Equal(orientation, actual);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryReadOrientation_AcceptsSingleLongValue(bool littleEndian)
    {
        byte[] jpeg = CreateExifJpeg(6, littleEndian, 4);

        using var stream = new MemoryStream(jpeg, writable: false);
        Assert.True(ImageOrientation.TryReadOrientation(stream, out int actual));
        Assert.Equal(6, actual);
    }

    [Fact]
    public void TryReadOrientation_MissingTag_ReturnsIdentityWithoutThrowing()
    {
        byte[] tiff = CreateTiff(6, true, 3);
        WriteUInt16(tiff, 10, 0x010F, true); // Make，而不是 Orientation 0x0112。
        byte[] jpeg = WrapTiff(tiff);

        AssertFalseAndIdentity(jpeg);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(65535)]
    public void TryReadOrientation_IllegalExifValue_ReturnsIdentity(uint orientation)
    {
        byte[] jpeg = CreateExifJpeg(orientation, true, 3);

        AssertFalseAndIdentity(jpeg);
    }

    [Fact]
    public void TryReadOrientation_EmptyNonJpegAndNull_ReturnIdentity()
    {
        Assert.False(ImageOrientation.TryReadOrientation(null, out int orientation));
        Assert.Equal(1, orientation);
        Assert.Equal(1, ImageOrientation.ReadOrientation(null));

        AssertFalseAndIdentity(Array.Empty<byte>());
        AssertFalseAndIdentity(new byte[] { 0xFF, 0xD8 }); // 只有 SOI，随后截断。
        AssertFalseAndIdentity(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        AssertFalseAndIdentity("not a jpeg"u8.ToArray());
    }

    [Fact]
    public void TryReadOrientation_EveryTruncatedApp1Prefix_DegradesSafely()
    {
        byte[] jpeg = CreateExifJpeg(8, false, 3);
        int app1PayloadLength = ExifMarker.Length + TiffLength;
        int app1End = 4 + 2 + app1PayloadLength; // SOI + APP1 marker/length/payload，不含 EOI。

        for (int length = 0; length < app1End; length++)
        {
            byte[] truncated = new byte[length];
            Array.Copy(jpeg, truncated, length);
            AssertFalseAndIdentity(truncated);
        }

        // APP1 已完整时，即使还没有 EOI，也足以读取方向。
        byte[] completeApp1 = new byte[app1End];
        Array.Copy(jpeg, completeApp1, app1End);
        using var stream = new MemoryStream(completeApp1, writable: false);
        Assert.True(ImageOrientation.TryReadOrientation(stream, out int actualOrientation));
        Assert.Equal(8, actualOrientation);
    }

    [Fact]
    public void TryReadOrientation_InvalidTiffOffsetsAndCounts_DoNotReadOutsideBuffer()
    {
        var malformed = new List<byte[]>();

        byte[] badByteOrder = CreateTiff(6, true, 3);
        badByteOrder[0] = (byte)'X';
        malformed.Add(WrapTiff(badByteOrder));

        byte[] badMagic = CreateTiff(6, true, 3);
        WriteUInt16(badMagic, 2, 99, true);
        malformed.Add(WrapTiff(badMagic));

        byte[] hugeIfdOffset = CreateTiff(6, true, 3);
        WriteUInt32(hugeIfdOffset, 4, uint.MaxValue, true);
        malformed.Add(WrapTiff(hugeIfdOffset));

        byte[] ifdBeyondTiff = CreateTiff(6, false, 3);
        WriteUInt32(ifdBeyondTiff, 4, TiffLength + 1, false);
        malformed.Add(WrapTiff(ifdBeyondTiff));

        byte[] hugeEntryCount = CreateTiff(6, true, 3);
        WriteUInt16(hugeEntryCount, 8, ushort.MaxValue, true);
        malformed.Add(WrapTiff(hugeEntryCount));

        byte[] wrongType = CreateTiff(6, true, 2);
        malformed.Add(WrapTiff(wrongType));

        byte[] wrongCount = CreateTiff(6, true, 3);
        WriteUInt32(wrongCount, 14, 2, true);
        malformed.Add(WrapTiff(wrongCount));

        byte[] missingNextIfd = new byte[TiffLength - 2];
        Array.Copy(CreateTiff(6, true, 3), missingNextIfd, missingNextIfd.Length);
        malformed.Add(WrapTiff(missingNextIfd));

        foreach (byte[] jpeg in malformed)
        {
            AssertFalseAndIdentity(jpeg);
        }
    }

    [Fact]
    public void TryReadOrientation_DoesNotModifyBytesAndRestoresSeekablePosition()
    {
        byte[] jpeg = CreateExifJpeg(6, true, 3);
        byte[] prefix = { 0x00, 0x11, 0x22 };
        byte[] data = new byte[prefix.Length + jpeg.Length];
        prefix.CopyTo(data, 0);
        jpeg.CopyTo(data, prefix.Length);
        byte[] original = (byte[])data.Clone();
        string expectedHash = Convert.ToHexString(SHA256.HashData(original));

        using var stream = new MemoryStream(data, writable: true);
        stream.Position = prefix.Length;
        long originalPosition = stream.Position;

        Assert.True(ImageOrientation.TryReadOrientation(stream, out int orientation));
        Assert.Equal(6, orientation);
        Assert.Equal(originalPosition, stream.Position);
        Assert.Equal(original, data);

        Assert.Equal(expectedHash, Convert.ToHexString(SHA256.HashData(data)));
    }

    [Fact]
    public void TryReadOrientation_WorksOnNonSeekableStream()
    {
        byte[] jpeg = CreateExifJpeg(8, false, 3);
        using var stream = new NonSeekableStream(jpeg);

        Assert.True(ImageOrientation.TryReadOrientation(stream, out int orientation));
        Assert.Equal(8, orientation);
    }

    [Fact]
    public void TryReadOrientation_StopsAtOneMiBAndDoesNotScanLaterExif()
    {
        using var stream = new NonSeekableStream(CreateJpegWithLargeLeadingSegments());

        Assert.False(ImageOrientation.TryReadOrientation(stream, out int orientation));
        Assert.Equal(1, orientation);
        Assert.True(stream.BytesRead <= ImageOrientation.MaxHeaderBytes,
            $"实际读取 {stream.BytesRead} 字节，超过 {ImageOrientation.MaxHeaderBytes} 字节上限。");
    }

    [Theory]
    [MemberData(nameof(ValidOrientations))]
    public void DisplayMatrix_MapsEverySourceCornerToExpectedOrientation(
        int orientation, int rotation, bool flip, bool swap)
    {
        const int width = 6;
        const int height = 4;
        var transform = new ImageOrientationTransform(rotation, flip, swap);
        Assert.Equal(ImageOrientation.Normalize(orientation), transform);
        Matrix matrix = ImageDisplayOrientation.CreateMatrix(transform, width, height);

        // 独立按 EXIF 语义计算：先顺时针旋转，再在旋转后的坐标系水平镜像。
        // 使用像素中心而非整数角点，避免边界坐标的 1 像素偏移干扰方向判断。
        foreach (Point source in new[]
                 {
                     new Point(0.5, 0.5), new Point(width - 0.5, 0.5),
                     new Point(width - 0.5, height - 0.5), new Point(0.5, height - 0.5),
                     new Point(2.5, 1.5),
                 })
        {
            double rotatedX;
            double rotatedY;
            double rotatedWidth;
            switch (rotation)
            {
                case 90:
                    rotatedX = height - source.Y;
                    rotatedY = source.X;
                    rotatedWidth = height;
                    break;
                case 180:
                    rotatedX = width - source.X;
                    rotatedY = height - source.Y;
                    rotatedWidth = width;
                    break;
                case 270:
                    rotatedX = source.Y;
                    rotatedY = width - source.X;
                    rotatedWidth = height;
                    break;
                default:
                    rotatedX = source.X;
                    rotatedY = source.Y;
                    rotatedWidth = width;
                    break;
            }

            var expected = new Point(flip ? rotatedWidth - rotatedX : rotatedX, rotatedY);
            Point actual = source.Transform(matrix);
            Assert.Equal(expected.X, actual.X, 6);
            Assert.Equal(expected.Y, actual.Y, 6);
        }

        Point[] transformedCorners =
        {
            new Point(0, 0).Transform(matrix),
            new Point(width, 0).Transform(matrix),
            new Point(width, height).Transform(matrix),
            new Point(0, height).Transform(matrix),
        };
        double minX = transformedCorners.Min(point => point.X);
        double minY = transformedCorners.Min(point => point.Y);
        double maxX = transformedCorners.Max(point => point.X);
        double maxY = transformedCorners.Max(point => point.Y);

        double expectedWidth = swap ? height : width;
        double expectedHeight = swap ? width : height;
        Assert.Equal(0, minX, 6);
        Assert.Equal(0, minY, 6);
        Assert.Equal(expectedWidth, maxX - minX, 6);
        Assert.Equal(expectedHeight, maxY - minY, 6);
    }

    [Fact]
    public void DisplayMatrix_UsesLayoutSizeAndIdentityForInvalidInput()
    {
        var transform = ImageOrientation.Normalize(6);

        Matrix dipMatrix = ImageDisplayOrientation.CreateMatrix(transform, new Size(1.5, 1));
        Point rotated = new Point(1.5, 0).Transform(dipMatrix);
        Assert.Equal(1, rotated.X, 6);
        Assert.Equal(1.5, rotated.Y, 6);

        Assert.Equal(Matrix.Identity,
            ImageDisplayOrientation.CreateMatrix(ImageOrientation.Normalize(1), 300, 200));
        Assert.Equal(Matrix.Identity, ImageDisplayOrientation.CreateMatrix(transform, 0, 200));
        Assert.Equal(Matrix.Identity,
            ImageDisplayOrientation.CreateMatrix(transform, new Size(3, 0)));
        Assert.True(ImageDisplayOrientation.IsIdentity(default));
        Assert.False(ImageDisplayOrientation.IsIdentity(ImageOrientation.Normalize(2)));
    }

    [Fact]
    public void ReadFile_ValidMissingCorruptAndUnreadablePath_DegradesWithoutChangingFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "TabTaskExplorer-EXIF-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string validPath = Path.Combine(directory, "orientation-6.jpg");
            byte[] validBytes = CreateExifJpeg(6, true, 3);
            File.WriteAllBytes(validPath, validBytes);
            string originalHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(validPath)));

            Assert.Equal(ImageOrientation.Normalize(6), ImageDisplayOrientation.ReadFile(validPath));
            Assert.Equal(originalHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(validPath))));

            string missingTagPath = Path.Combine(directory, "missing.jpg");
            File.WriteAllBytes(missingTagPath, CreateExifJpeg(6, true, 3));
            byte[] missingTiff = CreateTiff(6, true, 3);
            WriteUInt16(missingTiff, 10, 0x010F, true);
            File.WriteAllBytes(missingTagPath, WrapTiff(missingTiff));
            Assert.Equal(default, ImageDisplayOrientation.ReadFile(missingTagPath));

            string corruptPath = Path.Combine(directory, "corrupt.jpg");
            File.WriteAllBytes(corruptPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x04, 0x00 });
            Assert.Equal(default, ImageDisplayOrientation.ReadFile(corruptPath));

            Assert.Equal(default, ImageDisplayOrientation.ReadFile(Path.Combine(directory, "absent.jpg")));
            Assert.Equal(default, ImageDisplayOrientation.ReadFile(null));
            Assert.Equal(default, ImageDisplayOrientation.ReadFile(" "));
            Assert.Equal(originalHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(validPath))));
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清理失败不影响测试结论。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上。
            }
        }
    }

    private const int TiffLength = 26;

    private static byte[] CreateExifJpeg(uint orientation, bool littleEndian, ushort type)
    {
        return WrapTiff(CreateTiff(orientation, littleEndian, type));
    }

    private static byte[] CreateTiff(uint orientation, bool littleEndian, ushort type)
    {
        // TIFF header(8) + IFD count(2) + one entry(12) + next IFD offset(4)。
        var tiff = new byte[TiffLength];
        if (littleEndian)
        {
            tiff[0] = (byte)'I';
            tiff[1] = (byte)'I';
        }
        else
        {
            tiff[0] = (byte)'M';
            tiff[1] = (byte)'M';
        }

        WriteUInt16(tiff, 2, 42, littleEndian);
        WriteUInt32(tiff, 4, 8, littleEndian);
        WriteUInt16(tiff, 8, 1, littleEndian);
        WriteUInt16(tiff, 10, 0x0112, littleEndian);
        WriteUInt16(tiff, 12, type, littleEndian);
        WriteUInt32(tiff, 14, 1, littleEndian);

        if (type == 4)
        {
            WriteUInt32(tiff, 18, orientation, littleEndian);
        }
        else
        {
            WriteUInt16(tiff, 18, checked((ushort)orientation), littleEndian);
            tiff[20] = 0;
            tiff[21] = 0;
        }

        WriteUInt32(tiff, 22, 0, littleEndian);
        return tiff;
    }

    private static byte[] WrapTiff(byte[] tiff)
    {
        int segmentLength = 2 + ExifMarker.Length + tiff.Length;
        var jpeg = new List<byte>(2 + 2 + segmentLength + 2)
        {
            0xFF, 0xD8, // SOI
            0xFF, 0xE1, // APP1
        };
        AddUInt16BigEndian(jpeg, checked((ushort)segmentLength));
        jpeg.AddRange(ExifMarker);
        jpeg.AddRange(tiff);
        jpeg.AddRange(new byte[] { 0xFF, 0xD9 }); // EOI；测试不需要真实图像数据。
        return jpeg.ToArray();
    }

    private static byte[] CreateJpegWithLargeLeadingSegments()
    {
        var data = new List<byte> { 0xFF, 0xD8 };

        // 每个 APP0 段为 65535 字节长度字段 + 其载荷，约 64 KiB。
        for (int i = 0; i < 17; i++)
        {
            data.Add(0xFF);
            data.Add(0xE0);
            AddUInt16BigEndian(data, 65535);
            data.AddRange(new byte[65533]);
        }

        data.AddRange(CreateExifJpeg(6, true, 3).AsSpan(2));
        return data.ToArray();
    }

    private static void AssertFalseAndIdentity(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg, writable: false);
        bool result = ImageOrientation.TryReadOrientation(stream, out int orientation);
        Assert.False(result);
        Assert.Equal(1, orientation);
        Assert.Equal(1, ImageOrientation.ReadOrientation(new MemoryStream(jpeg, writable: false)));
    }

    private static void WriteUInt16(byte[] data, int offset, ushort value, bool littleEndian)
    {
        if (littleEndian)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset, 2), value);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset, 2), value);
        }
    }

    private static void WriteUInt32(byte[] data, int offset, uint value, bool littleEndian)
    {
        if (littleEndian)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset, 4), value);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset, 4), value);
        }
    }

    private static void AddUInt16BigEndian(List<byte> data, ushort value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        data.Add(bytes[0]);
        data.Add(bytes[1]);
    }

    private sealed class NonSeekableStream : Stream
    {
        private readonly MemoryStream _inner;

        public NonSeekableStream(byte[] data)
        {
            this._inner = new MemoryStream(data, writable: false);
        }

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = this._inner.Read(buffer, offset, count);
            this.BytesRead += read;
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            int read = this._inner.Read(buffer);
            this.BytesRead += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                this._inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
