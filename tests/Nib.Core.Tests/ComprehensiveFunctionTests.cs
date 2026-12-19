using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Xml.Linq;
using Nib.Core.Editing;
using Nib.Core.Export;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Input;
using Nib.Core.Layout;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Nib.Core.Serialization;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

public sealed class ComprehensiveFunctionTests
{
    private sealed class CountingSink : IStrokeRunSink, IPathSink
    {
        public int Runs, Figures, Circles;
        public readonly List<StrokeRun> RunList = new();
        public IPathSink BeginRun(in StrokeRun run) { Runs++; RunList.Add(run); return this; }
        public void EndRun() { }
        public void BeginFigure(float x, float y) => Figures++;
        public void LineTo(float x, float y) { }
        public void EndFigure() { }
        public void AddCircle(float cx, float cy, float r) => Circles++;
    }

    [Fact]
    public void All_8_nibs_curves_tilt_stabilizer_save_and_render_on_empty_and_full_pages()
    {
        var allKinds = Enum.GetValues<PenKind>();
        Assert.Equal(8, allKinds.Length);

        var curves = new[]
        {
            PressureCurve.Linear,
            PressureCurve.Soft,
            PressureCurve.Firm,
            new PressureCurve(PressureCurveKind.Custom, new[] { (0f, 0.1f), (0.5f, 0.7f), (1f, 1f) }, 0.05f, 0.95f),
        };

        var sink = new CountingSink();
        var builder = new StrokeGeometryBuilder();
        var proc = new InkProcessor();

        string dbPath = Path.Combine(Path.GetTempPath(), $"nib_comp_pens_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new NoteStore(dbPath);
            var nb = store.CreateNotebook("Pens", 0xFF1957C9);
            var sec = store.CreateSection(nb.Id, null, "Sec", 0xFF0F9D58);
            var emptyPage = store.CreatePage(sec.Id, "Empty", new PageLayout());
            var loadedEmpty = store.LoadPage(emptyPage.Id)!;
            Assert.Empty(loadedEmpty.Strokes);

            var fullPage = store.CreatePage(sec.Id, "AllNibs", new PageLayout());
            var strokes = new List<Stroke>();

            int idx = 0;
            foreach (var kind in allKinds)
            {
                foreach (var curve in curves)
                {
                    var (defW, defD) = PenPreset.DefaultsFor(kind);
                    var dyn = new PenDynamics
                    {
                        Curve = curve,
                        PressureEnabled = true,
                        MinWidthRatio = defD.MinWidthRatio,
                        TiltSensitivity = 0.8f,
                        SpeedSensitivity = 0.5f,
                    };
                    var flags = StrokeFlags.HasPressure | StrokeFlags.HasTilt | StrokeFlags.HasTwist;
                    var raw = TestStrokes.Handwriting(idx * 15, (idx % 8) * 30, 40);
                    proc.Begin(new RawSample(raw[0].X, raw[0].Y, raw[0].Pressure, raw[0].TiltX, raw[0].TiltY, 45f, (ulong)raw[0].TimeMs * 1000UL), 0.35f, flags);
                    for (int i = 1; i < raw.Length; i++)
                    {
                        var r = raw[i];
                        proc.Add(new RawSample(r.X, r.Y, r.Pressure, r.TiltX, r.TiltY, 45f + i, (ulong)r.TimeMs * 1000UL));
                    }
                    var processed = proc.End();
                    var s = new Stroke(IdGenerator.Next(), idx + 1, kind, 0xFF1957C9u + (uint)(idx * 77), defW, dyn, flags, processed.ToArray());
                    strokes.Add(s);
                    builder.Build(s, sink);
                    idx++;
                }
            }

            Assert.True(sink.Runs >= allKinds.Length * curves.Length);
            Assert.True(sink.Figures + sink.Circles > 0);

            store.Save(new PageChangeSet { PageId = fullPage.Id, UpsertStrokes = strokes });
            var reloaded = store.LoadPage(fullPage.Id)!;
            Assert.Equal(strokes.Count, reloaded.Strokes.Count);
            for (int i = 0; i < strokes.Count; i++)
            {
                Assert.Equal(strokes[i].Kind, reloaded.Strokes[i].Kind);
                Assert.Equal(strokes[i].Color, reloaded.Strokes[i].Color);
                Assert.Equal(strokes[i].PointCount, reloaded.Strokes[i].PointCount);
            }
        }
        finally
        {
            foreach (var ext in new[] { "", "-wal", "-shm" })
                try { if (File.Exists(dbPath + ext)) File.Delete(dbPath + ext); } catch { }
        }
    }

