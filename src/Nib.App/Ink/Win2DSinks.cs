using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Rendering;
using Windows.Foundation;
using Windows.UI;

namespace Nib.App.Ink;

internal static class Colors2D
{
    public static Color From(uint argb) => ColorHelper.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}

/// <summary>Device-ready geometry of one committed stroke (one fill per run). Stored in <see cref="Stroke.RenderCache"/>.</summary>
internal sealed class StrokeVisual : IDisposable
{
    public readonly CanvasGeometry[] Geometries;
    public readonly StrokeRun[] Runs;
    /// <summary>
    /// The device the geometry belongs to. Strokes outside any page (undo history, the clipboard) keep their visual through a
    /// device loss, so the renderer compares this before drawing and rebuilds visuals made on an old device.
    /// </summary>
    public CanvasDevice? Device { get; init; }

    public StrokeVisual(CanvasGeometry[] geometries, StrokeRun[] runs)
    {
        Geometries = geometries;
        Runs = runs;
    }

    private readonly object _gate = new();
    private volatile CanvasCachedGeometry?[]? _cached;
    private int _disposed;
    private static int s_cachedRuns;
    /// <summary>Tessellations kept at once across all pages: scaled by hardware tier and performance mode.</summary>
    public static int MaxCachedRuns { get; set; } = 6000;

    /// <summary>Returns an already-tessellated fill without creating one (used while erasing so ephemeral pieces never stall the ink thread).</summary>
    public CanvasCachedGeometry? PeekFill(int i) => System.Threading.Volatile.Read(ref _disposed) == 0 && _cached is { } cache ? System.Threading.Volatile.Read(ref cache[i]) : null;

    /// <summary>True when every run already has a pre-tessellated fill ready.</summary>
    public bool IsWarmed
    {
        get
        {
            if (System.Threading.Volatile.Read(ref _disposed) != 0 || _cached is not { } cache || cache.Length != Geometries.Length || cache.Length == 0) return false;
            for (int i = 0; i < cache.Length; i++) if (System.Threading.Volatile.Read(ref cache[i]) is null) return false;
            return true;
        }
    }

    /// <summary>
    /// The tessellated fill of run <paramref name="i"/>, or null when the global cap is reached. A stroke is a union of many
    /// overlapping outlines, which is slow to tessellate; doing it once and reusing the result makes every later tile
    /// repaint (zoom, page switch, eraser) cheap.
    /// </summary>
    public CanvasCachedGeometry? TryFill(int i)
    {
        if (System.Threading.Volatile.Read(ref _disposed) != 0) return null;
        if (_cached is { } fast && System.Threading.Volatile.Read(ref fast[i]) is { } hit) return hit;
        lock (_gate)
        {
            if (_disposed != 0) return null;
            var cache = _cached ?? (_cached = new CanvasCachedGeometry?[Geometries.Length]);
            if (cache[i] is { } c) return c;
            if (System.Threading.Interlocked.Increment(ref s_cachedRuns) > MaxCachedRuns)
            {
                System.Threading.Interlocked.Decrement(ref s_cachedRuns);
                return null;
            }
            try
            {
                var created = CanvasCachedGeometry.CreateFill(Geometries[i], FlatteningTolerance);
                System.Threading.Volatile.Write(ref cache[i], created);
                return created;
            }
            catch
            {
                System.Threading.Interlocked.Decrement(ref s_cachedRuns);
                throw;
            }
        }
    }

    /// <summary>Builds every cached fill now (called off the UI/ink thread when a page is preloaded).</summary>
    public void Warm() { for (int i = 0; i < Geometries.Length; i++) TryFill(i); }

    /// <summary>Tessellation flatness in page units (0.05 = ultra crisp, 0.08 = UHD 620 tuned, 0.14 = Ultra Fast).</summary>
    public static float FlatteningTolerance { get; set; } = 0.05f;

    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            if (_cached is { } cache)
            {
                for (int i = 0; i < cache.Length; i++)
                {
                    if (cache[i] is { } c)
                    {
                        cache[i] = null;
                        c.Dispose();
                        System.Threading.Interlocked.Decrement(ref s_cachedRuns);
                    }
                }
            }
            foreach (var g in Geometries) g.Dispose();
        }
    }
}

