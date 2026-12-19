using System;
using System.IO;
using System.Linq;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

/// <summary>Templates, saved elements, page pictures and handwriting bookkeeping.</summary>
public class LibraryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nib-library").FullName;
    private readonly NoteStore _s;

    public LibraryTests() => _s = new NoteStore(Path.Combine(_dir, "n.db"));

    public void Dispose()
    {
        _s.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static Stroke Line(long z, float x, float y, int layer = 0) =>
        new(IdGenerator.Next(), z, PenKind.Ballpoint, 0xFF223344, 2, PenDynamics.Default, StrokeFlags.None,
            new[] { new InkPoint(x, y, 0.5f, 0, 0, -1, 0), new InkPoint(x + 50, y + 20, 0.5f, 0, 0, -1, 10) }) { Layer = layer };

    private long Section()
    {
        var nb = _s.CreateNotebook("N", 0xFF112233);
        return _s.CreateSection(nb.Id, null, "S", 0xFF112233).Id;
    }

    [Fact]
    public void Every_template_fits_its_sheet_in_both_orientations_and_sizes()
    {
        foreach (string paper in new[] { "A4", "A5", "Letter" })
            foreach (bool landscape in new[] { false, true })
            {
                var like = new PageLayout { Mode = PageMode.Fixed, Paper = PaperSize.ByName(paper), Landscape = landscape, SheetCount = 3 };
                foreach (var t in PageTemplates.BuiltIn)
                {
                    var c = t.Make(like);
                    Assert.Equal(1, c.Layout!.SheetCount);
                    Assert.Equal(like.SheetWidth, c.Layout.SheetWidth);
                    foreach (var s in c.Strokes)
                        Assert.True(s.Bounds.Left >= 0 && s.Bounds.Top >= 0 && s.Bounds.Right <= like.SheetWidth && s.Bounds.Bottom <= like.SheetHeight, $"{t.Key} {paper} {landscape}");
                    foreach (var x in c.Texts) Assert.True(x.X + x.Width <= like.SheetWidth && x.Y < like.SheetHeight, $"{t.Key} {paper} {landscape}: {x.Text.PlainText}");
                }
            }
        Assert.Equal(PageTemplates.BuiltIn.Count, PageTemplates.BuiltIn.Select(t => t.Key).Distinct().Count());
    }

    [Fact]
    public void The_form_of_a_template_is_locked_and_writing_goes_on_top_of_it()
    {
        var c = PageTemplates.BuiltIn.Single(t => t.Key == "todo").Make(PageDefaults.ResolveNewPage(null, null));
        var page = _s.LoadPage(_s.CreatePageFrom(Section(), "", c).Id)!;
        Assert.Equal(0, page.ActiveLayer);
        Assert.True(page.IsEditable(page.ActiveLayer));
        Assert.All(page.Strokes, s => Assert.False(page.IsEditable(s.Layer)));
        var items = page.Texts.Single(t => t.Layer == 0);
        Assert.Equal(8, items.Text.Paragraphs.Count(p => p.TagIds.Contains(TagDefinition.ToDo)));
    }

    [Fact]
    public void A_page_designed_by_the_user_has_its_title_fields_and_areas()
    {
        var like = PageDefaults.ResolveNewPage(null, null);
        var c = PageTemplates.Make(new PageDesign { Title = "Plan", Fields = PageDesign.Split(" Date, Name ,,"), Columns = 2, Rows = 2, Headings = new[] { "A", "B", "C" }, Fill = CellFill.Checkboxes, Landscape = true }, like);
        Assert.True(c.Layout!.Landscape);
        Assert.Equal(new[] { "Plan", "Date", "Name", "A", "B", "C" }, c.Texts.Select(t => t.Text.PlainText.Trim()));
        Assert.All(c.Strokes, s => Assert.True(s.Bounds.Left >= 0 && s.Bounds.Top >= 0 && s.Bounds.Right <= c.Layout.SheetWidth && s.Bounds.Bottom <= c.Layout.SheetHeight));
        Assert.True(PageTemplates.Make(new PageDesign { Paper = BackgroundSpec.DotGrid5mm }, like) is { IsEmpty: true, Layout: { Layers: null, Background.Kind: BackgroundKind.Dots } });
        // Numbers out of range and a tiny sheet are no problem.
        PageTemplates.Make(new PageDesign { Columns = 900, Rows = -4, Fill = CellFill.Lines, Fields = Enumerable.Repeat("x", 60).ToArray() }, like with { Paper = PaperSize.Custom(20, 20) });
    }

    [Fact]
    public void Two_pages_from_one_template_share_nothing()
    {
        long sec = Section();
        var c = PageTemplates.BuiltIn.Single(t => t.Key == "week").Make(PageDefaults.ResolveNewPage(null, null));
        var a = _s.LoadPage(_s.CreatePageFrom(sec, "", c).Id)!;
        var b = _s.LoadPage(_s.CreatePageFrom(sec, "", c).Id)!;
        Assert.Equal(c.Strokes.Count, a.Strokes.Count);
        Assert.Equal(c.Texts.Count, b.Texts.Count);
        Assert.Empty(a.Strokes.Select(s => s.Id).Intersect(b.Strokes.Select(s => s.Id)));
    }

    [Fact]
    public void Saved_elements_come_back_as_they_were_and_keep_their_pictures()
    {
        var asset = new Asset("abc", AssetKind.Picture, 10, 10, "x.png", new byte[] { 1, 2, 3 });
        _s.PutAsset(asset);
        var c = new PageContent(null, new[] { Line(1, 10, 10) },
            new[] { new TextContainer(IdGenerator.Next(), 2, 30, 40, 200, RichText.FromPlain("Logo")) },
            new[] { new ImageItem(IdGenerator.Next(), 3, "abc", -1, new RectF(0, 0, 20, 20)) });
        long id = _s.SaveSnippet(SnippetKind.Element, "Logo", c);
        _s.SaveSnippet(SnippetKind.Template, "Page", c with { Layout = PageDefaults.ResolveNewPage(null, null) });
        Assert.Equal("Logo", Assert.Single(_s.ListSnippets(SnippetKind.Element)).Name);
        var back = _s.LoadSnippet(id)!;
        Assert.Null(back.Layout);
        Assert.Equal(c.Bounds, back.Bounds);
        Assert.Equal("Logo", back.Texts[0].Text.PlainText);

        Assert.Equal(0, _s.PurgeUnusedAssets()); // only the element uses the picture
        _s.RenameSnippet(id, "Brand");
        Assert.Equal("Brand", _s.ListSnippets(SnippetKind.Element)[0].Name);
        _s.DeleteSnippet(id);
        Assert.Null(_s.LoadSnippet(id));
        _s.DeleteSnippet(_s.ListSnippets(SnippetKind.Template)[0].Id);
        Assert.Equal(1, _s.PurgeUnusedAssets());
    }

    [Fact]
    public void A_page_picture_is_only_used_while_the_page_is_unchanged()
    {
        var page = _s.CreatePage(Section(), "P", PageDefaults.ResolveNewPage(null, null));
        long at = _s.PageModifiedMs(page.Id);
        _s.PutThumb(page.Id, at, 1, new byte[] { 9 });
        Assert.Equal(new byte[] { 9 }, _s.GetThumb(page.Id, 1));
        Assert.Null(_s.GetThumb(page.Id, 0)); // the light look was not drawn
        System.Threading.Thread.Sleep(5);
        _s.Save(new PageChangeSet { PageId = page.Id, UpsertStrokes = new[] { Line(1, 5, 5) } });
        Assert.Null(_s.GetThumb(page.Id, 1));
        _s.PutThumb(999, 1, 1, new byte[] { 1 }); // a page that is gone: no error
    }

    [Fact]
    public void Pages_are_read_again_when_their_ink_is_gone_or_the_index_was_cleared()
    {
        var page = _s.CreatePage(Section(), "P", PageDefaults.ResolveNewPage(null, null));
        Assert.Empty(_s.PagesToRecognize(5));
        var s = Line(1, 5, 5);
        _s.Save(new PageChangeSet { PageId = page.Id, UpsertStrokes = new[] { s } });
        Assert.Equal(page.Id, Assert.Single(_s.PagesToRecognize(5)));
        _s.SetPageInk(page.Id, _s.PageModifiedMs(page.Id), new[] { new InkWord("hello", new RectF(0, 0, 40, 20), 0) });
        Assert.Empty(_s.PagesToRecognize(5));
        _s.ClearPageInk();
        Assert.Equal(page.Id, Assert.Single(_s.PagesToRecognize(5)));
        _s.SetPageInk(page.Id, _s.PageModifiedMs(page.Id), new[] { new InkWord("hello", new RectF(0, 0, 40, 20), 0) });
        System.Threading.Thread.Sleep(5);
        _s.Save(new PageChangeSet { PageId = page.Id, DeleteStrokes = new[] { s.Id } });
        Assert.Equal(page.Id, Assert.Single(_s.PagesToRecognize(5)));
    }

    [Fact]
    public void Converted_text_is_about_as_big_as_the_handwriting()
    {
        InkWord W(float h) => new("word", new RectF(0, 0, 60, h), 0);
        float small = InkWords.SizePt(new[] { W(16), W(17), W(18) }), big = InkWords.SizePt(new[] { W(50), W(52), W(54) });
        Assert.InRange(small, 8, 16);
        Assert.True(big > small * 2);
        Assert.True(float.IsFinite(InkWords.SizePt(Array.Empty<InkWord>())));
    }
}