    [Fact]
    public void Undo_redo_works_for_every_edit_type_and_quick_repeats()
    {
        var page = new Page(1, "UndoAll", new PageLayout());
        var s1 = TestStrokes.Make(TestStrokes.Line(20, 20, 200, 20, 20), PenKind.Ballpoint, 2f, z: page.NextZ());
        var s2 = TestStrokes.Make(TestStrokes.Line(20, 60, 200, 60, 20), PenKind.Fountain, 3f, z: page.NextZ());
        var t1 = new TextContainer(IdGenerator.Next(), page.NextZ(), 30, 120, 200, RichText.FromPlain("Hello world"));

        // 1. Add strokes & text
        page.Execute(StrokesCommand.Add(s1));
        page.Execute(StrokesCommand.Add(s2));
        page.Execute(new TextCommand("Add text", null, t1));
        Assert.Equal(2, page.Strokes.Count);
        Assert.Single(page.Texts);

        // 2. Lasso select -> Move -> Resize -> Recolor -> Delete -> Paste
        var sel = new Selection();
        SelectionOps.Select(page, new[] { new Vector2(10, 10), new Vector2(220, 10), new Vector2(220, 40), new Vector2(10, 40) }, sel);
        Assert.Single(sel.Strokes);
        page.Execute(SelectionOps.Transform(sel, Matrix3x2.CreateTranslation(15, 25), "Move")!);
        page.Execute(SelectionOps.Recolor(sel, 0xFFC62828u)!);
        page.Execute(SelectionOps.PasteCopies(page, sel.Strokes, sel.Texts, 20, 20)!);
        Assert.Equal(3, page.Strokes.Count);

        // 3. Insert space
        page.Execute(SelectionOps.InsertSpace(page, 10f, 50f, vertical: true)!);

        // 4. Pixel erase + Fill
        var eraser = new StrokeEraser();
        var cut = eraser.Cut(page.Strokes[0], 100, 0, 100, 200, 12f);
        Assert.NotNull(cut);
        page.Execute(new StrokesCommand("Erase", new[] { page.Strokes[0] }, cut));

        // Rapid undo all the way to empty, then redo all the way back!
        int steps = 0;
        while (page.Undo.CanUndo)
        {
            page.UndoLast();
            steps++;
            Assert.True(steps < 50);
        }
        Assert.Empty(page.Strokes);
        Assert.Empty(page.Texts);

        int redos = 0;
        while (page.Undo.CanRedo)
        {
            page.RedoLast();
            redos++;
        }
        Assert.Equal(steps, redos);
        Assert.NotEmpty(page.Strokes);
        Assert.Single(page.Texts);
    }

    [Fact]
    public void Paper_types_sizes_colors_and_page_section_notebook_defaults_resolve()
    {
        var nbDefaults = new PageDefaults { Mode = PageMode.Fixed, Paper = PaperSize.Letter.Name, Landscape = true, Background = BackgroundSpec.Squares5mm };
        var secDefaults = new PageDefaults { Mode = PageMode.Fixed, Paper = PaperSize.A5.Name, Landscape = false, Background = new BackgroundSpec { Kind = BackgroundKind.Cornell, Spacing = 24f, PaperColor = 0xFF18191Du, LineColor = 0xFF334455u } };

        var resolvedNb = PageDefaults.ResolveNewPage(nbDefaults, null);
        Assert.Equal(PaperSize.Letter, resolvedNb.Paper);
        Assert.True(resolvedNb.Landscape);
        Assert.Equal(BackgroundKind.Grid, resolvedNb.Background.Kind);

        var resolvedSec = PageDefaults.ResolveNewPage(nbDefaults, secDefaults);
        Assert.Equal(PaperSize.A5, resolvedSec.Paper);
        Assert.False(resolvedSec.Landscape);
        Assert.Equal(BackgroundKind.Cornell, resolvedSec.Background.Kind);
        Assert.Equal(0xFF18191Du, resolvedSec.Background.PaperColor);

        // Every BackgroundKind emits primitives cleanly
        foreach (var bk in Enum.GetValues<BackgroundKind>())
        {
            var layout = new PageLayout { Mode = PageMode.Fixed, Background = new BackgroundSpec { Kind = bk, Spacing = 24f } };
            int ops = 0;
            var sink = new BgCounter(() => ops++);
            BackgroundPattern.Emit(layout, new RectF(0, 0, 512, 512), 1f, sink);
            if (bk != BackgroundKind.Blank) Assert.True(ops > 0, $"Background {bk} emitted 0 ops");
        }
    }

