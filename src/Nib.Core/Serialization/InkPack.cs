using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nib.Core.Serialization;

/// <summary>
/// Packs many strokes (as <see cref="InkCodec"/> writes them) into as few bytes as possible, for backups: an adaptive
/// arithmetic coder that predicts every number of a stroke from the ones before it. About a third of what the notebook uses.
/// The Rust library does the same (src/Nib.Native/src/ink_pack.rs) and both write exactly the same bytes.
/// </summary>
public static unsafe class InkPack
{
    /// <summary>Packs the blobs that follow each other in <paramref name="data"/>.</summary>
    public static byte[] Pack(byte[] data, int[] lengths)
    {
        if (!Native.NibNative.HasInkPack || lengths.Length == 0 || data.Length == 0) return PackManaged(data, lengths);
        var buffer = new byte[data.Length + data.Length / 4 + 1024 + lengths.Length * 8];
        int n;
        fixed (byte* d = data, o = buffer)
        fixed (int* l = lengths)
            n = Native.NibNative.nib_ink_pack(d, l, lengths.Length, o, buffer.Length);
        return n < 0 ? PackManaged(data, lengths) : buffer[..n];
    }

    /// <summary>The reverse, for <paramref name="count"/> blobs of <paramref name="total"/> bytes together. Null when the data is damaged.</summary>
    public static (byte[] Data, int[] Lengths)? Unpack(byte[] packed, int count, int total)
    {
        if (!Native.NibNative.HasInkPack || count == 0 || packed.Length == 0 || total == 0) return UnpackManaged(packed, count, total);
        var data = new byte[total];
        var lengths = new int[count];
        int n;
        fixed (byte* p = packed, o = data)
        fixed (int* l = lengths)
            n = Native.NibNative.nib_ink_unpack(p, packed.Length, count, l, o, total);
        return n == total ? (data, lengths) : null;
    }

    internal static byte[] PackManaged(byte[] data, int[] lengths)
    {
        var p = new Packer(Array.Empty<byte>(), false);
        int o = 0;
        foreach (int n in lengths)
        {
            p.Blob(data.AsSpan(o, n), null);
            o += n;
        }
        return p.C.Finish();
    }

    internal static (byte[] Data, int[] Lengths)? UnpackManaged(byte[] packed, int count, int total)
    {
        var p = new Packer(packed, true);
        var data = new List<byte>(total);
        var lengths = new int[count];
        for (int i = 0; i < count; i++)
        {
            int before = data.Count;
            p.Blob(default, data);
            if (data.Count > total || p.C.Ended) return null;
            lengths[i] = data.Count - before;
        }
        return data.Count == total ? (data.ToArray(), lengths) : null;
    }

    private const int N = 6; // contexts that vote on every bit
    private const int Nodes = 1024; // bits of one number: its size, sign and digits
    private const int Channels = 9;
    private const int Headers = 16;

    private const int ChDt = 0, ChP = 3, ChTx = 4, ChFirst = 7, ChMisc = 8;

    /// <summary>Steps of pens: pressure is stored with 16 bits, but a pen only knows these many levels.</summary>
    private static readonly long[] Levels = { 0, 1024, 4096, 8191, 8192 };

    private static readonly int[] SquashTable =
    {
        1, 2, 3, 6, 10, 16, 27, 45, 73, 120, 194, 310, 488, 747, 1101, 1546, 2047, 2549, 2994, 3348, 3607, 3785, 3901, 3975, 4022, 4050,
        4068, 4079, 4085, 4089, 4092, 4093, 4094,
    };

    private static int Squash(int d)
    {
        if (d > 2047) return 4095;
        if (d < -2047) return 0;
        int w = d & 127, i = (d >> 7) + 16;
        return (SquashTable[i] * (128 - w) + SquashTable[i + 1] * w + 64) >> 7;
    }

    private static readonly short[] Stretch = MakeStretch();

    private static short[] MakeStretch()
    {
        var t = new short[4096];
        int pi = 0;
        for (int x = -2047; x <= 2047; x++)
        {
            int v = Squash(x);
            while (pi <= v) t[pi++] = (short)x;
        }
        while (pi < 4096) t[pi++] = 2047;
        return t;
    }

    /// <summary>What each of the contexts of a number is.</summary>
    [InlineArray(N)]
    private struct Keys
    {
        private uint _0;

        public Keys(uint a, uint b, uint c, uint d, uint e, uint f)
        {
            this[0] = a; this[1] = b; this[2] = c; this[3] = d; this[4] = e; this[5] = f;
        }
    }

