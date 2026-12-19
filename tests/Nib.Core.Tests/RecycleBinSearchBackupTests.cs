using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

public sealed class RecycleBinSearchBackupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nib-bin-" + Guid.NewGuid().ToString("N"));
    private readonly NoteStore _store;

    public RecycleBinSearchBackupTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new NoteStore(Path.Combine(_dir, "notebooks.db"));
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void AddText(long pageId, long id, string text) =>
        _store.Save(new PageChangeSet { PageId = pageId, UpsertTexts = new[] { new TextContainer(id, id, 10, 10, 200, RichText.FromPlain(text)) } });

    [Fact]
    public void Text_search_matches_every_word_in_any_order_ignoring_case_beyond_ascii()
    {
        var tokens = TextSearch.Tokenize("ЗДРАВЕЙ свят");
        Assert.True(TextSearch.Matches("Свят, здравей!", tokens));
        Assert.False(TextSearch.Matches("здравей", tokens));
        Assert.Empty(TextSearch.Tokenize("a"));
        Assert.Empty(TextSearch.Tokenize("   "));
    }

    [Fact]
    public void Snippet_points_at_the_match_inside_a_long_line()
    {
        string text = "first line\n" + string.Join(' ', Enumerable.Repeat("filler", 40)) + " needle " + string.Join(' ', Enumerable.Repeat("tail", 40));
        var (snippet, start, length) = TextSearch.Snippet(text, TextSearch.Tokenize("needle"));
        Assert.Equal("needle", snippet.Substring(start, length));
        Assert.StartsWith("…", snippet);
        Assert.EndsWith("…", snippet);
        Assert.DoesNotContain('\n', snippet);
        Assert.InRange(snippet.Length, 10, TextSearch.SnippetLength + 2);
    }

    [Fact]
    public void Ink_words_round_trip_and_damaged_data_reads_as_empty()
    {
        var words = new List<InkWord> { new("hello", new RectF(1, 2, 30, 12), 0), new("world", new RectF(35, 2, 60, 12), 0), new("next", new RectF(1, 20, 30, 32), 1) };
        Assert.Equal("hello world\nnext", InkWords.Text(words));
        var bytes = InkWords.Encode(words);
        Assert.Equal(words, InkWords.Decode(bytes));
        Assert.Equal(words[1].Area, InkWords.FindArea(words, TextSearch.Tokenize("WORLD")));
        Assert.Empty(InkWords.Decode(bytes.AsSpan(0, bytes.Length / 2)));
        Assert.Empty(InkWords.Decode(default));
    }

    [Fact]
    public void Automatic_backups_run_once_a_day_and_only_ever_drop_their_own_files()
    {
        var now = new DateTime(2026, 12, 14, 9, 30, 0);
        for (int i = 0; i < 9; i++) File.WriteAllText(Path.Combine(_dir, AutoBackupPlan.FileName(now.AddDays(-i))), "x");
        File.WriteAllText(Path.Combine(_dir, "Nib backup 2020-01-01.nibpkg"), "mine");
        File.WriteAllText(Path.Combine(_dir, "Nib automatic backup keep me.nibpkg"), "mine");
        var list = AutoBackupPlan.List(_dir);
        Assert.Equal(9, list.Count);
        Assert.Equal(now, list[0].Time);
        Assert.False(AutoBackupPlan.IsDue(list[0].Time, now.AddHours(5)));
        Assert.True(AutoBackupPlan.IsDue(list[0].Time, now.AddDays(1)));
        Assert.True(AutoBackupPlan.IsDue(null, now));
        var old = AutoBackupPlan.ToDelete(list, 7);
        Assert.Equal(new[] { now.AddDays(-7), now.AddDays(-8) }, old.Select(p => AutoBackupPlan.TimeOf(Path.GetFileName(p))!.Value));
        Assert.Equal(8, AutoBackupPlan.ToDelete(list, 0).Count); // the newest always stays
    }

    [Fact]
    public void Backup_package_holds_an_openable_copy_of_the_notebooks()
    {
        string snap = Path.Combine(_dir, "snap.db"), pkg = Path.Combine(_dir, "b.nibpkg");
        _store.BackupTo(snap);
        BackupPackage.Write(snap, pkg, DateTime.Now);
        Assert.False(File.Exists(pkg + ".tmp"));
        string outDb = Path.Combine(_dir, "out.db");
        BackupPackage.Extract(pkg, null, outDb);
        using var copy = new NoteStore(outDb, readOnly: true);
        Assert.Equal(_store.ListNotebooks().Count, copy.ListNotebooks().Count);
    }

    private (NotebookInfo Nb, SectionInfo Sec, PageInfo Page) Make(string name)
    {
        var nb = _store.CreateNotebook(name, 0xFF2266AA);
        var sec = _store.CreateSection(nb.Id, null, name + " section", 0xFF22AA66);
        return (nb, sec, _store.CreatePage(sec.Id, name + " page", new PageLayout()));
    }

    [Fact]
    public void Bin_lists_the_outermost_deleted_thing_and_restoring_brings_its_contents_back()
    {
        var (nb, sec, page) = Make("Math");
        _store.DeletePage(page.Id);
        var item = Assert.Single(_store.ListDeleted());
        Assert.Equal((DeletedKind.Page, page.Id, "Math page", "Math › Math section"), (item.Kind, item.Id, item.Name, item.Location));

        Assert.Equal(page.Id, _store.RestoreDeleted(DeletedKind.Page, page.Id));
        Assert.Empty(_store.ListDeleted());

        _store.DeleteSection(sec.Id);
        item = Assert.Single(_store.ListDeleted());
        Assert.Equal((DeletedKind.Section, 1), (item.Kind, item.Pages));
        _store.DeleteNotebook(nb.Id);
        Assert.Equal(DeletedKind.Notebook, Assert.Single(_store.ListDeleted()).Kind); // the section is inside it
        _store.RestoreDeleted(DeletedKind.Notebook, nb.Id);
        Assert.Equal(DeletedKind.Section, Assert.Single(_store.ListDeleted()).Kind); // and shows again now
        Assert.Equal(page.Id, _store.RestoreDeleted(DeletedKind.Section, sec.Id));
        Assert.Contains(_store.ListPages(sec.Id), p => p.Id == page.Id);
    }

    [Fact]
    public void Restored_subpage_is_never_deeper_than_the_page_above_it_allows()
    {
        var (_, sec, parent) = Make("Trip");
        var child = _store.CreatePage(sec.Id, "child", new PageLayout(), 1, parent.Id);
        _store.DeletePage(child.Id);
        _store.DeletePage(parent.Id);
        _store.RestoreDeleted(DeletedKind.Page, child.Id);
        Assert.Equal(0, _store.GetPageInfo(child.Id)!.Level);
    }

    [Fact]
    public void Purge_removes_only_what_is_in_the_bin_and_old_enough()
    {
        var (_, sec, page) = Make("Work");
        AddText(page.Id, 1, "something");
        Assert.False(_store.PurgeDeleted(DeletedKind.Page, page.Id)); // not deleted: left alone
        Assert.NotNull(_store.LoadPage(page.Id));
        _store.DeletePage(page.Id);
        Assert.Equal(0, _store.PurgeDeletedBefore(DateTimeOffset.UtcNow.AddDays(-60)));
        Assert.Single(_store.ListDeleted());
        Assert.Equal(1, _store.PurgeDeletedBefore(null));
        Assert.Empty(_store.ListDeleted());
        Assert.Null(_store.GetPageInfo(page.Id));
        Assert.NotNull(_store.GetSection(sec.Id));
    }

    [Fact]
    public void Text_search_finds_typed_and_recognized_words_but_nothing_deleted()
    {
        var (_, _, a) = Make("Alpha");
        var (_, _, b) = Make("Beta");
        AddText(a.Id, 5, "The mitochondria\nis the powerhouse of the cell");
        _store.SetPageInk(b.Id, _store.PageModifiedMs(b.Id), new[] { new InkWord("Cell", new RectF(5, 6, 40, 20), 0), new InkWord("wall", new RectF(45, 6, 80, 20), 0) });
        var hits = _store.SearchText("cell");
        Assert.Equal(new[] { a.Id, b.Id }, hits.Select(h => h.PageId).Order());
        var typed = hits.Single(h => h.PageId == a.Id);
        Assert.Equal(5, typed.TextId);
        Assert.Equal("cell", typed.Snippet.Substring(typed.MatchStart, typed.MatchLength));
        var ink = hits.Single(h => h.IsInk);
        Assert.Equal(new RectF(5, 6, 40, 20), ink.Area);
        Assert.Empty(_store.SearchText("cell zebra"));
        _store.DeletePage(a.Id);
        Assert.Equal(b.Id, Assert.Single(_store.SearchText("cell")).PageId);
        Assert.Single(_store.SearchText("cell", limit: 1));
    }

    [Fact]
    public void Version_1_file_upgrades_and_keeps_its_notes()
    {
        var (_, _, page) = Make("Old");
        AddText(page.Id, 9, "kept");
        _store.Save(new PageChangeSet { PageId = page.Id, UpsertStrokes = new[] { TestStrokes.Make(TestStrokes.Line(0, 0, 50, 50, 12), id: 3) } });
        string v1 = Path.Combine(_dir, "v1.db");
        _store.BackupTo(v1);
        using (var db = new SqliteDb(v1))
            db.Execute("""
                DROP TABLE images; DROP TABLE assets; DROP TABLE snippet_items; DROP TABLE snippets; DROP TABLE page_ink; DROP TABLE thumbs;
                ALTER TABLE strokes DROP COLUMN layer; ALTER TABLE texts DROP COLUMN layer; PRAGMA user_version=1;
                """);
        using var up = new NoteStore(v1);
        var loaded = up.LoadPage(page.Id)!;
        Assert.Single(loaded.Strokes);
        Assert.Equal("kept", Assert.Single(up.SearchText("kept")).Snippet);
        Assert.Equal(new[] { page.Id }, up.PagesToRecognize(10));
    }

    [Fact]
    public void The_bin_empties_itself_only_after_the_chosen_days_counted_from_the_first_run()
    {
        var nb = _store.CreateNotebook("N", 0xFF000000);
        var sec = _store.CreateSection(nb.Id, null, "S", 0);
        var page = _store.CreatePage(sec.Id, "Old", PageDefaults.ResolveNewPage(null, null));
        _store.DeletePage(page.Id);
        var now = DateTimeOffset.Now;
        _store.AutoPurge(now, 60);                 // first run: starts the clock
        _store.AutoPurge(now.AddDays(59), 60);
        Assert.Single(_store.ListDeleted());
        _store.AutoPurge(now.AddDays(400), 0);     // 0 keeps everything
        Assert.Single(_store.ListDeleted());
        _store.AutoPurge(now.AddDays(61), 60);
        Assert.Empty(_store.ListDeleted());
    }
}
