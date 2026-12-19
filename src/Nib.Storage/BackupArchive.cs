using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using Nib.Core.Serialization;

namespace Nib.Storage;

/// <summary>
/// The inside of a .nibpkg: a zip, like a .docx, holding the notebooks as they were on one or more days. Ink is packed page by
/// page (<see cref="InkPack"/>) and pictures and PDFs are stored once, so another day only adds the pages that changed.
/// <list type="bullet">
/// <item><c>manifest.txt</c>: the days, for people and for the list in the settings;</item>
/// <item><c>days</c>: for every day the database without ink and files, and which of the parts below belong to it;</item>
/// <item><c>i/…</c>: the ink of one page, named after its content;</item>
/// <item><c>f/…</c>: one picture or PDF.</item>
/// </list>
/// </summary>
public static class BackupArchive
{
    private const string ManifestName = "manifest.txt", DaysName = "days";
    private const int HashBytes = 12;

    private sealed class Day
    {
        public DateTime Time;
        public List<(long Page, string Part)> Ink = new();
        public List<string> Files = new();
        public byte[] Skeleton = Array.Empty<byte>();
    }

    /// <summary>The days in the file, newest first. Empty when it is no such file (or an older kind of backup).</summary>
    public static List<DateTime> Days(string path)
    {
        var days = new List<DateTime>();
        if (!File.Exists(path)) return days;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            if (zip.GetEntry(ManifestName) is not { } entry || zip.GetEntry(DaysName) is null) return days;
            using var r = new StreamReader(entry.Open());
            while (r.ReadLine() is { } line)
                if (line.StartsWith("day=", StringComparison.Ordinal) && DateTime.TryParseExact(line.AsSpan(4), "yyyy-MM-dd HH:mm:ss",
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t))
                    days.Add(t);
        }
        catch (InvalidDataException) { days.Clear(); }
        return days;
    }

    /// <summary>
    /// Adds the notebooks in <paramref name="snapshot"/> (a finished database copy, which this empties) to the backup at
    /// <paramref name="path"/> and drops all but the newest <paramref name="keep"/> days. The file there is only replaced once the
    /// new one is complete and what was packed has been read back.
    /// </summary>
    public static void Add(string snapshot, string path, DateTime time, int keep = 1)
    {
        string tmp = path + ".tmp";
        try
        {
            File.Delete(tmp);
            using (var old = keep > 1 && Days(path).Count > 0 ? ZipFile.OpenRead(path) : null)
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                var days = old is null ? new List<Day>() : ReadDays(old);
                if (days.Count >= keep) days.RemoveRange(Math.Max(0, keep - 1), days.Count - Math.Max(0, keep - 1));
                var written = new HashSet<string>(StringComparer.Ordinal);
                foreach (var d in days)
                {
                    foreach (var (_, part) in d.Ink) if (!CopyPart(old, zip, part, written)) throw Damaged();
                    foreach (string part in d.Files) if (!CopyPart(old, zip, part, written)) throw Damaged();
                }
                var day = new Day { Time = new DateTime(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond) };
                TakeApart(snapshot, day, zip, old, written);
                days.Insert(0, day);
                Store(zip, DaysName, Squeeze(WriteDays(days)));
                using var w = new StreamWriter(zip.CreateEntry(ManifestName, CompressionLevel.SmallestSize).Open());
                w.Write("Nib backup\nformat=2\n");
                foreach (var d in days) w.Write($"day={d.Time.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}\n");
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Writes the notebooks of a day (the newest when null) to a new database at <paramref name="database"/>.</summary>
    public static void Extract(string path, DateTime? time, string database)
    {
        using var zip = ZipFile.OpenRead(path);
        var days = ReadDays(zip);
        var day = time is { } t ? days.Find(d => Math.Abs((d.Time - t).TotalSeconds) < 1) : days.Count > 0 ? days[0] : null;
        if (day is null) throw new InvalidDataException("This backup does not contain that day.");
        File.WriteAllBytes(database, day.Skeleton);
        using var db = new SqliteDb(database);
        db.Execute("PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF;");
        db.InTransaction(() =>
        {
            var put = db.Prepare("INSERT INTO strokes(page_id, id, z, layer, data) VALUES(?1,?2,?3,?4,?5)");
            foreach (var (page, part) in day.Ink)
                foreach (var s in UnpackInk(ReadPart(zip, part)))
                {
                    put.Bind(1, page).Bind(2, s.Id).Bind(3, s.Z).Bind(4, s.Layer).Bind(5, s.Data.Span);
                    put.Run();
                }
            var assets = new Dictionary<string, string>(StringComparer.Ordinal);
            var list = db.Prepare("SELECT id FROM assets");
            while (list.Step()) { string id = list.GetString(0)!; assets[FilePart(id)] = id; }
            list.Reset();
            var fill = db.Prepare("UPDATE assets SET data=?2 WHERE id=?1");
            foreach (string part in day.Files)
            {
                if (!assets.TryGetValue(part, out var id)) continue;
                fill.Bind(1, id).Bind(2, UnpackFile(ReadPart(zip, part)).AsSpan());
                fill.Run();
            }
        });
        db.Execute("PRAGMA synchronous=FULL;");
    }

    /// <summary>Moves ink and files out of the snapshot into parts, and what is left into the day.</summary>
    private static void TakeApart(string snapshot, Day day, ZipArchive zip, ZipArchive? old, HashSet<string> written)
    {
        string rest = snapshot + ".rest";
        File.Delete(rest);
        try
        {
            using (var db = new SqliteDb(snapshot))
            {
                var rows = new List<InkRow>();
                long page = 0;
                void EndPage()
                {
                    if (rows.Count == 0) return;
                    string part = "i/" + InkHash(rows);
                    day.Ink.Add((page, part));
                    if (!written.Contains(part) && !CopyPart(old, zip, part, written))
                    {
                        Store(zip, part, PackInk(rows));
                        written.Add(part);
                    }
                    rows.Clear();
                }
                var st = db.Prepare("SELECT page_id, id, z, layer, data FROM strokes ORDER BY page_id, id");
                while (st.Step())
                {
                    if (st.GetInt64(0) != page) EndPage();
                    page = st.GetInt64(0);
                    rows.Add(new InkRow(st.GetInt64(1), st.GetInt64(2), st.GetInt64(3), st.GetBlob(4).ToArray()));
                }
                EndPage();
                st.Reset();

                st = db.Prepare("SELECT id, data FROM assets");
                while (st.Step())
                {
                    string part = FilePart(st.GetString(0)!);
                    day.Files.Add(part);
                    if (written.Contains(part) || CopyPart(old, zip, part, written)) continue;
                    Store(zip, part, PackFile(st.GetBlob(1).ToArray()));
                    written.Add(part);
                }
                st.Reset();
                // Page pictures are drawn again when they are needed.
                db.Execute("PRAGMA journal_mode=OFF; PRAGMA synchronous=OFF; DELETE FROM strokes; DELETE FROM thumbs; UPDATE assets SET data=x'';");
                db.Execute("VACUUM INTO '" + rest.Replace("'", "''") + "'");
            }
            day.Skeleton = File.ReadAllBytes(rest);
        }
        finally { File.Delete(rest); }
    }

    // ---------------------------------------------------------------- parts

    private static string FilePart(string assetId) => "f/" + Name(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(assetId)));

    private static string Name(ReadOnlySpan<byte> hash) => Convert.ToBase64String(hash[..HashBytes]).Replace('/', '_').Replace('+', '-');

    private static byte[] HashOf(string part) => Convert.FromBase64String(part[2..].Replace('_', '/').Replace('-', '+'));

    private static void Store(ZipArchive zip, string name, byte[] data)
    {
        using var s = zip.CreateEntry(name, CompressionLevel.NoCompression).Open(); // squeezed already
        s.Write(data);
    }

    private static bool CopyPart(ZipArchive? from, ZipArchive to, string part, HashSet<string> written)
    {
        if (from?.GetEntry(part) is not { } entry) return false;
        if (!written.Add(part)) return true;
        byte[] data = ReadPart(from, part);
        Checked(data);
        Store(to, part, data);
        return true;
    }

    private static byte[] ReadPart(ZipArchive zip, string part)
    {
        var entry = zip.GetEntry(part) ?? throw Damaged();
        using var s = entry.Open();
        var data = new byte[entry.Length];
        s.ReadExactly(data);
        return data;
    }

    private static InvalidDataException Damaged() => new("This backup is damaged.");

    internal readonly record struct InkRow(long Id, long Z, long Layer, ReadOnlyMemory<byte> Data);

    private static string InkHash(List<InkRow> rows)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> head = stackalloc byte[28];
        foreach (var r in rows)
        {
            BinaryPrimitives.WriteInt64LittleEndian(head, r.Id);
            BinaryPrimitives.WriteInt64LittleEndian(head[8..], r.Z);
            BinaryPrimitives.WriteInt64LittleEndian(head[16..], r.Layer);
            BinaryPrimitives.WriteInt32LittleEndian(head[24..], r.Data.Length);
            sha.AppendData(head);
            sha.AppendData(r.Data.Span);
        }
        return Name(sha.GetHashAndReset());
    }

    private const int Packed = 1, Plain = 2;

    /// <summary>The ink of a page: ids, order and layers as columns, then the strokes.</summary>
    internal static byte[] PackInk(List<InkRow> rows)
    {
        // Ids are a time with a counter below it: kept apart, both are small numbers.
        const int CounterBits = 22;
        var columns = new VarintWriter(rows.Count * 8 + 64);
        long time = 0, counter = 0, z = 0;
        foreach (var r in rows) { columns.SVar((r.Id >> CounterBits) - time); time = r.Id >> CounterBits; }
        foreach (var r in rows) { long c = r.Id & ((1 << CounterBits) - 1); columns.SVar(c - counter); counter = c; }
        foreach (var r in rows) { columns.SVar(r.Z - z); z = r.Z; }
        foreach (var r in rows) columns.SVar(r.Layer);
        int total = 0;
        foreach (var r in rows) total = checked(total + r.Data.Length);
        var ink = new byte[total];
        var lengths = new int[rows.Count];
        int at = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            rows[i].Data.Span.CopyTo(ink.AsSpan(at));
            at += lengths[i] = rows[i].Data.Length;
        }
        byte[] head = Squeeze(columns.ToArray());
        byte[] body = InkPack.Pack(ink, lengths);
        // A backup nobody can read is worse than a large one: what was packed is read back, and kept plain if it differs.
        bool good = InkPack.Unpack(body, lengths.Length, total) is { } back && back.Data.AsSpan().SequenceEqual(ink) && back.Lengths.AsSpan().SequenceEqual(lengths);
        var w = new VarintWriter(head.Length + body.Length + 32);
        if (!good)
        {
            var plain = new VarintWriter(total + lengths.Length * 3);
            foreach (int n in lengths) plain.UVar((ulong)n);
            plain.Bytes(ink);
            body = Squeeze(plain.ToArray());
        }
        w.Byte((byte)(good ? Packed : Plain));
        w.UVar((ulong)rows.Count);
        w.UVar((ulong)total);
        w.UVar((ulong)head.Length);
        w.Bytes(head);
        w.Bytes(body);
        return WithCheck(w.WrittenSpan);
    }

    internal static List<InkRow> UnpackInk(byte[] part)
    {
        var data = Checked(part);
        var r = new VarintReader(data);
        int kind = r.Byte();
        int count = checked((int)r.UVar()), total = checked((int)r.UVar()), headLength = checked((int)r.UVar());
        var head = Expand(r.Bytes(headLength));
        byte[] body = r.Bytes(r.Remaining).ToArray();
        byte[] ink;
        int[] lengths;
        if (kind == Packed)
        {
            if (InkPack.Unpack(body, count, total) is not { } u) throw Damaged();
            (ink, lengths) = u;
        }
        else if (kind == Plain)
        {
            byte[] plain = Expand(body);
            var p = new VarintReader(plain);
            lengths = new int[count];
            for (int i = 0; i < count; i++) lengths[i] = checked((int)p.UVar());
            ink = p.Bytes(p.Remaining).ToArray();
        }
        else throw new InvalidDataException("This backup was made by a newer Nib.");

        var c = new VarintReader(head);
        var ids = new long[count];
        long last = 0;
        for (int i = 0; i < count; i++) ids[i] = (last += c.SVar()) << 22;
        last = 0;
        for (int i = 0; i < count; i++) ids[i] |= last += c.SVar();
        var zs = new long[count];
        last = 0;
        for (int i = 0; i < count; i++) zs[i] = last += c.SVar();
        var rows = new List<InkRow>(count);
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            rows.Add(new InkRow(ids[i], zs[i], c.SVar(), ink.AsMemory(at, lengths[i])));
            at += lengths[i];
        }
        return rows;
    }

    /// <summary>Pictures are mostly compressed already; PDFs, screenshots and drawings often still shrink.</summary>
    private static byte[] PackFile(byte[] data)
    {
        byte[] squeezed = Squeeze(data);
        bool worth = squeezed.Length < data.Length;
        var body = worth ? squeezed : data;
        var o = new byte[body.Length + 1];
        o[0] = (byte)(worth ? Packed : Plain);
        body.CopyTo(o, 1);
        return WithCheck(o);
    }

    private static byte[] UnpackFile(byte[] part)
    {
        var data = Checked(part);
        return data[0] == Packed ? Expand(data[1..]) : data[1..].ToArray();
    }

    // ---------------------------------------------------------------- days

    private static byte[] WriteDays(List<Day> days)
    {
        var w = new VarintWriter(1 << 16);
        w.UVar((ulong)days.Count);
        foreach (var d in days)
        {
            w.UVar((ulong)d.Time.Ticks);
            w.UVar((ulong)d.Ink.Count);
            foreach (var (page, part) in d.Ink) { w.UVar((ulong)page); w.Bytes(HashOf(part)); }
            w.UVar((ulong)d.Files.Count);
            foreach (string part in d.Files) w.Bytes(HashOf(part));
            w.UVar((ulong)d.Skeleton.Length);
            w.Bytes(d.Skeleton);
        }
        return WithCheck(w.WrittenSpan);
    }

    private static List<Day> ReadDays(ZipArchive zip)
    {
        var data = Checked(Expand(ReadPart(zip, DaysName)));
        var r = new VarintReader(data);
        var days = new List<Day>();
        int n = checked((int)r.UVar());
        for (int i = 0; i < n; i++)
        {
            var d = new Day { Time = new DateTime((long)r.UVar()) };
            int ink = checked((int)r.UVar());
            for (int k = 0; k < ink; k++) { long page = (long)r.UVar(); d.Ink.Add((page, "i/" + Name(r.Bytes(HashBytes)))); }
            int files = checked((int)r.UVar());
            for (int k = 0; k < files; k++) d.Files.Add("f/" + Name(r.Bytes(HashBytes)));
            d.Skeleton = r.Bytes(checked((int)r.UVar())).ToArray();
            days.Add(d);
        }
        return days;
    }

    // ---------------------------------------------------------------- bytes

    private static byte[] WithCheck(ReadOnlySpan<byte> data)
    {
        var o = new byte[data.Length + 4];
        SHA256.HashData(data).AsSpan(0, 4).CopyTo(o);
        data.CopyTo(o.AsSpan(4));
        return o;
    }

    private static ReadOnlySpan<byte> Checked(byte[] data)
    {
        if (data.Length < 5 || !SHA256.HashData(data.AsSpan(4)).AsSpan(0, 4).SequenceEqual(data.AsSpan(0, 4))) throw Damaged();
        return data.AsSpan(4);
    }

    /// <summary>The strongest setting is slow, so very large data gets the one below it.</summary>
    private static byte[] Squeeze(ReadOnlySpan<byte> data)
    {
        var o = new byte[BrotliEncoder.GetMaxCompressedLength(data.Length)];
        if (!BrotliEncoder.TryCompress(data, o, out int n, data.Length > 8 << 20 ? 9 : 11, 24)) throw new InvalidOperationException("Could not compress the backup.");
        return o[..n];
    }

    private static byte[] Expand(ReadOnlySpan<byte> data)
    {
        using var from = new BrotliStream(new MemoryStream(data.ToArray()), CompressionMode.Decompress);
        using var to = new MemoryStream();
        from.CopyTo(to);
        return to.ToArray();
    }
}
