using System;
using System.Collections.Generic;
using System.Numerics;
using Nib.Core.Geometry;
using Nib.Core.Model;
using Nib.Core.Rendering;
using Nib.Core.Spatial;
using Xunit;

namespace Nib.Core.Tests;

public sealed class GeometrySpatialRenderingTests
{
    private sealed class BoxItem : ISpatialItem
    {
        public RectF Bounds { get; }
        public int QueryStamp { get; set; }
        public BoxItem(RectF bounds) => Bounds = bounds;
    }

    private sealed class RecordingBackgroundSink : IBackgroundSink
    {
        public int Rects, Lines, Dots;
        public List<(RectF Rect, uint Color)> FilledRects { get; } = new();
        public List<(float X0, float Y0, float X1, float Y1, float W, uint C)> DrawnLines { get; } = new();
        public List<(float X, float Y, float R, uint C)> DrawnDots { get; } = new();

        public void FillRect(RectF rect, uint color) { Rects++; FilledRects.Add((rect, color)); }
        public void Line(float x0, float y0, float x1, float y1, float width, uint color) { Lines++; DrawnLines.Add((x0, y0, x1, y1, width, color)); }
        public void Dot(float cx, float cy, float radius, uint color) { Dots++; DrawnDots.Add((cx, cy, radius, color)); }
    }

    private sealed class RecordingShapeCanvas : IShapeCanvas
    {
        public int Polygons, Circles, Polylines;
        public List<float> Radii { get; } = new();
        public List<float> StrokeWidths { get; } = new();

        public void FillPolygon(ReadOnlySpan<Vector2> points, uint color) => Polygons++;
        public void FillCircle(float cx, float cy, float r, uint color) { Circles++; Radii.Add(r); }
        public void StrokePolyline(ReadOnlySpan<Vector2> points, bool closed, float width, uint color) { Polylines++; StrokeWidths.Add(width); }
    }

    // ---- RectF & PageUnits ----

    [Fact]
    public void RectF_all_operations_and_empty_invariants()
    {
        Assert.True(RectF.Empty.IsEmpty);
        Assert.Equal(0f, RectF.Empty.Width);
        Assert.Equal(0f, RectF.Empty.Height);
        Assert.Equal(0f, RectF.Empty.CenterX);
        Assert.Equal(0f, RectF.Empty.CenterY);
        Assert.Equal("Empty", RectF.Empty.ToString());

        var a = RectF.FromXYWH(10, 20, 30, 40);
        Assert.False(a.IsEmpty);
        Assert.Equal(30f, a.Width);
        Assert.Equal(40f, a.Height);
        Assert.Equal(25f, a.CenterX);
        Assert.Equal(40f, a.CenterY);
        Assert.Contains("10", a.ToString());

        var c = RectF.FromCenter(25, 40, 15, 20);
        Assert.Equal(a, c);
        Assert.True(a == c);
        Assert.False(a != c);
        Assert.Equal(a.GetHashCode(), c.GetHashCode());
        Assert.True(a.Equals((object)c));
        Assert.False(a.Equals("not a rect"));

        // Negative size yields canonical Empty.
        Assert.Equal(RectF.Empty, RectF.FromXYWH(10, 10, -5, 10));
        Assert.Equal(RectF.Empty, RectF.FromCenter(10, 10, 5, -1));

        // Non-canonical empty rect & negative Inflate past zero must obey Intersects == !Intersect.IsEmpty.
        var collapsed = new RectF(20, 20, 40, 40).Inflate(-15);
        Assert.Equal(RectF.Empty, collapsed);
        var inverted = new RectF(50, 50, 10, 10);
        Assert.True(inverted.IsEmpty);
        Assert.False(a.Intersects(inverted));
        Assert.True(a.Intersect(inverted).IsEmpty);
        Assert.Equal(a, a.Union(inverted));
        Assert.Equal(a, inverted.Union(a));
        Assert.Equal(new RectF(5, 7, 5, 7), inverted.Union(5, 7));

        // Inflate, Offset, Union, Contains, Intersect, Transform.
        Assert.Equal(new RectF(5, 15, 45, 65), a.Inflate(5));
        Assert.Equal(RectF.Empty, RectF.Empty.Inflate(5));
        Assert.Equal(new RectF(15, 10, 45, 50), a.Offset(5, -10));
        Assert.Equal(RectF.Empty, RectF.Empty.Offset(5, 5));
        Assert.Equal(new RectF(10, 20, 60, 70), a.Union(RectF.FromXYWH(50, 60, 10, 10)));
        Assert.Equal(new RectF(0, 20, 40, 60), a.Union(0, 30));
        Assert.True(a.Contains(10, 20));
        Assert.True(a.Contains(40, 60));
        Assert.False(a.Contains(9.9f, 20));
        Assert.False(RectF.Empty.Contains(0, 0));
        Assert.True(a.Contains(new RectF(15, 25, 35, 55)));
        Assert.False(a.Contains(RectF.Empty));
        Assert.False(a.Contains(inverted));

        var overlap = a.Intersect(RectF.FromXYWH(25, 30, 50, 50));
        Assert.Equal(new RectF(25, 30, 40, 60), overlap);
        Assert.True(a.Intersects(RectF.FromXYWH(40, 60, 10, 10))); // touching corner
        Assert.True(a.Intersect(RectF.FromXYWH(100, 100, 10, 10)).IsEmpty);

        // Rotation expands AABB; empty stays empty.
        var rot = RectF.FromCenter(0, 0, 10, 10).Transform(Matrix3x2.CreateRotation(MathF.PI / 4f));
        float diag = 10f * MathF.Sqrt(2f);
        Assert.InRange(rot.Right, diag - 0.01f, diag + 0.01f);
        Assert.Equal(RectF.Empty, RectF.Empty.Transform(Matrix3x2.CreateTranslation(10, 20)));
    }

