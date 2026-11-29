using System;
using System.Collections.Generic;
using System.Numerics;
using Nib.Core.Device;
using Nib.Core.Diagnostics;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Input;
using Nib.Core.Layout;
using Nib.Core.Model;
using Xunit;

namespace Nib.Core.Tests;

public sealed class EditingInputLayoutDevicePerfTests
{
    private static Stroke MakeStroke(long id, long z, float x0, float y0, float x1, float y1, float width = 2f) =>
        new(id, z, PenKind.Ballpoint, 0xFF000000u, width, PenDynamics.Default, StrokeFlags.HasPressure,
            new[] { new InkPoint(x0, y0, 0.5f, 0, 0, -1, 0), new InkPoint(x1, y1, 0.5f, 0, 0, -1, 10) });

    private sealed class GestureRec : ITouchGestureHandler
    {
        public float PanX, PanY, LastZoom = 1f, Vx, Vy;
        public int PanEndCount, Tap;
        public Action? OnPanHook;
        public void OnPan(float dx, float dy) { PanX += dx; PanY += dy; OnPanHook?.Invoke(); }
        public void OnZoom(float factor, float cx, float cy) => LastZoom *= factor;
        public void OnPanEnd(float vx, float vy) { PanEndCount++; Vx = vx; Vy = vy; }
        public void OnMultiFingerTap(int fingers) => Tap = fingers;
    }

    // ---- Selection & SelectionOps ----

    [Fact]
    public void SelectionOps_covers_all_operations_and_regressions()
    {
        var page = new Page(1, "Test", new PageLayout());
        var s1 = MakeStroke(1, 1, 10, 120, 40, 120);
        var s2 = MakeStroke(2, 2, 10, 200, 40, 200);
        var t1 = new TextContainer(10, 5, 10, 130, 100, RichText.FromPlain("Hello"), measuredHeight: 180f);
        var t2 = new TextContainer(11, 3, 10, 135, 100, RichText.FromPlain("Behind"), measuredHeight: 60f);
        page.Execute(new StrokesCommand("Add", null, new[] { s1, s2 }));
        page.Execute(new TextCommand("T1", null, t1));
        page.Execute(new TextCommand("T2", null, t2));

        var sel = new Selection();
        Assert.True(sel.IsEmpty);
        Assert.Equal(RectF.Empty, sel.Bounds);

        // Select with lasso covering all items; Texts must be sorted by Z too.
        var lasso = new[] { new Vector2(0, 100), new Vector2(200, 100), new Vector2(200, 350), new Vector2(0, 350) };
        SelectionOps.Select(page, lasso, sel);
        Assert.False(sel.IsEmpty);
        Assert.Equal(2, sel.Strokes.Count);
        Assert.Equal(2, sel.Texts.Count);
        Assert.Equal(t2.Id, sel.Texts[0].Id); // Z=3 before Z=5
        Assert.Equal(t1.Id, sel.Texts[1].Id);
        Assert.False(sel.Bounds.IsEmpty);

        // Regression: pure translation Transform preserves TextContainer.MeasuredHeight.
        page.Execute(SelectionOps.Transform(sel, Matrix3x2.CreateTranslation(20, 10), "Move"));
        sel.Refresh(page);
        Assert.Equal(180f, page.FindText(t1.Id)!.MeasuredHeight);

        // ScaleAround & RotateAround & Recolor.
        var scaledM = SelectionOps.ScaleAround(new Vector2(20, 120), 2f);
        var rotM = SelectionOps.RotateAround(new Vector2(20, 120), MathF.PI / 2f);
        Assert.NotEqual(Matrix3x2.Identity, scaledM);
        Assert.NotEqual(Matrix3x2.Identity, rotM);
        page.Execute(SelectionOps.Recolor(sel, 0x00FF0000u));
        sel.Refresh(page);
        Assert.All(sel.Strokes, s => Assert.Equal(0xFFFF0000u, s.Color));

        // PasteCopies & Delete.
        page.Execute(SelectionOps.PasteCopies(page, sel.Strokes, sel.Texts, 15, 15));
        Assert.Equal(4, page.Strokes.Count);
        Assert.Equal(4, page.Texts.Count);
        page.Execute(SelectionOps.Delete(sel));
        sel.Refresh(page);
        Assert.True(sel.IsEmpty);
        Assert.Equal(2, page.Strokes.Count);

        // InsertSpace: negative delta clamps at `at` (never pulls past line) and NaN returns null.
        Assert.Null(SelectionOps.InsertSpace(page, 100, float.NaN, vertical: true));
        Assert.Null(SelectionOps.InsertSpace(page, 100, 0.1f, vertical: true));
        var pullCmd = SelectionOps.InsertSpace(page, at: 100, delta: -500f, vertical: true);
        Assert.NotNull(pullCmd);
        page.Execute(pullCmd!);
        Assert.All(page.Strokes, s => Assert.True(s.Bounds.Top >= 99.9f, $"Pulled past line: {s.Bounds.Top}"));
        Assert.All(page.Texts, t => Assert.True(t.Y >= 99.9f));

        // Horizontal InsertSpace.
        var horizCmd = SelectionOps.InsertSpace(page, at: 0, delta: 50f, vertical: false);
        Assert.NotNull(horizCmd);
        page.Execute(horizCmd!);
        sel.Clear();
        Assert.True(sel.IsEmpty);
    }