/// <summary>
/// Turns stroke geometry into Win2D path geometry: all figures in a run share one path with the
/// non-zero fill rule, which unions them exactly (see <see cref="StrokeGeometryBuilder"/>).
/// Circles become two arcs, so they stay perfectly round at any zoom.
/// </summary>
internal sealed class Win2DRunSink : IPathRunSink, IPathSink
{
    private readonly ICanvasResourceCreator _creator;
    private CanvasPathBuilder? _builder;
    private StrokeRun _run;
    private readonly OutlineMerger _merger = new();
    private bool _merging;
    private readonly List<CanvasGeometry> _geometries = new(2);
    private readonly List<StrokeRun> _runs = new(2);

    public Win2DRunSink(ICanvasResourceCreator creator) => _creator = creator;

    private NativePaths? _native;

    /// <summary>Only for strokes that are kept: the one being written is drawn as it comes and is not joined.</summary>
    public nint Factory => Immediate is null && !TrackBounds ? (_native ??= NativePaths.For(_creator.Device)).Factory : 0;

    public bool AddPaths(ReadOnlySpan<StrokeRun> runs, ReadOnlySpan<nint> paths)
    {
        if (!_native!.Wrap(paths, _geometries)) return false;
        foreach (var run in runs) _runs.Add(run);
        return true;
    }

    /// <summary>When set, each finished run is drawn immediately instead of collected (active stroke).</summary>
    public Action<CanvasGeometry, StrokeRun>? Immediate { get; set; }

    /// <summary>When set, the sink records the bounds of every figure it emits (see <see cref="TakeBounds"/>).</summary>
    public bool TrackBounds { get; init; }
    private float _minX = float.PositiveInfinity, _minY = float.PositiveInfinity, _maxX = float.NegativeInfinity, _maxY = float.NegativeInfinity;

    /// <summary>Bounds (page units) of everything emitted since the last call, before antialiasing; empty when nothing was.</summary>
    public RectF TakeBounds()
    {
        var r = new RectF(_minX, _minY, _maxX, _maxY);
        _minX = _minY = float.PositiveInfinity;
        _maxX = _maxY = float.NegativeInfinity;
        return r;
    }

    private void Extend(float x, float y, float r)
    {
        // Comparisons rather than Min/Max: a NaN coordinate is skipped instead of poisoning the bounds.
        if (x - r < _minX) _minX = x - r;
        if (y - r < _minY) _minY = y - r;
        if (x + r > _maxX) _maxX = x + r;
        if (y + r > _maxY) _maxY = y + r;
    }

    public IPathSink BeginRun(in StrokeRun run)
    {
        _run = run;
        _builder = new CanvasPathBuilder(_creator);
        _builder.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        // A stroke that stays is tessellated once and drawn many times: as one outline that costs a fraction. The stroke being
        // written is drawn as it comes.
        _merging = Immediate is null;
        return _merging ? _merger.Begin(this) : this;
    }

    public void EndRun()
    {
        if (_builder is null) return;
        if (_merging) _merger.Finish();
        var geometry = CanvasGeometry.CreatePath(_builder);
        _builder.Dispose();
        _builder = null;
        if (Immediate is { } draw)
        {
            draw(geometry, _run);
            geometry.Dispose();
        }
        else
        {
            _geometries.Add(geometry);
            _runs.Add(_run);
        }
    }

    public void BeginFigure(float x, float y)
    {
        if (TrackBounds) Extend(x, y, 0);
        _builder!.BeginFigure(new Vector2(x, y), CanvasFigureFill.Default);
    }

    public void LineTo(float x, float y)
    {
        if (TrackBounds) Extend(x, y, 0);
        _builder!.AddLine(new Vector2(x, y));
    }

    public void EndFigure() => _builder!.EndFigure(CanvasFigureLoop.Closed);

