using System;
using System.Collections.Generic;
using System.Linq;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

public class SaveQueueTests
{
    private static PageChangeSet Set(long page, params Stroke[] strokes) => new() { PageId = page, UpsertStrokes = strokes };
    private static Stroke S(long id, uint color = 0xFF000000) => TestStrokes.Make(TestStrokes.Line(0, 0, 50, 0, 8), id: id, color: color);

    [Fact]
    public void A_failed_save_is_kept_and_written_first_once_saving_works_again()
    {
        var q = new SaveQueue();
        var written = new List<PageChangeSet>();
        bool diskFull = true;
        void Write(PageChangeSet c) { if (diskFull) throw new System.IO.IOException("disk full"); written.Add(c); }

        var older = Set(1, S(10));
        var newer = Set(1, S(10, 0xFFFF0000)); // the same stroke, recolored later
        Assert.NotNull(q.Drain(older, Write));
        Assert.NotNull(q.Drain(newer, Write));
        Assert.Equal(2, q.Count);              // nothing lost, nothing written out of order

        diskFull = false;
        Assert.Null(q.Drain(null, Write));    // the retry
        Assert.Equal(new[] { older, newer }, written); // oldest first: the recolored version ends up on disk
        Assert.Equal(0, q.Count);
    }

    [Fact]
    public void A_change_set_that_can_never_be_written_is_dropped_without_blocking_later_saves()
    {
        var q = new SaveQueue();
        var written = new List<PageChangeSet>();
        Exception? reported = null;
        q.Discarded += (_, e) => reported = e;
        var poison = Set(1, S(1));
        var good = Set(1, S(2));
        void Write(PageChangeSet c) { if (c == poison) throw new SqliteException(19, "constraint failed"); written.Add(c); }

        Assert.Null(q.Drain(poison, Write));
        Assert.Null(q.Drain(good, Write));
        Assert.Equal(new[] { good }, written);
        Assert.IsType<SqliteException>(reported);
    }

    [Theory]
    [InlineData(5, true)]   // busy
    [InlineData(13, true)]  // disk full
    [InlineData(10, true)]  // I/O error
    [InlineData(8, true)]   // read-only (e.g. a OneDrive file that is locked)
    [InlineData(19, false)] // constraint: retrying cannot help
    public void Only_errors_that_can_clear_up_are_retried(int code, bool transient) =>
        Assert.Equal(transient, SaveQueue.IsTransient(new SqliteException(code, "x")));

    [Fact]
    public void Storage_service_reports_a_dropped_change_set_and_keeps_saving()
    {
        using var tmp = new TempDb();
        long pageId;
        using (var setup = new NoteStore(tmp.Path))
        {
            var nb = setup.CreateNotebook("N", 0xFF000000);
            var sec = setup.CreateSection(nb.Id, null, "S", 0xFF000000);
            pageId = setup.CreatePage(sec.Id, "P", new PageLayout()).Id;
        }
        using var storage = new StorageService(tmp.Path);
        Exception? discarded = null;
        storage.ChangesDiscarded += e => discarded = e;

        storage.Save(Set(987654321, S(1))).Wait(); // no such page: the foreign key can never be satisfied
        storage.Save(Set(pageId, S(2))).Wait();
        storage.Flush(TimeSpan.FromSeconds(5));

        Assert.NotNull(discarded);
        Assert.Equal(0, storage.UnsavedCount);
        var page = storage.Read(s => s.LoadPage(pageId)).Result!;
        Assert.Equal(new long[] { 2 }, page.Strokes.Select(s => s.Id).ToArray());
    }
}