    // ---- StrokeEraser ----

    [Fact]
    public void StrokeEraser_cuts_long_segments_accurately_and_handles_twist_lerp()
    {
        var eraser = new StrokeEraser();
        // Regression: long 2-point segment where eraser falls between k/16 samples (at x=30, radius=5).
        var longStroke = new Stroke(1, 1, PenKind.Calligraphy, 0xFF000000, 2f, PenDynamics.Default, StrokeFlags.HasTwist,
            new[] { new InkPoint(0, 0, 0.5f, 0, 0, twist: 350f, 0), new InkPoint(1000, 0, 0.5f, 0, 0, twist: 10f, 100) });

        var pieces = eraser.Cut(longStroke, ax: 30, ay: -10, bx: 30, by: 10, radius: 5f);
        Assert.NotNull(pieces);
        Assert.Equal(2, pieces!.Count);
        Assert.InRange(pieces[0].Points[^1].X, 24.5f, 25.5f);
        Assert.InRange(pieces[1].Points[0].X, 34.5f, 35.5f);
        // Twist across 350° -> 10° wraps cleanly near 350°..10°, not 180°!
        float cutTwist = pieces[0].Points[^1].Twist;
        Assert.True(cutTwist >= 340f || cutTwist <= 20f, $"Twist wrapped wrong way: {cutTwist}");

        // Negative/NaN radius returns null / false.
        Assert.False(StrokeEraser.Touches(longStroke, 30, 0, 30, 0, -5f));
        Assert.Null(eraser.Cut(longStroke, 30, 0, 30, 0, float.NaN));

        // SegmentSegmentDistanceSquared: crossing, parallel, degenerate.
        Assert.Equal(0f, StrokeEraser.SegmentSegmentDistanceSquared(0, 0, 10, 10, 0, 10, 10, 0));
        Assert.Equal(25f, StrokeEraser.SegmentSegmentDistanceSquared(0, 0, 10, 0, 0, 5, 10, 5), 3);
        Assert.Equal(9f, StrokeEraser.SegmentSegmentDistanceSquared(0, 0, 0, 0, 3, 0, 3, 0), 3);
    }

    // ---- TagOps & RichText.Paragraph.WithTag ----

