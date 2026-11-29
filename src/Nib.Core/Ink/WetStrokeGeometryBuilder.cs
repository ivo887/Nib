using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nib.Core.Ink;

/// <summary>
/// Stateful incremental geometry builder for the live ("wet") stroke in progress.
/// Maintains a persistent <see cref="SpeedTracker"/>, applies the exact same decimation
/// thresholds as <see cref="StrokeGeometryBuilder"/> across frame boundaries, splits
/// confirmed segments (baked onto an offscreen target) from the live trailing tail + end cap
/// + nib-accurate predicted tail (drawn directly into the frame), and stays allocation-free
/// once warmed up.
/// </summary>
public sealed class WetStrokeGeometryBuilder
{
    private PenKind _kind;
    private uint _color;
    private float _width;
    private PenDynamics _dyn = PenDynamics.Default;
    private StrokeFlags _flags;
    private bool _multiply;
    private bool _needSpeed;

    private SpeedTracker _speed;
    private int _processed;

    private float[] _kx = new float[256];
    private float[] _ky = new float[256];
    private Footprint[] _kfp = new Footprint[256];
    private int _keptCount;

    private float _tipX;
    private float _tipY;
    private Footprint _tipFp;
    private bool _hasTip;

    private int _bakedSegs;

    private float[] _tx = new float[320];
    private float[] _ty = new float[320];
    private Footprint[] _tfp = new Footprint[320];

    private float[] _polyA = new float[2 * StrokeGeometryBuilder.MaxPolygon];
    private float[] _polyB = new float[2 * StrokeGeometryBuilder.MaxPolygon];

    public int KeptCount => _keptCount;
    public int BakedSegments => _bakedSegs;
    public int UnbakedSegments => Math.Max(0, _keptCount - 1 - _bakedSegs);

    public Footprint TipFootprint => _hasTip ? _tipFp : (_keptCount > 0 ? _kfp[_keptCount - 1] : default);

    public (float X, float Y, Footprint Footprint) GetKept(int index)
    {
        if ((uint)index >= (uint)_keptCount) throw new ArgumentOutOfRangeException(nameof(index));
        return (_kx[index], _ky[index], _kfp[index]);
    }

    public void Begin(PenKind kind, uint color, float width, PenDynamics dyn, StrokeFlags flags)
    {
        _kind = kind;
        _color = color;
        _width = width;
        _dyn = dyn;
        _flags = flags;
        _multiply = kind.IsMultiplyInk();
        _needSpeed = dyn.PressureEnabled && (flags & StrokeFlags.HasPressure) == 0 && (flags & StrokeFlags.SpeedWidth) != 0;
        _speed = new SpeedTracker();
        _processed = 0;
        _keptCount = 0;
        _hasTip = false;
        _bakedSegs = 0;
    }

    public void Advance(StrokeFlags flags, ReadOnlySpan<InkPoint> pts)
    {
        _flags = flags;
        _needSpeed = _dyn.PressureEnabled && (_flags & StrokeFlags.HasPressure) == 0 && (_flags & StrokeFlags.SpeedWidth) != 0;

        if (pts.Length < _processed)
        {
            _speed = new SpeedTracker();
            _processed = 0;
            _keptCount = 0;
            _hasTip = false;
            _bakedSegs = 0;
        }

        for (int i = _processed; i < pts.Length; i++)
        {
            ref readonly var pt = ref pts[i];
            float spd = _needSpeed ? _speed.Next(in pt) : 0f;
            NibModel.Compute(_kind, _width, _dyn, _flags, in pt, spd, out Footprint fp);

            if (_keptCount == 0)
            {
                EnsureKept(1);
                _kx[0] = pt.X;
                _ky[0] = pt.Y;
                _kfp[0] = fp;
                _keptCount = 1;
                _hasTip = false;
            }
            else
            {
                int last = _keptCount - 1;
                if (StrokeGeometryBuilder.ShouldKeep(_kx[last], _ky[last], in _kfp[last], pt.X, pt.Y, in fp, _multiply))
                {
                    EnsureKept(_keptCount + 1);
                    _kx[_keptCount] = pt.X;
                    _ky[_keptCount] = pt.Y;
                    _kfp[_keptCount] = fp;
                    _keptCount++;
                    _hasTip = false;
                }
                else
                {
                    float dx = pt.X - _kx[last], dy = pt.Y - _ky[last];
                    bool coincide = _keptCount > 1 && dx * dx + dy * dy < 1e-6f && StrokeGeometryBuilder.SameFootprint(in _kfp[last], in fp, _multiply);
                    if (!coincide)
                    {
                        _tipX = pt.X;
                        _tipY = pt.Y;
                        _tipFp = fp;
                        _hasTip = true;
                    }
                    else
                    {
                        _hasTip = false;
                    }
                }
            }
        }
        _processed = pts.Length;
    }