    private sealed class Coder
    {
        private readonly uint[] _votes = new uint[1 << 22]; // 22 bits of probability, 10 bits of how often it was seen
        private readonly int[] _weights = new int[N * Nodes * Channels];
        private readonly int[] _rate = new int[256];
        private readonly int[] _at = new int[N], _st = new int[N];
        private readonly byte[] _src;
        private readonly List<byte> _out = new();
        private uint _lo, _hi = uint.MaxValue, _x;
        private int _pos;
        public readonly bool Decode;

        public Coder(byte[] src, bool decode)
        {
            _src = src;
            Decode = decode;
            Array.Fill(_votes, 1u << 31);
            Array.Fill(_weights, (1 << 16) * 2 / N);
            for (int i = 0; i < _rate.Length; i++) _rate[i] = 131072 / (2 * i + 3);
            if (decode) for (int i = 0; i < 4; i++) _x = (_x << 8) | Next();
        }

        /// <summary>Reading well past the end: the data is damaged.</summary>
        public bool Ended => Decode && _pos > _src.Length + 64;

        private uint Next()
        {
            uint b = _pos < _src.Length ? _src[_pos] : 0u;
            _pos++;
            return b;
        }

        private uint Bit(int ch, int node, in Keys ctx, uint bit)
        {
            int set = (ch * Nodes + node) * N;
            var weights = _weights.AsSpan(set, N);
            var votes = _votes;
            int[] at = _at, st = _st;
            long dot = 0;
            for (int i = 0; i < N; i++)
            {
                uint h = unchecked((ctx[i] + (uint)node) * 0x9E3779B1u);
                int a = (int)((h ^ (h >> 15)) & 0x3FFFFF);
                at[i] = a;
                int s = Stretch[votes[a] >> 20];
                st[i] = s;
                dot += (long)s * weights[i];
            }
            int pr = Squash(Math.Clamp((int)(dot >> 16), -2047, 2047));
            uint p = Math.Clamp((uint)pr * 16 + 8, 32u, 65535u - 32u); // 16 bits, and never certain
            uint mid = _lo + (uint)(((ulong)(_hi - _lo) * p) >> 16);
            if (Decode) bit = _x <= mid ? 1u : 0u;
            if (bit == 1) _hi = mid; else _lo = mid + 1;

            int err = ((int)bit << 12) - pr;
            int target = (int)(bit << 22);
            for (int i = 0; i < N; i++)
            {
                weights[i] += (st[i] * err + 0x400) >> 11;
                ref uint v = ref votes[at[i]];
                int n = (int)(v & 1023), q = (int)(v >> 10);
                q = Math.Clamp(q + (int)(((long)((target - q) >> 3) * _rate[n]) >> 13), 0, (1 << 22) - 1);
                v = ((uint)q << 10) | (uint)(n < 250 ? n + 1 : n);
            }

            while (((_lo ^ _hi) & 0xFF000000) == 0)
            {
                if (Decode) _x = (_x << 8) | Next(); else _out.Add((byte)(_hi >> 24));
                _lo <<= 8;
                _hi = (_hi << 8) | 255;
            }
            return bit;
        }

        public byte[] Finish()
        {
            _out.Add((byte)((_lo >> 24) + ((_lo & 0xFFFFFF) != 0 ? 1u : 0u)));
            _out.Add(0); _out.Add(0); _out.Add(0);
            return _out.ToArray();
        }

        /// <summary>A signed number: how many digits it has, its sign, then the digits from the highest down.</summary>
        public long Num(int ch, Keys keys, long v)
        {
            for (int i = 0; i < N; i++) keys[i] = unchecked(((keys[i] * 16 + (uint)i) * Channels + (uint)ch) * 0x2C1B3C6Du);
            ulong mag = (ulong)Math.Abs(v);
            int size = 64 - BitOperations.LeadingZeroCount(mag);
            int k = 0;
            while (k < 48 && Bit(ch, k, keys, size > k ? 1u : 0u) == 1) k++;
            if (k == 0) return 0;
            uint neg = Bit(ch, 48 + k, keys, v < 0 ? 1u : 0u);
            ulong r = 1;
            for (int d = k - 2; d >= 0; d--)
            {
                int done = k - 2 - d;
                // The first three digits depend on each other, the rest is close to noise.
                int node = done < 3 ? 128 + k * 8 + (1 << done) + ((int)(uint)r & ((1 << done) - 1)) : 640 + d;
                r = (r << 1) | Bit(ch, node, keys, (uint)(mag >> d) & 1);
            }
            return neg == 1 ? -(long)r : (long)r;
        }
    }