    [Fact]
    public void TagOps_preserves_checked_state_and_duplicate_line_tag_order()
    {
        var page = new Page(1, "Tags", new PageLayout());
        var tc = new TextContainer(1, 1, 0, 0, 200, RichText.FromPlain(new string('A', 200)));
        page.Execute(new TextCommand("Add", null, tc));

        // Toggle ToDo ON, check it, add Important, then remove Important: Checked must remain true!
        page.Execute(TagOps.Toggle(tc, 0, TagDefinition.ToDo)!);
        tc = page.FindText(1)!;
        page.Execute(TagOps.SetChecked(tc, 0, true)!);
        tc = page.FindText(1)!;
        Assert.Null(TagOps.SetChecked(tc, 0, true)); // no-op
        page.Execute(TagOps.Toggle(tc, 0, TagDefinition.Important)!);
        tc = page.FindText(1)!;
        page.Execute(TagOps.Toggle(tc, 0, TagDefinition.Important)!);
        tc = page.FindText(1)!;
        Assert.True(tc.Text.Paragraphs[0].Checked, "Removing an unrelated tag wiped Checked!");

        // Extract truncates >160 chars with ellipsis.
        var extracted = new List<(int, int, bool, string)>(TagOps.Extract(tc));
        Assert.Single(extracted);
        Assert.EndsWith("…", extracted[0].Item4);
        Assert.Equal(161, extracted[0].Item4.Length);

        // Out-of-range paragraph returns null.
        Assert.Null(TagOps.Toggle(tc, -1, 1));
        Assert.Null(TagOps.ClearTags(tc, 99));
        Assert.Null(TagOps.SetChecked(tc, 99, false));

        // ClearTags clears both tags and Checked.
        page.Execute(TagOps.ClearTags(tc, 0)!);
        tc = page.FindText(1)!;
        Assert.Empty(tc.Text.Paragraphs[0].TagIds);
        Assert.False(tc.Text.Paragraphs[0].Checked);
        Assert.Null(TagOps.ClearTags(tc, 0));

        // Regression: CarryTags preserves relative order across duplicate identical lines when inserting above.
        var prev = new RichText
        {
            Paragraphs = System.Collections.Immutable.ImmutableArray.Create(
                Paragraph.Plain("Same").WithTag(TagDefinition.ToDo, true),
                Paragraph.Plain("Same"))
        };
        var carried = TagOps.CarryTags(prev, new[] { "Inserted", "Same", "Same" });
        Assert.Empty(carried[0].Tags);
        Assert.Contains(TagDefinition.ToDo, carried[1].Tags);
        Assert.Empty(carried[2].Tags);
    }

    // ---- UndoStack ----

    [Fact]
    public void UndoStack_group_state_name_preservation_and_all_commands()
    {
        var page = new Page(1, "Undo", new PageLayout());
        int changes = 0;
        page.Undo.Changed += () => changes++;

        Assert.False(page.Undo.CanUndo);
        Assert.False(page.Undo.CanRedo);
        Assert.Null(page.Undo.NextUndoName);
        Assert.Throws<ArgumentException>(() => new TextCommand("Bad", null, null));

        // LayoutCommand undo/redo.
        var oldLayout = page.Layout;
        var newLayout = oldLayout with { Mode = PageMode.Infinite };
        page.Execute(new LayoutCommand(oldLayout, newLayout));
        Assert.Equal(PageMode.Infinite, page.Layout.Mode);
        Assert.True(page.Undo.CanUndo);
        Assert.Equal("Page setup", page.Undo.NextUndoName);

        // Regression: CanUndo/CanRedo must be false while a group is open, and single-item group preserves group name.
        page.Undo.BeginGroup("Erase");
        Assert.False(page.Undo.CanUndo);
        Assert.False(page.Undo.Undo(page));
        page.Undo.Push(new StrokesCommand("sub", null, null));
        page.Undo.EndGroup();
        Assert.True(page.Undo.CanUndo);
        Assert.Equal("Erase", page.Undo.NextUndoName);

        // Nested groups + unmatched EndGroup no-op.
        page.Undo.BeginGroup("Outer");
        page.Undo.BeginGroup("Inner");
        page.Undo.EndGroup();
        Assert.False(page.Undo.CanUndo);
        page.Undo.EndGroup();
        page.Undo.EndGroup(); // unmatched safe no-op

        Assert.True(page.UndoLast());
        Assert.True(page.Undo.CanRedo);
        Assert.True(page.RedoLast());

        page.Undo.Clear();
        Assert.False(page.Undo.CanUndo);
        Assert.False(page.Undo.CanRedo);
        Assert.True(changes > 0);
    }

    // ---- TouchGestureEngine & PalmRejection ----

