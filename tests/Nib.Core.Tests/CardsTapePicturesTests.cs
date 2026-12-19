using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Input;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

public class CardsTapePicturesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nib-cards-" + Guid.NewGuid().ToString("N"));

    public CardsTapePicturesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    // ---- tape

    [Fact]
    public void Tape_is_a_filled_strip_of_the_chosen_width_that_hides_what_is_under_it()
    {
        var t = TapeStrip.Create(1, 1, 0x00FFE08A, new Vector2(100, 100), new Vector2(300, 100), 28)!;
        Assert.True(t.IsTape);
        Assert.Equal(0xFFFFE08A, t.Color);
        Assert.InRange(t.Bounds.Width, 198, 202);
        Assert.InRange(t.Bounds.Height, 27, 30);
    }

    [Fact]
    public void Tape_that_is_almost_level_or_upright_becomes_straight_and_a_tap_makes_none()
    {
        Assert.Equal(new Vector2(200, 10), TapeStrip.SnapEnd(new Vector2(0, 10), new Vector2(200, 20)));
        Assert.Equal(new Vector2(10, 200), TapeStrip.SnapEnd(new Vector2(10, 0), new Vector2(20, 200)));
        Assert.Equal(new Vector2(200, 100), TapeStrip.SnapEnd(Vector2.Zero, new Vector2(200, 100)));
        Assert.Null(TapeStrip.Create(1, 1, 0, Vector2.Zero, new Vector2(4, 3), 28));
        Assert.Null(TapeStrip.Create(1, 1, 0, Vector2.Zero, new Vector2(float.NaN, 3), 28));
    }

    // ---- crop

    [Theory]
    [InlineData(0, 0.1f, 0.2f, 0.1f, 0.2f, 1f, 1f)]
    [InlineData(2, -0.3f, -0.4f, 0f, 0f, 0.7f, 0.6f)]
    [InlineData(5, -0.3f, 0.5f, 0f, 0f, 0.7f, 1f)]
    [InlineData(4, 0.3f, 0.5f, 0f, 0.5f, 1f, 1f)]
    public void A_crop_handle_moves_only_its_own_edges(int handle, float dx, float dy, float l, float t, float r, float b)
    {
        var c = CropMath.Drag(new RectF(0, 0, 1, 1), handle, dx, dy, 0.1f, 0.1f);
        Assert.Equal(l, c.Left, 4);
        Assert.Equal(t, c.Top, 4);
        Assert.Equal(r, c.Right, 4);
        Assert.Equal(b, c.Bottom, 4);
    }

    [Fact]
    public void A_crop_never_leaves_the_picture_or_gets_too_small()
    {
        var rng = new Random(5);
        var c = new RectF(0.2f, 0.2f, 0.8f, 0.7f);
        for (int i = 0; i < 3000; i++)
        {
            c = CropMath.Drag(c, rng.Next(9), rng.NextSingle() * 4 - 2, rng.NextSingle() * 4 - 2, 0.05f, 0.08f);
            Assert.True(c.Left >= -1e-5f && c.Top >= -1e-5f && c.Right <= 1.00001f && c.Bottom <= 1.00001f, c.ToString());
            Assert.True(c.Width >= 0.0499f && c.Height >= 0.0799f, c.ToString());
        }
    }

    // ---- arranging

    [Fact]
    public void Bring_to_front_and_send_to_back_keep_the_order_inside_the_selection_and_undo()
    {
        var page = new Page(IdGenerator.Next(), "t", new PageLayout());
        var notes = Enumerable.Range(0, 4).Select(i => TextContainer.Note(IdGenerator.Next(), page.NextZ(), i * 20, 0, TextContainer.NoteColors[i])).ToArray();
        foreach (var n in notes) page.Execute(new TextCommand("Note", null, n));
        long[] Order() => page.Texts.OrderBy(t => t.Z).Select(t => t.Id).ToArray();
        var start = Order();
        var sel = new Selection();
        sel.Texts.Add(page.FindText(notes[0].Id)!);
        sel.Texts.Add(page.FindText(notes[1].Id)!);
        page.Execute(SelectionOps.Restack(page, sel, front: true)!);
        Assert.Equal(new[] { notes[2].Id, notes[3].Id, notes[0].Id, notes[1].Id }, Order());
        page.Undo.Undo(page);
        Assert.Equal(start, Order());
        sel.Clear();
        sel.Texts.Add(page.FindText(notes[3].Id)!);
        page.Execute(SelectionOps.Restack(page, sel, front: false)!);
        Assert.Equal(notes[3].Id, Order()[0]);
    }

    // ---- pictures on dark pages

    [Fact]
    public void Dark_picture_is_the_same_in_rust_and_csharp()
    {
        var rng = new Random(11);
        var a = new byte[4 * 4099];
        rng.NextBytes(a);
        var b = (byte[])a.Clone();
        DarkPicture.Invert(a, 0xFF1C1C1E, 0xFFE6E6EA);
        DarkPicture.InvertManaged(b, 0xFF1C1C1E, 0xFFE6E6EA);
        int worst = 0;
        for (int i = 0; i < a.Length; i++) worst = Math.Max(worst, Math.Abs(a[i] - b[i]));
        Assert.True(worst <= 1, $"differs by {worst}");
    }

    [Fact]
    public void A_dark_picture_turns_paper_dark_and_ink_light()
    {
        byte[] px = { 255, 255, 255, 255, 0, 0, 0, 255 };
        DarkPicture.Invert(px, 0xFF1C1C1E, 0xFFE6E6EA);
        Assert.InRange(px[1], 0x1A, 0x1E);
        Assert.InRange(px[5], 0xE2, 0xEA);
        Assert.Equal(255, px[3]);
    }

    // ---- toolbar

    [Fact]
    public void Toolbar_gains_notes_and_insert_once()
    {
        var v7 = new[] { "pen", "highlighter", "eraser", "|", "lasso", "text", "shapes", "fill", "|", "undo", "redo", "|", "more" };
        Assert.Equal(ToolbarLayout.Default, ToolbarLayout.Migrate(v7, 7));
        Assert.Equal(new[] { "text", "note", "insert", "pen", "more" }, ToolbarLayout.Migrate(new[] { "text", "pen", "more" }, 7));
        Assert.Equal(new[] { "pen", "more" }, ToolbarLayout.Migrate(new[] { "pen", "more" }, 7));
        Assert.Equal(new[] { "text", "pen", "more" }, ToolbarLayout.Migrate(new[] { "text", "pen", "more" }, ToolbarLayout.CurrentVersion));
    }

    // ---- PDF

    [Fact]
    public void A_pdf_becomes_a_section_with_a_locked_picture_on_every_page()
    {
        using var s = new NoteStore(Path.Combine(_dir, "n.db"));
        var book = s.CreateNotebook("School", 0xFF112233);
        var pdf = new Asset("abc", AssetKind.Pdf, 0, 0, "Lecture.pdf", new byte[] { 1, 2, 3 });
        var (section, first) = PdfImport.AddSection(s, book.Id, "Lecture", pdf, new[] { (793.7f, 1122.5f), (960f, 540f), (1f, 99999f) });
        var pages = s.ListPages(section);
        Assert.Equal(3, pages.Count);
        Assert.Equal(first, pages[0].Id);
        Assert.Equal("Lecture, page 2", pages[1].Title);
        for (int i = 0; i < 3; i++)
        {
            var p = s.LoadPage(pages[i].Id)!;
            var image = Assert.Single(p.Images);
            Assert.True(image.Locked && image.IsPdf);
            Assert.Equal(i, image.PageIndex);
            Assert.Equal(1, p.Layout.SheetCount);
            Assert.Equal(p.Layout.SheetWidth, image.Frame.Width, 2);
        }
        Assert.Equal(960f, s.LoadPage(pages[1].Id)!.Layout.SheetWidth, 1);
        Assert.Equal(new byte[] { 1, 2, 3 }, s.GetAsset("abc")!.Data);
    }

    // ---- a zoom tiles are drawn at pixel for pixel

    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void A_preset_zoom_fits_the_tiles_and_the_page_stays_in_view(float scale)
    {
        var v = new ViewController { RasterScale = scale };
        for (int w = 500; w < 2600; w += 37)
        {
            v.SetViewport(w, 900);
            v.SetPage(new PageLayout(), null);
            foreach (var preset in new[] { ZoomPreset.PageWidth, ZoomPreset.FitPage })
            {
                v.ApplyPreset(preset);
                Assert.Equal(TileMath.SnapZoom(v.State.Zoom, scale), v.State.Zoom, 5);
                Assert.True(v.Layout.SheetWidth * v.State.Zoom <= w, $"{w}: page wider than the window");
                Assert.True(v.Layout.SheetWidth * v.State.Zoom >= (w - 48) * 0.91f || preset == ZoomPreset.FitPage, $"{w}: page much too small");
            }
        }
    }
}
