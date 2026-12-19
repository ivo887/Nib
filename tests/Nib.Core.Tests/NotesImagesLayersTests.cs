using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

public class NotesImagesLayersTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nib-nil-" + Guid.NewGuid().ToString("N"));

    public NotesImagesLayersTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static Stroke Line(Page p, float x, float y, int layer = 0) =>
        new(IdGenerator.Next(), p.NextZ(), PenKind.Ballpoint, 0xFF000000, 2f, PenDynamics.Default, StrokeFlags.HasPressure,
            Enumerable.Range(0, 10).Select(i => new InkPoint(x + i * 4, y, 0.5f)).ToArray()) { Layer = layer };

    private static ImageItem Picture(Page p, RectF frame, float rotation = 0, string asset = "a") => new(IdGenerator.Next(), p.NextZ(), asset, -1, frame, rotation);

    private static Page NewPage(PageLayout? layout = null) => new(IdGenerator.Next(), "t", layout ?? new PageLayout());

    private static Vector2[] Around(RectF r) =>
        new[] { new Vector2(r.Left, r.Top), new Vector2(r.Right, r.Top), new Vector2(r.Right, r.Bottom), new Vector2(r.Left, r.Bottom) };

    // ---- sticky notes

    [Fact]
    public void A_new_sticky_note_is_square_and_grows_with_its_text()
    {
        var n = TextContainer.Note(1, 1, 100, 50, TextContainer.NoteColors[0]);
        Assert.True(n.IsNote);
        Assert.Equal(RectF.FromXYWH(100, 50, 200, 200), n.NoteRect);
        Assert.Equal(n.NoteRect, n.Bounds);
        Assert.Equal(436f, n.WithMeasuredHeight(400).NoteRect.Height);
        Assert.False(new TextContainer(2, 2, 0, 0, 100, RichText.Empty).IsNote);
    }

    [Fact]
    public void A_sticky_note_keeps_its_paper_through_every_edit_and_the_file_format()
    {
        var page = NewPage();
        var n = TextContainer.Note(IdGenerator.Next(), page.NextZ(), 100, 50, 0xFFBFE0FF, RichText.FromPlain("hello"));
        page.Execute(new TextCommand("Note", null, n));
        var sel = new Selection();
        SelectionOps.Select(page, Around(n.Bounds.Inflate(5)), sel);
        Assert.Single(sel.Texts);
        page.Execute(SelectionOps.Transform(sel, SelectionOps.ScaleAround(new Vector2(n.Bounds.Left, n.Bounds.Top), 2f), "Resize"));
        var big = page.FindText(n.Id)!;
        Assert.Equal(n.Paper, big.Paper);
        Assert.Equal(n.NoteRect.Width * 2, big.NoteRect.Width, 2); // the paper doubles, its margin stays
        Assert.Equal(n.NoteRect.Height * 2, big.NoteRect.Height, 2);
        Assert.Equal(n.NoteRect.Left, big.NoteRect.Left, 2);
        page.Execute(SelectionOps.PasteCopies(page, Array.Empty<Stroke>(), new[] { big }, 10, 10));
        Assert.All(page.Texts, t => Assert.Equal(0xFFBFE0FFu, t.Paper));
        page.Execute(TagOps.Toggle(big, 0, TagDefinition.ToDo)!);
        Assert.Equal(n.Paper, page.FindText(n.Id)!.Paper);
        var back = TextCodec.Decode(5, 6, TextCodec.Encode(big), 3);
        Assert.Equal((big.Paper, big.MinHeight, 3), (back.Paper, back.MinHeight, back.Layer));
        page.UndoLast(); page.UndoLast(); page.UndoLast(); page.UndoLast();
        Assert.Empty(page.Texts);
    }

    [Fact]
    public void Links_and_notes_use_the_new_format_and_plain_text_stays_readable_for_older_versions()
    {
        var plain = new TextContainer(1, 1, 0, 0, 100, RichText.FromPlain("plain"));
        Assert.Equal(1, TextCodec.Encode(plain)[0]);
        var linked = plain.WithText(RichText.FromPlain("go", TextStyle.Default with { Link = PageLink.To(42) }));
        var data = TextCodec.Encode(linked);
        Assert.Equal(2, data[0]);
        Assert.Equal("nib:page/42", TextCodec.Decode(1, 1, data).Text.Paragraphs[0].Runs[0].Style.Link);
        for (int n = 0; n < data.Length; n++)
        {
            try { TextCodec.Decode(1, 1, data.AsSpan(0, n)); } // a damaged row must never throw anything the loader doesn't expect
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException) { }
        }
    }

    [Theory]
    [InlineData("nib:page/42", 42, true)]
    [InlineData("nib:page/-1", 0, false)]
    [InlineData("nib:page/x", 0, false)]
    [InlineData("https://example.com", 0, false)]
    [InlineData(null, 0, false)]
    public void Page_links_are_recognized(string? link, long id, bool ok)
    {
        Assert.Equal(ok, PageLink.TryPage(link, out long got));
        if (ok) Assert.Equal(id, got);
    }

    [Theory]
    [InlineData("https://example.com/a", true)]
    [InlineData("example.com", true)]
    [InlineData("mailto:a@example.com", true)]
    [InlineData("file:///C:/Windows/notepad.exe", false)]
    [InlineData("C:\\Windows\\notepad.exe", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("ms-settings:", false)]
    [InlineData("", false)]
    public void Only_web_and_mail_links_open_outside(string link, bool ok) => Assert.Equal(ok, PageLink.Web(link) is not null);

    // ---- pictures

    [Fact]
    public void Pictures_move_turn_resize_and_undo()
    {
        var page = NewPage();
        var i = Picture(page, RectF.FromXYWH(100, 100, 200, 100));
        page.Execute(new ImageCommand("Picture", null, i));
        var sel = new Selection();
        SelectionOps.Select(page, Around(RectF.FromXYWH(50, 50, 300, 200)), sel);
        Assert.Same(i, sel.SingleImage);
        page.Execute(SelectionOps.Transform(sel, SelectionOps.RotateAround(new Vector2(200, 150), MathF.PI / 2), "Rotate"));
        var turned = page.FindImage(i.Id)!;
        Assert.Equal(MathF.PI / 2, turned.Rotation, 4);
        Assert.Equal(100f, turned.Bounds.Width, 2);
        Assert.Equal(200f, turned.Bounds.Height, 2);
        Assert.True(turned.Contains(200, 240));
        Assert.False(turned.Contains(290, 150));
        page.UndoLast();
        Assert.Same(i, page.FindImage(i.Id));
        page.UndoLast();
        Assert.Empty(page.Images);
        page.RedoLast();
        Assert.Single(page.Images);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.7f)]
    [InlineData(-2.2f)]
    public void Cropping_leaves_the_visible_part_where_it_is(float rotation)
    {
        var i = new ImageItem(1, 1, "a", -1, RectF.FromXYWH(100, 100, 400, 200), rotation);
        Vector2 OnPage(ImageItem x, float u, float v) // a point of the picture, given as a share of the whole picture
        {
            var p = new Vector2(
                x.Frame.Left + (u - x.Crop.Left) / x.Crop.Width * x.Frame.Width,
                x.Frame.Top + (v - x.Crop.Top) / x.Crop.Height * x.Frame.Height);
            return Vector2.Transform(p, x.RotationMatrix);
        }
        var c = i.Cropped(new RectF(0.25f, 0.1f, 0.75f, 0.6f));
        foreach (var (u, v) in new[] { (0.3f, 0.2f), (0.7f, 0.5f), (0.5f, 0.35f) })
            Assert.True(Vector2.Distance(OnPage(i, u, v), OnPage(c, u, v)) < 0.05f);
        var back = c.Cropped(ImageItem.FullCrop);
        Assert.True(Vector2.Distance(OnPage(i, 0, 0), OnPage(back, 0, 0)) < 0.1f);
        Assert.Equal(400f, back.Frame.Width, 1);
    }

    [Fact]
    public void Locked_pictures_stay_where_they_are()
    {
        var page = NewPage();
        var pdf = Picture(page, RectF.FromXYWH(0, 0, 700, 1000)).With(locked: true);
        page.Execute(new ImageCommand("Picture", null, pdf));
        var sel = new Selection();
        SelectionOps.Select(page, Around(RectF.FromXYWH(-10, -10, 800, 1100)), sel);
        Assert.True(sel.IsEmpty);
        Assert.Null(page.ImageAt(100, 100));
        Assert.Same(pdf, page.ImageAt(100, 100, includeLocked: true));
        Assert.Null(SelectionOps.InsertSpace(page, -5, 100, true));
        Assert.Equal(1, page.Layout.SheetCount); // an imported page does not add an empty sheet below itself
    }

    [Fact]
    public void A_big_picture_is_made_to_fit_and_a_small_one_keeps_its_size()
    {
        Assert.Equal((400f, 300f), ImageItem.FitSize(4000, 3000, 400, 900));
        Assert.Equal((120f, 80f), ImageItem.FitSize(120, 80, 400, 900));
        Assert.Equal((200f, 200f), ImageItem.FitSize(0, float.NaN, 400, 900));
    }

    // ---- layers

    [Fact]
    public void Deleting_a_layer_takes_everything_on_it_and_undo_brings_it_back()
    {
        var layout = PageLayers.Add(new PageLayout(), 0, out int top);
        var page = new Page(1, "p", layout);
        Stroke Ink(int layer) => new Stroke(IdGenerator.Next(), page.NextZ(), PenKind.Ballpoint, 0xFF000000, 2, new PenDynamics(), default, new[] { new InkPoint(0, 0, 1), new InkPoint(9, 9, 1) }) { Layer = layer };
        page.Execute(new StrokesCommand("ink", null, new[] { Ink(0), Ink(top), Ink(99) })); // a layer that is gone counts as the bottom one
        page.Execute(new TextCommand("text", null, new TextContainer(IdGenerator.Next(), page.NextZ(), 0, 0, 100, RichText.FromPlain("x")) { Layer = top }));

        page.Execute(LayerOps.Delete(page, top)!);
        Assert.Equal(new[] { 0, 99 }, page.Strokes.Select(s => s.Layer));
        Assert.Empty(page.Texts);
        page.Undo.Undo(page);
        Assert.Equal(3, page.Strokes.Count);
        Assert.Single(page.Texts);
        Assert.Equal(2, PageLayers.Of(page.Layout).Count);

        page.Execute(LayerOps.Delete(page, 0)!);
        Assert.Equal(new[] { top }, page.Strokes.Select(s => s.Layer));
        Assert.Null(LayerOps.Delete(page, top));
    }

    [Fact]
    public void A_page_opens_on_the_top_layer_that_can_be_written_on()
    {
        var l = PageLayers.Add(PageLayers.Add(new PageLayout(), 0, out int mid), mid, out int top);
        l = PageLayers.Change(l, top, x => x with { Locked = true });
        Assert.Equal(mid, Page.Load(1, 1, "p", l, Array.Empty<Stroke>(), Array.Empty<TextContainer>()).ActiveLayer);
        Assert.Equal(0, LayerOps.Default(new PageLayout()));
    }

    [Fact]
    public void Layers_are_added_moved_and_removed()
    {
        var l = new PageLayout();
        Assert.Single(PageLayers.Of(l));
        l = PageLayers.Add(l, 0, out int a);
        l = PageLayers.Add(l, 0, out int b);
        Assert.Equal(new[] { 0, b, a }, PageLayers.Of(l).Select(x => x.Id));
        Assert.Equal(3, PageLayers.Of(l).Select(x => x.Name).Distinct().Count());
        l = PageLayers.Move(l, a, -2);
        Assert.Equal(new[] { a, 0, b }, PageLayers.Of(l).Select(x => x.Id));
        l = PageLayers.Change(l, b, x => x with { Hidden = true, Name = "Answers" });
        var back = NibJson.DeserializePageLayout(NibJson.Serialize(l))!;
        Assert.Equal(PageLayers.Of(l), PageLayers.Of(back));
        l = PageLayers.Remove(PageLayers.Remove(PageLayers.Remove(l, a), b), 0);
        Assert.Single(PageLayers.Of(l));
        for (int i = 0; i < 40; i++) l = PageLayers.Add(l, 0, out _);
        Assert.Equal(PageLayers.Max, PageLayers.Of(l).Count);
    }

    [Fact]
    public void Hidden_and_locked_layers_are_left_alone_by_lasso_and_eraser()
    {
        var layout = PageLayers.Add(new PageLayout(), 0, out int top);
        var page = NewPage(layout);
        page.Execute(StrokesCommand.Add(Line(page, 100, 100)));
        page.Execute(StrokesCommand.Add(Line(page, 100, 110, top)));
        var all = Around(RectF.FromXYWH(50, 50, 200, 200));
        var sel = new Selection();
        SelectionOps.Select(page, all, sel);
        Assert.Equal(2, sel.Strokes.Count);
        foreach (var change in new Func<PageLayer, PageLayer>[] { x => x with { Hidden = true }, x => x with { Locked = true } })
        {
            page.Execute(new LayoutCommand(page.Layout, PageLayers.Change(page.Layout, top, change)));
            SelectionOps.Select(page, all, sel);
            Assert.Equal(0, Assert.Single(sel.Strokes).Layer);
            var touched = new System.Collections.Generic.List<Stroke>();
            new StrokeEraser().FindTouched(page, 110, 90, 110, 120, 5, touched);
            Assert.Equal(0, Assert.Single(touched).Layer);
            page.UndoLast();
        }
        SelectionOps.Select(page, all, sel);
        page.SetActiveLayer(top);
        page.Execute(SelectionOps.ToLayer(sel, top));
        Assert.All(page.Strokes, s => Assert.Equal(top, s.Layer));
        page.Execute(new LayoutCommand(page.Layout, PageLayers.Remove(page.Layout, top)));
        Assert.Equal(0, page.ActiveLayer);
        Assert.True(page.IsVisible(top)); // content of a layer that is gone shows on the bottom one
    }

    [Fact]
    public void Every_copy_of_a_stroke_keeps_its_layer()
    {
        var page = NewPage();
        var s = Line(page, 10, 10, 3);
        Assert.Equal(3, s.WithColor(0xFF00FF00).Layer);
        Assert.Equal(3, s.WithZ(9).Layer);
        Assert.Equal(3, s.WithPoints(s.Points.ToArray()).Layer);
        Assert.Equal(3, s.Transformed(Matrix3x2.CreateTranslation(1, 1)).Layer);
        Assert.Equal(3, s.Transformed(SelectionOps.RotateAround(new Vector2(0, 0), 1f)).Layer);
        Assert.Equal(3, InkCodec.Decode(1, 1, InkCodec.Encode(s), 3).Layer);
    }

    // ---- saving

    [Fact]
    public void Notes_pictures_and_layers_are_saved_and_loaded()
    {
        using var store = new NoteStore(Path.Combine(_dir, "nib.db"));
        var nb = store.CreateNotebook("N", 0xFF000000);
        var sec = store.CreateSection(nb.Id, null, "S", 0);
        var info = store.CreatePage(sec.Id, "P", PageDefaults.ResolveNewPage(null, null));
        byte[] bytes = { 1, 2, 3, 4 };
        var asset = new Asset(Asset.IdFor(bytes), AssetKind.Picture, 640, 480, "cat.png", bytes);
        store.PutAsset(asset);
        store.PutAsset(asset); // the same picture twice is kept once

        var page = store.LoadPage(info.Id)!;
        var tracker = new AutosaveTracker(page.Id);
        page.AddObserver(tracker);
        page.Execute(new LayoutCommand(page.Layout, PageLayers.Add(page.Layout, 0, out int top)));
        page.SetActiveLayer(top);
        var pic = Picture(page, RectF.FromXYWH(10, 20, 320, 240), 0.5f, asset.Id).With(crop: new RectF(0.1f, 0.2f, 0.9f, 1f), layer: top);
        page.Execute(new ImageCommand("Picture", null, pic));
        page.Execute(new TextCommand("Note", null, TextContainer.Note(IdGenerator.Next(), page.NextZ(), 5, 5, 0xFFFFF1A6, RichText.FromPlain("buy milk")).With(layer: top)));
        page.Execute(StrokesCommand.Add(Line(page, 10, 10, top)));
        store.Save(tracker.TakeChanges());
        Assert.False(tracker.HasChanges);

        var back = store.LoadPage(info.Id)!;
        var p2 = Assert.Single(back.Images);
        Assert.Equal((pic.Id, pic.Z, pic.AssetId, pic.Frame, pic.Crop, top), (p2.Id, p2.Z, p2.AssetId, p2.Frame, p2.Crop, p2.Layer));
        Assert.Equal(0.5f, p2.Rotation, 5);
        Assert.Equal(top, Assert.Single(back.Strokes).Layer);
        Assert.True(Assert.Single(back.Texts).IsNote);
        Assert.Equal(2, PageLayers.Of(back.Layout).Count);
        Assert.Equal(bytes, store.GetAsset(asset.Id)!.Data);
        Assert.Equal("cat.png", store.GetAsset(asset.Id)!.Name);
        Assert.Contains(store.SearchText("milk"), h => h.PageId == info.Id);

        store.PurgeUnusedAssets();
        Assert.NotNull(store.GetAsset(asset.Id));
        page.Execute(new ImageCommand("Delete", pic, null));
        store.Save(tracker.TakeChanges());
        Assert.Empty(store.LoadPage(info.Id)!.Images);
        store.PurgeUnusedAssets();
        Assert.Null(store.GetAsset(asset.Id));
    }

    // ---- paint order and exports

    private sealed class Recorder : Nib.Core.Rendering.IPagePainter
    {
        public readonly System.Collections.Generic.List<string> Log = new();
        public void Stroke(Stroke s) => Log.Add((s.IsTape ? "tape" : s.IsBackground ? "highlight" : "ink") + s.Z);
        public void Text(TextContainer t) => Log.Add((t.IsNote ? "note" : "text") + t.Z);
        public void Image(ImageItem i) => Log.Add("picture" + i.Z);
    }

    private static string Order(Page p)
    {
        var r = new Recorder();
        new Nib.Core.Rendering.PaintOrder().Paint(p.Layout, p.Strokes, p.Texts, p.Images, r);
        return string.Join(' ', r.Log);
    }

    private static Stroke Inked(long z, PenKind kind = PenKind.Ballpoint, int layer = 0, StrokeFlags flags = 0) =>
        new(z, z, kind, 0xFF000000, 4f, PenDynamics.Default, flags, new[] { new InkPoint(0, 0), new InkPoint(50, 50) }) { Layer = layer };

    [Fact]
    public void Cards_cover_what_is_older_and_highlighter_stays_under_words()
    {
        var text = new TextContainer(2, 2, 0, 0, 100, RichText.FromPlain("x"));
        var p = Page.Load(1, 1, "", new PageLayout(),
            new[] { Inked(1), Inked(3, PenKind.Highlighter), Inked(5), Inked(6, flags: StrokeFlags.Tape), Inked(8, PenKind.Highlighter), Inked(9) },
            new[] { text, TextContainer.Note(4, 4, 0, 0, 0xFFFFF1A6), new TextContainer(10, 10, 0, 0, 100, RichText.FromPlain("y")) },
            new[] { new ImageItem(7, 7, "a", -1, RectF.FromXYWH(0, 0, 10, 10)) });
        Assert.Equal("highlight3 text2 ink1 note4 ink5 tape6 picture7 highlight8 text10 ink9", Order(p));
    }

    [Fact]
    public void Layers_paint_bottom_to_top_and_hidden_ones_not_at_all()
    {
        var l = PageLayers.Add(new PageLayout(), 0, out int top);
        l = PageLayers.Move(l, top, -1); // the new layer goes below
        var p = Page.Load(1, 1, "", l, new[] { Inked(1), Inked(2, layer: top), Inked(5, layer: 77) },
            new[] { TextContainer.Note(3, 3, 0, 0, 0xFFFFF1A6) }, new[] { new ImageItem(4, 4, "a", -1, RectF.FromXYWH(0, 0, 10, 10)) { Layer = top } });
        Assert.Equal("ink2 picture4 ink5 ink1 note3", Order(p)); // 77 does not exist: it counts as the bottom layer
        p.Execute(new LayoutCommand(p.Layout, PageLayers.Change(p.Layout, top, x => x with { Hidden = true })));
        Assert.Equal("ink1 note3", Order(p));
    }

    [Fact]
    public void Ink_under_a_note_is_safe_from_the_eraser()
    {
        var page = NewPage();
        page.Execute(StrokesCommand.Add(Line(page, 100, 100)));
        page.Execute(new TextCommand("Note", null, TextContainer.Note(IdGenerator.Next(), page.NextZ(), 50, 50, 0xFFFFF1A6)));
        page.Execute(StrokesCommand.Add(Line(page, 100, 100)));
        var touched = new System.Collections.Generic.List<Stroke>();
        new StrokeEraser().FindTouched(page, 110, 95, 110, 105, 5, touched);
        Assert.Same(page.Strokes[^1], Assert.Single(touched));
    }

    private sealed class TwoPixels : Nib.Core.Export.IExportImages
    {
        public Nib.Core.Export.ExportImage? Load(ImageItem i) => i.AssetId == "missing" ? null
            : i.AssetId == "jpeg" ? new(2, 1, Array.Empty<byte>(), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 })
            : new(2, 1, new byte[] { 1, 2, 3, 255, 4, 5, 6, 128 });
    }

    private static Nib.Core.Export.ExportPage PicturePage() => new("P", new PageLayout(), Array.Empty<Stroke>(), new[] { TextContainer.Note(1, 1, 300, 300, 0xFFFFF1A6) })
    {
        Images = new[]
        {
            new ImageItem(2, 2, "a", -1, RectF.FromXYWH(10, 20, 100, 50), 0.3f, new RectF(0, 0, 0.5f, 1)),
            new ImageItem(3, 3, "a", -1, RectF.FromXYWH(10, 120, 100, 50)),
            new ImageItem(4, 4, "jpeg", -1, RectF.FromXYWH(10, 220, 100, 50)),
            new ImageItem(5, 5, "missing", -1, RectF.FromXYWH(10, 320, 100, 50)),
        },
    };

    [Fact]
    public void Pdf_export_holds_each_picture_once()
    {
        using var ms = new MemoryStream();
        Nib.Core.Export.PdfExporter.Export(new[] { PicturePage(), PicturePage() }, ms, new Nib.Core.Export.PdfExportOptions(), images: new TwoPixels());
        string pdf = System.Text.Encoding.Latin1.GetString(ms.ToArray());
        int Count(string what) => pdf.Split(what).Length - 1;
        Assert.Equal(3, Count("/Subtype /Image")); // the picture, its transparency, the JPEG
        Assert.Equal(1, Count("/DCTDecode"));
        Assert.Equal(1, Count("/SMask"));
        Assert.Equal(2, Count("/XObject << /Im"));
    }

    [Fact]
    public void Svg_export_is_valid_xml_with_the_pictures_and_the_note()
    {
        var page = PicturePage();
        using var w = new StringWriter();
        Nib.Core.Export.SvgExporter.WriteSheet(page, Nib.Core.Export.PdfExporter.Paginate(page, new Nib.Core.Export.PdfExportOptions())[0], true, null, w, images: new TwoPixels());
        var svg = System.Xml.Linq.XDocument.Parse(w.ToString());
        Assert.Equal(3, svg.Descendants().Count(e => e.Name.LocalName == "image"));
        Assert.Contains("#FFF1A6", w.ToString());
        Assert.Contains("data:image/jpeg;base64,", w.ToString());
    }

    [Fact]
    public void Png_files_made_for_exports_hold_the_same_pixels()
    {
        var png = new Nib.Core.Export.ExportImage(2, 1, new byte[] { 1, 2, 3, 255, 4, 5, 6, 128 }).ToPng();
        int idat = System.Text.Encoding.Latin1.GetString(png).IndexOf("IDAT", StringComparison.Ordinal);
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(idat - 4));
        using var z = new System.IO.Compression.ZLibStream(new MemoryStream(png, idat + 4, length), System.IO.Compression.CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        Assert.Equal(new byte[] { 0, 3, 2, 1, 255, 6, 5, 4, 128 }, raw.ToArray());
    }

    [Fact]
    public void Note_paper_stays_readable_and_tells_its_color_on_dark_pages()
    {
        foreach (bool black in new[] { false, true })
        {
            var seen = TextContainer.NoteColors.Select(c => Nib.Core.Rendering.NotePaper.ForDisplay(c, true, black)).ToArray();
            Assert.Equal(seen.Length, seen.Distinct().Count());
            foreach (uint c in seen)
            {
                double ratio = (Lum(Nib.Core.Rendering.NotePaper.TextForDisplay(Nib.Core.Rendering.ColorUtil.ToDarkMode(0xFF1F1F1F, black), true)) + 0.05) / (Lum(c) + 0.05);
                Assert.True(ratio > 4.5, $"{c:X8}: {ratio:0.0}");
                Assert.True(Lum(c) > 0.12, "too dark on a dark page");
            }
        }
        Assert.Equal(0xFFFFF1A6u, Nib.Core.Rendering.NotePaper.ForDisplay(0xFFFFF1A6, false));

        static double Lum(uint c)
        {
            static double L(uint v) { double s = (v & 255) / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * L(c >> 16) + 0.7152 * L(c >> 8) + 0.0722 * L(c);
        }
    }
}