    public void AddCircle(float cx, float cy, float r)
    {
        if (TrackBounds) Extend(cx, cy, MathF.Abs(r));
        // Increasing angle in y-down coordinates is clockwise on screen: same orientation as the polygons.
        var b = _builder!;
        b.BeginFigure(new Vector2(cx + r, cy), CanvasFigureFill.Default);
        b.AddArc(new Vector2(cx - r, cy), r, r, 0, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
        b.AddArc(new Vector2(cx + r, cy), r, r, 0, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
        b.EndFigure(CanvasFigureLoop.Closed);
    }

    public StrokeVisual TakeVisual()
    {
        var v = new StrokeVisual(_geometries.ToArray(), _runs.ToArray()) { Device = _creator.Device };
        _geometries.Clear();
        _runs.Clear();
        return v;
    }

    public void Reset()
    {
        if (_builder is not null)
        {
            _builder.Dispose();
            _builder = null;
        }
        _geometries.Clear();
        _runs.Clear();
    }
}

/// <summary>Draws paper patterns into a drawing session whose transform maps page units to pixels.</summary>
internal sealed class Win2DBackgroundSink : IBackgroundSink
{
    public CanvasDrawingSession? Session;
    /// <summary>Minimum line width in page units so rules stay visible when zoomed out (≈ 0.7 px).</summary>
    public float MinLineWidth = 0.75f;
    public Func<uint, uint> MapColor = static c => c;
    private bool _hasCachedColor;
    private uint _cachedRaw;
    private Color _cachedMapped;

    public void ResetColorCache() => _hasCachedColor = false;

    private Color Resolve(uint color)
    {
        if (_hasCachedColor && _cachedRaw == color) return _cachedMapped;
        _cachedRaw = color;
        _cachedMapped = Colors2D.From(MapColor(color));
        _hasCachedColor = true;
        return _cachedMapped;
    }

    public void FillRect(RectF r, uint color) =>
        Session!.FillRectangle(new Rect(r.Left, r.Top, r.Width, r.Height), Resolve(color));

    public void Line(float x0, float y0, float x1, float y1, float width, uint color) =>
        Session!.DrawLine(x0, y0, x1, y1, Resolve(color), MathF.Max(width, MinLineWidth));

    public void Dot(float cx, float cy, float radius, uint color) =>
        Session!.FillCircle(cx, cy, MathF.Max(radius, MinLineWidth * 0.6f), Resolve(color));
}

/// <summary>Tag glyphs and other small vector shapes for Win2D.</summary>
internal sealed class Win2DShapeCanvas : IShapeCanvas
{
    private static CanvasStrokeStyle? s_round;
    private readonly Vector2[]?[] _polyBufs = new Vector2[17][];
    public CanvasDrawingSession? Session;
    public Func<uint, uint> MapColor = static c => c;

    private static CanvasStrokeStyle Round => s_round ??= new CanvasStrokeStyle
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round,
    };

    public void FillPolygon(ReadOnlySpan<Vector2> points, uint color)
    {
        if (points.Length == 0) return;
        Vector2[] buf;
        if (points.Length < _polyBufs.Length)
        {
            buf = _polyBufs[points.Length] ??= new Vector2[points.Length];
            points.CopyTo(buf);
        }
        else
        {
            buf = points.ToArray();
        }
        using var g = CanvasGeometry.CreatePolygon(Session!, buf);
        Session!.FillGeometry(g, Colors2D.From(MapColor(color)));
    }

    public void FillCircle(float cx, float cy, float r, uint color) => Session!.FillCircle(cx, cy, r, Colors2D.From(MapColor(color)));

    public void StrokePolyline(ReadOnlySpan<Vector2> points, bool closed, float width, uint color)
    {
        var c = Colors2D.From(MapColor(color));
        for (int i = 1; i < points.Length; i++)
            Session!.DrawLine(points[i - 1], points[i], c, width, Round);
        if (closed && points.Length > 2)
            Session!.DrawLine(points[^1], points[0], c, width, Round);
    }
}
