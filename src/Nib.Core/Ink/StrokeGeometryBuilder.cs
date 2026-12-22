using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Nib.Core.Rendering;

namespace Nib.Core.Ink;

/// <summary>
/// Receives closed figures. Every figure a builder emits has the same orientation (positive shoelace
/// area in page coordinates), so filling all figures of a run with the non-zero rule yields their exact
/// union: no seams, no overlap darkening, correct at any zoom.
/// </summary>
public interface IPathSink
{
    void BeginFigure(float x, float y);
    void LineTo(float x, float y);
    void EndFigure();
    /// <summary>A full circle figure, traversed with increasing angle (same orientation as polygons).</summary>
    void AddCircle(float cx, float cy, float r);
}

/// <summary>A part of a stroke drawn with one fill. Opaque pens produce exactly one run per stroke.</summary>
public readonly struct StrokeRun
{
    /// <summary>The pen color (opaque ARGB).</summary>
    public readonly uint BaseColor;
    /// <summary>Ink strength 0..1 for this run (1 for opaque pens).</summary>
    public readonly float Strength;
    /// <summary>True for pencil/highlighter: draw with a darken (min) blend using <see cref="FillColor"/>.</summary>
    public readonly bool Multiply;
    /// <summary>The color to fill with: the base color for opaque pens, the color the ink produces on white paper for multiply inks.</summary>
    public readonly uint FillColor;

    public StrokeRun(uint baseColor, float strength, bool multiply)
    {
        BaseColor = baseColor;
        Strength = strength;
        Multiply = multiply;
        FillColor = multiply ? ColorUtil.OverWhite(baseColor, strength) : baseColor;
    }
}

public interface IStrokeRunSink
{
    IPathSink BeginRun(in StrokeRun run);
    void EndRun();
}

/// <summary>A sink that can also take whole runs as finished Direct2D paths, which saves a call for every point.</summary>
public interface IPathRunSink : IStrokeRunSink
{
    /// <summary>The ID2D1Factory the paths must come from, or 0 to get the runs point by point.</summary>
    nint Factory { get; }

    /// <summary>One joined ID2D1PathGeometry per run. The sink adds its own references. False when it took none of them.</summary>
    bool AddPaths(ReadOnlySpan<StrokeRun> runs, ReadOnlySpan<nint> paths);
}

/// <summary>
/// Turns a stroke into fill geometry, identically for the screen renderer and the vector exporters.
/// Round nibs: tangent trapezoids between consecutive circles, plus a circle wherever the outline would
/// otherwise leave a gap (caps, sharp turns, width jumps). Elliptical and chisel nibs: convex hull of
/// consecutive footprints (a swept shape). Pencil and highlighter strokes are split into runs of equal
/// strength so pressure-driven opacity survives vector export.
/// Reuses internal buffers: one instance per thread, no allocations once warmed up.
/// </summary>
public sealed class StrokeGeometryBuilder
{
    internal const int StrengthLevels = 24;
    /// <summary>Largest outline gap left unfilled at a joint, page units (≈ 0.3 px at 1000% zoom on a 200% display).</summary>
    private const float JointTolerance = 0.015f;
    private const float JointToleranceSq = JointTolerance * JointTolerance;

    private Footprint[] _fp = new Footprint[256];
    private float[] _cx = new float[256], _cy = new float[256];
    private int[] _kept = new int[256], _thinned = new int[256];
    private float[] _polyA = new float[2 * MaxPolygon], _polyB = new float[2 * MaxPolygon];
    private int _kA;
    private int _cachedIndex = -1;
    private int _endSupPlus = -1, _endSupMinus = -1;

    internal const int MaxPolygon = 32;
    /// <summary>Duplicated unit-circle samples per vertex count for branch-free SIMD FootprintPolygon evaluation.</summary>
    private static readonly float[][] UnitCircleX2 = BuildUnitCircleDup(cos: true);
    private static readonly float[][] UnitCircleY2 = BuildUnitCircleDup(cos: false);

    private static float[][] BuildUnitCircleDup(bool cos)
    {
        var t = new float[MaxPolygon + 1][];
        for (int k = 3; k <= MaxPolygon; k++)
        {
            t[k] = new float[2 * k];
            for (int i = 0; i < k; i++)
            {
                double a = 2 * Math.PI * i / k;
                float val = (float)(cos ? Math.Cos(a) : Math.Sin(a));
                t[k][2 * i] = val;
                t[k][2 * i + 1] = val;
            }
        }
        return t;
    }

    public void Build(Stroke stroke, IStrokeRunSink sink) =>
        Build(stroke.Kind, stroke.Color, stroke.Width, stroke.Dynamics, stroke.Flags, stroke.Points, sink);