    public bool BakeAll(IStrokeRunSink sink)
    {
        if (_keptCount - 1 <= _bakedSegs) return false;
        int segStart = _bakedSegs;
        int segEnd = _keptCount - 2;
        EmitRange(_kx, _ky, _kfp, segStart, segEnd, isStrokeStart: segStart == 0, sealStart: segStart > 0, capEnd: false, sink);
        _bakedSegs = segEnd + 1;
        return true;
    }

    public bool BakeChunk(int segmentCount, IStrokeRunSink sink)
    {
        int available = (_keptCount - 1) - _bakedSegs;
        int take = Math.Min(segmentCount, available);
        if (take <= 0) return false;
        int segStart = _bakedSegs;
        int segEnd = segStart + take - 1;
        EmitRange(_kx, _ky, _kfp, segStart, segEnd, isStrokeStart: segStart == 0, sealStart: segStart > 0, capEnd: false, sink);
        _bakedSegs = segEnd + 1;
        return true;
    }

    public void EmitLiveTail(ReadOnlySpan<Vector2> predicted, IStrokeRunSink sink)
    {
        if (_keptCount == 0) return;

        int tailStart = _bakedSegs;
        int keptTail = _keptCount - tailStart;
        int maxCount = keptTail + (_hasTip ? 1 : 0) + predicted.Length;
        EnsureTail(maxCount);

        for (int i = 0; i < keptTail; i++)
        {
            int src = tailStart + i;
            _tx[i] = _kx[src];
            _ty[i] = _ky[src];
            _tfp[i] = _kfp[src];
        }
        int count = keptTail;
        if (_hasTip)
        {
            _tx[count] = _tipX;
            _ty[count] = _tipY;
            _tfp[count] = _tipFp;
            count++;
        }

        Footprint predFp = _tfp[count - 1];
        float px = _tx[count - 1], py = _ty[count - 1];
        for (int i = 0; i < predicted.Length; i++)
        {
            var p = predicted[i];
            float dx = p.X - px, dy = p.Y - py;
            if (dx * dx + dy * dy <= 0.01f) continue;
            _tx[count] = p.X;
            _ty[count] = p.Y;
            _tfp[count] = predFp;
            count++;
            px = p.X;
            py = p.Y;
        }

        if (count == 1)
        {
            float level = _multiply ? StrokeGeometryBuilder.Quantize(_tfp[0].Strength) : 1f;
            var path = sink.BeginRun(new StrokeRun(_color, level, _multiply));
            StrokeGeometryBuilder.EmitFootprint(path, _tx[0], _ty[0], in _tfp[0], _polyA);
            sink.EndRun();
        }
        else
        {
            EmitRange(_tx, _ty, _tfp, 0, count - 2, isStrokeStart: tailStart == 0, sealStart: tailStart > 0, capEnd: true, sink);
        }
    }

