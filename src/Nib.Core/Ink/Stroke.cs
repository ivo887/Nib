using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nib.Core.Geometry;
using Nib.Core.Spatial;

namespace Nib.Core.Ink;

/// <summary>
/// A committed stroke. Immutable after construction (edits create a new instance with the same
/// <see cref="Id"/>), which makes strokes safe to hand to the autosave and export threads without copying.
/// </summary>
public sealed class Stroke : ISpatialItem
{
    private readonly InkPoint[] _points;

    /// <summary>Unique within the page; stable across edits of the same stroke.</summary>
    public long Id { get; }
    /// <summary>Paint order within the page (higher = on top). Stable across edits.</summary>
    public long Z { get; }
    public PenKind Kind { get; }
    /// <summary>Opaque ARGB.</summary>
    public uint Color { get; }
    /// <summary>Maximum nib width in page units.</summary>
    public float Width { get; }
    public PenDynamics Dynamics { get; }
    public StrokeFlags Flags { get; }
    /// <summary>Layer of the page it belongs to.</summary>
    public int Layer { get; init; }
    public RectF Bounds { get; }

    public ReadOnlySpan<InkPoint> Points => _points;
    public int PointCount => _points.Length;

    /// <summary>A filled area (bucket fill or filled shape) rather than a pen line.</summary>
    public bool IsFill => (Flags & StrokeFlags.Fill) != 0;

    public bool IsTape => (Flags & StrokeFlags.Tape) != 0;

    /// <summary>Painted underneath page text and ink: highlighter, watercolor and fills.</summary>
    public bool IsBackground => IsFill || Kind.IsBackgroundInk();

    /// <summary>Renderer-owned cache (device geometry). Only touched by the ink thread.</summary>
    public object? RenderCache { get; set; }

    int ISpatialItem.QueryStamp { get; set; }
    RectF ISpatialItem.Bounds => Bounds;

    public Stroke(long id, long z, PenKind kind, uint color, float width, PenDynamics dynamics, StrokeFlags flags, InkPoint[] points)
    {
        if (points is null || points.Length == 0) throw new ArgumentException("A stroke needs at least one point.", nameof(points));
        Id = id;
        Z = z;
        Kind = kind;
        Color = color | 0xFF000000u;
        Width = float.IsFinite(width) && width >= 0f ? width : 0f;
        Dynamics = dynamics;
        Flags = flags;
        _points = points;
        Bounds = ComputeBounds(points, NibModel.MaxExtent(kind, Width));
    }

    internal Stroke(long id, long z, PenKind kind, uint color, float width, PenDynamics dynamics, StrokeFlags flags, InkPoint[] points, RectF knownBounds)
    {
        Id = id;
        Z = z;
        Kind = kind;
        Color = color | 0xFF000000u;
        Width = float.IsFinite(width) && width >= 0f ? width : 0f;
        Dynamics = dynamics;
        Flags = flags;
        _points = points;
        Bounds = knownBounds;
    }

    private static RectF ComputeBounds(InkPoint[] pts, float extent)
    {
        float l = float.PositiveInfinity, t = float.PositiveInfinity, r = float.NegativeInfinity, b = float.NegativeInfinity;
        for (int i = 0; i < pts.Length; i++)
        {
            float x = pts[i].X, y = pts[i].Y;
            if (x < l) l = x;
            if (x > r) r = x;
            if (y < t) t = y;
            if (y > b) b = y;
        }
        return new RectF(l - extent, t - extent, r + extent, b + extent);
    }

    public Stroke WithPoints(InkPoint[] points, long? newId = null) =>
        new(newId ?? Id, Z, Kind, Color, Width, Dynamics, Flags, points) { Layer = Layer };

    public Stroke WithColor(uint color) => new(Id, Z, Kind, color, Width, Dynamics, Flags, _points, Bounds) { Layer = Layer };

    public Stroke WithZ(long z, long? newId = null) => new(newId ?? Id, z, Kind, Color, Width, Dynamics, Flags, _points, Bounds) { Layer = Layer };

    public Stroke WithLayer(int layer) => new(Id, Z, Kind, Color, Width, Dynamics, Flags, _points, Bounds) { Layer = layer };

    /// <summary>
    /// Applies a similarity transform (move / uniform resize / rotate). Width scales with the transform
    /// and tilt directions rotate with it, so fountain-pen and pencil shapes keep their look.
    /// </summary>
    public Stroke Transformed(Matrix3x2 m) => Transformed(m, Id, Z);