    /// <summary>
    /// A fill (see <see cref="FillShape"/>): one opaque run with one figure per contour. The outline is emitted with positive
    /// orientation and holes with negative, so the non-zero rule cuts the holes out. If a transform mirrored the stored
    /// contours, all of them are flipped back together, judged by the largest contour.
    /// </summary>
    private static void BuildFill(uint color, ReadOnlySpan<InkPoint> pts, IStrokeRunSink sink)
    {
        double largest = 0;
        bool any = false;
        for (int start = 0; start < pts.Length;)
        {
            int count = FillShape.ContourLength(pts, start);
            if (count >= 3)
            {
                any = true;
                double a = FillShape.SignedArea2(pts, start, count);
                if (Math.Abs(a) > Math.Abs(largest)) largest = a;
            }
            start += count;
        }
        if (!any) return;
        bool reverse = largest < 0;
        var path = sink.BeginRun(new StrokeRun(color, 1f, multiply: false));
        for (int start = 0; start < pts.Length;)
        {
            int count = FillShape.ContourLength(pts, start);
            if (count >= 3)
            {
                int first = reverse ? start + count - 1 : start;
                int step = reverse ? -1 : 1;
                path.BeginFigure(pts[first].X, pts[first].Y);
                for (int k = 1; k < count; k++)
                {
                    ref readonly var p = ref pts[first + k * step];
                    path.LineTo(p.X, p.Y);
                }
                path.EndFigure();
            }
            start += count;
        }
        sink.EndRun();
    }

    private static unsafe void BuildNative(PenKind kind, uint color, float width, PenDynamics dyn, StrokeFlags flags, ReadOnlySpan<InkPoint> pts, IStrokeRunSink sink)
    {
        var curve = dyn.Curve;
        fixed (float* pLut = curve.DangerousGetLut())
        fixed (InkPoint* pPts = pts)
        {
            var np = Params(kind, color, width, dyn, flags, pLut);
            if (sink is IPathRunSink { Factory: not 0 } paths && Native.NibNative.HasPaths && BuildPaths(&np, pPts, pts.Length, paths)) return;
            var res = Native.NibNative.nib_build_stroke_geometry(&np, pPts, pts.Length);
            Replay(res, sink);
        }
    }

    /// <summary>The joined outlines of nib_native as they reach Direct2D, for the tests: what <see cref="OutlineMerger"/> makes of the same stroke.</summary>
    internal static unsafe void BuildJoined(Stroke s, IStrokeRunSink sink)
    {
        fixed (float* pLut = s.Dynamics.Curve.DangerousGetLut())
        fixed (InkPoint* pPts = s.Points)
        {
            var np = Params(s.Kind, s.Color, s.Width, s.Dynamics, s.Flags, pLut);
            Replay(Native.NibNative.nib_build_joined(&np, pPts, s.PointCount), sink);
        }
    }

    /// <summary>False when Direct2D or the sink refused: then nothing was added.</summary>
    private static unsafe bool BuildPaths(Native.NibNative.NativePenParams* np, InkPoint* pts, int count, IPathRunSink sink)
    {
        var res = Native.NibNative.nib_build_paths(np, pts, count, sink.Factory);
        if (res.Count < 0) return false;
        var paths = new ReadOnlySpan<nint>(res.Paths, res.Count);
        try
        {
            var runs = new StrokeRun[res.Count];
            for (int r = 0; r < runs.Length; r++) runs[r] = new StrokeRun(res.Runs[r].BaseColor, res.Runs[r].Strength, res.Runs[r].Multiply != 0);
            return sink.AddPaths(runs, paths);
        }
        finally
        {
            foreach (nint p in paths) System.Runtime.InteropServices.Marshal.Release(p);
        }
    }

    private static unsafe Native.NibNative.NativePenParams Params(PenKind kind, uint color, float width, PenDynamics dyn, StrokeFlags flags, float* lut) => new()
    {
        Kind = (byte)kind,
        Flags = (byte)flags,
        PressureEnabled = dyn.PressureEnabled ? (byte)1 : (byte)0,
        Color = color,
        Width = width,
        MinWidthRatio = dyn.MinWidthRatio,
        TiltSensitivity = dyn.TiltSensitivity,
        SpeedSensitivity = dyn.SpeedSensitivity,
        InputMin = dyn.Curve.InputMin,
        InvSpan = dyn.Curve.InvSpan,
        Lut = lut,
    };

    private static unsafe void Replay(in Native.NibNative.NativeGeomResult res, IStrokeRunSink sink)
    {
        if (res.RunCount <= 0 || res.Runs == null) return;
        var runs = res.Runs;
        byte* cmds = res.Cmds;
        float* coords = res.Coords;
        int coordIdx = 0;
        for (int r = 0; r < res.RunCount; r++)
        {
            ref readonly var run = ref runs[r];
            var path = sink.BeginRun(new StrokeRun(run.BaseColor, run.Strength, run.Multiply != 0));
            uint endCmd = run.CmdStart + run.CmdCount;
            for (uint c = run.CmdStart; c < endCmd; c++)
            {
                switch (cmds[c])
                {
                    case 0:
                        path.BeginFigure(coords[coordIdx], coords[coordIdx + 1]);
                        coordIdx += 2;
                        break;
                    case 1:
                        path.LineTo(coords[coordIdx], coords[coordIdx + 1]);
                        coordIdx += 2;
                        break;
                    case 2:
                        path.EndFigure();
                        break;
                    case 3:
                        path.AddCircle(coords[coordIdx], coords[coordIdx + 1], coords[coordIdx + 2]);
                        coordIdx += 3;
                        break;
                }
            }
            sink.EndRun();
        }
    }

