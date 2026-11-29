using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Nib.Core.Export;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

public sealed class ModelExportSerializationStorageTests
{
    private static string TempDbPath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "nib-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "notebooks.db");
    }

    private sealed class ThrowingObserver : IPageObserver
    {
        public void OnStrokesChanged(Page page, IReadOnlyList<Stroke> removed, IReadOnlyList<Stroke> added) => throw new InvalidOperationException("boom");
        public void OnTextChanged(Page page, TextContainer? oldText, TextContainer? newText) { }
        public void OnLayoutChanged(Page page, PageLayout oldLayout) { }
        public void OnTitleChanged(Page page) { }
    }

    // ---- Model: AppSettings, CustomSettings, Hierarchy, IdGenerator, Page, PageLayout, RichText, Tags ----

    [Fact]
    public void Model_settings_hierarchy_idgenerator_layout_and_richtext()
    {
        // AppSettings.ActivePenPreset clamping and empty fallback.
        var cfg = new AppSettings { ActivePen = -5 };
        Assert.Equal(cfg.Pens[0], cfg.ActivePenPreset);
        cfg.ActivePen = 999;
        Assert.Equal(cfg.Pens[^1], cfg.ActivePenPreset);
        cfg.Pens.Clear();
        Assert.NotNull(cfg.ActivePenPreset);

        // CustomSettings: PointerSettings NaN guard, AnimationSettings, TiltSettings NaN DeadZoneDeg, ToolbarLayout.
        var ps = new PointerSettings { FixedSize = float.NaN, Opacity = float.NaN, LineWidth = float.NaN }.Sanitized();
        Assert.True(float.IsFinite(ps.FixedSize) && float.IsFinite(ps.Opacity) && float.IsFinite(ps.LineWidth));
        Assert.Equal(120, new AnimationSettings { Speed = AnimationSpeed.Snappy }.DurationMs);
        Assert.Equal(175, new AnimationSettings { Speed = AnimationSpeed.Normal }.DurationMs);
        Assert.Equal(250, new AnimationSettings { Speed = AnimationSpeed.Relaxed }.DurationMs);
        var animOn = new AnimationSettings();
        Assert.True(animOn.AllowPanes(PerformanceProfile.Auto));
        Assert.True(animOn.AllowOverlays(PerformanceProfile.Balanced));
        Assert.True(animOn.AllowCanvas(PerformanceProfile.Auto));
        Assert.True(animOn.AllowMicro(PerformanceProfile.Auto));
        Assert.False(animOn.AllowMicro(PerformanceProfile.UltraFast));
        Assert.False((animOn with { Enabled = false }).AllowMicro(PerformanceProfile.Auto));

        var tiltNan = new TiltSettings { DeadZoneDeg = float.NaN }.Apply(30f, 0f);
        Assert.True(float.IsFinite(tiltNan.X) && float.IsFinite(tiltNan.Y));

        Assert.Contains("exit-focus", ToolbarLayout.ForFocus(Array.Empty<string>()));
        Assert.Contains("focus", ToolbarLayout.Migrate(null, 0));

        // Hierarchy.
        var nb = new NotebookInfo(1, "Work", 0xFF112233, 1.0, null);
        Assert.Equal("Work", nb.ToString());
        Assert.Equal("Untitled page", new PageInfo(1, 1, "   ", 1, 0, new PageLayout(), default, default, false).DisplayTitle);
        Assert.Equal("Notes", new PageInfo(1, 1, "Notes", 1, 0, new PageLayout(), default, default, false).DisplayTitle);
        Assert.Equal(SectionColors.Palette[0], SectionColors.ForIndex(0));
        Assert.Equal(SectionColors.Palette[0], SectionColors.ForIndex(SectionColors.Palette.Length));
        Assert.Equal(SectionColors.Palette[^1], SectionColors.ForIndex(-1));

        // IdGenerator uniqueness and monotonicity.
        var ids = Enumerable.Range(0, 2000).Select(_ => IdGenerator.Next()).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        for (int i = 1; i < ids.Length; i++) Assert.True(ids[i] > ids[i - 1]);

        // PageLayout & PaperSize.
        Assert.Equal(BackgroundSpec.Rules.Narrow, BackgroundSpec.Rules.For(LineRule.Narrow, 99f));
        Assert.Equal(BackgroundSpec.Rules.Wide, BackgroundSpec.Rules.For(LineRule.Wide, 99f));
        Assert.Equal(42f, BackgroundSpec.Rules.For(LineRule.Custom, 42f));
        Assert.Equal(PaperSize.A5, PaperSize.ByName("A5"));
        Assert.Equal(PaperSize.A4, PaperSize.ByName(null));
        var badCustom = PaperSize.Custom(0f, float.NaN);
        Assert.True(badCustom.WidthMm >= 20f && badCustom.HeightMm >= 20f);
        var layout = new PageLayout { Paper = PaperSize.A4, Landscape = true };
        Assert.True(layout.SheetWidth > layout.SheetHeight);
        Assert.Equal(layout, layout.EnsureSheetsFor(float.NaN));
        var resolved = PageDefaults.ResolveNewPage(new PageDefaults { Paper = "Custom", CustomWidthMm = 150, CustomHeightMm = 200 }, null);
        Assert.Equal(150f, resolved.Paper.WidthMm);

        // RichText & TextStyle & TextContainer.
        var st = new TextStyle(TextStyleFlags.Bold | TextStyleFlags.Italic | TextStyleFlags.Underline | TextStyleFlags.Strikethrough, 12f, 0xFF000000, 0, "Consolas");
        Assert.True(st.Bold && st.Italic && st.Underline && st.Strikethrough);
        Assert.Equal(16f, st.SizeUnits, 3);
        Assert.True(RichText.FromPlain("   \r\n  ").IsBlank);
        Assert.False(RichText.FromPlain("Hello\r\nWorld").IsBlank);
        var tc = new TextContainer(1, 1, 0, 0, float.NaN, RichText.FromPlain("hi"), float.NaN);
        Assert.Equal(40f, tc.Width);
        Assert.Equal(0f, tc.MeasuredHeight);
        Assert.Equal(0f, tc.WithWidth(100f).MeasuredHeight);
        Assert.Equal(5, TagDefinition.BuiltIn.Count);
    }

    [Fact]
    public void Page_batching_phantom_removals_dirty_hint_cleanup_and_nan_height()
    {
        var page = new Page(1, "P", new PageLayout());
        var phantom = new Stroke(999, 1, PenKind.Ballpoint, 0xFF000000, 2f, PenDynamics.Default, 0, new[] { new InkPoint(0, 0) });

        // Regression: removing a non-existent stroke inside a batch must not report a phantom removal.
        page.BeginBatch();
        page.ReplaceStrokes(new[] { phantom }, null);
        var (rem, add) = page.EndBatch(null);
        Assert.Empty(rem);
        Assert.Empty(add);

        // Regression: empty non-batched ReplaceStrokes does not bump Version.
        int vBefore = page.Version;
        page.ReplaceStrokes(null, null);
        Assert.Equal(vBefore, page.Version);

        // Regression: observer throwing inside EndBatch must not leak DirtyHint.
        var thrower = new ThrowingObserver();
        page.AddObserver(thrower);
        page.BeginBatch();
        page.ReplaceStrokes(null, new[] { phantom });
        Assert.Throws<InvalidOperationException>(() => page.EndBatch(RectF.FromXYWH(0, 0, 10, 10)));
        Assert.Null(page.DirtyHint);
        page.RemoveObserver(thrower);

        // Regression: UpdateMeasuredHeight rejects NaN/negative heights.
        var tc = new TextContainer(10, 2, 0, 0, 100, RichText.FromPlain("text"), 50f);
        page.PutText(tc);
        page.UpdateMeasuredHeight(10, float.NaN);
        page.UpdateMeasuredHeight(10, -20f);
        Assert.Equal(50f, page.FindText(10)!.MeasuredHeight);
        Assert.False(page.ContentBounds.IsEmpty);
        page.RemoveText(10);
        Assert.Null(page.FindText(10));
    }

    // ---- Export: PdfWriter, PdfExporter, SvgExporter ----

    [Fact]
    public void PdfWriter_PdfExporter_and_SvgExporter_cover_all_edge_cases()
    {
        // Regression 1: 0-page PDF with outlines and null title must not throw.
        using (var ms = new MemoryStream())
        using (var doc = new PdfDocumentBuilder(ms, null!))
        {
            doc.AddOutline("Empty", 0);
            doc.Finish();
            doc.Finish(); // idempotent
            Assert.Contains("%PDF-1.7", Encoding.Latin1.GetString(ms.ToArray()));
        }

        // Regression 2: PdfContent.Num with large float near buffer end and NaN/Inf.
        var content = new PdfContent();
        content.Raw(new string(' ', 8168));
        content.Num(-1e30f);
        content.Num(float.NaN);
        content.Num(float.PositiveInfinity);
        string tail = Encoding.Latin1.GetString(content.WrittenSpan[8168..]);
        Assert.Contains("-1000000000000000000000000000000", tail);
        Assert.DoesNotContain("NaN", tail);
        Assert.DoesNotContain("Infinity", tail);

        // Regression 3: PdfPageCanvas honors ARGB alpha via /ExtGState.
        using (var ms = new MemoryStream())
        {
            using (var doc = new PdfDocumentBuilder(ms, "Alpha (test)\\1"))
            {
                var canvas = doc.BeginPage(200, 200);
                canvas.FillRect(RectF.FromXYWH(0, 0, 50, 20), 0x40FFFF00u);
                canvas.BeginFill(0x80112233u);
                canvas.MoveTo(0, 0); canvas.CubicTo(1, 2, 3, 4, 5, 6); canvas.ClosePath();
                canvas.EndFill(evenOdd: true);
                canvas.FillPolygon(new[] { new Vector2(0, 0), new Vector2(10, 0), new Vector2(5, 10) }, 0x80FF0000u);
                canvas.StrokePolyline(new[] { new Vector2(0, 0), new Vector2(10, 10) }, closed: true, 1f, 0x800000FFu);
                canvas.EndTranslucentStroke(); // no-op when not in group
                canvas.Finish();
                doc.Finish();
            }
            string pdfText = Encoding.Latin1.GetString(ms.ToArray());
            Assert.Contains("/ExtGState", pdfText);
            Assert.Contains("/ca 0.25", pdfText);
        }

        // Regression 4: PdfExporter.Paginate clamps oversized InfiniteMargin cleanly.
        var stroke = new Stroke(1, 1, PenKind.Ballpoint, 0xFF000000, 2f, PenDynamics.Default, 0,
            new[] { new InkPoint(0, 0), new InkPoint(100, 100) });
        var infPage = new ExportPage("Inf", new PageLayout { Mode = PageMode.Infinite }, new[] { stroke }, Array.Empty<TextContainer>());
        var sheets = PdfExporter.Paginate(infPage, new PdfExportOptions { InfiniteMargin = 5000f });
        Assert.NotEmpty(sheets);
        Assert.All(sheets, sh => Assert.True(sh.Scale > 0f && sh.Origin.Width > 0f && sh.Origin.Height > 0f));

        // Regression 5: SvgExporter includeBackground=false omits white background rect and strips XML control chars.
        using var sw = new StringWriter();
        SvgExporter.WriteSheet(infPage, sheets[0], includeBackground: false, null, sw, "Bad\u0001Title & <ok>");
        string svg = sw.ToString();
        Assert.DoesNotContain("fill=\"#FFFFFF\"", svg);
        var xml = XDocument.Parse(svg); // must parse cleanly without XmlException!
        Assert.NotNull(xml.Root);
        Assert.Equal("0", SvgExporter.Num(-0.0001f));
        Assert.Equal("0", SvgExporter.Num(float.NaN));
    }

    // ---- Serialization: VarintBuffer, InkCodec, TextCodec, NibJson ----

    [Fact]
    public void Serialization_varint_codecs_and_json_cover_all_edge_cases()
    {
        // VarintWriter / VarintReader round-trip all primitives.
        var w = new VarintWriter(0);
        w.Byte(0xAB);
        w.UVar(0); w.UVar(127); w.UVar(128); w.UVar(ulong.MaxValue);
        w.SVar(0); w.SVar(-1); w.SVar(long.MinValue); w.SVar(long.MaxValue);
        w.UInt16(0xBEEF); w.UInt32(0xDEADBEEFu); w.Int32(-123456); w.Single(3.25f);
        w.String(null); w.String(""); w.String("héllo 📓");

        var r = new VarintReader(w.WrittenSpan);
        Assert.Equal(0xAB, r.Byte());
        Assert.Equal(0UL, r.UVar()); Assert.Equal(127UL, r.UVar()); Assert.Equal(128UL, r.UVar()); Assert.Equal(ulong.MaxValue, r.UVar());
        Assert.Equal(0L, r.SVar()); Assert.Equal(-1L, r.SVar()); Assert.Equal(long.MinValue, r.SVar()); Assert.Equal(long.MaxValue, r.SVar());
        Assert.Equal(0xBEEF, r.UInt16()); Assert.Equal(0xDEADBEEFu, r.UInt32()); Assert.Equal(-123456, r.Int32()); Assert.Equal(3.25f, r.Single());
        Assert.Equal("", r.String()); Assert.Equal("", r.String()); Assert.Equal("héllo 📓", r.String());
        Assert.True(r.End);

        // Regression: 10th-byte varint overflow must throw FormatException.
        Assert.Throws<FormatException>(() =>
        {
            var bad = new VarintReader(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02 });
            bad.UVar();
        });

        // Regression: InkCodec roundtrip of custom PressureCurve with closely-spaced X points must not crash on Decode.
        var closeCurve = new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0f), (0.5f, 0.5f), (0.500005f, 0.6f), (1f, 1f) });
        var customStroke = new Stroke(1, 1, PenKind.Ballpoint, 0xFF000000, 2f, new PenDynamics { Curve = closeCurve }, StrokeFlags.HasPressure | StrokeFlags.HasTwist,
            new[] { new InkPoint(0, 0, 0.5f, 0, 0, twist: -1f, 0), new InkPoint(5, 5, 0.8f, 0, 0, twist: 120f, 10) });
        var decoded = InkCodec.Decode(1, 1, InkCodec.Encode(customStroke));
        Assert.Equal(2, decoded.PointCount);
        Assert.Equal(120f, decoded.Points[1].Twist, 1);

        // Regression: TextCodec clamps indent on decode.
        var tc = new TextContainer(1, 1, 10, 20, 100, RichText.FromPlain("abc"));
        var tBytes = TextCodec.Encode(tc);
        // Header: 1(v) + 16(4 floats) + 1(pc=1) + 1(kind) + 1(indent at offset 19)
        tBytes[19] = 200;
        var tDec = TextCodec.Decode(1, 1, tBytes);
        Assert.Equal(8, tDec.Text.Paragraphs[0].Indent);

        // Regression: NibJson handles malformed PressureCurve JSON and explicit JSON nulls gracefully.
        Assert.Null(NibJson.DeserializeSettings("""{"Highlighter":{"Dynamics":{"Curve":{"kind":123}}}}"""));
        Assert.Null(NibJson.DeserializeSettings("""{"Highlighter":{"Dynamics":{"Curve":{"kind":"Custom","points":[[0,0],[0.5,0.5],[0.5,0.8],[1,1]]}}}}"""));
        Assert.Null(NibJson.DeserializeSettings("""{"Highlighter":{"Dynamics":{"Curve":{"kind":"Custom","points":[[0,0,99],[1,1]]}}}}"""));
        var nullSafe = NibJson.DeserializeSettings("""{"Pens":null,"Tilt":null,"Pointer":null}""");
        Assert.NotNull(nullSafe);
        Assert.NotNull(nullSafe!.ActivePenPreset);
        Assert.NotNull(nullSafe.Tilt);
        var nullLayout = NibJson.DeserializePageLayout("""{"Paper":null,"Background":null}""");
        Assert.NotNull(nullLayout);
        Assert.NotNull(nullLayout!.Paper);
        Assert.NotNull(nullLayout.Background);
    }

    // ---- Storage: SqliteDb, NoteStore, AutosaveTracker, SaveQueue, StorageService ----

    [Fact]
    public async Task Storage_NoteStore_Sqlite_and_StorageService_cover_all_apis_and_regressions()
    {
        string dbPath = TempDbPath();
        string dir = Path.GetDirectoryName(dbPath)!;
        string backupPath = Path.Combine(dir, "backup.db");
        try
        {
            using (var store = new NoteStore(dbPath))
            {
                // Meta.
                Assert.Null(store.GetMeta("k"));
                store.SetMeta("k", "v");
                Assert.Equal("v", store.GetMeta("k"));

                // Notebooks, SectionGroups, Sections, Pages.
                var nb1 = store.CreateNotebook("NB1", 0xFF111111);
                var nb2 = store.CreateNotebook("NB2", 0xFF222222);
                store.ReorderNotebook(nb2.Id, 0.5);
                var nb3 = store.CreateNotebook("NB3", 0xFF333333); // float sort preserved
                Assert.True(nb3.Sort > 1.0);

                var grp = store.CreateSectionGroup(nb1.Id, null, "G1");
                Assert.Single(store.ListSectionGroups(nb1.Id));

                var s1 = store.CreateSection(nb1.Id, grp.Id, "S1", 0xFF0000FF);
                var s2 = store.CreateSection(nb1.Id, null, "S2", 0xFF00FF00);
                store.RenameSection(s1.Id, "S1-Renamed");
                store.SetSectionColor(s1.Id, 0xFFFF0000);
                store.SetSectionDefaults(s1.Id, new PageDefaults { Mode = PageMode.Infinite });
                store.ReorderSections(new[] { s2.Id, s1.Id });
                Assert.Equal("S1-Renamed", store.GetSection(s1.Id)!.Name);

                // Regression: CreatePage clamps returned Level to MaxLevel (2).
                var p1 = store.CreatePage(s1.Id, "P1", new PageLayout(), level: 5);
                Assert.Equal(PageInfo.MaxLevel, p1.Level);
                var p2 = store.CreatePage(s1.Id, "P2", new PageLayout(), level: 1, afterPageId: p1.Id);
                store.RenamePage(p2.Id, "P2-Renamed");
                store.ReorderPages(new[] { p2.Id, p1.Id });

                // Regression: MovePageToSection to same section is a no-op (does not flatten level).
                store.MovePageToSection(p2.Id, s1.Id);
                Assert.Equal(1, store.GetPageInfo(p2.Id)!.Level);
                store.MovePageToSection(p2.Id, s2.Id);
                Assert.Equal(s2.Id, store.GetPageInfo(p2.Id)!.SectionId);
                Assert.Equal(0, store.GetPageInfo(p2.Id)!.Level);

                // Regression: EnsureUnfiledSection creates a fresh live section after old unfiled section is deleted.
                long unfiled1 = store.EnsureUnfiledSection();
                store.DeleteSection(unfiled1);
                Assert.Null(store.GetSection(unfiled1));
                long unfiled2 = store.EnsureUnfiledSection();
                Assert.NotEqual(unfiled1, unfiled2);
                Assert.NotNull(store.GetSection(unfiled2));

                // Regression: RecentPages and FavoritePages exclude pages in soft-deleted notebooks/sections.
                var nbDel = store.CreateNotebook("ToDelete", 0);
                var sDel = store.CreateSection(nbDel.Id, null, "SecDel", 0);
                var pDel = store.CreatePage(sDel.Id, "FavDel", new PageLayout());
                store.SetFavorite(pDel.Id, true);
                store.MarkOpened(pDel.Id);
                store.DeleteNotebook(nbDel.Id);
                Assert.DoesNotContain(store.FavoritePages(), p => p.Id == pDel.Id);
                Assert.DoesNotContain(store.RecentPages(10), p => p.Id == pDel.Id);

                // Custom tag definition.
                store.UpsertTagDefinition(new TagDefinition(99, "Custom", TagSymbol.Flag, 0xFFAA00AA, false, 9));
                Assert.Contains(store.ListTagDefinitions(), t => t.Id == 99);

                // BackupTo + Regression: opening backup DB in readOnly mode must succeed without failing on PRAGMA journal_mode=WAL.
                store.BackupTo(backupPath);
                using (var ro = new NoteStore(backupPath, readOnly: true))
                {
                    Assert.NotEmpty(ro.ListNotebooks());
                }
            }

            // SqliteDb nested InTransaction savepoint rollback & post-dispose ObjectDisposedException.
            using (var db = new SqliteDb(dbPath))
            {
                db.InTransaction(() =>
                {
                    db.Execute("INSERT OR REPLACE INTO meta(key,value) VALUES('outer','1')");
                    Assert.Throws<InvalidOperationException>(() => db.InTransaction(() =>
                    {
                        db.Execute("INSERT OR REPLACE INTO meta(key,value) VALUES('inner','2')");
                        throw new InvalidOperationException("inner fail");
                    }));
                    // Outer transaction stays intact!
                });
                var st = db.Prepare("SELECT value FROM meta WHERE key=?1");
                st.Bind(1, "outer");
                Assert.True(st.Step());
                Assert.Equal("1", st.GetString(0));
                st.Reset();
                st.Bind(1, "inner");
                Assert.False(st.Step());
                st.Reset();
            }

            // SaveQueue extended SQLite error codes regression.
            Assert.True(SaveQueue.IsTransient(new SqliteException(517 /* SQLITE_BUSY_SNAPSHOT */, "busy")));
            Assert.True(SaveQueue.IsTransient(new SqliteException(778 /* SQLITE_IOERR_WRITE */, "ioerr")));
            Assert.False(SaveQueue.IsTransient(new SqliteException(19 /* SQLITE_CONSTRAINT */, "constraint")));

            // StorageService Read/Write/Flush/Dispose lifecycle.
            using var svc = new StorageService(dbPath);
            var nbs = await svc.Read(s => s.ListNotebooks());
            Assert.NotEmpty(nbs);
            await svc.Write(s => s.SetMeta("svc", "ok"));
            Assert.Equal("ok", await svc.Read(s => s.GetMeta("svc")));
            svc.Flush(TimeSpan.FromSeconds(5));
            svc.Dispose();
            svc.Dispose(); // idempotent
            svc.Flush(TimeSpan.FromSeconds(1)); // safe after dispose
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
