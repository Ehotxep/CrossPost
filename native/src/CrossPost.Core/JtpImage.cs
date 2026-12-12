using System.Buffers.Binary;
using SkiaSharp;

namespace CrossPost.Core;

internal static class JtpImage
{
    private const int Size = JtpGraph.Size;
    private const int Bits = 22;
    private readonly record struct Filter(int Start, int[] Factors);

    internal static float[] Prepare(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        var pngOrigin = PngOrientation(file, ct);
        file.Position = 0;
        using var codec = SKCodec.Create(file) ?? throw new InvalidDataException("JTP не смог открыть изображение.");
        var w = codec.Info.Width;
        var h = codec.Info.Height;
        if (w <= 0 || h <= 0 || (long)w * h > 100_000_000 || w > 65535 || h > 65535)
            throw new InvalidDataException("Размер изображения не поддерживается теггером JTP.");
        using var bitmap = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("Не удалось прочитать первый кадр для JTP.");
        return Prepare(bitmap.GetPixelSpan(), w, h, pngOrigin ?? codec.EncodedOrigin, ct);
    }

    // Skia reports TopLeft for PNG even when the file carries an eXIf orientation.
    // Skip image data without decoding it and inspect only the primary TIFF directory.
    private static SKEncodedOrigin? PngOrientation(Stream file, CancellationToken ct)
    {
        Span<byte> header = stackalloc byte[8];
        if (file.Length < 8) return null;
        file.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504E470D0A1A0A) return null;
        while (file.Length - file.Position >= 12)
        {
            ct.ThrowIfCancellationRequested();
            file.ReadExactly(header);
            var size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size > file.Length - file.Position - 4 || header[4..].SequenceEqual("IEND"u8)) break;
            if (header[4..].SequenceEqual("eXIf"u8) && size is >= 10 and <= 1024 * 1024)
            {
                var bytes = new byte[size];
                file.ReadExactly(bytes);
                var little = bytes.AsSpan(0, 2).SequenceEqual("II"u8);
                if (!little && !bytes.AsSpan(0, 2).SequenceEqual("MM"u8)) break;
                ushort Short(int at) => little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at))
                    : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at));
                uint Long(int at) => little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at))
                    : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
                var offset = Long(4);
                if (Short(2) != 42 || offset < 8 || offset > size - 2) break;
                var entries = Short((int)offset);
                var pos = (int)offset + 2;
                for (var i = 0; i < entries && pos <= bytes.Length - 12; i++, pos += 12)
                    if (Short(pos) == 274 && Short(pos + 2) == 3 && Long(pos + 4) == 1 && Short(pos + 8) is >= 1 and <= 8)
                        return (SKEncodedOrigin)Short(pos + 8);
                break;
            }
            file.Position += (long)size + 4;
        }
        return null;
    }

    internal static float[] Prepare(ReadOnlySpan<byte> pixels, int w, int h, SKEncodedOrigin origin, CancellationToken ct)
    {
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (width, height) = swap ? (h, w) : (w, h);
        var scale = (double)Size / Math.Max(w, h);
        var ow = Math.Max(1, (int)Math.Round(width * scale));
        var oh = Math.Max(1, (int)Math.Round(height * scale));
        var resize = width != ow || height != oh;
        var horizontal = Filters(width, ow);
        var vertical = Filters(height, oh);
        var rows = new byte[height * ow * 4];
        var row = new byte[width * 4];
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var (sx, sy) = origin switch
                {
                    SKEncodedOrigin.TopRight => (w - 1 - x, y),
                    SKEncodedOrigin.BottomRight => (w - 1 - x, h - 1 - y),
                    SKEncodedOrigin.BottomLeft => (x, h - 1 - y),
                    SKEncodedOrigin.LeftTop => (y, x),
                    SKEncodedOrigin.RightTop => (y, h - 1 - x),
                    SKEncodedOrigin.RightBottom => (w - 1 - y, h - 1 - x),
                    SKEncodedOrigin.LeftBottom => (w - 1 - y, x),
                    _ => (x, y)
                };
                var offset = 4 * (sy * w + sx);
                var alpha = pixels[offset + 3];
                for (var c = 0; c < 3; c++)
                    row[x * 4 + c] = resize ? (byte)((pixels[offset + c] * alpha + 127) / 255) : pixels[offset + c];
                row[x * 4 + 3] = alpha;
            }
            for (var x = 0; x < ow; x++)
                for (var c = 0; c < 4; c++)
                    rows[4 * (y * ow + x) + c] = Sample(row, c, 4, horizontal[x]);
        }
        var tensor = new float[3 * Size * Size];
        for (var y = 0; y < oh; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (var x = 0; x < ow; x++)
            {
                var index = (y + (Size - oh) / 2) * Size + x + (Size - ow) / 2;
                var a = Sample(rows, x * 4 + 3, ow * 4, vertical[y]);
                var alpha = a / 255f;
                for (var c = 0; c < 3; c++)
                {
                    int color = Sample(rows, x * 4 + c, ow * 4, vertical[y]);
                    if (resize && a is > 0 and < 255) color = Math.Min(255, color * 255 / a);
                    var blended = color / 255f * alpha + 0.5f * (1 - alpha);
                    tensor[index + c * Size * Size] = (blended - 0.5f) / 0.5f;
                }
            }
        }
        return tensor;
    }

    // Pillow uses a separable Lanczos-3 filter on premultiplied RGBA and rounds each pass to 8 bits.
    private static byte Sample(byte[] data, int offset, int stride, Filter filter)
    {
        var sum = 1 << (Bits - 1);
        var start = offset + stride * filter.Start;
        foreach (var factor in filter.Factors)
        {
            sum += data[start] * factor;
            start += stride;
        }
        return (byte)Math.Clamp(sum >> Bits, 0, 255);
    }

    private static Filter[] Filters(int input, int output)
    {
        static double Sinc(double x) => x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
        var scale = (double)input / output;
        var radius = Math.Max(1, scale);
        var filters = new Filter[output];
        for (var i = 0; i < output; i++)
        {
            var center = (i + 0.5) * scale;
            var left = Math.Max(0, (int)(center - 3 * radius + 0.5));
            var right = Math.Min(input, (int)(center + 3 * radius + 0.5));
            var weights = new double[right - left];
            double total = 0;
            for (var j = 0; j < weights.Length; j++)
            {
                var x = (left + j + 0.5 - center) / radius;
                total += weights[j] = Sinc(x) * Sinc(x / 3);
            }
            filters[i] = new(left, weights.Select(v => (int)Math.Round(v / total * (1 << Bits), MidpointRounding.AwayFromZero)).ToArray());
        }
        return filters;
    }
}