    /// <summary>
    /// Filters raw <c>PointerPredictor</c> positions against the recent stroke direction and motion:
    /// blocks overshoot hooks at corners/stops, zeroes prediction when the nib rests, and clamps crazy distance spikes.
    /// </summary>
    public static void FilterPredictedPoints(ReadOnlySpan<InkPoint> strokePts, ReadOnlySpan<Vector2> rawPredicted, float maxReachPageUnits, List<Vector2> dst)
    {
        dst.Clear();
        if (strokePts.Length < 2 || rawPredicted.Length == 0 || !(maxReachPageUnits > 0f)) return;

        var anchor = strokePts[^1];
        float dx = 0f, dy = 0f, d2 = 0f;
        int minIdx = Math.Max(0, strokePts.Length - 7);
        for (int i = strokePts.Length - 2; i >= minIdx; i--)
        {
            dx = anchor.X - strokePts[i].X;
            dy = anchor.Y - strokePts[i].Y;
            d2 = dx * dx + dy * dy;
            if (d2 >= 0.25f) break;
        }
        if (d2 < 0.0625f) return;

        float invD = 1f / MathF.Sqrt(d2);
        float dirX = dx * invD, dirY = dy * invD;
        float maxReach2 = maxReachPageUnits * maxReachPageUnits;
        float prevX = anchor.X, prevY = anchor.Y;

        for (int i = 0; i < rawPredicted.Length; i++)
        {
            var q = rawPredicted[i];
            if (!float.IsFinite(q.X) || !float.IsFinite(q.Y)) break;
            float sx = q.X - prevX, sy = q.Y - prevY;
            float s2 = sx * sx + sy * sy;
            if (s2 < 0.04f) continue;
            float dot = sx * dirX + sy * dirY;
            if (dot <= 0f || dot < 0.35f * MathF.Sqrt(s2)) break;

            float ax = q.X - anchor.X, ay = q.Y - anchor.Y;
            float a2 = ax * ax + ay * ay;
            if (a2 > maxReach2)
            {
                float scale = maxReachPageUnits / MathF.Sqrt(a2);
                dst.Add(new Vector2(anchor.X + ax * scale, anchor.Y + ay * scale));
                break;
            }
            dst.Add(q);
            prevX = q.X;
            prevY = q.Y;
        }
    }

    private static float SegmentLevel(Footprint[] fps, int s) =>
        StrokeGeometryBuilder.Quantize(MathF.Max(fps[s].Strength, fps[s + 1].Strength));