    public unsafe void Build(PenKind kind, uint color, float width, PenDynamics dyn, StrokeFlags flags, ReadOnlySpan<InkPoint> pts, IStrokeRunSink sink)
    {
        int n = pts.Length;
        if (n == 0) return;
        if ((flags & StrokeFlags.Fill) != 0) { BuildFill(color, pts, sink); return; }
        if (Native.NibNative.IsAvailable)
        {
            BuildNative(kind, color, width, dyn, flags, pts, sink);
            return;
        }
        Ensure(n);

        var sp = new NibStrokeParams(kind, width, dyn, flags);
        var speed = new SpeedTracker();
        bool needSpeed = sp.NeedSpeed;
        bool tiltActive = sp.TiltActive;
        float lastTx = float.NaN, lastTy = float.NaN;
        float cachedT = 0f, cachedCos2Az = 1f, cachedSin2Az = 0f, cachedAz = 0f;
        ref InkPoint pSpan = ref MemoryMarshal.GetReference(pts);
        for (int i = 0; i < n; i++)
        {
            ref readonly var pt = ref Unsafe.Add(ref pSpan, i);
            float spd = needSpeed ? speed.Next(in pt) : 0f;
            if (tiltActive)
            {
                if (pt.TiltX != lastTx || pt.TiltY != lastTy)
                {
                    lastTx = pt.TiltX;
                    lastTy = pt.TiltY;
                    if (lastTx != 0f || lastTy != 0f)
                        NibModel.EvalTilt(lastTx, lastTy, sp.SqrtSens, sp.NeedAzimuth, out cachedT, out cachedCos2Az, out cachedSin2Az, out cachedAz);
                    else
                    {
                        cachedT = 0f; cachedCos2Az = 1f; cachedSin2Az = 0f; cachedAz = 0f;
                    }
                }
                NibModel.ComputeWithParams(in sp, in pt, spd, cachedT, cachedCos2Az, cachedSin2Az, cachedAz, out _fp[i]);
            }
            else
            {
                NibModel.ComputeWithParams(in sp, in pt, spd, 0f, 1f, 0f, 0f, out _fp[i]);
            }
            _cx[i] = pt.X;
            _cy[i] = pt.Y;
        }

        bool multiply = kind.IsMultiplyInk();
        int keptCount = Decimate(n, multiply);
        _cachedIndex = -1;

        if (keptCount == 1)
        {
            int k = _kept[0];
            var path = sink.BeginRun(new StrokeRun(color, multiply ? Quantize(_fp[k].Strength) : 1f, multiply));
            EmitFootprint(path, _cx[k], _cy[k], in _fp[k]);
            sink.EndRun();
            return;
        }

        // Segment s joins kept[s] and kept[s+1]. Group consecutive segments of equal strength into runs.
        int segCount = keptCount - 1;
        int runStart = 0;
        while (runStart < segCount)
        {
            float level = multiply ? SegmentLevel(runStart) : 1f;
            int runEnd = runStart;
            if (multiply)
                while (runEnd + 1 < segCount && SegmentLevel(runEnd + 1) == level) runEnd++;
            else
                runEnd = segCount - 1;

            var path = sink.BeginRun(new StrokeRun(color, level, multiply));
            bool prevSwept = false;
            bool hasInNorm = false;
            float p1x = 0f, p1y = 0f, p2x = 0f, p2y = 0f;
            for (int s = runStart; s <= runEnd; s++)
            {
                int a = _kept[s], b = _kept[s + 1];
                ref readonly var fa = ref _fp[a];
                ref readonly var fb = ref _fp[b];
                if (fa.Shape == FootprintShape.Circle && fb.Shape == FootprintShape.Circle)
                {
                    float ax = _cx[a], ay = _cy[a], ra = fa.Rx;
                    float bx = _cx[b], by = _cy[b], rb = fb.Rx;
                    bool hasOutNorm = TangentNormals(ax, ay, ra, bx, by, rb, out float n1x, out float n1y, out float n2x, out float n2y);
                    if (s == 0 || s == runStart || prevSwept)
                    {
                        path.AddCircle(ax, ay, ra);
                    }
                    else
                    {
                        int prev = _kept[s - 1];
                        if (!hasInNorm) hasInNorm = TangentNormals(_cx[prev], _cy[prev], _fp[prev].Rx, ax, ay, ra, out p1x, out p1y, out p2x, out p2y);
                        if (NeedsJointFromNormals(_fp[prev].Rx, ra, rb, hasInNorm, p1x, p1y, p2x, p2y, hasOutNorm, n1x, n1y, n2x, n2y))
                            path.AddCircle(ax, ay, ra);
                    }
                    EmitTrapezoidFromNormals(path, ax, ay, ra, bx, by, rb, hasOutNorm, n1x, n1y, n2x, n2y);
                    if (s == runEnd) path.AddCircle(bx, by, rb);
                    hasInNorm = hasOutNorm;
                    p1x = n1x; p1y = n1y; p2x = n2x; p2y = n2y;
                    prevSwept = false;
                }
                else
                {
                    EmitSwept(path, a, b, startOfChain: s == runStart || !prevSwept);
                    prevSwept = true;
                    hasInNorm = false;
                }
            }
            if (prevSwept) EmitPolygon(path, _polyA, _kA); // end footprint of the chain
            sink.EndRun();
            runStart = runEnd + 1;
        }
    }