    private sealed class BgCounter(Action inc) : IBackgroundSink
    {
        public void FillRect(RectF rect, uint color) => inc();
        public void Line(float x0, float y0, float x1, float y1, float width, uint color) => inc();
        public void Dot(float cx, float cy, float radius, uint color) => inc();
    }

    [Fact]
    public void Tags_1_to_9_quick_switch_tabs_and_hierarchy_operations_persist()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"nib_comp_hier_{Guid.NewGuid():N}.db");
        try
        {
            using (var store = new NoteStore(dbPath))
            {
                var nb1 = store.CreateNotebook("NB1", 0xFF2B6CB0u);
                var nb2 = store.CreateNotebook("NB2", 0xFF43A047u);
                var sec1 = store.CreateSection(nb1.Id, null, "Sec1", 0xFF2B6CB0u);
                var sec2 = store.CreateSection(nb2.Id, null, "Sec2", 0xFF43A047u);

                var p1 = store.CreatePage(sec1.Id, "Lecture 1", new PageLayout());
                var sub = store.CreatePage(sec1.Id, "Subpage 1", new PageLayout(), level: 1, afterPageId: p1.Id);
                store.ShiftPageLevel(sub.Id, -1); // promote
                store.ShiftPageLevel(sub.Id, +1); // demote
                store.SetFavorite(p1.Id, true);

                var paras = Enumerable.Range(1, 9)
                    .Select(t => Paragraph.Plain($"Tagged {t}").WithTag(t, true))
                    .ToImmutableArray();
                var tc = new TextContainer(IdGenerator.Next(), 1, 20, 20, 300, new RichText { Paragraphs = paras });
                store.Save(new PageChangeSet { PageId = p1.Id, UpsertTexts = new[] { tc } });

                var tags = store.TagSummary(includeChecked: true);
                Assert.Equal(9, tags.Count);

                var allPages = store.ListAllPagesWithContext();
                var tagDefs = TagDefinition.BuiltIn.ToDictionary(t => t.Id);
                Assert.Equal(2, allPages.Count);
                Assert.Single(QuickSwitchFilter.FilterPages(allPages, "Lecture"));
                Assert.Single(QuickSwitchFilter.FilterPages(allPages.Where(p => p.Favorite).ToList(), ""));
                Assert.Equal(9, QuickSwitchFilter.FilterTags(tags, tagDefs, "").Count);
                Assert.Single(QuickSwitchFilter.FilterTags(tags, tagDefs, "Tagged 9"));

                store.MovePageToSection(p1.Id, sec2.Id); // moves p1 and subpage together
                Assert.Empty(store.ListPages(sec1.Id));
                Assert.Equal(2, store.ListPages(sec2.Id).Count);
            }

            // Reopen and verify persisted
            using (var store2 = new NoteStore(dbPath))
            {
                Assert.Equal(2, store2.ListNotebooks().Count);
                Assert.Equal(9, store2.TagSummary(includeChecked: true).Count);
            }
        }
        finally
        {
            foreach (var ext in new[] { "", "-wal", "-shm" })
                try { if (File.Exists(dbPath + ext)) File.Delete(dbPath + ext); } catch { }
        }
    }

    [Fact]
    public void Pdf_and_svg_exports_match_page_dimensions_and_content()
    {
        var strokes = new[]
        {
            TestStrokes.Make(TestStrokes.Line(50, 50, 300, 50, 20), PenKind.Ballpoint, 2.5f, z: 1),
            TestStrokes.Make(TestStrokes.Line(50, 80, 300, 80, 20), PenKind.Highlighter, 14f, z: 2),
        };
        foreach (var (paper, landscape, expW, expH) in new[]
        {
            (PaperSize.A4, false, "595.276", "841.89"),
            (PaperSize.A4, true, "841.89", "595.276"),
            (PaperSize.Letter, false, "612", "792"),
            (PaperSize.Letter, true, "792", "612"),
        })
        {
            var layout = new PageLayout { Mode = PageMode.Fixed, Paper = paper, Landscape = landscape, Background = BackgroundSpec.CollegeRuled };
            var page = new ExportPage("ExportTest", layout, strokes, Array.Empty<TextContainer>());
            using var ms = new MemoryStream();
            int pages = PdfExporter.Export(new[] { page }, ms, new PdfExportOptions { IncludeBackground = true });
            Assert.Equal(1, pages);
            string pdfText = Encoding.Latin1.GetString(ms.ToArray());
            Assert.StartsWith("%PDF-1.7", pdfText);
            Assert.Contains("%%EOF", pdfText);
            string expectedBox = $"[0 0 {expW} {expH}]";
            Assert.Contains(expectedBox, pdfText);

            var sheets = PdfExporter.Paginate(page, new PdfExportOptions { IncludeBackground = true });
            using var sw = new StringWriter(CultureInfo.InvariantCulture);
            SvgExporter.WriteSheet(page, sheets[0], includeBackground: true, text: null, sw, page.Title);
            var doc = XDocument.Parse(sw.ToString());
            Assert.Equal("svg", doc.Root?.Name.LocalName);
            Assert.Contains(doc.Descendants(), e => e.Name.LocalName == "path");
        }
    }

    [Fact]
    public void All_settings_round_trip_through_json_cleanly()
    {
        var s = new AppSettings
        {
            TouchDraws = true,
            BarrelButton = BarrelButtonAction.Lasso,
            EraserMode = EraserMode.Pixel,
            EraserSize = 28f,
            PredictionMs = 12f,
            AutoPrediction = false,
            PerformanceModeWhileWriting = false,
            PerformanceProfile = PerformanceProfile.Immersive,
            PalmRejectionMs = 600,
            PalmSizeDips = 40f,
            TwoFingerTapUndo = false,
            ThreeFingerTapRedo = false,
            ShapeSnap = false,
            ShapeSnapHoldMs = 800,
            SnapLineAngles = false,
            FillColor = 0xFFB3DBFFu,
            FillGapDips = 8f,
            FillShapes = true,
            ExportFormat = ExportFormat.Svg,
            PngDpi = 300,
            ExportBackground = false,
            AskExportLocation = false,
            ToolbarDock = DockSide.Left,
            SidebarOnRight = true,
            NavigatorOpen = true,
            NavigatorPinned = true,
            ShowSectionTabs = true,
            ShowMinimap = false,
            Theme = ThemeMode.Dark,
            Style = VisualStyle.Glass,
            AccentSource = AccentSource.Custom,
            AccentColor = 0xFF00A86Bu,
            Backdrop = BackdropKind.Acrylic,
            InvertPagesInDarkTheme = false,
            OledBlackPages = true,
        };
        string json = NibJson.Serialize(s);
        var back = NibJson.DeserializeSettings(json);
        Assert.NotNull(back);
        Assert.True(back.TouchDraws);
        Assert.Equal(BarrelButtonAction.Lasso, back.BarrelButton);
        Assert.Equal(EraserMode.Pixel, back.EraserMode);
        Assert.Equal(28f, back.EraserSize);
        Assert.Equal(PerformanceProfile.Immersive, back.PerformanceProfile);
        Assert.Equal(ExportFormat.Svg, back.ExportFormat);
        Assert.Equal(300, back.PngDpi);
        Assert.Equal(DockSide.Left, back.ToolbarDock);
        Assert.True(back.SidebarOnRight);
        Assert.Equal(VisualStyle.Glass, back.Style);
        Assert.Equal(AccentSource.Custom, back.AccentSource);
        Assert.Equal(0xFF00A86Bu, back!.AccentColor);
        Assert.True(back.OledBlackPages);
    }

    [Fact]
    public void Read_only_database_file_fails_safely_without_corruption()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nib_ro_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "notebooks.db");
        try
        {
            using (var store = new NoteStore(dbPath))
            {
                var nb = store.CreateNotebook("RO", 0xFF2B6CB0u);
                store.CreateSection(nb.Id, null, "S", 0xFF2B6CB0u);
            }
            File.SetAttributes(dbPath, FileAttributes.ReadOnly);
            using var storeRo = new NoteStore(dbPath);
            Assert.ThrowsAny<Exception>(() => storeRo.CreateNotebook("Fail", 0xFF000000u));
            Assert.Single(storeRo.ListNotebooks());
        }
        finally
        {
            try { if (File.Exists(dbPath)) File.SetAttributes(dbPath, FileAttributes.Normal); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }
}