    internal Stroke Transformed(Matrix3x2 m, long newId, long newZ)
    {
        int len = _points.Length;
        ref InkPoint src = ref MemoryMarshal.GetArrayDataReference(_points);
        if (m.M11 == 1f && m.M12 == 0f && m.M21 == 0f && m.M22 == 1f)
        {
            float dx = m.M31, dy = m.M32;
            var translated = new InkPoint[len];
            ref InkPoint dstT = ref MemoryMarshal.GetArrayDataReference(translated);
            for (int i = 0; i < len; i++)
            {
                var p = Unsafe.Add(ref src, i);
                p.X += dx;
                p.Y += dy;
                Unsafe.Add(ref dstT, i) = p;
            }
            return new Stroke(newId, newZ, Kind, Color, Width, Dynamics, Flags, translated, Bounds.Offset(dx, dy)) { Layer = Layer };
        }
        float scale = MathF.Sqrt(MathF.Abs(m.M11 * m.M22 - m.M12 * m.M21));
        float rot = MathF.Atan2(m.M12, m.M11);
        bool rotates = MathF.Abs(rot) > 1e-5f;
        bool rotTilt = rotates && (Flags & StrokeFlags.HasTilt) != 0;
        bool rotTwist = rotates && (Flags & StrokeFlags.HasTwist) != 0;
        float rotDeg = rot * (180f / MathF.PI) + 360f;
        (float s, float c) = rotates ? MathF.SinCos(rot) : (0f, 1f);
        float m11 = m.M11, m12 = m.M12, m21 = m.M21, m22 = m.M22, m31 = m.M31, m32 = m.M32;
        var pts = new InkPoint[len];
        ref InkPoint dst = ref MemoryMarshal.GetArrayDataReference(pts);
        float l = float.PositiveInfinity, t = float.PositiveInfinity, r = float.NegativeInfinity, b = float.NegativeInfinity;
        if (!rotTilt && !rotTwist)
        {
            for (int i = 0; i < len; i++)
            {
                var p = Unsafe.Add(ref src, i);
                float nx = p.X * m11 + p.Y * m21 + m31;
                float ny = p.X * m12 + p.Y * m22 + m32;
                p.X = nx; p.Y = ny;
                if (nx < l) l = nx;
                if (nx > r) r = nx;
                if (ny < t) t = ny;
                if (ny > b) b = ny;
                Unsafe.Add(ref dst, i) = p;
            }
        }
        else
        {
            float prevTx = float.NaN, prevTy = float.NaN, cachedTx = 0f, cachedTy = 0f;
            for (int i = 0; i < len; i++)
            {
                var p = Unsafe.Add(ref src, i);
                float nx = p.X * m11 + p.Y * m21 + m31;
                float ny = p.X * m12 + p.Y * m22 + m32;
                p.X = nx; p.Y = ny;
                if (nx < l) l = nx;
                if (nx > r) r = nx;
                if (ny < t) t = ny;
                if (ny > b) b = ny;
                if (rotTilt)
                {
                    if (p.TiltX != prevTx || p.TiltY != prevTy)
                    {
                        prevTx = p.TiltX;
                        prevTy = p.TiltY;
                        if (prevTx != 0f || prevTy != 0f)
                        {
                            RotateTilt(prevTx, prevTy, c, s, out cachedTx, out cachedTy);
                        }
                        else
                        {
                            cachedTx = 0f; cachedTy = 0f;
                        }
                    }
                    p.TiltX = cachedTx;
                    p.TiltY = cachedTy;
                }
                if (rotTwist && p.Twist >= 0)
                {
                    float tw = p.Twist + rotDeg;
                    while (tw >= 360f) tw -= 360f;
                    if (tw < 0f) tw = (tw % 360f + 360f) % 360f;
                    p.Twist = tw;
                }
                Unsafe.Add(ref dst, i) = p;
            }
        }
        float newWidth = Width * scale;
        float ext = NibModel.MaxExtent(Kind, float.IsFinite(newWidth) && newWidth >= 0f ? newWidth : 0f);
        return new Stroke(newId, newZ, Kind, Color, newWidth, Dynamics, Flags, pts, new RectF(l - ext, t - ext, r + ext, b + ext)) { Layer = Layer };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RotateTilt(float inTx, float inTy, float c, float s, out float outTx, out float outTy)
    {
        const float d2r = MathF.PI / 180f;
        const float r2d = 180f / MathF.PI;
        float tx = MathF.Tan(Math.Clamp(inTx, -89f, 89f) * d2r);
        float ty = MathF.Tan(Math.Clamp(inTy, -89f, 89f) * d2r);
        float rx = tx * c - ty * s, ry = tx * s + ty * c;
        outTx = MathF.Atan(rx) * r2d;
        outTy = MathF.Atan(ry) * r2d;
    }

    /// <summary>Distance from a point to the stroke's centerline, minus the local nib radius (≤ 0 means touching).</summary>
    public float DistanceTo(float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return float.NaN;
        var pts = _points;
        float r0 = Width * 0.5f;
        if (pts.Length == 1)
        {
            double dx = (double)x - pts[0].X, dy = (double)y - pts[0].Y;
            return (float)Math.Sqrt(dx * dx + dy * dy) - r0;
        }
        double best = double.PositiveInfinity;
        for (int i = 1; i < pts.Length; i++)
        {
            double d = SegmentDistanceSquaredDouble(x, y, pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y);
            if (d < best) best = d;
        }
        return (float)Math.Sqrt(best) - r0;
    }

    internal static float SegmentDistanceSquared(float px, float py, float ax, float ay, float bx, float by) =>
        (float)SegmentDistanceSquaredDouble(px, py, ax, ay, bx, by);

    private static double SegmentDistanceSquaredDouble(double px, double py, double ax, double ay, double bx, double by)
    {
        double vx = bx - ax, vy = by - ay;
        double len2 = vx * vx + vy * vy;
        double t = len2 > 0 ? ((px - ax) * vx + (py - ay) * vy) / len2 : 0;
        t = Math.Clamp(t, 0.0, 1.0);
        double cx = ax + t * vx - px, cy = ay + t * vy - py;
        return cx * cx + cy * cy;
    }

    public override string ToString() => $"Stroke {Id} {Kind} {PointCount}pts {Bounds}";
}
