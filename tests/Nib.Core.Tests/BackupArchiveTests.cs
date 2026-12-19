using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

/// <summary>Backups take little space and always give back exactly what went in.</summary>
public sealed class BackupArchiveTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nib-backup").FullName;
    private readonly NoteStore _store;

    public BackupArchiveTests() => _store = new NoteStore(Path.Combine(_dir, "notebooks.db"));

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_dir, true);
    }

    /// <summary>A written line: loops that get lighter and heavier, with the uneven steps of a real pen.</summary>
    private static Stroke Written(int seed, int n, StrokeFlags flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt)
    {
        var r = new Random(seed);
        var pts = new InkPoint[n];
        int t = 0;
        double x0 = r.Next(20, 700), y0 = r.Next(20, 900);
        for (int i = 0; i < n; i++)
        {
            double a = i * 0.21 + seed;
            pts[i] = new InkPoint((float)(x0 + i * 0.4 + 9 * Math.Sin(a)), (float)(y0 + 11 * Math.Cos(a * 1.1)),
                MathF.Round((float)(2048 + 1500 * Math.Sin(i * 0.05)) + r.Next(-9, 9)) / 4096f,
                (flags & StrokeFlags.HasTilt) != 0 ? 22 + r.Next(0, 3) * 0.5f : 0, (flags & StrokeFlags.HasTilt) != 0 ? -14 : 0,
                (flags & StrokeFlags.HasTwist) != 0 ? r.Next(0, 3599) / 10f : -1, t);
            t += r.Next(3, 5);
        }
        var (width, dyn) = PenPreset.DefaultsFor(PenKind.Fountain);
        return new Stroke(IdGenerator.Next(), seed, seed % 5 == 0 ? PenKind.Pencil : PenKind.Fountain, 0xFF101828, width, dyn, flags, pts);
    }

    private static List<byte[]> Blobs()
    {
        var r = new Random(5);
        var list = new List<byte[]>();
        for (int i = 0; i < 40; i++) list.Add(InkCodec.Encode(Written(i, 1 + r.Next(0, 160), (StrokeFlags)(1 | (i % 4) << 1))));
        var noise = new byte[300];
        r.NextBytes(noise);
        list.Add(noise);
        list.Add(Array.Empty<byte>());
        list.Add(list[0][..^1]); // cut off
        var odd = new byte[list[3].Length + 2]; // something after the last point
        list[3].CopyTo(odd, 0);
        list.Add(odd);
        list.Add(InkCodec.Encode(new Stroke(1, 1, PenKind.Marker, 0xFFFF0000, 9, new PenDynamics { Curve = new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f), (0.3f, 0.6f), (1f, 1f) }, 0, 1) },
            StrokeFlags.HasPressure, new[] { new InkPoint(-900000, 900000, 0.123f, 0, 0, -1, 0), new InkPoint(900000, -900000, 1, 0, 0, -1, int.MaxValue) })));
        return list;
    }

    [Fact]
    public void Packed_ink_comes_back_exactly_and_is_the_same_in_rust_and_csharp()
    {
        var blobs = Blobs();
        byte[] data = blobs.SelectMany(b => b).ToArray();
        int[] lengths = blobs.Select(b => b.Length).ToArray();
        byte[] managed = InkPack.PackManaged(data, lengths);
        var back = InkPack.UnpackManaged(managed, lengths.Length, data.Length);
        Assert.Equal(data, back!.Value.Data);
        Assert.Equal(lengths, back.Value.Lengths);

        Assert.True(Nib.Core.Native.NibNative.HasInkPack);
        Assert.Equal(managed, InkPack.Pack(data, lengths));
        back = InkPack.Unpack(managed, lengths.Length, data.Length);
        Assert.Equal(data, back!.Value.Data);
        Assert.Equal(lengths, back.Value.Lengths);
    }

    [Fact]
    public void Damaged_ink_is_refused_or_wrong_but_never_crashes()
    {
        var blobs = Blobs();
        byte[] data = blobs.SelectMany(b => b).ToArray();
        int[] lengths = blobs.Select(b => b.Length).ToArray();
        byte[] packed = InkPack.Pack(data, lengths);
        var r = new Random(3);
        for (int i = 0; i < 12; i++)
        {
            var bad = (byte[])packed.Clone();
            for (int k = 0; k < 4; k++) bad[r.Next(bad.Length)] ^= (byte)r.Next(1, 255);
            var a = InkPack.Unpack(bad, lengths.Length, data.Length);
            var b = InkPack.UnpackManaged(bad, lengths.Length, data.Length);
            Assert.Equal(a is null, b is null);
            if (a is not null) Assert.Equal(a.Value.Data, b!.Value.Data);
        }
        Assert.Null(InkPack.Unpack(packed[..(packed.Length / 3)], lengths.Length, data.Length));
    }

    private PageInfo Page(string name, int strokes, int seed)
    {
        var nb = _store.CreateNotebook(name, 0xFF2266AA);
        var page = _store.CreatePage(_store.CreateSection(nb.Id, null, "S", 0xFF22AA66).Id, name, new PageLayout());
        _store.Save(new PageChangeSet { PageId = page.Id, UpsertStrokes = Enumerable.Range(seed, strokes).Select(i => Written(i, 60)).ToArray() });
        return page;
    }

    private string Snapshot()
    {
        string p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".db");
        _store.BackupTo(p);
        return p;
    }

    private static void Same(NoteStore a, NoteStore b, long page)
    {
        var (x, y) = (a.LoadPage(page)!, b.LoadPage(page)!);
        Assert.Equal(x.Title, y.Title);
        Assert.Equal(x.Strokes.Select(s => (s.Id, s.Z, s.Layer, Convert.ToHexString(InkCodec.Encode(s)))), y.Strokes.Select(s => (s.Id, s.Z, s.Layer, Convert.ToHexString(InkCodec.Encode(s)))));
        Assert.Equal(x.Texts.Select(t => Convert.ToHexString(TextCodec.Encode(t))), y.Texts.Select(t => Convert.ToHexString(TextCodec.Encode(t))));
    }

    [Fact]
    public void Another_day_only_adds_what_changed_and_every_day_can_be_restored()
    {
        var page = Page("Math", 60, 0);
        var other = Page("Art", 60, 100);
        var asset = new Asset(Asset.IdFor(new byte[] { 1, 2, 3 }), AssetKind.Picture, 3, 1, "p", new byte[] { 1, 2, 3 });
        _store.PutAsset(asset);
        string path = Path.Combine(_dir, AutoBackupPlan.ArchiveName);
        var monday = new DateTime(2026, 12, 14, 9, 30, 5);
        BackupArchive.Add(Snapshot(), path, monday, 3);
        long first = new FileInfo(path).Length;
        long database = new FileInfo(Snapshot()).Length;
        Assert.True(first * 3 < database, $"{first} of {database}");

        _store.Save(new PageChangeSet { PageId = page.Id, UpsertStrokes = new[] { Written(500, 80) } });
        BackupArchive.Add(Snapshot(), path, monday.AddDays(1), 3);
        long second = new FileInfo(path).Length;
        Assert.True(second - first < first * 0.7, $"{first} then {second}"); // only the one page

        Assert.Equal(new[] { monday.AddDays(1), monday }, BackupArchive.Days(path));
        Assert.Equal(2, AutoBackupPlan.List(_dir).Count);

        string db = Path.Combine(_dir, "a.db");
        BackupPackage.Extract(path, null, db);
        using (var copy = new NoteStore(db))
        {
            Same(_store, copy, page.Id);
            Same(_store, copy, other.Id);
            Assert.Equal(asset.Data, copy.GetAsset(asset.Id)!.Data);
        }
        db = Path.Combine(_dir, "b.db");
        BackupPackage.Extract(path, monday, db);
        using (var copy = new NoteStore(db)) Assert.Equal(60, copy.LoadPage(page.Id)!.Strokes.Count);
        Assert.Throws<InvalidDataException>(() => BackupPackage.Extract(path, monday.AddDays(9), Path.Combine(_dir, "c.db")));

        for (int i = 2; i < 6; i++) BackupArchive.Add(Snapshot(), path, monday.AddDays(i), 3);
        Assert.Equal(new[] { monday.AddDays(5), monday.AddDays(4), monday.AddDays(3) }, BackupArchive.Days(path));
        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(2, zip.Entries.Count(e => e.FullName.StartsWith("i/"))); // the old state of the page is gone
    }

    [Fact]
    public void Older_backups_are_still_restored_and_aged_out()
    {
        Page("Math", 3, 0);
        string old = Path.Combine(_dir, AutoBackupPlan.FileName(new DateTime(2026, 12, 1, 8, 0, 0)));
        using (var zip = ZipFile.Open(old, ZipArchiveMode.Create)) zip.CreateEntryFromFile(Snapshot(), "notebooks.db");
        string db = Path.Combine(_dir, "a.db");
        BackupPackage.Extract(old, null, db);
        using (var copy = new NoteStore(db)) Assert.Single(copy.ListNotebooks(), n => n.Name == "Math");

        string path = Path.Combine(_dir, AutoBackupPlan.ArchiveName);
        BackupArchive.Add(Snapshot(), path, new DateTime(2026, 12, 2), 2);
        Assert.Equal(new[] { path, old }, AutoBackupPlan.List(_dir).Select(x => x.Path));
        Assert.Empty(AutoBackupPlan.ToDelete(AutoBackupPlan.List(_dir), 2));
        BackupArchive.Add(Snapshot(), path, new DateTime(2026, 12, 3), 2);
        Assert.Equal(new[] { old }, AutoBackupPlan.ToDelete(AutoBackupPlan.List(_dir), 2)); // never the file with the days in it
    }

    [Fact]
    public void A_damaged_backup_is_refused()
    {
        Page("Math", 20, 0);
        string path = Path.Combine(_dir, "x.nibpkg");
        BackupPackage.Write(Snapshot(), path, DateTime.Now);
        var bytes = File.ReadAllBytes(path);
        bytes[200] ^= 0x55;
        File.WriteAllBytes(path, bytes);
        string db = Path.Combine(_dir, "a.db");
        Assert.Throws<InvalidDataException>(() => BackupPackage.Extract(path, null, db));
        Assert.False(File.Exists(db));
    }
}