    [Fact]
    public void TouchGestureEngine_rest_no_fling_reland_no_phantom_and_CancelAll()
    {
        // Regression 1: resting >80 ms before lifting produces 0 velocity (no fling).
        var rec = new GestureRec();
        var g = new TouchGestureEngine(rec) { OneFingerPans = true };
        g.Down(1, 0, 0, 0);
        g.Move(1, 0, 20, 8);
        g.Move(1, 0, 100, 16);
        g.Up(1, 0, 100, 105); // rested 89 ms
        Assert.Equal(0f, rec.Vy);

        // Regression 2: 2nd finger re-landing within 100 ms does not inherit velocity from prior gesture.
        var rec2 = new GestureRec();
        var g2 = new TouchGestureEngine(rec2) { OneFingerPans = false };
        g2.Down(1, 100, 300, 0); g2.Down(2, 200, 300, 0);
        g2.Move(1, 100, 280, 10); g2.Move(2, 200, 280, 10);
        g2.Move(1, 100, 100, 50); g2.Move(2, 200, 100, 50);
        g2.Up(2, 200, 100, 50);
        g2.Down(2, 200, 100, 60);
        g2.Move(2, 220, 100, 70); // pinch only
        g2.Up(2, 220, 100, 75);
        Assert.Equal(0f, rec2.Vy);

        // Regression 3: CancelAll notifies OnPanEnd(0, 0) when cancelling active manipulation.
        var rec3 = new GestureRec();
        var g3 = new TouchGestureEngine(rec3) { OneFingerPans = true };
        g3.Down(1, 0, 0, 0);
        g3.Move(1, 0, 20, 10);
        Assert.True(g3.IsManipulating);
        g3.CancelAll();
        Assert.False(g3.IsManipulating);
        Assert.Equal(0, g3.ContactCount);
        Assert.Equal(1, rec3.PanEndCount);

        // Regression 4: synchronous CancelAll inside OnPan during Up does not throw or corrupt ContactCount.
        var rec4 = new GestureRec();
        var g4 = new TouchGestureEngine(rec4) { OneFingerPans = true };
        g4.Down(1, 0, 0, 0);
        g4.Move(1, 0, 20, 10);
        rec4.OnPanHook = () => g4.CancelAll();
        g4.Up(1, 0, 30, 20);
        Assert.Equal(0, g4.ContactCount);

        // PalmRejection.
        var palm = new PalmRejection();
        palm.PenSeen(100);
        Assert.True(palm.PenInRange);
        Assert.True(palm.ShouldRejectTouch(99999, 5, 5));
        palm.PenLeft(200);
        Assert.False(palm.PenInRange);
        Assert.True(palm.ShouldRejectTouch(200 + PalmRejection.GraceMs - 1, 5, 5));
        Assert.False(palm.ShouldRejectTouch(200 + PalmRejection.GraceMs, 5, 5));
        Assert.True(palm.ShouldRejectTouch(2000, 5, PalmRejection.PalmSize + 1));
    }

    // ---- ViewController, InertiaAnimator, CanvasScrollMath ----

    [Fact]
    public void ViewController_InertiaAnimator_and_CanvasScrollMath_regressions()
    {
        var vs = new ViewState(2f, 10f, 20f);
        Assert.Equal(vs, new ViewState(2f, 10f, 20f));
        Assert.Equal(vs.GetHashCode(), new ViewState(2f, 10f, 20f).GetHashCode());
        Assert.Equal(vs.ToScreen(5, 7), Vector2.Transform(new Vector2(5, 7), vs.PageToScreen));

        var vc = new ViewController();
        vc.SetViewport(1600, 900);
        // Regression: SheetCount <= 0 must not throw in FitPage.
        vc.SetPage(new PageLayout { SheetCount = 0 }, null);
        vc.ApplyPreset(ZoomPreset.FitPage);
        Assert.True(float.IsFinite(vc.State.Zoom));

        // Regression: FitPage preserves vertical centering on SetViewport resize.
        vc.SetPage(new PageLayout(), null);
        vc.ApplyPreset(ZoomPreset.FitPage);
        vc.SetViewport(800, 1200);
        float expectedCenteredY = (1200f - vc.Layout.SheetHeight * vc.State.Zoom) * 0.5f;
        Assert.InRange(vc.State.OffsetY, expectedCenteredY - 1f, expectedCenteredY + 1f);

        // Regression: ZoomAt rejects <= 0 and NaN.
        var before = vc.State;
        vc.ZoomAt(0f, 100, 100);
        vc.ZoomAt(-2f, 100, 100);
        vc.ZoomAt(float.NaN, 100, 100);
        Assert.Equal(before, vc.State);

        // UpdateLayout, EnsureVisible, VisiblePageRect.
        vc.UpdateLayout(new PageLayout { SheetCount = 3 });
        Assert.False(vc.VisiblePageRect.IsEmpty);
        vc.EnsureVisible(RectF.Empty);
        vc.EnsureVisible(RectF.FromXYWH(0, 2000, 50, 50));

        // Regression: InertiaAnimator rejects NaN/Infinity/1e38f without getting stuck active.
        var anim = new InertiaAnimator();
        anim.Start(float.NaN, 0f);
        Assert.False(anim.IsActive);
        anim.Start(float.PositiveInfinity, 0f);
        Assert.False(anim.IsActive);
        anim.Start(1e38f, 1e38f);
        Assert.True(anim.IsActive);
        Assert.True(anim.Step(0.016f, out float dx, out float dy));
        Assert.True(float.IsFinite(dx) && float.IsFinite(dy));
        Assert.False(anim.Step(float.NaN, out _, out _));
        anim.Stop();
        Assert.False(anim.IsActive);

        // Regression: CanvasScrollMath with Zoom == 0 must not emit NaN/Infinity.
        var ext = RectF.Empty;
        var scroll = CanvasScrollMath.Compute(new PageLayout(), RectF.Empty, default, 800, 600, 24, ref ext, false);
        Assert.True(double.IsFinite(scroll.Horizontal.Minimum) && double.IsFinite(scroll.Horizontal.Maximum));
        Assert.True(double.IsFinite(scroll.Vertical.Minimum) && double.IsFinite(scroll.Vertical.Maximum));
    }

