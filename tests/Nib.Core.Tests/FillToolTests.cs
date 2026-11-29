using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Xunit;

namespace Nib.Core.Tests;

public class FillToolTests
{
    private static readonly RectF Window = new(0, 0, 400, 400);

    private static Stroke Line(float x0, float y0, float x1, float y1, float width = 2f, PenKind kind = PenKind.Ballpoint) =>
        TestStrokes.Make(TestStrokes.Line(x0, y0, x1, y1, 40), kind, width);

    private static List<Stroke> Box(float l, float t, float r, float b, float width = 2f, PenKind kind = PenKind.Ballpoint) => new()
    {
        Line(l, t, r, t, width, kind), Line(r, t, r, b, width, kind), Line(r, b, l, b, width, kind), Line(l, b, l, t, width, kind),
    };

    private static Stroke Circle(float cx, float cy, float radius, float width = 2f)
    {
        var pts = new InkPoint[181];
        for (int i = 0; i < pts.Length; i++)
        {
            float a = i * MathF.PI * 2f / (pts.Length - 1);
            pts[i] = new InkPoint(cx + MathF.Cos(a) * radius, cy + MathF.Sin(a) * radius, 0.5f, 0, 0, -1, i * 4);
        }
        return TestStrokes.Make(pts, width: width);
    }

    private static CoverageSink Geometry(Stroke s)
    {
        var sink = new CoverageSink();
        new StrokeGeometryBuilder().Build(s, sink);
        return sink;
    }

    private static Stroke FillOf(FillResult r) => FillShape.Create(IdGenerator.Next(), 1, 0xFFFFE08A, r.Contours);

    [Fact]
    public void Tapping_inside_a_box_fills_it_up_to_the_lines()
    {
        var r = RegionFill.Compute(Box(100, 100, 300, 250), new Vector2(200, 170), Window, 1f, 3f);
        Assert.Equal(FillOutcome.Filled, r.Outcome);
        // The outline reaches under the lines' centerlines, never past their outer edge.
        Assert.InRange(r.Bounds.Left, 98f, 102f);
        Assert.InRange(r.Bounds.Right, 298f, 302f);
        Assert.InRange(r.Bounds.Top, 98f, 102f);
        Assert.InRange(r.Bounds.Bottom, 248f, 252f);

        var fill = FillOf(r);
        Assert.True(fill.IsFill);
        Assert.True(fill.IsBackground);
        var g = Geometry(fill);
        Assert.Equal(1, g.Runs);
        Assert.False(g.RunInfo[0].Multiply);
        Assert.True(g.Covered(200, 170));
        Assert.True(g.Covered(101.5f, 101.5f));
        Assert.False(g.Covered(50, 50));
        Assert.False(g.Covered(310, 170));
        Assert.True(CoverageSink.SignedArea(g.Polygons[0]) > 0);
        double area = g.UnionArea(90, 90, 310, 260, 1f);
        Assert.InRange(area, 200 * 150 * 0.97, 200 * 150 * 1.03);
    }

    [Fact]
    public void Simplified_outline_of_a_box_has_few_points()
    {
        var r = RegionFill.Compute(Box(100, 100, 300, 250), new Vector2(200, 170), Window, 1f, 3f);
        Assert.InRange(r.Contours.Length, 4, 24);
    }

    [Fact]
    public void An_open_shape_is_not_filled()
    {
        var u = new List<Stroke> { Line(100, 100, 100, 250), Line(100, 250, 300, 250), Line(300, 250, 300, 100) };
        var r = RegionFill.Compute(u, new Vector2(200, 170), Window, 1f, 3f);
        Assert.Equal(FillOutcome.NotClosed, r.Outcome);
        Assert.Empty(r.Contours);
    }

    [Fact]
    public void Empty_paper_and_taps_outside_the_window_are_not_filled()
    {
        Assert.Equal(FillOutcome.NotClosed, RegionFill.Compute(new List<Stroke>(), new Vector2(200, 200), Window, 1f, 3f).Outcome);
        Assert.Equal(FillOutcome.Outside, RegionFill.Compute(Box(100, 100, 300, 250), new Vector2(500, 170), Window, 1f, 3f).Outcome);
        Assert.Equal(FillOutcome.Outside, RegionFill.Compute(Box(100, 100, 300, 250), new Vector2(float.NaN, 170), Window, 1f, 3f).Outcome);
    }

    [Fact]
    public void Tapping_a_line_reports_it()
    {
        var r = RegionFill.Compute(Box(100, 100, 300, 250), new Vector2(200, 100.5f), Window, 1f, 3f);
        Assert.Equal(FillOutcome.OnLine, r.Outcome);
    }

    [Fact]
    public void Small_gaps_still_close_the_area_but_wide_ones_do_not()
    {
        // The top edge stops 4 units short of the right edge.
        var gapped = new List<Stroke>
        {
            Line(100, 100, 296, 100), Line(300, 100, 300, 250), Line(300, 250, 100, 250), Line(100, 250, 100, 100),
        };
        Assert.Equal(FillOutcome.Filled, RegionFill.Compute(gapped, new Vector2(200, 170), Window, 1f, 3f).Outcome);
        Assert.Equal(FillOutcome.NotClosed, RegionFill.Compute(gapped, new Vector2(200, 170), Window, 1f, 0.2f).Outcome);
    }

