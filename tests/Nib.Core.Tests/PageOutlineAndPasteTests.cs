using System;
using System.Linq;
using System.Numerics;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Model;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

/// <summary>Subpages that move with their page, and where pasted ink lands.</summary>
public class PageOutlineAndPasteTests
{
    private static string Outline(NoteStore store, long section) =>
        string.Join(" ", store.ListPages(section).Select(p => $"{p.Title}{p.Level}"));

    private static (long Section, long[] Pages) Section(NoteStore store, params int[] levels)
    {
        var nb = store.CreateNotebook("N", 0xFF123456);
        long section = store.CreateSection(nb.Id, null, "S", 0xFF123456).Id;
        var ids = new long[levels.Length];
        for (int i = 0; i < levels.Length; i++)
        {
            ids[i] = store.CreatePage(section, ((char)('a' + i)).ToString(), new PageLayout()).Id;
            store.SetPageLevel(ids[i], levels[i]);
        }
        return (section, ids);
    }

    [Theory]
    [InlineData(1, 1, "a0 b1 c2 d0")]   // a page takes its subpage along
    [InlineData(0, 1, "a0 b0 c1 d0")]   // the first page has nothing to be a subpage of
    [InlineData(2, 1, "a0 b0 c1 d0")]   // never more than one level below the page above
    [InlineData(2, -1, "a0 b0 c0 d0")]
    [InlineData(3, -1, "a0 b0 c1 d0")]  // already at the top
    public void Shifting_a_page_keeps_its_subpages_under_it(int page, int delta, string expected)
    {
        using var tmp = new TempDb();
        using var store = new NoteStore(tmp.Path);
        var (section, ids) = Section(store, 0, 0, 1, 0);
        store.ShiftPageLevel(ids[page], delta);
        Assert.Equal(expected, Outline(store, section));
    }

    [Fact]
    public void Deleting_a_page_promotes_its_subpages_instead_of_giving_them_to_the_page_before()
    {
        using var tmp = new TempDb();
        using var store = new NoteStore(tmp.Path);
        var (section, ids) = Section(store, 0, 0, 1, 2, 0, 1);
        store.DeletePage(ids[1]);
        Assert.Equal("a0 c0 d1 e0 f1", Outline(store, section));
    }

    [Fact]
    public void Each_paste_lands_beside_the_one_before_and_never_on_the_original()
    {
        var copied = new RectF(100, 100, 200, 150);
        var first = SelectionOps.PasteOffset(copied, new Vector2(100, 100), 0);
        Assert.Equal(new Vector2(SelectionOps.PasteStep), first);
        var second = SelectionOps.PasteOffset(copied, new Vector2(100, 100), 1);
        Assert.Equal(first + new Vector2(SelectionOps.PasteStep), second);
        Assert.Equal(new Vector2(300, 40), SelectionOps.PasteOffset(copied, new Vector2(400, 140), 0));
    }

    [Fact]
    public void Insertion_point_is_always_in_view_and_on_the_sheet()
    {
        var infinite = new PageLayout { Mode = PageMode.Infinite };
        var view = new RectF(500, 500, 1300, 1100);
        Assert.Equal(new Vector2(600, 700), SelectionOps.InsertionPoint(new Vector2(600, 700), view, infinite));
        foreach (var last in new[] { new Vector2(0, 0), new Vector2(float.NaN, float.NaN) })
        {
            var p = SelectionOps.InsertionPoint(last, view, infinite);
            Assert.True(view.Contains(p.X, p.Y));
        }
        var sheet = new PageLayout { Mode = PageMode.Fixed };
        var wide = new RectF(-900, -300, sheet.Bounds.Right + 900, 400); // a sheet in the middle of a wide window
        var on = SelectionOps.InsertionPoint(new Vector2(float.NaN, float.NaN), wide, sheet);
        Assert.True(sheet.Bounds.Contains(on.X, on.Y));
    }
}
