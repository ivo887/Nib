using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Nib.Core.Serialization;

/// <summary>Growable byte buffer with LEB128 varints and zig-zag signed encoding.</summary>
public sealed class VarintWriter
{
    private byte[] _buf;
    private int _len;

    public VarintWriter(int capacity = 1024) => _buf = new byte[capacity];

    public int Length => _len;
    public ReadOnlySpan<byte> WrittenSpan => _buf.AsSpan(0, _len);
    public byte[] ToArray() => _buf.AsSpan(0, _len).ToArray();
    public void Reset() => _len = 0;

    internal byte[] RawBuffer => _buf;
    internal int RawLength { get => _len; set => _len = value; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureSpace(int extra) => Ensure(extra);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Ensure(int extra)
    {
        if (_len + extra <= _buf.Length) return;
        Grow(extra);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int extra) => Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + extra));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Bytes(ReadOnlySpan<byte> b) { Ensure(b.Length); b.CopyTo(_buf.AsSpan(_len)); _len += b.Length; }
    public void Byte(byte b) { Ensure(1); _buf[_len++] = b; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void UVar(ulong v)
    {
        if (v < 0x80)
        {
            Ensure(1);
            _buf[_len++] = (byte)v;
            return;
        }
        if (v < 0x4000)
        {
            Ensure(2);
            _buf[_len] = (byte)(v | 0x80);
            _buf[_len + 1] = (byte)(v >> 7);
            _len += 2;
            return;
        }
        Ensure(10);
        while (v >= 0x80) { _buf[_len++] = (byte)(v | 0x80); v >>= 7; }
        _buf[_len++] = (byte)v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SVar(long v) => UVar((ulong)((v << 1) ^ (v >> 63)));

    public void UInt32(uint v) { Ensure(4); BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_len), v); _len += 4; }
    public void Int32(int v) { Ensure(4); BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_len), v); _len += 4; }
    public void UInt16(ushort v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_len), v); _len += 2; }
    public void Single(float v) { Ensure(4); BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_len), v); _len += 4; }

    public void String(string? s)
    {
        if (string.IsNullOrEmpty(s)) { UVar(0); return; }
        int n = Encoding.UTF8.GetByteCount(s);
        UVar((ulong)n);
        Ensure(n);
        _len += Encoding.UTF8.GetBytes(s, _buf.AsSpan(_len, n));
    }
}

/// <summary>Reader for <see cref="VarintWriter"/> output. Throws <see cref="FormatException"/> on truncated data.</summary>
public ref struct VarintReader
{
    private readonly ReadOnlySpan<byte> _data;
    private int _pos;

    public VarintReader(ReadOnlySpan<byte> data) { _data = data; _pos = 0; }

    public readonly int Position => _pos;
    internal int PositionRw { readonly get => _pos; set => _pos = value; }
    internal readonly ReadOnlySpan<byte> Span => _data;
    public readonly bool End => _pos >= _data.Length;
    public readonly int Remaining => _data.Length - _pos;

    /// <summary>
    /// A length or element count. Every element takes at least one byte, so a count larger than the bytes left can only be
    /// damaged data: it is rejected as a <see cref="FormatException"/> before anything is allocated for it.
    /// </summary>
    public int Count()
    {
        ulong n = UVar();
        if (n > (ulong)Remaining) throw new FormatException("Invalid count.");
        return (int)n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Byte()
    {
        if (_pos >= _data.Length) throw new FormatException("Unexpected end of data.");
        return _data[_pos++];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong UVar()
    {
        int pos = _pos;
        if ((uint)pos >= (uint)_data.Length) ThrowEof();
        byte b0 = _data[pos];
        if (b0 < 0x80) { _pos = pos + 1; return b0; }
        if ((uint)(pos + 1) < (uint)_data.Length)
        {
            byte b1 = _data[pos + 1];
            if (b1 < 0x80)
            {
                _pos = pos + 2;
                return (uint)(b0 & 0x7F) | ((ulong)b1 << 7);
            }
        }
        _pos = pos + 1;
        return UVarSlow(b0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ulong UVarSlow(byte b0)
    {
        ulong result = (ulong)(b0 & 0x7F);
        int shift = 7;
        while (true)
        {
            byte b = Byte();
            if (shift == 63 && b > 1) throw new FormatException("Varint overflow.");
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
            if (shift > 63) throw new FormatException("Varint too long.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowEof() => throw new FormatException("Unexpected end of data.");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long SVar()
    {
        ulong v = UVar();
        return (long)(v >> 1) ^ -(long)(v & 1);
    }

    private ReadOnlySpan<byte> Take(int n)
    {
        if ((uint)n > (uint)(_data.Length - _pos)) throw new FormatException("Unexpected end of data.");
        var s = _data.Slice(_pos, n);
        _pos += n;
        return s;
    }

    public ReadOnlySpan<byte> Bytes(int n) => Take(n);
    public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public float Single() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));

    public string String()
    {
        int n = Count();
        return n == 0 ? string.Empty : Encoding.UTF8.GetString(Take(n));
    }

    internal string FontString()
    {
        int n = Count();
        if (n == 0) return string.Empty;
        var span = Take(n);
        if (n == 8 && span.SequenceEqual("Segoe UI"u8)) return "Segoe UI";
        return Encoding.UTF8.GetString(span);
    }
}
