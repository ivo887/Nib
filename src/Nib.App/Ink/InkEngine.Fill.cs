using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.App.Ink;

/// <summary>
/// Fill bucket and eyedropper (ink thread). A tap with the Fill tool finds the closed area around it on a worker
/// (<see cref="RegionFill"/>) and adds it as a fill under the ink; tapping an existing fill of the same area recolors it.
/// With the eyedropper armed, the next tap picks the color of the ink under it instead.
/// </summary>
internal sealed partial class InkEngine
{
    private bool _fillBusy;
    private bool _eyedropperArmed;

    /// <summary>Ink thread: the eyedropper picked a color (opaque ARGB). The window marshals it to the UI thread.</summary>
    public Action<uint>? ColorPicked { get; set; }

    /// <summary>The next Fill tap picks a color from the page instead of filling (or stops waiting for one).</summary>
    public void ArmEyedropper(bool armed) => _ink.TryEnqueue(() => _eyedropperArmed = armed);

    private void FillOrPickAt(Vector2 pagePt)
    {
        if (_page is null) return;
        DrainCommits();
        if (_eyedropperArmed)
        {
            _eyedropperArmed = false;
            if (PickColorAt(pagePt) is { } c) ColorPicked?.Invoke(c);
            else _host.Post(_ui, h => h.OnStatus("No ink there to pick a color from"));
            return;
        }
        if (_fillBusy) return;
        StartFill(pagePt);
    }

    private void StartFill(Vector2 seed)
    {
        var page = _page!;
        var tool = Tool;
        float zoom = MathF.Max(_view.State.Zoom, 0.01f);
        var visible = _view.VisiblePageRect;
        float pad = MathF.Max(visible.Width, visible.Height) * 0.1f;
        var near = visible.Inflate(pad);
        var far = visible.Inflate(MathF.Max(visible.Width, visible.Height) * 1.5f);
        if (page.Layout.Mode == PageMode.Fixed)
        {
            // Paper has edges: an area that runs off the sheet isn't closed.
            var sheet = page.Layout.Bounds.Inflate(1f);
            near = near.Intersect(sheet);
            far = far.Intersect(sheet);
        }
        if (!near.Contains(seed.X, seed.Y)) return;
        float cell = 0.85f / zoom;                                     // about a screen pixel
        float gap = MathF.Max(tool.FillGapDips, 0f) * 0.5f / zoom;    // each side of a gap grows by half of it
        var strokes = new List<Stroke>(256);
        page.StrokeIndex.Query(far, strokes); // immutable snapshots: safe to read on the worker
        uint color = tool.FillColor | 0xFF000000u;
        _fillBusy = true;
        Task.Run(() =>
        {
            FillResult r;
            try
            {
                r = RegionFill.Compute(strokes, seed, near, cell, gap);
                // A big shape that runs off screen: look again over a wider area at a coarser grid.
                if (r.Outcome == FillOutcome.NotClosed && !far.Equals(near))
                    r = RegionFill.Compute(strokes, seed, far, cell, gap);
            }
            catch (Exception e)
            {
                Services.CrashLog.Write(e);
                r = null!;
            }
            _ink.TryEnqueue(() => FinishFill(page, seed, color, r));
        });
    }

    private void FinishFill(Page page, Vector2 seed, uint color, FillResult? r)
    {
        _fillBusy = false;
        if (r is null || _renderer is null || !ReferenceEquals(page, _page)) return;
        switch (r.Outcome)
        {
            case FillOutcome.NotClosed:
                _host.Post(_ui, h => h.OnStatus("That area isn't closed. Close the gap, or zoom out and tap again"));
                return;
            case FillOutcome.OnLine:
                _host.Post(_ui, h => h.OnStatus("Tap inside an area to fill it"));
                return;
            case FillOutcome.Outside:
                return;
        }
        DrainCommits();
        // Tapping an area that is already filled recolors that fill instead of stacking another one on it.
        Stroke? old = TopFillAt(page, seed);
        if (old is not null && !SameArea(old.Bounds, r.Bounds, r.CellSize)) old = null;
        if (old is not null && old.Color == color) return;
        var fill = FillShape.Create(IdGenerator.Next(), old?.Z ?? page.NextZ(), color, r.Contours);
        _renderer.PrepareAsync(fill, () =>
        {
            if (!ReferenceEquals(page, _page) || _renderer is null) return;
            if (old is not null && page.FindStroke(old.Id) is null) old = null; // changed meanwhile: just add
            page.Execute(new StrokesCommand(old is null ? "Fill" : "Recolor fill", old is null ? null : new[] { old }, new[] { fill }));
            RequestRender();
            NotifyScrollState();
        });
    }

    private static bool SameArea(RectF a, RectF b, float cell)
    {
        float tol = MathF.Max(cell * 4f, 0.03f * MathF.Max(a.Width, a.Height));
        return MathF.Abs(a.Left - b.Left) <= tol && MathF.Abs(a.Top - b.Top) <= tol
            && MathF.Abs(a.Right - b.Right) <= tol && MathF.Abs(a.Bottom - b.Bottom) <= tol;
    }

    private static Stroke? TopFillAt(Page page, Vector2 p)
    {
        var hits = new List<Stroke>(8);
        page.StrokeIndex.Query(RectF.FromCenter(p.X, p.Y, 0.5f, 0.5f), hits);
        Stroke? best = null;
        foreach (var s in hits)
            if (s.IsFill && !s.IsTape && (best is null || s.Z > best.Z) && FillShape.Contains(s, p.X, p.Y)) best = s;
        return best;
    }

    /// <summary>The color of the topmost ink under the point: a line within a few pixels, else a fill containing it.</summary>
    private uint? PickColorAt(Vector2 p)
    {
        var page = _page!;
        float reach = 6f / MathF.Max(_view.State.Zoom, 0.01f);
        var hits = new List<Stroke>(16);
        page.StrokeIndex.Query(RectF.FromCenter(p.X, p.Y, reach, reach), hits);
        Stroke? line = null;
        foreach (var s in hits)
        {
            if (s.IsFill || (line is not null && s.Z <= line.Z)) continue;
            if (s.DistanceTo(p.X, p.Y) <= reach) line = s;
        }
        if (line is not null) return line.Color;
        return TopFillAt(page, p)?.Color;
    }

    /// <summary>A snapped closed shape from the Shapes tool, filled with the fill color (when that option is on).</summary>
    private static Stroke? ShapeFillFor(Page page, ShapeKind kind, Stroke outline, ToolState tool)
    {
        if (!tool.FillShapes || kind is ShapeKind.None or ShapeKind.Line or ShapeKind.Arrow or >= ShapeKind.Angle) return null;
        var pts = outline.Points;
        var poly = new Vector2[pts.Length];
        for (int i = 0; i < pts.Length; i++) poly[i] = new Vector2(pts[i].X, pts[i].Y);
        var contour = FillShape.FromPolygon(poly);
        return contour.Length < 3 ? null : FillShape.Create(IdGenerator.Next(), page.NextZ(), tool.FillColor | 0xFF000000u, contour);
    }
}