    [Fact]
    public void A_ring_keeps_its_hole()
    {
        var strokes = new List<Stroke> { Circle(200, 200, 120), Circle(200, 200, 50) };
        var r = RegionFill.Compute(strokes, new Vector2(200, 115), Window, 1f, 3f);
        Assert.Equal(FillOutcome.Filled, r.Outcome);
        var fill = FillOf(r);
        var g = Geometry(fill);
        Assert.Equal(2, g.FigureCount);
        Assert.True(g.Covered(200, 115));
        Assert.True(g.Covered(285, 200));
        Assert.False(g.Covered(200, 200)); // the hole
        Assert.False(g.Covered(200, 10));  // outside
        Assert.True(FillShape.Contains(fill, 200, 115));
        Assert.False(FillShape.Contains(fill, 200, 200));

        // Tapping the middle fills only the inner disc.
        var inner = RegionFill.Compute(strokes, new Vector2(200, 200), Window, 1f, 3f);
        Assert.Equal(FillOutcome.Filled, inner.Outcome);
        Assert.InRange(inner.Bounds.Width, 96f, 104f);
    }

    [Fact]
    public void Writing_inside_an_area_does_not_punch_holes_but_a_closed_letter_does()
    {
        var strokes = Box(50, 50, 350, 350);
        strokes.Add(TestStrokes.Make(TestStrokes.Handwriting(80, 120, 300), width: 1.8f)); // loops of handwriting
        strokes.Add(Line(100, 300, 250, 300)); // an underline
        strokes.Add(Circle(250, 220, 15, 1.8f)); // an "o"
        var r = RegionFill.Compute(strokes, new Vector2(300, 80), Window, 1f, 3f);
        Assert.Equal(FillOutcome.Filled, r.Outcome);
        var fill = FillOf(r);
        Assert.False(FillShape.Contains(fill, 250, 220)); // the "o" counter stays white
        Assert.True(FillShape.Contains(fill, 175, 300));  // under the underline: no centerline hole
        Assert.True(FillShape.Contains(fill, 300, 300));
    }

    [Fact]
    public void Highlighter_and_existing_fills_are_not_boundaries()
    {
        var hl = Box(100, 100, 300, 250, 14f, PenKind.Highlighter);
        Assert.Equal(FillOutcome.NotClosed, RegionFill.Compute(hl, new Vector2(200, 170), Window, 1f, 3f).Outcome);

        var box = Box(100, 100, 300, 250);
        var first = FillOf(RegionFill.Compute(box, new Vector2(200, 170), Window, 1f, 3f));
        box.Add(first);
        var again = RegionFill.Compute(box, new Vector2(200, 170), Window, 1f, 3f);
        Assert.Equal(FillOutcome.Filled, again.Outcome);
        Assert.Equal(first.Points.Length, again.Contours.Length);
    }

    [Fact]
    public void Large_windows_use_coarser_cells_and_stay_bounded()
    {
        var big = new RectF(0, 0, 20000, 20000);
        var r = RegionFill.Compute(Box(5000, 5000, 15000, 15000, 20f), new Vector2(10000, 10000), big, 1f, 3f);
        Assert.Equal(FillOutcome.Filled, r.Outcome);
        Assert.True(r.CellSize * r.CellSize * RegionFill.MaxCells >= big.Width * big.Height * 0.99f);
        Assert.InRange(r.Bounds.Left, 4980f, 5030f);
    }

    [Fact]
    public void Fills_round_trip_through_the_codec_and_transforms()
    {
        var fill = FillOf(RegionFill.Compute(new List<Stroke> { Circle(200, 200, 120), Circle(200, 200, 50) }, new Vector2(200, 115), Window, 1f, 3f));
        var back = InkCodec.Decode(fill.Id, fill.Z, InkCodec.Encode(fill));
        Assert.True(back.IsFill);
        Assert.Equal(fill.Color, back.Color);
        Assert.Equal(fill.PointCount, back.PointCount);
        for (int i = 0; i < fill.PointCount; i++) Assert.Equal(fill.Points[i].TimeMs, back.Points[i].TimeMs);
        Assert.False(FillShape.Contains(back, 200, 200));

        var moved = fill.Transformed(Matrix3x2.CreateRotation(0.7f, new Vector2(200, 200)) * Matrix3x2.CreateScale(0.5f));
        var g = Geometry(moved);
        Assert.True(g.Covered(100 + 85 * 0.5f * MathF.Cos(0.7f), 100 + 85 * 0.5f * MathF.Sin(0.7f)));
        Assert.False(g.Covered(100, 100));

        var mirrored = fill.Transformed(Matrix3x2.CreateScale(-1f, 1f, new Vector2(200, 200)));
        var gm = Geometry(mirrored);
        Assert.True(gm.Covered(200, 115));
        Assert.False(gm.Covered(200, 200));
    }

