using System;
using System.Collections.Generic;
using System.Numerics;

namespace Nib.Core.Ink;

/// <summary>
/// Joins the figures of a stroke run (a nib footprint, then one quad per segment, with another footprint wherever the path
/// turns) into as few outlines as possible before they reach the graphics library.
/// <para>
/// The builder's figures overlap each other, which is exact but slow to tessellate: Direct2D needs about 4 ms for one
/// handwritten stroke of a hundred overlapping figures, and does it under a lock that also holds up drawing. As one outline
/// the same stroke takes a small fraction of that.
/// </para>
/// <para>
/// The filled area stays the same under the non-zero rule. Two neighboring quads are joined only if, on each side of the path,
/// their corners either leave a gap (filled along the footprint's own edge, so inside the union) or overlap completely (each
/// corner inside the other quad, so what the joined outline takes away once is covered twice). Anything else, such as a turn
/// tighter than the nib, is passed on as separate figures, exactly as it came.
/// </para>
/// </summary>
public sealed class OutlineMerger : IPathSink
{
    /// <summary>How far a circle's edge may lie from the polygon that replaces it, page units.</summary>
    public const float ArcTolerance = 0.02f;
    /// <summary>Corners this far apart may be joined where the builder left out the footprint between them.</summary>
    private const float OpenJoint = 0.04f;
    private const float Same = 1e-4f;

    private IPathSink _out = null!;
    // The figure being received.
    private readonly List<Vector2> _figure = new(32);
    // The chain: one side of the stroke forwards, the other side collected backwards.
    private readonly List<Vector2> _right = new(256), _left = new(256);
    private bool _chain;
    private Vector2 _a, _d, _c, _b; // last quad, positively oriented: a, d at its start, c, b at its end
    // A nib that is not round can change shape along the way and stick out where no quad covers it: the chain's quads and the
    // footprints left out at its joints are kept until it ends, and a footprint that does stick out is added after all.
    private readonly List<(Vector2 A, Vector2 D, Vector2 C, Vector2 B)> _quads = new(128);
    private readonly List<Vector2> _leftOut = new(256);
    private readonly List<(int First, int Count, int Quad)> _leftOutAt = new(64);
    private readonly List<Vector2> _ends = new(64);
    private int _startCount;
    // The footprint waiting for the quad that leaves it.
    private readonly List<Vector2> _nib = new(32);
    private bool _hasNib, _nibIsCircle;
    private Vector2 _center;
    private float _radius;

    /// <summary>Starts a run whose joined figures go to <paramref name="target"/>.</summary>
    public IPathSink Begin(IPathSink target)
    {
        _out = target;
        Reset();
        return this;
    }

    /// <summary>Emits what is still held. Call before the run ends.</summary>
    public void Finish()
    {
        if (_chain)
        {
            if (_hasNib && OnNib(_c) && OnNib(_b)) { Cap(); _hasNib = false; }
            FlushChain();
        }
        FlushNib();
    }

    public void Reset()
    {
        _figure.Clear(); _nib.Clear();
        ClearChain();
        _chain = _hasNib = _chainNeedsWholeNib = false;
    }

    public void AddCircle(float cx, float cy, float r)
    {
        TakeNib();
        _center = new Vector2(cx, cy);
        _radius = r;
        _hasNib = _nibIsCircle = true;
    }

    public void BeginFigure(float x, float y)
    {
        _figure.Clear();
        _figure.Add(new Vector2(x, y));
    }

    public void LineTo(float x, float y) => _figure.Add(new Vector2(x, y));

    public void EndFigure()
    {
        if (_figure.Count == 4)
        {
            if (_hasNib ? TryQuad() : _chain && TryQuad()) return;
        }
        // Not a segment that fits: the footprint at a joint or at the start of a chain.
        TakeNib();
        _nib.AddRange(_figure);
        _hasNib = true;
        _nibIsCircle = false;
    }

    /// <summary>Makes room for another footprint. One that nothing joined is passed on as it is, after the chain it ended.</summary>
    private void TakeNib()
    {
        if (!_hasNib) return;
        if (_chain)
        {
            if (OnNib(_c) && OnNib(_b)) 
            {
                Cap();
                _hasNib = false;
                _nib.Clear();
                FlushChain();
                return;
            }
            FlushChain();
        }
        FlushNib();
    }

