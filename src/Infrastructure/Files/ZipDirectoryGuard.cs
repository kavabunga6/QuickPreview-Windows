using System.Buffers.Binary;
using System.IO;

namespace QuickPreview;

/// <summary>Inspect the bounded ZIP end record before ZipArchive materializes every entry.</summary>
internal static class ZipDirectoryGuard
{
    internal static void Check(Stream stream, int maximumEntries)
    {
        const int endBytes = 22;
        const int maximumDirectoryBytes = 16 * 1024 * 1024;
        var originalPosition = stream.Position;
        try
        {
            var tail = new byte[(int)Math.Min(endBytes + ushort.MaxValue, stream.Length)];
            var tailOffset = stream.Length - tail.Length;
            ReadAt(stream, tailOffset, tail);
            for (int i = tail.Length - endBytes; i >= 0; i--)
            {
                var footer = tail.AsSpan(i);
                if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != 0x06054b50 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(footer[20..]) != footer.Length - endBytes) continue;
                if (BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) != 0 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(footer[8..]) != BinaryPrimitives.ReadUInt16LittleEndian(footer[10..]))
                    throw Invalid();

                // The source/model budgets are below ZIP32's entry, offset and size
                // sentinel values. Reject ZIP64 sentinels and split archives up front.
                var entries = BinaryPrimitives.ReadUInt16LittleEndian(footer[10..]);
                var size = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]);
                var offset = BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]);
                if (entries > maximumEntries || size > maximumDirectoryBytes) throw TooMany();
                if (offset + (long)size > tailOffset + i || size < 46L * entries) throw Invalid();
                // Do not trust an understated size pointing at a much larger directory.
                if (offset + (long)size != tailOffset + i && tailOffset + i - offset >= (maximumEntries + 1L) * 46)
                    throw Invalid();

                // A forged small count could still produce many objects. Check actual
                // record boundaries only if enough bytes exist to exceed the budget.
                if (size >= (maximumEntries + 1L) * 46)
                {
                    var bytes = new byte[size];
                    ReadAt(stream, offset, bytes);
                    var remaining = bytes.AsSpan();
                    for (int j = 0; j < entries; j++)
                    {
                        if (remaining.Length < 46 || BinaryPrimitives.ReadUInt32LittleEndian(remaining) != 0x02014b50)
                            throw Invalid();
                        var length = 46 + BinaryPrimitives.ReadUInt16LittleEndian(remaining[28..]) +
                            BinaryPrimitives.ReadUInt16LittleEndian(remaining[30..]) +
                            BinaryPrimitives.ReadUInt16LittleEndian(remaining[32..]);
                        if (length > remaining.Length) throw Invalid();
                        remaining = remaining[length..];
                    }
                    if (!remaining.IsEmpty) throw Invalid();
                }
                return;
            }
            throw Invalid();
        }
        finally { stream.Position = originalPosition; }
    }

    private static void ReadAt(Stream stream, long offset, Span<byte> bytes)
    {
        stream.Position = offset;
        while (!bytes.IsEmpty)
        {
            var count = stream.Read(bytes);
            if (count == 0) throw Invalid();
            bytes = bytes[count..];
        }
    }

    private static InvalidDataException Invalid() => new("Некорректный каталог ZIP.");
    private static NotSupportedException TooMany() => new("Каталог контейнера модели превышает лимит предпросмотра.");
}