    /// <summary>Small and large numbers as one of a few sizes, with the sign.</summary>
    private static uint Q(long v) => v < 0 ? 12 + Uq(v) : Uq(v);

    private static uint Uq(long v) => Math.Abs(v) switch
    {
        0 => 0, 1 => 1, 2 => 2, <= 4 => 3, <= 7 => 4, <= 12 => 5, <= 20 => 6, <= 36 => 7, <= 70 => 8, <= 150 => 9, <= 400 => 10, _ => 11,
    };

    /// <summary>v * a / b, rounded to the nearest, away from zero in the middle.</summary>
    private static long Scale(long v, long a, long b)
    {
        if (b <= 0) return v;
        long n = unchecked(v * a);
        return n >= 0 ? unchecked(n + b / 2) / b : -(unchecked(-n + b / 2) / b);
    }

    /// <summary>The time since the point before, then the differences of x, y, pressure, tilt x, tilt y and twist.</summary>
    [InlineArray(7)]
    private struct Pt { private long _0; }

    private sealed class Ink
    {
        public byte[] Header = Array.Empty<byte>();
        public int Count;
        public List<Pt> Points = new();

        public bool Tilt => (Header[2] & 2) != 0;
        public bool Twist => (Header[2] & 4) != 0;

        public void Write(List<byte> o)
        {
            o.AddRange(Header);
            PutUVar(o, (ulong)Count);
            foreach (var p in Points)
            {
                for (int c = 1; c <= 3; c++) PutUVar(o, Zig(p[c]));
                if (Tilt) { PutUVar(o, Zig(p[4])); PutUVar(o, Zig(p[5])); }
                if (Twist) PutUVar(o, Zig(p[6]));
                PutUVar(o, (ulong)p[0]);
            }
        }

        /// <summary>The numbers of a stroke, or null when writing them again would not give exactly the same bytes.</summary>
        public static Ink? Read(ReadOnlySpan<byte> d)
        {
            int o = HeaderLength(d);
            if (o < 0) return null;
            var ink = new Ink { Header = d[..o].ToArray() };
            if (!UVar(d, ref o, out ulong n) || n == 0 || n > (ulong)d.Length) return null;
            ink.Count = (int)n;
            bool tilt = ink.Tilt, twist = ink.Twist;
            Pt sum = default;
            for (int i = 0; i < ink.Count; i++)
            {
                Pt p = default;
                for (int c = 1; c < 7; c++)
                {
                    if (c is 4 or 5 && !tilt || c == 6 && !twist) continue;
                    if (!UVar(d, ref o, out ulong u)) return null;
                    p[c] = (long)(u >> 1) ^ -(long)(u & 1);
                }
                if (!UVar(d, ref o, out ulong dt)) return null;
                p[0] = (long)dt;
                for (int c = 0; c < 7; c++)
                {
                    sum[c] += p[c];
                    // Small enough that no product below can overflow.
                    if (Math.Abs(p[c]) > 1 << 30 || Math.Abs(sum[c]) > 1 << 30) return null;
                }
                ink.Points.Add(p);
            }
            if (o != d.Length) return null;
            var again = new List<byte>(d.Length);
            ink.Write(again);
            return d.SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(again)) ? ink : null;
        }

        private static int HeaderLength(ReadOnlySpan<byte> d)
        {
            if (d.Length < 12 || d[0] != 1) return -1;
            int o = 12;
            if (d[11] == 3)
            {
                if (d.Length < 13) return -1;
                o += 1 + d[12] * 4;
            }
            o += 11;
            return o <= d.Length && o < 1200 ? o : -1;
        }

        private static ulong Zig(long v) => (ulong)((v << 1) ^ (v >> 63));

        private static void PutUVar(List<byte> o, ulong v)
        {
            while (v >= 128) { o.Add((byte)(v | 128)); v >>= 7; }
            o.Add((byte)v);
        }

