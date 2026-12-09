using System.Buffers.Binary;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

internal static class Fixtures
{
    internal static string Write(string root, string name, byte[] bytes)
    { var path = Path.Combine(root, name); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, bytes); return path; }
    internal static string Text(string root, string name, string text) => Write(root, name, Encoding.UTF8.GetBytes(text));
    internal static string Sized(string root, string name, long length, byte[]? prefix = null)
    {
        var path = Path.Combine(root, name); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = File.Create(path); if (prefix is not null) output.Write(prefix); output.SetLength(length); return path;
    }
    internal static string Hash(string path) { using var input = File.OpenRead(path); using var algorithm = SHA256.Create(); return Convert.ToHexString(algorithm.ComputeHash(input)); }
    internal static byte[] Packet()
    {
        var packet = new byte[42]; packet[12] = 8; packet[14] = 0x45; packet[23] = 17;
        new byte[] { 192, 0, 2, 1 }.CopyTo(packet, 26); new byte[] { 198, 51, 100, 2 }.CopyTo(packet, 30);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(34), 12345); BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(36), 53);
        return packet;
    }
    internal static string Pcap(string root, bool big, bool nanos, int count = 1)
    {
        var path = Path.Combine(root, $"packets-{big}-{nanos}-{count}.pcap");
        using var output = File.Create(path); U32(output, nanos ? 0xA1B23C4D : 0xA1B2C3D4, big); U16(output, 2, big); U16(output, 4, big);
        U32(output, 0, big); U32(output, 0, big); U32(output, 65535, big); U32(output, 1, big);
        var packet = Packet();
        for (var index = 0; index < count; index++)
        {
            U32(output, 1700000000, big); U32(output, nanos ? 123456000u : 123456u, big);
            U32(output, (uint)packet.Length, big); U32(output, (uint)packet.Length, big); output.Write(packet);
        }
        return path;
    }
    internal static string Pcapng(string root, bool big)
    {
        var path = Path.Combine(root, $"packets-{big}.pcapng");
        using var output = File.Create(path);
        U32(output, 0x0A0D0D0A, big); U32(output, 28, big); U32(output, 0x1A2B3C4D, big); U16(output, 1, big); U16(output, 0, big);
        U32(output, uint.MaxValue, big); U32(output, uint.MaxValue, big); U32(output, 28, big);
        // Decimal nanosecond resolution and a +2 second interface time offset.
        U32(output, 1, big); U32(output, 44, big); U16(output, 1, big); U16(output, 0, big); U32(output, 65535, big);
        U16(output, 9, big); U16(output, 1, big); output.Write(new byte[] { 9, 0, 0, 0 });
        U16(output, 14, big); U16(output, 8, big); U64(output, 2, big); U16(output, 0, big); U16(output, 0, big); U32(output, 44, big);
        var packet = Packet(); var length = 32u + (uint)((packet.Length + 3) & ~3); const ulong stamp = 1700000000123456000;
        U32(output, 6, big); U32(output, length, big); U32(output, 0, big); U32(output, (uint)(stamp >> 32), big); U32(output, unchecked((uint)stamp), big);
        U32(output, (uint)packet.Length, big); U32(output, (uint)packet.Length, big); output.Write(packet); output.Write(new byte[2]); U32(output, length, big);
        return path;
    }
    internal static string Pe(string root)
    {
        var bytes = new byte[1024]; bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x3C), 0x80); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x80), 0x4550);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x84), 0x8664); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x86), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x94), 240); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x96), 0x2022);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0x98), 0x20B); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0xA8), 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0xB8), 4096); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0xBC), 512);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0xD0), 8192); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0xD4), 512);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0xDC), 3); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x104), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x110), 0x1000); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x114), 40);
        Encoding.ASCII.GetBytes(".text").CopyTo(bytes, 0x188); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x190), 512);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x194), 0x1000); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x198), 512);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x19C), 512); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x20C), 0x1040);
        Encoding.ASCII.GetBytes("KERNEL32.dll\0").CopyTo(bytes, 0x240);
        return Write(root, "synthetic.dll", bytes);
    }
    internal static string Iso(string root, bool unicode)
    {
        var bytes = new byte[24 * 2048];
        for (var sector = 16; sector <= 18; sector++)
        {
            var descriptor = bytes.AsSpan(sector * 2048, 2048);
            descriptor[0] = sector == 16 ? (byte)1 : sector == 17 && unicode ? (byte)2 : (byte)255;
            Encoding.ASCII.GetBytes("CD001").CopyTo(descriptor[1..]); descriptor[6] = 1;
            if (descriptor[0] == 255) continue;
            if (descriptor[0] == 2) { descriptor[88] = (byte)'%'; descriptor[89] = (byte)'/'; descriptor[90] = (byte)'E'; }
            (descriptor[0] == 2 ? Encoding.BigEndianUnicode.GetBytes("ТЕСТ") : Encoding.ASCII.GetBytes("TESTVOL")).CopyTo(descriptor[40..]);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[80..], 24); BinaryPrimitives.WriteUInt32BigEndian(descriptor[84..], 24);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[128..], 2048); BinaryPrimitives.WriteUInt16BigEndian(descriptor[130..], 2048);
            IsoRecord(descriptor[156..], new byte[] { 0 }, 2, 20, 2048);
        }
        var directory = bytes.AsSpan(20 * 2048, 2048); var offset = IsoRecord(directory, new byte[] { 0 }, 2, 20, 2048);
        offset += IsoRecord(directory[offset..], new byte[] { 1 }, 2, 20, 2048);
        offset += IsoRecord(directory[offset..], unicode ? Encoding.BigEndianUnicode.GetBytes("Привет.txt;1") : Encoding.ASCII.GetBytes("HELLO.TXT;1"), 0, 21, 123);
        IsoRecord(directory[offset..], unicode ? Encoding.BigEndianUnicode.GetBytes("Папка") : Encoding.ASCII.GetBytes("FOLDER"), 2, 22, 2048);
        return Write(root, unicode ? "joliet.img" : "plain.iso", bytes);
    }
    private static int IsoRecord(Span<byte> record, byte[] name, byte flags, uint extent, uint length)
    {
        var size = (33 + name.Length + 1) & ~1; record[0] = (byte)size;
        BinaryPrimitives.WriteUInt32LittleEndian(record[2..], extent); BinaryPrimitives.WriteUInt32BigEndian(record[6..], extent);
        BinaryPrimitives.WriteUInt32LittleEndian(record[10..], length); BinaryPrimitives.WriteUInt32BigEndian(record[14..], length);
        record[25] = flags; record[28] = 1; record[31] = 1; record[32] = (byte)name.Length; name.CopyTo(record[33..]); return size;
    }
    internal static string Sqlite(string root)
    {
        var path = Path.Combine(root, "rows.sqlite");
        if (Native.SqliteOpen(Encoding.UTF8.GetBytes(path + '\0'), out var database) != 0) throw new IOException("Fixture SQLite open failed.");
        try
        {
            var sql = "CREATE TABLE items(id INTEGER,name TEXT,payload BLOB);" +
                "INSERT INTO items VALUES(1,'Привет SQLite',X'010203');" +
                string.Concat(Enumerable.Range(2, 15).Select(index => $"INSERT INTO items VALUES({index},'fixture-row-{index}',NULL);")) +
                "CREATE TABLE \"odd\"\"table\"(value TEXT); INSERT INTO \"odd\"\"table\" VALUES('quoted identifier works');" +
                "CREATE VIEW never_execute AS SELECT load_extension('never-load-preview-fixture');";
            var result = Native.SqliteExec(database, Encoding.UTF8.GetBytes(sql + '\0'), IntPtr.Zero, IntPtr.Zero, out var error);
            if (error != IntPtr.Zero) Native.SqliteFree(error);
            if (result != 0) throw new IOException("Fixture SQLite SQL failed.");
        }
        finally { Native.SqliteClose(database); }
        return path;
    }
    internal static string ModelZip(string root, string name, int count = 1, uint? forgedExpandedLength = null)
    {
        var path = Path.Combine(root, name); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var output = File.Create(path))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
            for (var index = 0; index < count; index++)
            {
                var entry = archive.CreateEntry(index == 0 ? "3D/3dmodel.model" : $"part-{index}.xml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("<model unit=\"millimeter\" xmlns=\"http://schemas.microsoft.com/3dmanufacturing/core/2015/02\"><resources><object id=\"1\" type=\"model\"><mesh><vertices><vertex x=\"0\" y=\"0\" z=\"0\"/><vertex x=\"1\" y=\"0\" z=\"0\"/><vertex x=\"0\" y=\"1\" z=\"0\"/></vertices><triangles><triangle v1=\"0\" v2=\"1\" v3=\"2\"/></triangles></mesh></object></resources><build><item objectid=\"1\"/></build></model>");
            }
        if (forgedExpandedLength is { } length)
        {
            // Metadata-only bomb: the model guard must reject before inflating.
            var bytes = File.ReadAllBytes(path);
            for (var index = 0; index + 46 < bytes.Length; index++)
                if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(index)) == 0x02014B50)
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(index + 24), length);
            File.WriteAllBytes(path, bytes);
        }
        return path;
    }
    internal static string EmptyEvtx(string root)
    {
        var path = Path.Combine(root, "empty-generated.evtx");
        using var session = new EventLogSession();
        // Mutually exclusive predicates export zero records; no personal/system
        // event content is copied into these generated fixtures.
        session.ExportLog("Application", PathType.LogName, "*[System[(EventID=0) and (EventID=1)]]", path);
        return path;
    }
    private static void U16(Stream output, ushort value, bool big = false)
    { Span<byte> data = stackalloc byte[2]; if (big) BinaryPrimitives.WriteUInt16BigEndian(data, value); else BinaryPrimitives.WriteUInt16LittleEndian(data, value); output.Write(data); }
    private static void U32(Stream output, uint value, bool big = false)
    { Span<byte> data = stackalloc byte[4]; if (big) BinaryPrimitives.WriteUInt32BigEndian(data, value); else BinaryPrimitives.WriteUInt32LittleEndian(data, value); output.Write(data); }
    private static void U64(Stream output, ulong value, bool big = false)
    { Span<byte> data = stackalloc byte[8]; if (big) BinaryPrimitives.WriteUInt64BigEndian(data, value); else BinaryPrimitives.WriteUInt64LittleEndian(data, value); output.Write(data); }
}