    [Fact]
    public void Filled_shapes_from_polygons_wind_positively()
    {
        var cw = new[] { new Vector2(0, 0), new Vector2(0, 50), new Vector2(80, 50), new Vector2(80, 0), new Vector2(0, 0) };
        var pts = FillShape.FromPolygon(cw);
        Assert.Equal(4, pts.Length);
        var g = Geometry(FillShape.Create(1, 1, 0xFF336699, pts));
        Assert.True(CoverageSink.SignedArea(g.Polygons[0]) > 0);
        Assert.True(g.Covered(40, 25));
        Assert.Empty(FillShape.FromPolygon(new[] { new Vector2(0, 0), new Vector2(1, 1) }));
    }

    [Fact]
    public void The_eraser_removes_a_fill_only_when_rubbing_inside_it()
    {
        var fill = FillOf(RegionFill.Compute(Box(100, 100, 300, 250), new Vector2(200, 170), Window, 1f, 3f));
        // Erasing along the box's top line (the fill's edge) leaves the fill alone.
        Assert.False(StrokeEraser.Touches(fill, 120, 100, 280, 100, 7f));
        Assert.Null(new StrokeEraser().Cut(fill, 120, 100, 280, 100, 7f));
        // Rubbing inside removes it whole.
        Assert.True(StrokeEraser.Touches(fill, 180, 170, 220, 170, 7f));
        var pieces = new StrokeEraser().Cut(fill, 180, 170, 220, 170, 7f);
        Assert.NotNull(pieces);
        Assert.Empty(pieces!);
        // Outside: untouched.
        Assert.False(StrokeEraser.Touches(fill, 20, 20, 60, 20, 7f));
    }

    [Fact]
    public void Svg_export_paints_fills_before_the_ink()
    {
        // A wobbly hand-drawn loop that doesn't quite meet, with writing inside.
        var loop = new InkPoint[200];
        for (int i = 0; i < loop.Length; i++)
        {
            float a = i * MathF.PI * 2f * 0.993f / (loop.Length - 1);
            float rad = 110 + 9 * MathF.Sin(a * 5);
            loop[i] = new InkPoint(220 + MathF.Cos(a) * rad, 200 + MathF.Sin(a) * rad * 0.8f, 0.6f, 0, 0, -1, i * 4);
        }
        var strokes = new List<Stroke> { TestStrokes.Make(loop, width: 2.2f, color: 0xFF1F1F1F, z: 1) };
        strokes.Add(TestStrokes.Make(TestStrokes.Handwriting(150, 190, 220), width: 1.8f, color: 0xFF1957C9, z: 2));
        strokes.Add(Circle(300, 210, 14, 1.8f));
        var r = RegionFill.Compute(strokes, new Vector2(220, 270), new RectF(0, 0, 450, 420), 0.85f, 3f);
        Assert.Equal(FillOutcome.Filled, r.Outcome);
        strokes.Add(FillShape.Create(IdGenerator.Next(), 10, 0xFFFFE08A, r.Contours));

        var layout = new PageLayout { Mode = PageMode.Fixed, Background = BackgroundSpec.Blank };
        var page = new Nib.Core.Export.ExportPage("Fill", layout, strokes, Array.Empty<TextContainer>());
        var sheet = Nib.Core.Export.PdfExporter.Paginate(page, new Nib.Core.Export.PdfExportOptions()).First();
        using var sw = new System.IO.StringWriter();
        Nib.Core.Export.SvgExporter.WriteSheet(page, sheet, true, null, sw, "Fill");
        string svg = sw.ToString();
        int fillAt = svg.IndexOf("FFE08A", StringComparison.OrdinalIgnoreCase);
        int inkAt = svg.IndexOf("1F1F1F", StringComparison.OrdinalIgnoreCase);
        Assert.True(fillAt > 0 && inkAt > fillAt, "the fill is painted underneath the ink");
        if (Environment.GetEnvironmentVariable("NIB_FILL_PREVIEW") is { Length: > 0 } path) System.IO.File.WriteAllText(path, svg);
    }

    [Fact]
    public void Toolbar_gains_the_fill_bucket_after_shapes()
    {
        Assert.Contains("fill", ToolbarLayout.Default);
        Assert.Equal(ToolbarLayout.Default.ToList().IndexOf("shapes") + 1, ToolbarLayout.Default.ToList().IndexOf("fill"));
        var v6Default = new[] { "pen", "highlighter", "eraser", "|", "lasso", "text", "shapes", "|", "undo", "redo", "|", "more" };
        Assert.Equal(ToolbarLayout.Default, ToolbarLayout.Migrate(v6Default, version: 6));
        var custom = new[] { "pen", "shapes", "more" };
        Assert.Equal(new[] { "pen", "shapes", "fill", "more" }, ToolbarLayout.Migrate(custom, version: 6));
        // A user who removed it after the upgrade keeps it removed.
        Assert.Equal(custom, ToolbarLayout.Migrate(custom, ToolbarLayout.CurrentVersion));
    }
}