    // ---- WindowLayout ----

    [Fact]
    public void WindowLayout_covers_all_calculators_and_edge_cases()
    {
        var r = new RectI(0, 0, 100, 100);
        Assert.False(r.Contains(new RectI(100, 100, -50, 10)));
        Assert.True(r.Contains(new RectI(10, 10, 50, 50)));

        // Regression: SafeAreaCalculator with NaN scale does not leak NaN.
        var ctx = new ScreenContext(new(0, 0, 1920, 1080), new(0, 0, 1920, 1080), new(0, 0, 1920, 1032), false, false, ScreenEdge.None, default, double.NaN);
        var insets = SafeAreaCalculator.Compute(ctx);
        Assert.Equal(48, insets.Bottom);

        // Regression: bottom-left narrow input pane uses bottom inset instead of eating half the screen on the left.
        var paneCtx = new ScreenContext(new(0, 0, 1920, 1080), new(0, 0, 1920, 1080), new(0, 0, 1920, 1080), false, false, ScreenEdge.None, new(0, 780, 900, 300), 1.0);
        var paneInsets = SafeAreaCalculator.Compute(paneCtx);
        Assert.Equal(300, paneInsets.Bottom);
        Assert.Equal(0, paneInsets.Left);

        // Regression: empty/tiny workArea in PlacementCalculator.
        var savedEmpty = PlacementCalculator.ToSaved(new(0, 0, 800, 600), default, false, false);
        Assert.True(double.IsFinite(savedEmpty.RelWidth));
        var shrunk = PlacementCalculator.FollowWorkArea(new(16, 16, 1888, 1008), new(0, 0, 1920, 1040), new(0, 0, 30, 30));
        Assert.True(shrunk.Width > 0 && shrunk.Height > 0);
        var def = PlacementCalculator.DefaultFor(new(0, 0, 1920, 1080));
        Assert.True(def.Width > 0 && def.Height > 0);
        var fromNan = PlacementCalculator.FromSaved(new SavedPlacement(double.NaN, 0, 1, 1, false, false), new(0, 0, 1920, 1080));
        Assert.Equal(def, fromNan);

        // PlacementStore.
        var store = new PlacementStore();
        store.Remember("M1", savedEmpty);
        Assert.Equal("M1", store.LastMonitor);
        Assert.True(store.ByMonitor.ContainsKey("M1"));
    }

    // ---- DeviceProfile ----