    private void EmitRange(float[] xs, float[] ys, Footprint[] fps, int segStart, int segEnd, bool isStrokeStart, bool sealStart, bool capEnd, IStrokeRunSink sink)
    {
        if (segEnd < segStart) return;
        var polyA = _polyA;
        var polyB = _polyB;

        int runStart = segStart;
        while (runStart <= segEnd)
        {
            float level = _multiply ? SegmentLevel(fps, runStart) : 1f;
            int runEnd = runStart;
            if (_multiply)
                while (runEnd + 1 <= segEnd && SegmentLevel(fps, runEnd + 1) == level) runEnd++;
            else
                runEnd = segEnd;

            var path = sink.BeginRun(new StrokeRun(_color, level, _multiply));
            bool prevSwept = false;
            int cachedIndex = -1, kA = 0, endSupPlus = -1, endSupMinus = -1;
            bool hasInNorm = false;
            float p1x = 0f, p1y = 0f, p2x = 0f, p2y = 0f;

            for (int s = runStart; s <= runEnd; s++)
            {
                int a = s, b = s + 1;
                if (fps[a].Shape == FootprintShape.Circle && fps[b].Shape == FootprintShape.Circle)
                {
                    float ax = xs[a], ay = ys[a], ra = fps[a].Rx;
                    float bx = xs[b], by = ys[b], rb = fps[b].Rx;
                    bool hasOutNorm = StrokeGeometryBuilder.TangentNormals(ax, ay, ra, bx, by, rb, out float n1x, out float n1y, out float n2x, out float n2y);
                    if ((isStrokeStart && s == 0)
                        || (s == runStart && (s > segStart || sealStart)))
                    {
                        path.AddCircle(ax, ay, ra);
                    }
                    else if (s > runStart)
                    {
                        if (prevSwept)
                        {
                            path.AddCircle(ax, ay, ra);
                        }
                        else
                        {
                            if (!hasInNorm) hasInNorm = StrokeGeometryBuilder.TangentNormals(xs[a - 1], ys[a - 1], fps[a - 1].Rx, ax, ay, ra, out p1x, out p1y, out p2x, out p2y);
                            if (StrokeGeometryBuilder.NeedsJointFromNormals(fps[a - 1].Rx, ra, rb, hasInNorm, p1x, p1y, p2x, p2y, hasOutNorm, n1x, n1y, n2x, n2y))
                                path.AddCircle(ax, ay, ra);
                        }
                    }
                    StrokeGeometryBuilder.EmitTrapezoidFromNormals(path, ax, ay, ra, bx, by, rb, hasOutNorm, n1x, n1y, n2x, n2y);
                    if (s == runEnd && (s < segEnd || capEnd))
                        path.AddCircle(bx, by, rb);
                    hasInNorm = hasOutNorm;
                    p1x = n1x; p1y = n1y; p2x = n2x; p2y = n2y;
                    prevSwept = false;
                }
                else
                {
                    hasInNorm = false;
                    bool startOfChain = s == runStart || !prevSwept;
                    if (cachedIndex != a)
                    {
                        kA = StrokeGeometryBuilder.FootprintPolygon(in fps[a], xs[a], ys[a], polyA);
                        cachedIndex = a;
                        startOfChain = true;
                    }
                    int ka = kA;
                    int kb = StrokeGeometryBuilder.FootprintPolygon(in fps[b], xs[b], ys[b], polyB);

                    float dx = xs[b] - xs[a], dy = ys[b] - ys[a];
                    float len = MathF.Sqrt(dx * dx + dy * dy);
                    if (len <= 1e-5f)
                    {
                        StrokeGeometryBuilder.EmitPolygon(path, polyA, ka);
                        endSupPlus = endSupMinus = -1;
                    }
                    else
                    {
                        float invLen = 1f / len;
                        float nx = -dy * invLen, ny = dx * invLen;
                        int hintPlus = startOfChain ? -1 : endSupPlus;
                        int hintMinus = startOfChain ? -1 : endSupMinus;
                        StrokeGeometryBuilder.Bitangent(polyA, ka, polyB, kb, nx, ny, hintPlus, out int ia, out int ib);
                        if (hintMinus < 0)
                        {
                            int opp = ia + (ka >> 1);
                            hintMinus = opp >= ka ? opp - ka : opp;
                        }
                        StrokeGeometryBuilder.Bitangent(polyA, ka, polyB, kb, -nx, -ny, hintMinus, out int ja, out int jb);
                        if (startOfChain || ia != endSupPlus || ja != endSupMinus)
                            StrokeGeometryBuilder.EmitPolygon(path, polyA, ka);
                        StrokeGeometryBuilder.EmitPositiveQuadOrHull(
                            path,
                            polyA[2 * ia], polyA[2 * ia + 1],
                            polyB[2 * ib], polyB[2 * ib + 1],
                            polyB[2 * jb], polyB[2 * jb + 1],
                            polyA[2 * ja], polyA[2 * ja + 1]);
                        endSupPlus = ib;
                        endSupMinus = jb;
                    }

                    (polyA, polyB) = (polyB, polyA);
                    kA = kb;
                    cachedIndex = b;
                    prevSwept = true;
                }
            }
            if (prevSwept && (runEnd < segEnd || capEnd))
                StrokeGeometryBuilder.EmitPolygon(path, polyA, kA);
            sink.EndRun();
            runStart = runEnd + 1;
        }

        _polyA = polyA;
        _polyB = polyB;
    }

    private void EnsureKept(int needed)
    {
        if (_kx.Length >= needed) return;
        int size = Math.Max(needed, _kx.Length * 2);
        Array.Resize(ref _kx, size);
        Array.Resize(ref _ky, size);
        Array.Resize(ref _kfp, size);
    }

    private void EnsureTail(int needed)
    {
        if (_tx.Length >= needed) return;
        int size = Math.Max(needed, _tx.Length * 2);
        Array.Resize(ref _tx, size);
        Array.Resize(ref _ty, size);
        Array.Resize(ref _tfp, size);
    }
}