    private bool TryQuad()
    {
        Vector2 a = _figure[0], d = _figure[1], c = _figure[2], b = _figure[3];
        if (_chain)
        {
            bool onNib = _hasNib && OnNib(_c) && OnNib(_b) && OnNib(a) && OnNib(d);
            // Turning back by a right angle or more, the next quad can start on the very corners this one ended on, the wrong way
            // round: nothing would be left of the footprint's round end there.
            bool onward = Vector2.Dot(_c - _b, d - a) > 0f;
            if (onward && (onNib ? Side(_c, d, a, d, c, b) && Side(_b, a, a, d, c, b) : !_hasNib && Near(_c, d) && Near(_b, a)))
            {
                if (onNib)
                {
                    if (Outside(_c, _b, d)) Arc(_c, d, _right);
                    if (Outside(_c, _b, a)) ArcBack(a, _b, _left);
                    if (!_nibIsCircle) LeaveOut(_quads.Count);
                }
                _hasNib = false;
                _nib.Clear();
                Extend(a, d, c, b);
                return true;
            }
            FlushChain();
            if (!_hasNib)
            {
                _chain = true;
                Extend(a, d, c, b);
                return true;
            }
        }
        // A chain starts at its footprint: the outline begins around the footprint's back.
        if (!OnNib(a) || !OnNib(d)) return false;
        if (Outside(a, d, c) || Outside(a, d, b)) return false;
        if (_chainNeedsWholeNib)
        {
            EmitNib(); // a joint that could not be joined: the whole footprint stays, under the new chain's start
        }
        else
        {
            Arc(a, d, _right);
            if (!_nibIsCircle) { LeaveOut(0); _ends.AddRange(_nib); _startCount = _nib.Count; }
        }
        _chainNeedsWholeNib = false;
        _hasNib = false;
        _nib.Clear();
        _chain = true;
        Extend(a, d, c, b);
        return true;
    }

    private bool _chainNeedsWholeNib;

    /// <summary>Notes a footprint the outline does without, before the quad of that number.</summary>
    private void LeaveOut(int quad)
    {
        _leftOutAt.Add((_leftOut.Count, _nib.Count, quad));
        _leftOut.AddRange(_nib);
    }

    /// <summary>Ends the chain around the front of the footprint it arrived at.</summary>
    private void Cap()
    {
        Arc(_c, _b, _right);
        if (!_nibIsCircle) { LeaveOut(_quads.Count); _ends.AddRange(_nib); }
    }

    private void Extend(Vector2 a, Vector2 d, Vector2 c, Vector2 b)
    {
        Add(_right, d); Add(_right, c);
        Add(_left, a); Add(_left, b);
        (_a, _d, _c, _b) = (a, d, c, b);
        _quads.Add((a, d, c, b));
    }

    private static void Add(List<Vector2> side, Vector2 p)
    {
        if (side.Count == 0 || side[^1] != p) side.Add(p);
    }

    private static bool Near(Vector2 p, Vector2 q) => Vector2.DistanceSquared(p, q) <= OpenJoint * OpenJoint;

    /// <summary>
    /// Whether the outline can run on from the last quad into this one on one side: the corners leave a gap, or both lie in the
    /// other quad. <paramref name="end"/> is the last quad's corner, <paramref name="start"/> the next one's.
    /// </summary>
    private bool Side(Vector2 end, Vector2 start, Vector2 a, Vector2 d, Vector2 c, Vector2 b)
    {
        if (Vector2.DistanceSquared(end, start) <= Same * Same) return true;
        if (Outside(_c, _b, start)) return Outside(a, d, end);
        return Inside(_a, _d, _c, _b, start) && Inside(a, d, c, b, end);
    }

    /// <summary>On the outer side of a positively oriented edge.</summary>
    private static bool Outside(Vector2 from, Vector2 to, Vector2 p) => Cross(to - from, p - from) < 0f;

    private static bool Inside(Vector2 a, Vector2 d, Vector2 c, Vector2 b, Vector2 p) =>
        !Outside(a, d, p) && !Outside(d, c, p) && !Outside(c, b, p) && !Outside(b, a, p);

    private static float Cross(Vector2 u, Vector2 v) => u.X * v.Y - u.Y * v.X;

    private bool OnNib(Vector2 p)
    {
        if (_nibIsCircle) return MathF.Abs(Vector2.Distance(p, _center) - _radius) <= 2e-3f;
        return _nib.IndexOf(p) >= 0;
    }

    /// <summary>The footprint's edge between two of its points in the positive direction, without the points themselves.</summary>
    private void Arc(Vector2 from, Vector2 to, List<Vector2> into)
    {
        if (!_nibIsCircle)
        {
            int i = _nib.IndexOf(from), end = _nib.IndexOf(to), n = _nib.Count;
            for (int k = (i + 1) % n; k != end && i != end; k = (k + 1) % n) Add(into, _nib[k]);
            return;
        }
        float start = Angle(from), sweep = Angle(to) - start;
        if (sweep < 0f) sweep += 2 * MathF.PI;
        int steps = Steps(sweep);
        for (int k = 1; k < steps; k++) Add(into, OnCircle(start + sweep * k / steps));
    }

    /// <summary>The same for the side that is collected backwards.</summary>
    private void ArcBack(Vector2 from, Vector2 to, List<Vector2> into)
    {
        int first = into.Count;
        Arc(from, to, into);
        into.Reverse(first, into.Count - first);
    }

    private float Angle(Vector2 p) => MathF.Atan2(p.Y - _center.Y, p.X - _center.X);