    [Fact]
    public void DeviceProfile_covers_HID_overflows_CPU_classifier_and_tuning_branches()
    {
        // Regressions: int.MinValue tilt overflow, int.MaxValue pressure overflow, radian unit (0x12).
        var caps = PenCapabilities.FromHidUsages("Pen", new[]
        {
            new HidUsage(0x0D, 0x30, 0, int.MaxValue, 0, 0, 0, 0),
            new HidUsage(0x0D, 0x3D, 0, 0, int.MinValue, 0, 0x14, 0),
            new HidUsage(0x0D, 0x3E, -15708, 15708, -15708, 15708, 0x12, 0x0C),
            new HidUsage(0x0D, 0x41, 0, 360, 0, 360, 0x14, 0),
        });
        Assert.Equal(int.MaxValue, caps.PressureLevels);
        Assert.True(caps.HasTilt && caps.HasTwist);
        Assert.InRange(caps.MaxTiltDegrees, 89f, 90f);
        Assert.Contains("twist", caps.Describe());

        // Regressions: "Ultra 7 155H vPro" must NOT classify as LunarLake; "i7-7600U CPU @ 2.80GHz" MUST classify as KabyLakeUlv.
        var hybridCores = new[] { new CpuCore(1, 1, false, false), new CpuCore(2, 0, false, false) };
        Assert.Equal(CpuArchitectureTier.Generic, CpuClassifier.Classify("Intel(R) Core(TM) Ultra 7 155H vPro", hybridCores));
        Assert.Equal(CpuArchitectureTier.KabyLakeUlv, CpuClassifier.Classify("Intel(R) Core(TM) i7-7600U CPU @ 2.80GHz", Array.Empty<CpuCore>()));
        Assert.Equal("Intel Core i5-8250U @ 1.60GHz", CpuClassifier.ShortName("Intel(R) Core(TM) i5-8250U CPU @ 1.60GHz"));
        Assert.Equal("", CpuClassifier.ShortName(null));
        Assert.Equal("unknown", CpuTopology.Describe(Array.Empty<CpuCore>()));

        // EffectivePredictionMs NaN guard + ComputeTuning branches + Describe.
        var cfg = new AppSettings { AutoPrediction = false, PredictionMs = float.NaN };
        Assert.True(float.IsFinite(DeviceTuner.EffectivePredictionMs(cfg, 60)));

        var lunarNoCores = new DeviceSnapshot("PC", null, caps, Array.Empty<CpuCore>(), 60, 1920, 1200, false, true, true, "Intel(R) Core(TM) Ultra 7 256V");
        var lunarTuning = DeviceTuner.ComputeTuning(lunarNoCores, new AppSettings { PerformanceProfile = PerformanceProfile.Auto });
        Assert.False(lunarTuning.PinToPerformanceCores); // no hybrid cores detected
        Assert.Equal(2, lunarTuning.WorkerParallelism); // battery saver halves workers

        var desc = DeviceTuner.Describe(lunarNoCores, cfg);
        Assert.Contains(desc, l => l.Contains("battery saver"));
    }

    // ---- Perf / Diagnostics ----

    [Fact]
    public void Perf_histogram_counters_and_verdict_cover_all_edge_cases()
    {
        NibEventSource.Log.InkInputToPresent(100);
        NibEventSource.Log.Frame(16000, 1000);
        NibEventSource.Log.UiThreadStall(12);
        NibEventSource.Log.PageSwitch(1, 5);
        NibEventSource.Log.StartupMilestone("Test", 10);
        NibEventSource.Log.Autosave(1, 2);
        NibEventSource.Log.TileRaster(1, 3);

        var h = new LatencyHistogram();
        Assert.Equal(0, h.Count);
        Assert.Equal(0, h.Mean);
        Assert.Equal(0, h.Percentile(50));

        // Regressions: PositiveInfinity / huge ms must not throw; Percentile(0) & Percentile(NaN) must not return 0.05 for 100ms data.
        h.Record(double.PositiveInfinity);
        h.Record(double.NaN);
        h.Record(-1);
        Assert.Equal(0, h.Count);
        h.Record(2e8); // overflow bucket, no int overflow
        Assert.Equal(1, h.Count);
        h.Reset();
        Assert.Equal(0, h.Count);

        h.Record(100.0);
        Assert.InRange(h.Percentile(0), 99.9, 100.1);
        Assert.InRange(h.Percentile(double.NaN), 99.9, 100.1);
        Assert.Equal(100.0, h.Mean, 3);

        // PerfCounters.ResetAll clears Last* fields too.
        var pc = new PerfCounters { LastFrameMs = 16, LastInkLatencyMs = 8, LastUiStallMs = 12, DroppedFrames = 3 };
        pc.ResetAll();
        Assert.Equal(0, pc.LastFrameMs);
        Assert.Equal(0, pc.LastInkLatencyMs);
        Assert.Equal(0, pc.LastUiStallMs);
        Assert.Equal(0, pc.DroppedFrames);

        // Regressions: Empty PerfMeasurements fails Evaluate; PerfVerdict.Percentile(NaN) does not throw.
        var emptyReport = PerfVerdict.Evaluate(new PerfMeasurements(), new PerfTargets());
        Assert.False(emptyReport.Pass);
        Assert.Empty(emptyReport.Metrics);
        Assert.Equal(1.0, PerfVerdict.Percentile(new List<double> { 3.0, 1.0, 2.0 }, double.NaN));
    }
}
