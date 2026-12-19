using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.Core.Serialization;

/// <summary>
/// Compact lossless-at-device-precision stroke format ("NIB1"), one blob per stroke so autosave writes
/// only changed strokes. Per point: zig-zag varint deltas of position (1/64 page unit ≈ 4 µm),
/// pressure (16-bit, exact for 4096- and 8192-level pens), tilt (0.1°), twist (0.1°) and time (ms).
/// Typical size: 6–9 bytes per point. Stores the pen dynamics too, so strokes re-render identically.
/// </summary>
public static class InkCodec
{
    public const byte Version = 1;
    private const float PosScale = 64f;
    private const float PressureScale = 65535f;
    private const float AngleScale = 10f;
    private const float InvPosScale = 1f / PosScale;
    private const float InvPressureScale = 1f / PressureScale;
    private const float InvAngleScale = 1f / AngleScale;

    [ThreadStatic] private static VarintWriter? t_writer;

    public static byte[] Encode(Stroke s) => EncodeToSpan(s).ToArray();

    /// <summary>Encodes into a reusable thread-local buffer without allocating; valid until the next <see cref="EncodeToSpan"/> on this thread.</summary>
    public static ReadOnlySpan<byte> EncodeToSpan(Stroke s)
    {
        var w = t_writer ??= new VarintWriter(4096);
        w.Reset();
        w.Byte(Version);
        w.Byte((byte)s.Kind);
        w.Byte((byte)s.Flags);
        w.UInt32(s.Color);
        w.Single(s.Width);
        WriteDynamics(w, s.Dynamics);

        var pts = s.Points;
        w.UVar((ulong)pts.Length);
        bool tilt = (s.Flags & StrokeFlags.HasTilt) != 0;
        bool twist = (s.Flags & StrokeFlags.HasTwist) != 0;
        if (Native.NibNative.IsAvailable && pts.Length > 0)
        {
            w.EnsureSpace(pts.Length * 70 + 64);
            unsafe
            {
                fixed (InkPoint* pPts = pts)
                fixed (byte* pOut = w.RawBuffer)
                {
                    int written = Native.NibNative.nib_ink_encode_points(
                        pPts, pts.Length,
                        tilt ? (byte)1 : (byte)0, twist ? (byte)1 : (byte)0,
                        pOut + w.RawLength, w.RawBuffer.Length - w.RawLength);
                    if (written >= 0)
                    {
                        w.RawLength += written;
                        return w.WrittenSpan;
                    }
                }
            }
        }
        long px = 0, py = 0, pp = 0, ptx = 0, pty = 0, ptw = 0, pt = 0;
        w.EnsureSpace(Math.Min(pts.Length * 16 + 64, 1_000_000));
        byte[] buf = w.RawBuffer;
        int pos = w.RawLength;
        ref byte bRef = ref MemoryMarshal.GetArrayDataReference(buf);
        for (int i = 0; i < pts.Length; i++)
        {
            if (pos + 64 > buf.Length)
            {
                w.RawLength = pos;
                w.EnsureSpace(Math.Max(64, Math.Min((pts.Length - i) * 16, 262_144)));
                buf = w.RawBuffer;
                bRef = ref MemoryMarshal.GetArrayDataReference(buf);
            }
            ref readonly var p = ref pts[i];
            long x = Q(p.X, PosScale), y = Q(p.Y, PosScale);
            long pr = Q(Math.Clamp(p.Pressure, 0f, 1f), PressureScale);
            WriteSVarFast(ref bRef, ref pos, x - px);
            WriteSVarFast(ref bRef, ref pos, y - py);
            WriteSVarFast(ref bRef, ref pos, pr - pp);
            px = x; py = y; pp = pr;
            if (tilt)
            {
                long tx = Q(p.TiltX, AngleScale), ty = Q(p.TiltY, AngleScale);
                WriteSVarFast(ref bRef, ref pos, tx - ptx);
                WriteSVarFast(ref bRef, ref pos, ty - pty);
                ptx = tx; pty = ty;
            }
            if (twist)
            {
                long tw = p.Twist < 0 ? -1 : Q(p.Twist, AngleScale);
                WriteSVarFast(ref bRef, ref pos, tw - ptw);
                ptw = tw;
            }
            long t = Math.Max(p.TimeMs, pt);
            WriteUVarFast(ref bRef, ref pos, (ulong)(t - pt));
            pt = t;
        }
        w.RawLength = pos;
        return w.WrittenSpan;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSVarFast(ref byte buf, ref int pos, long v) =>
        WriteUVarFast(ref buf, ref pos, (ulong)((v << 1) ^ (v >> 63)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteUVarFast(ref byte buf, ref int pos, ulong v)
    {
        if (v < 0x80)
        {
            Unsafe.Add(ref buf, pos++) = (byte)v;
            return;
        }
        if (v < 0x4000)
        {
            Unsafe.Add(ref buf, pos) = (byte)(v | 0x80);
            Unsafe.Add(ref buf, pos + 1) = (byte)(v >> 7);
            pos += 2;
            return;
        }
        while (v >= 0x80) { Unsafe.Add(ref buf, pos++) = (byte)(v | 0x80); v >>= 7; }
        Unsafe.Add(ref buf, pos++) = (byte)v;
    }

    public static Stroke Decode(long id, long z, ReadOnlySpan<byte> data, int layer = 0)
    {
        var r = new VarintReader(data);
        byte version = r.Byte();
        if (version != Version) throw new FormatException($"Unsupported ink format version {version}.");
        var kind = (PenKind)r.Byte();
        var flags = (StrokeFlags)r.Byte();
        uint color = r.UInt32();
        float width = r.Single();
        if (!float.IsFinite(width) || width < 0) throw new FormatException("Invalid stroke width.");
        var dyn = ReadDynamics(ref r);

        int n = r.Count();
        if (n <= 0 || n > 1_000_000) throw new FormatException("Invalid point count.");
        bool tilt = (flags & StrokeFlags.HasTilt) != 0;
        bool twist = (flags & StrokeFlags.HasTwist) != 0;
        var pts = new InkPoint[n];
        if (Native.NibNative.IsAvailable)
        {
            unsafe
            {
                fixed (byte* pData = data)
                fixed (InkPoint* pPts = pts)
                {
                    float minX, minY, maxX, maxY;
                    int endPos = Native.NibNative.nib_ink_decode_points(
                        pData, data.Length, r.PositionRw, n,
                        tilt ? (byte)1 : (byte)0, twist ? (byte)1 : (byte)0,
                        pPts, &minX, &minY, &maxX, &maxY);
                    if (endPos < 0) throw new FormatException("Unexpected end of ink data.");
                    float extN = NibModel.MaxExtent(kind, width);
                    return new Stroke(id, z, kind, color, width, dyn, flags, pts, new RectF(minX - extN, minY - extN, maxX + extN, maxY + extN)) { Layer = layer };
                }
            }
        }
        long px = 0, py = 0, pp = 0, ptx = 0, pty = 0, ptw = 0, pt = 0;
        long minPx = long.MaxValue, maxPx = long.MinValue, minPy = long.MaxValue, maxPy = long.MinValue;

        ref byte src = ref MemoryMarshal.GetReference(data);
        ref InkPoint dstRef = ref MemoryMarshal.GetArrayDataReference(pts);
        int pos = r.PositionRw;
        int end = data.Length;
        int i = 0;
        while (i < n && end - pos >= 64)
        {
            px += ReadSVarFast(ref src, ref pos);
            py += ReadSVarFast(ref src, ref pos);
            pp += ReadSVarFast(ref src, ref pos);
            if (px < minPx) minPx = px;
            if (px > maxPx) maxPx = px;
            if (py < minPy) minPy = py;
            if (py > maxPy) maxPy = py;
            if (tilt) { ptx += ReadSVarFast(ref src, ref pos); pty += ReadSVarFast(ref src, ref pos); }
            if (twist) ptw += ReadSVarFast(ref src, ref pos);
            ulong dt = ReadUVarFast(ref src, ref pos);
            pt = dt > (ulong)(int.MaxValue - pt) ? int.MaxValue : pt + (long)dt;
            ref var d = ref Unsafe.Add(ref dstRef, i);
            d = new InkPoint(
                px * InvPosScale, py * InvPosScale, pp * InvPressureScale,
                tilt ? ptx * InvAngleScale : 0f, tilt ? pty * InvAngleScale : 0f,
                twist ? (ptw < 0 ? -1f : ptw * InvAngleScale) : -1f,
                (int)pt);
            i++;
        }
        r.PositionRw = pos;
        for (; i < n; i++)
        {
            px += r.SVar(); py += r.SVar(); pp += r.SVar();
            if (px < minPx) minPx = px;
            if (px > maxPx) maxPx = px;
            if (py < minPy) minPy = py;
            if (py > maxPy) maxPy = py;
            if (tilt) { ptx += r.SVar(); pty += r.SVar(); }
            if (twist) ptw += r.SVar();
            ulong dt = r.UVar();
            pt = dt > (ulong)(int.MaxValue - pt) ? int.MaxValue : pt + (long)dt;
            Unsafe.Add(ref dstRef, i) = new InkPoint(
                px * InvPosScale, py * InvPosScale, pp * InvPressureScale,
                tilt ? ptx * InvAngleScale : 0f, tilt ? pty * InvAngleScale : 0f,
                twist ? (ptw < 0 ? -1f : ptw * InvAngleScale) : -1f,
                (int)pt);
        }
        float ext = NibModel.MaxExtent(kind, width);
        var bounds = new RectF(minPx * InvPosScale - ext, minPy * InvPosScale - ext, maxPx * InvPosScale + ext, maxPy * InvPosScale + ext);
        return new Stroke(id, z, kind, color, width, dyn, flags, pts, bounds) { Layer = layer };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ReadSVarFast(ref byte src, ref int pos)
    {
        ulong v = ReadUVarFast(ref src, ref pos);
        return (long)(v >> 1) ^ -(long)(v & 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadUVarFast(ref byte src, ref int pos)
    {
        byte b0 = Unsafe.Add(ref src, pos);
        if (b0 < 0x80) { pos++; return b0; }
        byte b1 = Unsafe.Add(ref src, pos + 1);
        if (b1 < 0x80) { pos += 2; return (uint)(b0 & 0x7F) | ((ulong)b1 << 7); }
        return ReadUVarSlow(ref src, ref pos, b0, b1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong ReadUVarSlow(ref byte src, ref int pos, byte b0, byte b1)
    {
        ulong result = (uint)(b0 & 0x7F) | ((ulong)(b1 & 0x7F) << 7);
        pos += 2;
        int shift = 14;
        while (true)
        {
            byte b = Unsafe.Add(ref src, pos++);
            if (shift == 63 && b > 1) throw new FormatException("Varint overflow.");
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
            if (shift > 63) throw new FormatException("Varint too long.");
        }
    }

    private static long Q(float v, float scale) => (long)MathF.Round(v * scale);

    internal static void WriteDynamics(VarintWriter w, PenDynamics d)
    {
        var c = d.Curve;
        w.Byte((byte)c.Kind);
        if (c.Kind == PressureCurveKind.Custom)
        {
            // Deduplicate any control points whose X values collide under 16-bit quantization so Decode never fails on its own output.
            var qpts = new List<(ushort X, ushort Y)>(Math.Min(c.Points.Count, 255));
            for (int i = 0; i < c.Points.Count && qpts.Count < 255; i++)
            {
                ushort qx = U16(c.Points[i].X), qy = U16(c.Points[i].Y);
                if (qpts.Count > 0 && qx <= qpts[^1].X)
                {
                    // Keep the endpoint's Y if we are at the last point; otherwise update the colliding slot.
                    qpts[^1] = (qpts[^1].X, qy);
                    continue;
                }
                qpts.Add((qx, qy));
            }
            if (qpts.Count < 2)
            {
                qpts.Clear();
                qpts.Add((0, U16(c.Points[0].Y)));
                qpts.Add((65535, U16(c.Points[^1].Y)));
            }
            w.Byte((byte)qpts.Count);
            foreach (var (x, y) in qpts) { w.UInt16(x); w.UInt16(y); }
        }
        w.UInt16(U16(c.InputMin));
        w.UInt16(U16(c.InputMax));
        w.Byte(d.PressureEnabled ? (byte)1 : (byte)0);
        w.UInt16(U16(d.MinWidthRatio));
        w.UInt16(U16(d.TiltSensitivity));
        w.UInt16(U16(d.SpeedSensitivity));
    }

    internal static PenDynamics ReadDynamics(ref VarintReader r)
    {
        var kind = (PressureCurveKind)r.Byte();
        if (kind == PressureCurveKind.Custom)
        {
            int n = r.Byte();
            if (n < 2) throw new FormatException("Custom pressure curve needs at least two points.");
            var pts = new (float X, float Y)[n];
            for (int i = 0; i < n; i++)
            {
                pts[i] = (F16(r.UInt16()), F16(r.UInt16()));
                if (i > 0 && pts[i].X <= pts[i - 1].X) throw new FormatException("Custom pressure curve x values must be strictly increasing.");
            }
            float inMin = F16(r.UInt16()), inMax = F16(r.UInt16());
            var customCurve = new PressureCurve(PressureCurveKind.Custom, pts, inMin, inMax);
            bool cEnabled = r.Byte() != 0;
            float cMinW = F16(r.UInt16()), cTiltS = F16(r.UInt16()), cSpeedS = F16(r.UInt16());
            return DynamicsCache.Intern(new PenDynamics
            {
                Curve = customCurve, PressureEnabled = cEnabled, MinWidthRatio = cMinW, TiltSensitivity = cTiltS, SpeedSensitivity = cSpeedS,
            });
        }

        ushort inMinU = r.UInt16(), inMaxU = r.UInt16();
        bool enabled = r.Byte() != 0;
        ushort minWU = r.UInt16(), tiltSU = r.UInt16(), speedSU = r.UInt16();
        var stdKey = new StandardDynamicsKey(kind, inMinU, inMaxU, enabled, minWU, tiltSU, speedSU);
        if (DynamicsCache.TryGetStandard(stdKey, out var cached)) return cached;

        float sInMin = F16(inMinU), sInMax = F16(inMaxU);
        var curve = PressureCurve.FromKind(kind);
        if (sInMin != 0f || sInMax != 1f) curve = curve.WithCalibration(sInMin, sInMax);
        var d = new PenDynamics
        {
            Curve = curve, PressureEnabled = enabled, MinWidthRatio = F16(minWU), TiltSensitivity = F16(tiltSU), SpeedSensitivity = F16(speedSU),
        };
        return DynamicsCache.InternStandard(stdKey, d);
    }

    private static ushort U16(float v) => (ushort)MathF.Round(Math.Clamp(v, 0f, 1f) * 65535f);
    private static float F16(ushort v) => v / 65535f;

    private readonly record struct StandardDynamicsKey(
        PressureCurveKind Kind, ushort InMin, ushort InMax, bool Enabled, ushort MinW, ushort TiltS, ushort SpeedS);

    /// <summary>Interns identical dynamics so a 10,000-stroke page holds a handful of objects with zero allocation on cache hits.</summary>
    private static class DynamicsCache
    {
        [ThreadStatic] private static Dictionary<PenDynamics, PenDynamics>? t_cache;
        [ThreadStatic] private static Dictionary<StandardDynamicsKey, PenDynamics>? t_stdCache;

        public static bool TryGetStandard(StandardDynamicsKey key, out PenDynamics d)
        {
            var cache = t_stdCache;
            if (cache is not null && cache.TryGetValue(key, out d!)) return true;
            d = null!;
            return false;
        }

        public static PenDynamics InternStandard(StandardDynamicsKey key, PenDynamics d)
        {
            var interned = Intern(d);
            var cache = t_stdCache ??= new Dictionary<StandardDynamicsKey, PenDynamics>();
            if (cache.Count > 256) cache.Clear();
            cache[key] = interned;
            return interned;
        }

        public static PenDynamics Intern(PenDynamics d)
        {
            var cache = t_cache ??= new Dictionary<PenDynamics, PenDynamics>();
            if (cache.TryGetValue(d, out var existing)) return existing;
            if (cache.Count > 256) cache.Clear();
            cache[d] = d;
            return d;
        }
    }
}

/// <summary>
/// Binary format for text containers (position, size, rich text, tags). Version 2 adds note paper and links; text without
/// either is still written as version 1, so an older Nib keeps reading it.
/// </summary>
public static class TextCodec
{
    public const byte Version = 2;

    [ThreadStatic] private static VarintWriter? t_writer;

    public static byte[] Encode(TextContainer c) => EncodeToSpan(c).ToArray();

    /// <summary>Encodes into a reusable thread-local buffer without allocating; valid until the next <see cref="EncodeToSpan"/> on this thread.</summary>
    public static ReadOnlySpan<byte> EncodeToSpan(TextContainer c)
    {
        var w = t_writer ??= new VarintWriter(1024);
        w.Reset();
        bool v2 = c.IsNote || HasLinks(c.Text);
        w.Byte(v2 ? Version : (byte)1);
        if (v2) { w.UInt32(c.Paper); w.Single(c.MinHeight); }
        w.Single(c.X); w.Single(c.Y); w.Single(c.Width); w.Single(c.MeasuredHeight);
        var paras = c.Text.Paragraphs;
        w.UVar((ulong)paras.Length);
        foreach (var p in paras)
        {
            w.Byte((byte)p.Kind);
            w.Byte((byte)Math.Clamp(p.Indent, 0, 8));
            w.Byte(p.Checked ? (byte)1 : (byte)0);
            w.UVar((ulong)p.TagIds.Length);
            foreach (int t in p.TagIds) w.UVar((ulong)t);
            w.UVar((ulong)p.Runs.Length);
            foreach (var run in p.Runs)
            {
                w.String(run.Text);
                w.Byte((byte)run.Style.Flags);
                w.Single(run.Style.SizePt);
                w.UInt32(run.Style.Color);
                w.UInt32(run.Style.Highlight);
                w.String(run.Style.Font);
                if (v2) w.String(run.Style.Link);
            }
        }
        return w.WrittenSpan;
    }

    private static bool HasLinks(RichText text)
    {
        foreach (var p in text.Paragraphs)
            foreach (var r in p.Runs)
                if (r.Style.Link is not null) return true;
        return false;
    }

    public static TextContainer Decode(long id, long z, ReadOnlySpan<byte> data, int layer = 0)
    {
        var r = new VarintReader(data);
        byte v = r.Byte();
        if (v is not (1 or 2)) throw new FormatException($"Unsupported text format version {v}.");
        uint paper = 0;
        float minHeight = 0;
        if (v == 2)
        {
            paper = r.UInt32();
            minHeight = r.Single();
            if (!float.IsFinite(minHeight) || minHeight < 0) minHeight = 0;
        }
        float x = r.Single(), y = r.Single(), width = r.Single(), measured = r.Single();
        // Damaged numbers here would break layout and the spatial index for the whole page.
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(width) || width < 0) throw new FormatException("Invalid text box geometry.");
        if (!float.IsFinite(measured) || measured < 0) measured = 0; // derived data: measured again when drawn
        int pc = r.Count();
        ImmutableArray<Paragraph> parasArr;
        if (pc == 0)
        {
            parasArr = ImmutableArray<Paragraph>.Empty;
        }
        else
        {
            var paras = ImmutableArray.CreateBuilder<Paragraph>(pc);
            for (int i = 0; i < pc; i++)
            {
                var kind = (ParagraphKind)r.Byte();
                int indent = Math.Clamp((int)r.Byte(), 0, 8);
                bool isChecked = r.Byte() != 0;
                int tc = r.Count();
                ImmutableArray<int> tagsArr;
                if (tc == 0) tagsArr = ImmutableArray<int>.Empty;
                else
                {
                    var tags = ImmutableArray.CreateBuilder<int>(tc);
                    for (int k = 0; k < tc; k++) tags.Add((int)r.UVar());
                    tagsArr = tags.MoveToImmutable();
                }
                int rc = r.Count();
                ImmutableArray<TextRun> runsArr;
                if (rc == 0) runsArr = ImmutableArray<TextRun>.Empty;
                else
                {
                    var runs = ImmutableArray.CreateBuilder<TextRun>(rc);
                    for (int k = 0; k < rc; k++)
                    {
                        string text = r.String();
                        var flags = (TextStyleFlags)r.Byte();
                        float size = r.Single();
                        if (!float.IsFinite(size) || size <= 0 || size > 1000) size = TextStyle.Default.SizePt;
                        uint color = r.UInt32(), highlight = r.UInt32();
                        string font = r.FontString();
                        string link = v == 2 ? r.String() : "";
                        runs.Add(new TextRun(text, new TextStyle(flags, size, color, highlight, font.Length == 0 ? null : font) { Link = link.Length == 0 ? null : link }));
                    }
                    runsArr = runs.MoveToImmutable();
                }
                paras.Add(new Paragraph { Kind = kind, Indent = indent, Checked = isChecked, TagIds = tagsArr, Runs = runsArr });
            }
            parasArr = paras.MoveToImmutable();
        }
        return new TextContainer(id, z, x, y, width, new RichText { Paragraphs = parasArr }, measured) { Paper = paper, MinHeight = minHeight, Layer = layer };
    }
}