    private Vector2 OnCircle(float angle)
    {
        var (s, c) = MathF.SinCos(angle);
        return new Vector2(_center.X + _radius * c, _center.Y + _radius * s);
    }

    private int Steps(float sweep)
    {
        float step = _radius <= ArcTolerance ? 1.5f : 2f * MathF.Acos(1f - ArcTolerance / _radius);
        return Math.Max(1, (int)MathF.Ceiling(sweep / MathF.Min(step, 1f)));
    }

    private void FlushChain()
    {
        if (_chain && _right.Count + _left.Count >= 3)
        {
            _left.Reverse();
            _out.BeginFigure(_right[0].X, _right[0].Y);
            for (int i = 1; i < _right.Count; i++) _out.LineTo(_right[i].X, _right[i].Y);
            for (int i = 0; i < _left.Count; i++) _out.LineTo(_left[i].X, _left[i].Y);
            _out.EndFigure();
            for (int i = 0; i < _leftOutAt.Count; i++)
            {
                var (first, count, quad) = _leftOutAt[i];
                if (!SticksOut(first, count, quad)) continue;
                _out.BeginFigure(_leftOut[first].X, _leftOut[first].Y);
                for (int k = 1; k < count; k++) _out.LineTo(_leftOut[first + k].X, _leftOut[first + k].Y);
                _out.EndFigure();
            }
        }
        ClearChain();
        _chainNeedsWholeNib = _hasNib;
    }

    private void ClearChain()
    {
        _right.Clear(); _left.Clear();
        _quads.Clear(); _leftOut.Clear(); _leftOutAt.Clear(); _ends.Clear();
        _startCount = 0;
        _chain = false;
    }

    /// <summary>Whether part of a footprint that was left out between quads <paramref name="quad"/> - 1 and <paramref name="quad"/> lies outside the outline.</summary>
    private bool SticksOut(int first, int count, int quad)
    {
        for (int k = 0; k < count; k++)
        {
            var p = _leftOut[first + k];
            if (!Covered(p, quad) || !Covered((p + _leftOut[first + (k + 1) % count]) * 0.5f, quad)) return true;
        }
        return false;
    }

    private bool Covered(Vector2 p, int quad)
    {
        const int Reach = 12;
        // In the gap between the two quads, or around an end of the stroke: the outline follows the footprint there.
        bool ahead = quad == 0 || Beyond(_quads[quad - 1].C, _quads[quad - 1].B, p) >= -Slack;
        bool behind = quad == _quads.Count || Beyond(_quads[quad].A, _quads[quad].D, p) >= -Slack;
        if (ahead && behind) return true;
        for (int r = 0; r < Reach; r++)
        {
            if (quad + r < _quads.Count && Covers(_quads[quad + r], p)) return true;
            if (quad - 1 - r >= 0 && Covers(_quads[quad - 1 - r], p)) return true;
        }
        // Past the last quad, where an end of the stroke is rounded off with its own footprint.
        if (quad > 0 && quad <= Reach && _startCount > 0 && Beyond(_quads[0].A, _quads[0].D, p) >= -Slack && Covers(_ends, 0, _startCount, p)) return true;
        return quad < _quads.Count && _quads.Count - quad <= Reach && _ends.Count > _startCount
            && Beyond(_quads[^1].C, _quads[^1].B, p) >= -Slack && Covers(_ends, _startCount, _ends.Count - _startCount, p);
    }

    /// <summary>How far outside its neighbors a left-out footprint may reach, page units.</summary>
    private const float Slack = 0.02f;

    private static float Beyond(Vector2 from, Vector2 to, Vector2 p)
    {
        float length = Vector2.Distance(from, to);
        return length < 1e-6f ? 0f : -Cross(to - from, p - from) / length;
    }

    private static bool Covers((Vector2 A, Vector2 D, Vector2 C, Vector2 B) q, Vector2 p) =>
        Beyond(q.A, q.D, p) <= Slack && Beyond(q.D, q.C, p) <= Slack && Beyond(q.C, q.B, p) <= Slack && Beyond(q.B, q.A, p) <= Slack;

    private static bool Covers(List<Vector2> polygon, int first, int count, Vector2 p)
    {
        for (int i = 0; i < count; i++)
            if (Beyond(polygon[first + i], polygon[first + (i + 1) % count], p) > Slack) return false;
        return true;
    }

    private void FlushNib()
    {
        if (_hasNib) EmitNib();
        _chainNeedsWholeNib = false;
        _hasNib = false;
        _nib.Clear();
    }

    private void EmitNib()
    {
        if (_nibIsCircle) { _out.AddCircle(_center.X, _center.Y, _radius); return; }
        _out.BeginFigure(_nib[0].X, _nib[0].Y);
        for (int i = 1; i < _nib.Count; i++) _out.LineTo(_nib[i].X, _nib[i].Y);
        _out.EndFigure();
    }
}
