namespace CrossPost.Core;

public sealed partial record Draft
{
    private static void ValidateWebM(string path)
    {
        using var stream = File.OpenRead(path);
        if (!HasWebMHeader(stream))
            throw new InvalidOperationException("У файла нет распознаваемого заголовка WebM.");
    }

    private static bool HasWebMHeader(Stream stream)
    {
        const long ebmlHeader = 0x1A45DFA3;
        const long docType = 0x4282;
        var id = ReadEbmlNumber(stream, stream.Length, identifier: true);
        if (id != ebmlHeader) return false;
        var size = ReadEbmlNumber(stream, stream.Length);
        if (size is not { } headerSize || headerSize > stream.Length - stream.Position) return false;

        var end = stream.Position + headerSize;
        while (stream.Position < end)
        {
            var element = ReadEbmlNumber(stream, end, identifier: true);
            if (element is null) return false;
            var length = ReadEbmlNumber(stream, end);
            if (length is not { } contentSize || contentSize > end - stream.Position) return false;
            if (element == docType)
            {
                Span<byte> type = stackalloc byte[4];
                return contentSize == type.Length && stream.ReadAtLeast(type, type.Length, false) == type.Length &&
                    type.SequenceEqual("webm"u8);
            }
            stream.Position += contentSize;
        }
        return false;
    }

    private static long? ReadEbmlNumber(Stream stream, long end, bool identifier = false)
    {
        if (stream.Position >= end) return null;
        var first = stream.ReadByte();
        if (first < 1) return null;
        var marker = 0x80;
        var width = 1;
        while ((first & marker) == 0)
        {
            marker >>= 1;
            width++;
        }
        if ((identifier && width > 4) || width - 1 > end - stream.Position) return null;

        long number = identifier ? first : first & (marker - 1);
        for (var index = 1; index < width; index++)
        {
            var next = stream.ReadByte();
            if (next < 0) return null;
            number = (number << 8) | (byte)next;
        }

        return !identifier && number == (1L << (7 * width)) - 1 ? null : number;
    }
}