    private float SegmentLevel(int s) => Quantize(MathF.Max(_fp[_kept[s]].Strength, _fp[_kept[s + 1]].Strength));

    internal static float Quantize(float strength) =>
        Math.Clamp(MathF.Round(strength * StrengthLevels), 1f, StrengthLevels) / StrengthLevels;

    /// <summary>Drops samples that cannot change the outline (dense high-rate pens at slow speed).</summary>
    private int Decimate(int n, bool multiply)
    {
        int count = 0;
        _kept[count++] = 0;
        int last = 0;
        float lastQ = multiply ? Quantize(_fp[0].Strength) : 1f;
        for (int i = 1; i < n - 1; i++)
        {
            ref readonly var lf = ref _fp[last];
            ref readonly var f = ref _fp[i];
            float dx = _cx[i] - _cx[last], dy = _cy[i] - _cy[last];
            float minDist = MathF.Max(0.2f * MathF.Min(f.Ry, lf.Ry), 0.04f);
            bool keep = dx * dx + dy * dy > minDist * minDist
                || MathF.Abs(f.Rx - lf.Rx) > 0.04f * MathF.Max(MathF.Min(f.Rx, lf.Rx), 0.1f)
                || MathF.Abs(f.Ry - lf.Ry) > 0.04f * MathF.Max(MathF.Min(f.Ry, lf.Ry), 0.1f)
                || AngleChanged(lf.Angle, f.Angle);
            if (!keep && multiply)
            {
                float q = Quantize(f.Strength);
                if (q != lastQ) { keep = true; lastQ = q; }
            }
            else if (keep && multiply)
            {
                lastQ = Quantize(f.Strength);
            }
            if (keep)
            {
                _kept[count++] = i;
                last = i;
            }
        }
        if (n > 1)
        {
            // Always keep the final sample, merging it with the previous one only if both position and footprint match.
            int lastIdx = n - 1;
            float dx = _cx[lastIdx] - _cx[last], dy = _cy[lastIdx] - _cy[last];
            if (count > 1 && dx * dx + dy * dy < 1e-6f && SameFootprint(in _fp[lastIdx], in _fp[last], multiply))
                _kept[count - 1] = lastIdx;
            else
                _kept[count++] = lastIdx;
        }
        return Thin(count, multiply);
    }

    /// <summary>How far a left-out sample's nib may lie from the one drawn in its place, page units (less than a fifth of a pixel at 500% zoom on a 150% screen).</summary>
    private const float ThinTolerance = 0.02f;
    /// <summary>Most samples one segment may stand in for.</summary>
    private const int ThinSpan = 24;

    /// <summary>
    /// Leaves out the samples a straight segment passes within <see cref="ThinTolerance"/> of, in place, size and rotation. Pens
    /// report points far closer together than the outline needs, and every point costs when the stroke is drawn.
    /// nib_native does exactly the same.
    /// </summary>
    private int Thin(int count, bool multiply)
    {
        if (count < 3) return count;
        int write = 1, from = 0;
        while (from < count - 1)
        {
            int to = from + 1;
            while (to + 1 < count && to + 1 - from <= ThinSpan && StraightBetween(from, to + 1, multiply)) to++;
            _thinned[write++] = _kept[to];
            from = to;
        }
        _thinned[0] = _kept[0];
        (_kept, _thinned) = (_thinned, _kept);
        return write;
    }

    private bool StraightBetween(int from, int to, bool multiply)
    {
        int a = _kept[from], b = _kept[to];
        ref readonly var fa = ref _fp[a];
        ref readonly var fb = ref _fp[b];
        if (fa.Shape != fb.Shape) return false;
        float turn = HalfTurn(fb.Angle - fa.Angle);
        if (MathF.Max(fa.Rx, fb.Rx) * turn * turn > 8f * ThinTolerance) return false;
        float ax = _cx[a], ay = _cy[a];
        float dx = _cx[b] - ax, dy = _cy[b] - ay;
        float len2 = dx * dx + dy * dy;
        if (len2 < 1e-8f) return false;
        float inv = 1f / len2;
        float qa = multiply ? Quantize(fa.Strength) : 1f;
        if (multiply && Quantize(fb.Strength) != qa) return false;
        for (int k = from + 1; k < to; k++)
        {
            int i = _kept[k];
            ref readonly var f = ref _fp[i];
            if (f.Shape != fa.Shape) return false;
            float px = _cx[i] - ax, py = _cy[i] - ay;
            float t = (px * dx + py * dy) * inv;
            if (t < 0f || t > 1f) return false;
            float ex = px - dx * t, ey = py - dy * t;
            if (ex * ex + ey * ey > ThinTolerance * ThinTolerance) return false;
            if (MathF.Abs(f.Rx - (fa.Rx + (fb.Rx - fa.Rx) * t)) > ThinTolerance) return false;
            if (MathF.Abs(f.Ry - (fa.Ry + (fb.Ry - fa.Ry) * t)) > ThinTolerance) return false;
            if (MathF.Abs(HalfTurn(f.Angle - fa.Angle) - turn * t) * f.Rx > ThinTolerance) return false;
            if (multiply && Quantize(f.Strength) != qa) return false;
        }
        return true;
    }