        private static bool UVar(ReadOnlySpan<byte> d, ref int o, out ulong r)
        {
            r = 0;
            for (int s = 0; s <= 56; s += 7)
            {
                if (o >= d.Length) return false;
                byte b = d[o++];
                r |= (ulong)(b & 127) << s;
                if (b < 128) return true;
            }
            return false;
        }
    }

    /// <summary>Pressure as a step of the pen, or -1 when it is none of its steps.</summary>
    private static long ToStep(long p, long levels)
    {
        long k = (p * levels + 32767) / 65535;
        return FromStep(k, levels) == p ? k : -1;
    }

    private static long FromStep(long k, long levels)
    {
        // Rounded to the nearest, and to the even number in the middle, as the app does.
        long n = k * 65535, w = n / levels, r = n % levels;
        return r * 2 > levels || r * 2 == levels && (w & 1) == 1 ? w + 1 : w;
    }

    private sealed class Packer
    {
        public readonly Coder C;
        private readonly List<byte[]> _headers = new();
        private long _endX, _startY;
        private int _levels;

        public Packer(byte[] src, bool decode) => C = new Coder(src, decode);

        private long Misc(uint what, uint ctx, long v)
        {
            uint both = what | ctx << 4;
            return C.Num(ChMisc, new Keys(what, both, what, both, what, what), v);
        }

        private byte[] Bytes(ReadOnlySpan<byte> b)
        {
            int n = (int)Math.Clamp(Misc(1, 0, b.Length), 0, 1 << 30);
            var o = new List<byte>();
            uint last = 0;
            for (int i = 0; i < n && !C.Ended; i++)
            {
                last = (byte)Misc(2, last + 1, i < b.Length ? b[i] : 0);
                o.Add((byte)last);
            }
            return o.ToArray();
        }

        /// <summary>One stroke: packs <paramref name="d"/>, or reads the next one to the end of <paramref name="to"/>.</summary>
        public void Blob(ReadOnlySpan<byte> d, List<byte>? to)
        {
            var ink = C.Decode ? null : Ink.Read(d);
            if (Misc(0, 0, !C.Decode && ink is null ? 1 : 0) != 0)
            {
                var raw = Bytes(d);
                to?.AddRange(raw);
                return;
            }
            ink = Stroke(ink ?? new Ink());
            if (to is not null) ink.Write(to);
        }

        private Ink Stroke(Ink ink)
        {
            bool decode = C.Decode;
            // Most strokes are written with one of the last few pens.
            int known = _headers.Count;
            for (int i = 0; i < _headers.Count; i++)
                if (_headers[i].AsSpan().SequenceEqual(ink.Header)) { known = i; break; }
            long which = Misc(3, 0, known);
            if ((ulong)which >= (ulong)_headers.Count)
            {
                ink.Header = Bytes(ink.Header);
                if (ink.Header.Length < 3) ink.Header = new byte[23]; // damaged data
            }
            else
            {
                ink.Header = _headers[(int)which];
                _headers.RemoveAt((int)which);
            }
            _headers.Insert(0, ink.Header);
            if (_headers.Count > Headers) _headers.RemoveAt(Headers);
            ink.Count = (int)Math.Clamp(Misc(4, 0, ink.Count), 1, 1 << 24);

            int levels = 0;
            if (!decode)
                for (int i = 1; i < Levels.Length && levels == 0; i++)
                {
                    long p = 0;
                    bool all = true;
                    foreach (var t in ink.Points)
                    {
                        p += t[3];
                        if (p < 0 || ToStep(p, Levels[i]) < 0) { all = false; break; }
                    }
                    if (all) levels = i;
                }
            long found = Misc(5, (uint)_levels, levels);
            _levels = (ulong)found < (ulong)Levels.Length ? (int)found : Levels.Length - 1;
            long level = Levels[_levels];
            bool tilt = ink.Tilt, twist = ink.Twist;

            Pt at = default; // sums of the differences
            long step = 0; // pressure in steps of the pen
            Pt d0 = default, d1 = default, d2 = default, d3 = default; // the last four differences; pressure in steps
            Pt r0 = default, r1 = default; // how far the last two guesses were off
            for (int i = 0; i < ink.Count && !C.Ended; i++)
            {
                Pt p = decode ? default : ink.Points[i];
                uint age = (uint)Math.Min(i, 3);
                if (i == 0)
                {
                    p[1] = _endX + C.Num(ChFirst, new Keys(0, 0, 0, 0, 0, 0), p[1] - _endX);
                    p[2] = _startY + C.Num(ChFirst, new Keys(1, 1, 1, 1, 1, 1), p[2] - _startY);
                    p[0] = C.Num(ChFirst, new Keys(2, 2, 2, 2, 2, 2), p[0]);
                    _startY = p[2];
                }
                else
                {
                    uint a = Small(d0[0]), b = Small(d1[0]), c = Small(d2[0]), e = Small(d3[0]);
                    p[0] = C.Num(ChDt, new Keys(
                        a | b << 6 | c << 12 | e << 18,
                        a | b << 6,
                        a | b << 6 | c << 12,
                        Small(d0[0] + d1[0]) | Small(d2[0] + d3[0]) << 6,
                        (uint)(at[0] % 15) | a << 6,
                        Uq(d0[0]) | Uq(d1[0]) << 5 | Uq(d2[0]) << 10 | Uq(d3[0]) << 15), p[0]);
                }
                long dt = p[0];
                if (i > 0)
                    for (int c = 1; c <= 2; c++)
                    {
                        // On with the same speed, and with the speed over two steps: pens report alternating steps.
                        long a = age < 2 ? d0[c] : Scale(d0[c], dt, d0[0]);
                        long b = age < 3 ? a : Scale(d0[c] + d1[c], dt, d0[0] + d1[0]);
                        long turn = a - b;
                        long guess = age < 2 ? 0 : a + Scale(turn, 1, 3);
                        long other = r0[3 - c];
                        long off0 = r0[c], off1 = r1[c];
                        uint speed = Uq(Math.Abs(d0[1]) + Math.Abs(d0[2]));
                        uint k = age | (uint)Math.Min(ink.Count - i, 3) << 2;
                        long now = C.Num(c, new Keys(
                            Q(off0) | Q(off1) << 5 | k << 10,
                            Q(turn) | Uq(off0) << 5 | k << 10,
                            speed | Uq(off0 + off1) << 5 | Uq(other) << 10 | k << 15,
                            Q(other) | Q(d0[3 - c]) << 5 | Uq(off0) << 10 | age << 15,
                            (uint)(Math.Clamp(guess, -40, 40) + 40) | (uint)Math.Clamp(dt, 0, 7) << 7 | speed << 10,
                            Uq(Math.Abs(off0) + Math.Abs(off1) + Math.Abs(other)) | k << 5), p[c] - guess);
                        p[c] = guess + now;
                        r1[c] = off0;
                        r0[c] = now;
                    }
                {
                    long was = level > 0 ? step : at[3];
                    long want = at[3] + p[3];
                    if (level > 0 && !decode) want = ToStep(want, level);
                    long guess = was + (i < 2 ? 0 : Scale(d0[3], 1, 2));
                    uint left = (uint)Math.Min(ink.Count - i, 6);
                    uint high = (uint)Math.Clamp(was >> (level > 0 ? 0 : 4) >> 6, 0, 255);
                    long off0 = r0[3], off1 = r1[3];
                    long now = C.Num(ChP, new Keys(
                        Q(off0) | Q(off1) << 5 | age << 10,
                        Q(d0[3]) | Q(d1[3]) << 5 | left << 10,
                        high | Uq(off0) << 8 | left << 13,
                        Q(d0[3]) | high >> 2 << 5 | age << 12,
                        Uq(Math.Abs(off0) + Math.Abs(off1)) | left << 5 | age << 8,
                        Uq(Math.Abs(d0[1]) + Math.Abs(d0[2])) | Q(off0) << 5 | left << 10), want - guess);
                    long now2 = guess + now;
                    p[3] = (level > 0 ? FromStep(now2, level) : now2) - at[3];
                    d3 = d2; d2 = d1; d1 = d0;
                    for (int c = 0; c < 3; c++) d0[c] = p[c];
                    d0[3] = i == 0 ? 0 : now2 - was;
                    step = now2;
                    r1[3] = off0;
                    r0[3] = i == 0 ? 0 : now;
                }
                for (int c = 4; c < 7; c++)
                {
                    if (c < 6 ? !tilt : !twist) continue;
                    long a = d1[c], b = d2[c], o = c == 5 ? p[4] : d1[5];
                    p[c] = C.Num(ChTx + c - 4, new Keys(
                        Q(a) | Q(b) << 5 | age << 10,
                        Q(a) | Q(o) << 5 | age << 10,
                        Q(a + b) | Q(d3[c]) << 5 | age << 10,
                        (uint)(Math.Clamp(at[c], -900, 900) + 900) | age << 11 | Q(a) << 13,
                        Uq(Math.Abs(d0[1]) + Math.Abs(d0[2])) | Q(a) << 5 | age << 10,
                        age), p[c]);
                    d0[c] = i == 0 ? 0 : p[c];
                }
                for (int c = 0; c < 7; c++) at[c] = unchecked(at[c] + p[c]);
                if (i == 0) d0 = default;
                if (decode) ink.Points.Add(p);
            }
            _endX = at[1];
            return ink;
        }

        private static uint Small(long v) => (uint)Math.Clamp(v, 0, 63);
    }
}