    [Fact]
    public void PageUnits_conversions_round_trip()
    {
        Assert.Equal(96f, PageUnits.FromMillimeters(25.4f), 3);
        Assert.Equal(25.4f, PageUnits.ToMillimeters(96f), 3);
        Assert.Equal(96f, PageUnits.FromPoints(72f), 3);
        Assert.Equal(0f, PageUnits.FromMillimeters(0f));
        Assert.Equal(-10f, PageUnits.ToMillimeters(PageUnits.FromMillimeters(-10f)), 3);
    }

    // ---- SpatialGrid ----

    [Fact]
    public void SpatialGrid_validates_cellSize_and_handles_clear_remove_and_stamps()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialGrid<BoxItem>(0f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialGrid<BoxItem>(-10f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialGrid<BoxItem>(float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialGrid<BoxItem>(float.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpatialGrid<BoxItem>(float.Epsilon));

        var g1 = new SpatialGrid<BoxItem>(128f);
        Assert.Equal(128f, g1.CellSize);

        // Empty bounds ignored.
        g1.Insert(new BoxItem(RectF.Empty));
        Assert.Equal(0, g1.Count);

        var item = new BoxItem(RectF.FromXYWH(-50, -50, 100, 100));
        g1.Insert(item);
        Assert.Equal(1, g1.Count);

        var res = new List<BoxItem>();
        g1.Query(RectF.FromXYWH(0, 0, 10, 10), res);
        Assert.Single(res);

        // Regression: inserting an item previously queried in g1 (QueryStamp == 1) into a fresh grid g2 must still be found on g2's first Query.
        var g2 = new SpatialGrid<BoxItem>(128f);
        g2.Insert(item);
        res.Clear();
        g2.Query(item.Bounds, res);
        Assert.Single(res);

        // Remove(item, bounds) overload and double-remove.
        Assert.True(g1.Remove(item, item.Bounds));
        Assert.False(g1.Remove(item, item.Bounds));
        Assert.False(g1.Remove(item, RectF.Empty));
        Assert.Equal(0, g1.Count);

        // Clear + reuse.
        g2.Clear();
        Assert.Equal(0, g2.Count);
        res.Clear();
        g2.Query(item.Bounds, res);
        Assert.Empty(res);
        g2.Insert(item);
        Assert.Equal(1, g2.Count);
    }

    [Fact]
    public void SpatialGrid_handles_extreme_query_rects_without_overflow_or_hang()
    {
        var g = new SpatialGrid<BoxItem>(256f);
        var item = new BoxItem(RectF.FromXYWH(10, 10, 20, 20));
        g.Insert(item);

        var res = new List<BoxItem>();
        // Previously overflowed (int)(r.Right * _inv) to int.MinValue and returned 0 results.
        g.Query(new RectF(0, 0, 1e12f, 100f), res);
        Assert.Single(res);

        // Previously overflowed (x1 - x0 + 1) in 32-bit int and bypassed the occupied-cells fallback.
        var gSmall = new SpatialGrid<BoxItem>(1f);
        var origin = new BoxItem(RectF.FromXYWH(0, 0, 2, 2));
        gSmall.Insert(origin);
        res.Clear();
        gSmall.Query(new RectF(-1.5e9f, 0, 1.5e9f, 1), res);
        Assert.Single(res);

        // Empty query returns nothing.
        res.Clear();
        g.Query(RectF.Empty, res);
        Assert.Empty(res);
    }

    // ---- ColorUtil ----

    [Fact]
    public void ColorUtil_channels_overwhite_darkmode_luminance_and_hex()
    {
        uint c = ColorUtil.Argb(0x80, 0x01, 0x02, 0x03);
        Assert.Equal(0x80, ColorUtil.A(c));
        Assert.Equal(0x01, ColorUtil.R(c));
        Assert.Equal(0x02, ColorUtil.G(c));
        Assert.Equal(0x03, ColorUtil.B(c));
        Assert.Equal("#010203", ColorUtil.ToHex(c));

        Assert.Equal(0f, ColorUtil.Luminance(0xFF000000u), 4);
        Assert.Equal(1f, ColorUtil.Luminance(0xFFFFFFFFu), 4);
        Assert.InRange(ColorUtil.Luminance(0xFF00FF00u), 0.70f, 0.73f);

        // OverWhite boundaries & NaN regression (previously returned pure black 0xFF000000 on NaN!).
        Assert.Equal(0xFFFFFFFFu, ColorUtil.OverWhite(0xFF102030u, 0f));
        Assert.Equal(0xFF102030u, ColorUtil.OverWhite(0xFF102030u, 1f));
        Assert.Equal(0xFFFFFFFFu, ColorUtil.OverWhite(0xFFFFFFFFu, float.NaN));
        Assert.Equal(0xFFFFFFFFu, ColorUtil.OverWhite(0xFF000000u, -5f));
        Assert.Equal(0xFF000000u, ColorUtil.OverWhite(0xFF000000u, 5f));

        // ToDarkMode across all 6 hue sectors + alpha preservation + trueBlack OLED mapping.
        uint[] samples = { 0x80FF0000u, 0x80FFFF00u, 0x8000FF00u, 0x8000FFFFu, 0x800000FFu, 0x80FF00FFu, 0x80808080u };
        foreach (uint s in samples)
        {
            uint d = ColorUtil.ToDarkMode(s);
            Assert.Equal(0x80, ColorUtil.A(d));
        }
        Assert.Equal(0xFF000000u, ColorUtil.ToDarkMode(0xFFFFFFFFu, trueBlack: true));
        Assert.True(ColorUtil.Luminance(ColorUtil.ToDarkMode(0xFFFFFFFFu, trueBlack: false)) > 0.05f);
    }

    // ---- TagGlyphs ----

    [Fact]
    public void TagGlyphs_draws_every_symbol_and_guards_invalid_sizes()
    {
        foreach (TagSymbol sym in Enum.GetValues<TagSymbol>())
        {
            var tag = new TagDefinition(1, sym.ToString(), sym, 0xFF336699, sym == TagSymbol.Checkbox, 1);
            var canvas = new RecordingShapeCanvas();
            TagGlyphs.Draw(tag, isChecked: false, 10, 20, 16, canvas);
            Assert.True(canvas.Polygons + canvas.Circles + canvas.Polylines > 0, $"Expected drawing for {sym}");
            Assert.All(canvas.Radii, r => Assert.True(r > 0));
            Assert.All(canvas.StrokeWidths, w => Assert.True(w > 0));

            if (sym == TagSymbol.Checkbox)
            {
                var checkedCanvas = new RecordingShapeCanvas();
                TagGlyphs.Draw(tag, isChecked: true, 10, 20, 16, checkedCanvas);
                Assert.True(checkedCanvas.Polygons >= 1 && checkedCanvas.Polylines >= 2);
            }
        }

        // Regression: non-positive or non-finite size must be a clean no-op.
        var bad = new RecordingShapeCanvas();
        TagGlyphs.Draw(TagDefinition.BuiltIn[0], true, 0, 0, -10f, bad);
        TagGlyphs.Draw(TagDefinition.BuiltIn[0], true, 0, 0, 0f, bad);
        TagGlyphs.Draw(TagDefinition.BuiltIn[0], true, 0, 0, float.NaN, bad);
        Assert.Equal(0, bad.Polygons + bad.Circles + bad.Polylines);
    }

    // ---- TileMath ----

    [Fact]
    public void TileMath_all_functions_and_edge_cases()
    {
        Assert.Equal(0, TileMath.ZoomKey(1f));
        Assert.Equal(1f, TileMath.PixelsPerUnit(0), 4);
        Assert.True(float.IsFinite(TileMath.PixelsPerUnit(500)));
        Assert.True(float.IsFinite(TileMath.PixelsPerUnit(-500)));
        Assert.True(TileMath.ZoomKey(float.NaN) < 0);
        Assert.True(TileMath.ZoomKey(float.PositiveInfinity) > 0);
        Assert.True(float.IsFinite(TileMath.SnapZoom(1.23f, 0f)));
        Assert.True(float.IsFinite(TileMath.SnapZoom(1.23f, float.NaN)));

        var tr = TileMath.TileRect(-1, 2, 2f);
        Assert.Equal(-256f, tr.Left);
        Assert.Equal(512f, tr.Top);
        Assert.Equal(256f, tr.Width);
        Assert.True(TileMath.TileRect(0, 0, 0f).IsEmpty);

        // Regression: RectF.Empty must produce an empty loop range (tx0 > tx1), not (int.MinValue, int.MinValue).
        TileMath.TileRange(RectF.Empty, 1f, out int x0, out int y0, out int x1, out int y1);
        Assert.True(x0 > x1 && y0 > y1);

        TileMath.TileRange(RectF.FromXYWH(0, 0, 1000, 1000), 0f, out x0, out y0, out x1, out y1);
        Assert.True(x0 > x1);

        // Unique TileIds across negative/positive coords.
        var ids = new HashSet<long>
        {
            TileMath.TileId(0, 0), TileMath.TileId(-1, 0), TileMath.TileId(0, -1),
            TileMath.TileId(-1, -1), TileMath.TileId(int.MinValue, int.MaxValue), TileMath.TileId(int.MaxValue, int.MinValue),
        };
        Assert.Equal(6, ids.Count);
    }

    // ---- BackgroundPattern ----

    [Fact]
    public void BackgroundPattern_all_kinds_and_overflow_regressions()
    {
        // Empty visible is a no-op.
        var sink = new RecordingBackgroundSink();
        BackgroundPattern.Emit(new PageLayout(), RectF.Empty, 1f, sink);
        Assert.Equal(0, sink.Rects + sink.Lines + sink.Dots);

        // Blank: paper fill only.
        BackgroundPattern.Emit(new PageLayout { Background = BackgroundSpec.Blank }, RectF.FromXYWH(0, 0, 500, 500), 1f, sink);
        Assert.Equal(1, sink.Rects);
        Assert.Equal(0, sink.Lines);

        // Graph: minor + major at zoom 1, major-only when zoomed far out.
        var graphLayout = new PageLayout { Background = BackgroundSpec.Graph1mm };
        var graphFull = new RecordingBackgroundSink();
        BackgroundPattern.Emit(graphLayout, RectF.FromXYWH(0, 0, 200, 200), 1f, graphFull);
        Assert.True(graphFull.Lines > 40);

        var graphZoomedOut = new RecordingBackgroundSink();
        BackgroundPattern.Emit(graphLayout, RectF.FromXYWH(0, 0, 400, 400), 0.3f, graphZoomedOut);
        Assert.True(graphZoomedOut.Lines > 0 && graphZoomedOut.Lines < graphFull.Lines);

        // Cornell in Infinite mode.
        var cornellInf = new RecordingBackgroundSink();
        BackgroundPattern.Emit(new PageLayout { Mode = PageMode.Infinite, Background = BackgroundSpec.Cornell }, RectF.FromXYWH(-100, -100, 400, 400), 1f, cornellInf);
        Assert.True(cornellInf.Lines > 5);

        // Dots in Infinite mode with negative coords.
        var dotsInf = new RecordingBackgroundSink();
        BackgroundPattern.Emit(new PageLayout { Mode = PageMode.Infinite, Background = BackgroundSpec.DotGrid5mm }, RectF.FromXYWH(-50, -50, 100, 100), 1f, dotsInf);
        Assert.True(dotsInf.Dots > 10);

        // Regression 1: HorizontalRules at huge Y (536_870_912f where float32 y + 27 == y) must terminate cleanly!
        var hugeY = new RecordingBackgroundSink();
        BackgroundPattern.Emit(new PageLayout { Mode = PageMode.Infinite, Background = BackgroundSpec.CollegeRuled }, RectF.FromXYWH(0, 536_870_912f, 500, 100), 1f, hugeY);
        Assert.Equal(1, hugeY.Rects);
        Assert.InRange(hugeY.Lines, 1, 10);

        // Regression 2: Fixed mode with huge visible.Bottom must not overflow int and drop all sheets!
        var hugeBottom = new RecordingBackgroundSink();
        BackgroundPattern.Emit(new PageLayout { SheetCount = 2, Background = BackgroundSpec.CollegeRuled }, new RectF(0, 0, 1000, 1e13f), 1f, hugeBottom);
        Assert.Equal(2, hugeBottom.Rects);
        Assert.True(hugeBottom.Lines > 10);
    }
}