    /// <summary>A nib looks the same after half a turn: the difference between two angles, -90° to 90°.</summary>
    private static float HalfTurn(float d) => d - MathF.PI * MathF.Round(d * (1f / MathF.PI), MidpointRounding.ToEven);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ShouldKeep(float lcx, float lcy, in Footprint lf, float cx, float cy, in Footprint f, bool multiply)
    {
        float dx = cx - lcx, dy = cy - lcy;
        float d2 = dx * dx + dy * dy;
        float r = MathF.Min(f.Rx, lf.Rx);
        float minDist = MathF.Max(0.2f * MathF.Min(f.Ry, lf.Ry), 0.04f);
        return d2 > minDist * minDist
            || MathF.Abs(f.Rx - lf.Rx) > 0.04f * MathF.Max(r, 0.1f)
            || MathF.Abs(f.Ry - lf.Ry) > 0.04f * MathF.Max(MathF.Min(f.Ry, lf.Ry), 0.1f)
            || AngleChanged(lf.Angle, f.Angle)
            || (multiply && Quantize(f.Strength) != Quantize(lf.Strength));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool SameFootprint(in Footprint a, in Footprint b, bool multiply) =>
        MathF.Abs(a.Rx - b.Rx) <= 0.04f * MathF.Max(MathF.Min(a.Rx, b.Rx), 0.1f)
        && MathF.Abs(a.Ry - b.Ry) <= 0.04f * MathF.Max(MathF.Min(a.Ry, b.Ry), 0.1f)
        && !AngleChanged(b.Angle, a.Angle)
        && (!multiply || Quantize(a.Strength) == Quantize(b.Strength));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool AngleChanged(float a, float b)
    {
        float d = MathF.Abs(b - a);
        if (d <= 0.03f) return false;
        if (d < MathF.PI - 0.03f) return true;
        d -= MathF.PI * MathF.Round(d * (1f / MathF.PI));
        return MathF.Abs(d) > 0.03f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool NeedsJointFromNormals(
        float rp, float ra, float rn,
        bool hasIn, float n1x, float n1y, float n2x, float n2y,
        bool hasOut, float m1x, float m1y, float m2x, float m2y)
    {
        if (!hasIn || !hasOut) return true;
        // At any local radius peak or plateau shoulder (r_a >= both neighbors and strictly > at least one),
        // neither tangent chord reaches past center a, leaving a wedge/slit right through the stroke centerline.
        if (ra >= rp && ra >= rn && (ra > rp || ra > rn)) return true;
        // Also seal decelerating swells/turns where both sides pull apart across the centerline.
        float cross1 = n1x * m1y - n1y * m1x;
        float cross2 = n2x * m2y - n2y * m2x;
        if (cross1 < 0f && cross2 > 0f) return true;
        float dot = MathF.Min(n1x * m1x + n1y * m1y, n2x * m2x + n2y * m2y);
        float d2 = 2f - 2f * dot;
        return d2 > 0f && ra * ra * d2 > JointToleranceSq;
    }

    internal static bool TangentNormals(float ax, float ay, float r0, float bx, float by, float r1, out float n1x, out float n1y, out float n2x, out float n2y)
    {
        float dx = bx - ax, dy = by - ay;
        float d = MathF.Sqrt(dx * dx + dy * dy);
        if (d <= MathF.Abs(r1 - r0) + 1e-5f)
        {
            n1x = n1y = n2x = n2y = 0;
            return false;
        }
        float invD = 1f / d;
        float ux = dx * invD, uy = dy * invD;
        float s = (r0 - r1) * invD;
        float c = MathF.Sqrt(MathF.Max(0f, 1f - s * s));
        // perp(u) = (-uy, ux)
        n1x = s * ux - c * uy; n1y = s * uy + c * ux;
        n2x = s * ux + c * uy; n2y = s * uy - c * ux;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void EmitTrapezoidFromNormals(IPathSink path, float ax0, float ay0, float r0, float bx0, float by0, float r1, bool hasNorm, float n1x, float n1y, float n2x, float n2y)
    {
        if (!hasNorm)
        {
            // One circle contains the other: the larger circle is the whole segment.
            if (r0 >= r1) path.AddCircle(ax0, ay0, r0);
            else path.AddCircle(bx0, by0, r1);
            return;
        }
        float ax = ax0 + r0 * n1x, ay = ay0 + r0 * n1y;
        float bx = bx0 + r1 * n1x, by = by0 + r1 * n1y;
        float cx = bx0 + r1 * n2x, cy = by0 + r1 * n2y;
        float dx = ax0 + r0 * n2x, dy = ay0 + r0 * n2y;
        float area = (ax * by - bx * ay) + (bx * cy - cx * by) + (cx * dy - dx * cy) + (dx * ay - ax * dy);
        path.BeginFigure(ax, ay);
        if (area >= 0) { path.LineTo(bx, by); path.LineTo(cx, cy); path.LineTo(dx, dy); }
        else { path.LineTo(dx, dy); path.LineTo(cx, cy); path.LineTo(bx, by); }
        path.EndFigure();
    }

    private void EmitFootprint(IPathSink path, float x, float y, in Footprint f) =>
        EmitFootprint(path, x, y, in f, _polyA);

    internal static void EmitFootprint(IPathSink path, float x, float y, in Footprint f, float[] scratchPoly)
    {
        if (f.Shape == FootprintShape.Circle)
        {
            path.AddCircle(x, y, f.Rx);
            return;
        }
        int k = FootprintPolygon(in f, x, y, scratchPoly);
        EmitPolygon(path, scratchPoly, k);
    }

    /// <summary>
    /// Swept convex nib between two samples: the quad between the footprints' outer tangent points
    /// (support points refined twice toward the true bitangent), plus a footprint polygon at the chain start
    /// and wherever consecutive quads stop sharing their tangent vertices (a joint where the outline would
    /// otherwise open up). All parts are positively oriented, so their non-zero union is the swept shape.
    /// O(K) per segment, no sorting; straight runs emit only 4 vertices per sample.
    /// </summary>
    private void EmitSwept(IPathSink path, int a, int b, bool startOfChain)
    {
        if (_cachedIndex != a)
        {
            _kA = FootprintPolygon(in _fp[a], _cx[a], _cy[a], _polyA);
            _cachedIndex = a;
            startOfChain = true;
        }
        int ka = _kA;
        int kb = FootprintPolygon(in _fp[b], _cx[b], _cy[b], _polyB);

        float dx = _cx[b] - _cx[a], dy = _cy[b] - _cy[a];
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len <= 1e-5f)
        {
            // Coincident samples: keep both shapes, start a fresh chain.
            EmitPolygon(path, _polyA, ka);
            _endSupPlus = _endSupMinus = -1;
        }
        else
        {
            float invLen = 1f / len;
            float nx = -dy * invLen, ny = dx * invLen;
            int hintPlus = startOfChain ? -1 : _endSupPlus;
            int hintMinus = startOfChain ? -1 : _endSupMinus;
            Bitangent(ka, kb, nx, ny, hintPlus, out int ia, out int ib);
            if (hintMinus < 0)
            {
                int opp = ia + (ka >> 1);
                hintMinus = opp >= ka ? opp - ka : opp;
            }
            Bitangent(ka, kb, -nx, -ny, hintMinus, out int ja, out int jb);
            if (startOfChain || ia != _endSupPlus || ja != _endSupMinus) EmitPolygon(path, _polyA, ka);
            float ax = _polyA[2 * ia], ay = _polyA[2 * ia + 1];
            float bx = _polyB[2 * ib], by = _polyB[2 * ib + 1];
            float cx = _polyB[2 * jb], cy = _polyB[2 * jb + 1];
            float qx = _polyA[2 * ja], qy = _polyA[2 * ja + 1];
            EmitPositiveQuadOrHull(path, ax, ay, bx, by, cx, cy, qx, qy);
            _endSupPlus = ib;
            _endSupMinus = jb;
        }

        // The end footprint becomes the start of the next segment.
        (_polyA, _polyB) = (_polyB, _polyA);
        _kA = kb;
        _cachedIndex = b;
    }

    /// <summary>
    /// Emits (a,b,c,q) positively oriented when it is a simple convex quad, or its positively oriented convex hull
    /// when sharp nib rotation twists the two support pairs into a self-intersecting bowtie (which would otherwise
    /// have a negatively wound lobe that punches a hole under the non-zero fill rule).
    /// </summary>
    internal static void EmitPositiveQuadOrHull(IPathSink path, float ax, float ay, float bx, float by, float cx, float cy, float qx, float qy)
    {
        float c0 = Cross(ax, ay, bx, by, cx, cy);
        float c1 = Cross(bx, by, cx, cy, qx, qy);
        float c2 = Cross(cx, cy, qx, qy, ax, ay);
        float c3 = Cross(qx, qy, ax, ay, bx, by);
        bool allPos = c0 >= -1e-6f && c1 >= -1e-6f && c2 >= -1e-6f && c3 >= -1e-6f;
        bool allNeg = c0 <= 1e-6f && c1 <= 1e-6f && c2 <= 1e-6f && c3 <= 1e-6f;
        if (allPos || allNeg)
        {
            float area = (ax * by - bx * ay) + (bx * cy - cx * by) + (cx * qy - qx * cy) + (qx * ay - ax * qy);
            if (MathF.Abs(area) <= 1e-6f) return;
            path.BeginFigure(ax, ay);
            if (area > 0) { path.LineTo(bx, by); path.LineTo(cx, cy); path.LineTo(qx, qy); }
            else { path.LineTo(qx, qy); path.LineTo(cx, cy); path.LineTo(bx, by); }
            path.EndFigure();
            return;
        }

        // Bowtie / concave: compute positively oriented 2D convex hull of the 4 vertices (Monotone chain, stack-only).
        Span<float> px = stackalloc float[4] { ax, bx, cx, qx };
        Span<float> py = stackalloc float[4] { ay, by, cy, qy };
        for (int i = 1; i < 4; i++)
        {
            float tx = px[i], ty = py[i];
            int j = i - 1;
            while (j >= 0 && (px[j] > tx || (px[j] == tx && py[j] > ty)))
            {
                px[j + 1] = px[j]; py[j + 1] = py[j]; j--;
            }
            px[j + 1] = tx; py[j + 1] = ty;
        }
        Span<float> hx = stackalloc float[8];
        Span<float> hy = stackalloc float[8];
        int m = 0;
        for (int i = 0; i < 4; i++)
        {
            while (m >= 2 && Cross(hx[m - 2], hy[m - 2], hx[m - 1], hy[m - 1], px[i], py[i]) <= 0f) m--;
            hx[m] = px[i]; hy[m] = py[i]; m++;
        }
        int lower = m + 1;
        for (int i = 2; i >= 0; i--)
        {
            while (m >= lower && Cross(hx[m - 2], hy[m - 2], hx[m - 1], hy[m - 1], px[i], py[i]) <= 0f) m--;
            hx[m] = px[i]; hy[m] = py[i]; m++;
        }
        int hCount = m - 1;
        if (hCount < 3) return;
        path.BeginFigure(hx[0], hy[0]);
        for (int i = 1; i < hCount; i++) path.LineTo(hx[i], hy[i]);
        path.EndFigure();
    }

    private static float Cross(float ox, float oy, float ax, float ay, float bx, float by) =>
        (ax - ox) * (by - oy) - (ay - oy) * (bx - ox);

    private void Bitangent(int ka, int kb, float nx, float ny, int hintA, out int ia, out int ib) =>
        Bitangent(_polyA, ka, _polyB, kb, nx, ny, hintA, out ia, out ib);

    internal static void Bitangent(float[] polyA, int ka, float[] polyB, int kb, float nx, float ny, int hintA, out int ia, out int ib)
    {
        ia = Support(polyA, ka, nx, ny, hintA);
        int hintB = ka == kb ? ia : -1;
        ib = Support(polyB, kb, nx, ny, hintB);
        for (int iter = 0; iter < 2; iter++)
        {
            float ex = polyB[2 * ib] - polyA[2 * ia], ey = polyB[2 * ib + 1] - polyA[2 * ia + 1];
            float mx = -ey, my = ex;
            if (mx * nx + my * ny < 0) { mx = -mx; my = -my; }
            if (mx * mx + my * my < 1e-12f) return;
            int na = Support(polyA, ka, mx, my, ia), nb = Support(polyB, kb, mx, my, ib);
            if (na == ia && nb == ib) return;
            ia = na; ib = nb;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Support(float[] poly, int k, float nx, float ny, int hint)
    {
        ref float p = ref MemoryMarshal.GetArrayDataReference(poly);
        if (k == 4)
        {
            float d0 = p * nx + Unsafe.Add(ref p, 1) * ny;
            float d1 = Unsafe.Add(ref p, 2) * nx + Unsafe.Add(ref p, 3) * ny;
            float d2 = Unsafe.Add(ref p, 4) * nx + Unsafe.Add(ref p, 5) * ny;
            float d3 = Unsafe.Add(ref p, 6) * nx + Unsafe.Add(ref p, 7) * ny;
            int best4 = 0; float bd = d0;
            if (d1 > bd) { bd = d1; best4 = 1; }
            if (d2 > bd) { bd = d2; best4 = 2; }
            if (d3 > bd) best4 = 3;
            return best4;
        }

        int cur;
        float curDot;
        if ((uint)hint < (uint)k)
        {
            cur = hint;
            curDot = Unsafe.Add(ref p, 2 * cur) * nx + Unsafe.Add(ref p, 2 * cur + 1) * ny;
        }
        else
        {
            // Pick best of 4 compass vertices on the convex ring before local hill-climb (at most k/8 steps).
            cur = 0;
            curDot = p * nx + Unsafe.Add(ref p, 1) * ny;
            int q1 = k >> 2, q2 = k >> 1, q3 = (3 * k) >> 2;
            float d1 = Unsafe.Add(ref p, 2 * q1) * nx + Unsafe.Add(ref p, 2 * q1 + 1) * ny;
            if (d1 > curDot) { curDot = d1; cur = q1; }
            float d2 = Unsafe.Add(ref p, 2 * q2) * nx + Unsafe.Add(ref p, 2 * q2 + 1) * ny;
            if (d2 > curDot) { curDot = d2; cur = q2; }
            float d3 = Unsafe.Add(ref p, 2 * q3) * nx + Unsafe.Add(ref p, 2 * q3 + 1) * ny;
            if (d3 > curDot) { curDot = d3; cur = q3; }
        }

        int next = cur + 1;
        if (next == k) next = 0;
        float nextDot = Unsafe.Add(ref p, 2 * next) * nx + Unsafe.Add(ref p, 2 * next + 1) * ny;
        if (nextDot > curDot)
        {
            do
            {
                cur = next;
                curDot = nextDot;
                if (++next == k) next = 0;
                nextDot = Unsafe.Add(ref p, 2 * next) * nx + Unsafe.Add(ref p, 2 * next + 1) * ny;
            } while (nextDot > curDot);
            return cur;
        }

        int prev = cur - 1;
        if (prev < 0) prev = k - 1;
        float prevDot = Unsafe.Add(ref p, 2 * prev) * nx + Unsafe.Add(ref p, 2 * prev + 1) * ny;
        while (prevDot > curDot)
        {
            cur = prev;
            curDot = prevDot;
            if (--prev < 0) prev = k - 1;
            prevDot = Unsafe.Add(ref p, 2 * prev) * nx + Unsafe.Add(ref p, 2 * prev + 1) * ny;
        }
        return cur;
    }

    internal static void EmitPolygon(IPathSink path, float[] poly, int k)
    {
        ref float p = ref MemoryMarshal.GetArrayDataReference(poly);
        path.BeginFigure(p, Unsafe.Add(ref p, 1));
        for (int i = 1; i < k; i++) path.LineTo(Unsafe.Add(ref p, 2 * i), Unsafe.Add(ref p, 2 * i + 1));
        path.EndFigure();
    }

    /// <summary>Writes the footprint outline (increasing angle = positive orientation) and returns the vertex count.</summary>
    internal static int FootprintPolygon(in Footprint f, float x, float y, float[] dst)
    {
        (float s, float c) = MathF.SinCos(f.Angle);
        ref float dRef = ref MemoryMarshal.GetArrayDataReference(dst);
        if (f.Shape == FootprintShape.Rect)
        {
            float rxC = f.Rx * c, rxS = f.Rx * s, ryC = f.Ry * c, ryS = f.Ry * s;
            dRef = x + rxC - ryS; Unsafe.Add(ref dRef, 1) = y + rxS + ryC;
            Unsafe.Add(ref dRef, 2) = x - rxC - ryS; Unsafe.Add(ref dRef, 3) = y - rxS + ryC;
            Unsafe.Add(ref dRef, 4) = x - rxC + ryS; Unsafe.Add(ref dRef, 5) = y - rxS - ryC;
            Unsafe.Add(ref dRef, 6) = x + rxC + ryS; Unsafe.Add(ref dRef, 7) = y + rxS - ryC;
            return 4;
        }
        float maxR = MathF.Min(MathF.Max(f.Rx, f.Ry), 100f);
        int k = Math.Clamp((int)MathF.Ceiling(maxR * 3f) + 8, 10, MaxPolygon);
        ref float uxRef = ref MemoryMarshal.GetArrayDataReference(UnitCircleX2[k]);
        ref float uyRef = ref MemoryMarshal.GetArrayDataReference(UnitCircleY2[k]);
        float m00 = f.Rx * c, m01 = -f.Ry * s, m10 = f.Rx * s, m11 = f.Ry * c;
        int end = k * 2;
        int j = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            var vc = Vector256.Create(x, y, x, y, x, y, x, y);
            var vm0 = Vector256.Create(m00, m10, m00, m10, m00, m10, m00, m10);
            var vm1 = Vector256.Create(m01, m11, m01, m11, m01, m11, m01, m11);
            for (; j + 8 <= end; j += 8)
            {
                var vx = Vector256.LoadUnsafe(ref uxRef, (nuint)j);
                var vy = Vector256.LoadUnsafe(ref uyRef, (nuint)j);
                var res = vc + vm0 * vx + vm1 * vy;
                res.StoreUnsafe(ref dRef, (nuint)j);
            }
        }
        if (Vector128.IsHardwareAccelerated && j + 4 <= end)
        {
            var vc4 = Vector128.Create(x, y, x, y);
            var vm04 = Vector128.Create(m00, m10, m00, m10);
            var vm14 = Vector128.Create(m01, m11, m01, m11);
            for (; j + 4 <= end; j += 4)
            {
                var vx = Vector128.LoadUnsafe(ref uxRef, (nuint)j);
                var vy = Vector128.LoadUnsafe(ref uyRef, (nuint)j);
                var res = vc4 + vm04 * vx + vm14 * vy;
                res.StoreUnsafe(ref dRef, (nuint)j);
            }
        }
        for (; j < end; j += 2)
        {
            float ux = Unsafe.Add(ref uxRef, j), uy = Unsafe.Add(ref uyRef, j);
            Unsafe.Add(ref dRef, j) = x + m00 * ux + m01 * uy;
            Unsafe.Add(ref dRef, j + 1) = y + m10 * ux + m11 * uy;
        }
        return k;
    }

    private static void Corner(float[] dst, int i, float lx, float ly, float c, float s, float x, float y)
    {
        dst[2 * i] = x + lx * c - ly * s;
        dst[2 * i + 1] = y + lx * s + ly * c;
    }

    private void Ensure(int n)
    {
        if (_fp.Length >= n) return;
        int size = Math.Max(n, _fp.Length * 2);
        _fp = new Footprint[size];
        _cx = new float[size];
        _cy = new float[size];
        _kept = new int[size];
        _thinned = new int[size];
    }
}
