using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Rendering;

namespace Nib.Core.Export;

/// <summary>
/// Minimal PDF 1.7 writer: objects, Flate-compressed streams, transparency groups, outlines, xref.
/// Purpose-built for vector ink: every stroke becomes filled path geometry (no rasterization), with
/// knockout groups and Multiply blending for pencil and highlighter so translucent ink never stacks.
/// </summary>
public sealed class PdfDocumentBuilder : IDisposable
{
    private readonly Stream _out;
    private readonly bool _ownsStream;
    private readonly List<long> _offsets = new() { 0 };
    private long _pos;
    private readonly int _catalogId, _pagesId, _infoId;
    private readonly List<int> _pageIds = new();
    private readonly List<(string Title, int PageIndex)> _outlines = new();
    private readonly string _title;
    private readonly MemoryStream _compressBuf = new(16384);
    private readonly PdfContent _xobjNames = new(4096, pooled: true);
    private readonly PdfContent _gsBuf = new(2048, pooled: true);
    private readonly PdfContent _hdrBuf = new(4096, pooled: true);
    /// <summary>
    /// Form XObject dictionary entries. Must NOT be <see cref="_hdrBuf"/>: WriteStream resets _hdrBuf and writes "&lt;&lt; "
    /// into it before copying the entries, so passing a span of _hdrBuf overwrote the entries' first bytes and every
    /// knockout group (highlighter / translucent multi-run strokes) came out as "&lt;&lt; &lt;&lt; pe /XObject …".
    /// </summary>
    private readonly PdfContent _formDictBuf = new(512, pooled: true);
    internal readonly PdfContent SharedPageContent = new(65536, pooled: true);
    internal readonly PdfContent SharedStrokeContent = new(16384, pooled: true);
    internal readonly PdfContent SharedFormsSlab = new(65536, pooled: true);
    private bool _finished;

    private readonly Dictionary<string, int> _images = new();

    public int PageCount => _pageIds.Count;

    /// <summary>Writes a picture once, however many pages show it, and returns its object id.</summary>
    internal int AddImage(string key, ExportImage image)
    {
        if (_images.TryGetValue(key, out int known)) return known;
        int id = Reserve(), mask = 0;
        int count = image.Width * image.Height;
        if (image.Jpeg is null && image.HasAlpha)
        {
            mask = Reserve();
            var a = new byte[count];
            for (int i = 0; i < count; i++) a[i] = image.Bgra[i * 4 + 3];
            WriteStream(mask, Encoding.ASCII.GetBytes($"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} /ColorSpace /DeviceGray /BitsPerComponent 8"), a);
        }
        string dict = $"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Interpolate true"
            + (mask != 0 ? $" /SMask {mask} 0 R" : "");
        if (image.Jpeg is { } jpeg)
        {
            BeginObject(id);
            WriteAscii($"<< {dict} /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
            _out.Write(jpeg);
            _pos += jpeg.Length;
            WriteAscii("\nendstream\n"u8);
            EndObject();
        }
        else
        {
            var rgb = new byte[count * 3];
            for (int i = 0, o = 0; i < count; i++)
            {
                rgb[o++] = image.Bgra[i * 4 + 2]; rgb[o++] = image.Bgra[i * 4 + 1]; rgb[o++] = image.Bgra[i * 4];
            }
            WriteStream(id, Encoding.ASCII.GetBytes(dict), rgb);
        }
        _images[key] = id;
        return id;
    }

    public PdfDocumentBuilder(Stream output, string title, bool ownsStream = false)
    {
        _out = output;
        _ownsStream = ownsStream;
        _title = title;
        WriteAscii("%PDF-1.7\n%âãÏÓ\n");
        _catalogId = Reserve();
        _pagesId = Reserve();
        _infoId = Reserve();
    }

    public int Reserve()
    {
        _offsets.Add(-1);
        return _offsets.Count - 1;
    }

    /// <summary>Starts a page of the given size in PDF points (1/72 inch).</summary>
    public PdfPageCanvas BeginPage(float widthPt, float heightPt) => new(this, widthPt, heightPt);

    internal void EndPage(PdfPageCanvas page)
    {
        // Form XObjects (knockout groups) first.
        _xobjNames.Reset();
        var slab = page.FormsSlab;
        var forms = page.Forms;
        for (int i = 0; i < forms.Count; i++)
        {
            var form = forms[i];
            int id = Reserve();
            _formDictBuf.Reset();
            _formDictBuf.Raw("/Type /XObject /Subtype /Form /BBox ["u8)
                .Num(form.BBox.Left).Num(form.BBox.Top).Num(form.BBox.Right).NumNoSpace(form.BBox.Bottom)
                .Raw("] /Group << /S /Transparency /K true /I true >> /Resources << >>"u8);
            WriteStream(id, _formDictBuf.WrittenSpan, slab.Slice(form.Offset, form.Length));
            _xobjNames.Raw("/Fm"u8).Int(form.Index).Raw(" "u8).Int(id).Raw(" 0 R "u8);
        }
        foreach (int image in page.ImageIds) _xobjNames.Raw("/Im"u8).Int(image).Raw(" "u8).Int(image).Raw(" 0 R "u8);
        _gsBuf.Reset();
        var gstates = page.GStates;
        for (int i = 0; i < gstates.Count; i++)
        {
            var (idx, alpha, multiply) = gstates[i];
            _gsBuf.Raw("/GS"u8).Int(idx).Raw(" << /Type /ExtGState /ca "u8).Num(alpha).Raw("/CA "u8).NumNoSpace(alpha);
            if (multiply) _gsBuf.Raw(" /BM /Multiply"u8);
            _gsBuf.Raw(" >> "u8);
        }
        int contentId = Reserve();
        WriteStream(contentId, ReadOnlySpan<byte>.Empty, page.Content.WrittenSpan);

        int pageId = Reserve();
        BeginObject(pageId);
        _hdrBuf.Reset();
        _hdrBuf.Raw("<< /Type /Page /Parent "u8).Int(_pagesId).Raw(" 0 R /MediaBox [0 0 "u8)
            .Num(page.WidthPt).NumNoSpace(page.HeightPt)
            .Raw("] /Resources << "u8);
        if (_gsBuf.Length > 0) _hdrBuf.Raw("/ExtGState << "u8).Raw(_gsBuf.WrittenSpan).Raw(">> "u8);
        if (_xobjNames.Length > 0) _hdrBuf.Raw("/XObject << "u8).Raw(_xobjNames.WrittenSpan).Raw(">> "u8);
        _hdrBuf.Raw(">> /Contents "u8).Int(contentId)
            .Raw(" 0 R /Group << /S /Transparency /CS /DeviceRGB >> >>\n"u8);
        WriteAscii(_hdrBuf.WrittenSpan);
        EndObject();
        _pageIds.Add(pageId);
    }

    public void AddOutline(string title, int pageIndex) => _outlines.Add((title, pageIndex));

    public void Finish()
    {
        if (_finished) return;
        _finished = true;

        int outlinesId = 0;
        if (_outlines.Count > 0 && _pageIds.Count > 0)
        {
            outlinesId = Reserve();
            var itemIds = new int[_outlines.Count];
            for (int i = 0; i < itemIds.Length; i++) itemIds[i] = Reserve();
            for (int i = 0; i < itemIds.Length; i++)
            {
                var (title, pageIndex) = _outlines[i];
                int target = _pageIds[Math.Clamp(pageIndex, 0, _pageIds.Count - 1)];
                var sb = new StringBuilder();
                sb.Append($"<< /Title {TextString(title)} /Parent {outlinesId} 0 R /Dest [{target} 0 R /XYZ null null null]");
                if (i > 0) sb.Append($" /Prev {itemIds[i - 1]} 0 R");
                if (i < itemIds.Length - 1) sb.Append($" /Next {itemIds[i + 1]} 0 R");
                sb.Append(" >>\n");
                BeginObject(itemIds[i]);
                WriteAscii(sb.ToString());
                EndObject();
            }
            BeginObject(outlinesId);
            WriteAscii($"<< /Type /Outlines /First {itemIds[0]} 0 R /Last {itemIds[^1]} 0 R /Count {itemIds.Length} >>\n");
            EndObject();
        }

        BeginObject(_pagesId);
        var kids = new StringBuilder();
        foreach (var id in _pageIds) kids.Append(id).Append(" 0 R ");
        WriteAscii($"<< /Type /Pages /Kids [{kids}] /Count {_pageIds.Count} >>\n");
        EndObject();

        BeginObject(_catalogId);
        WriteAscii(outlinesId != 0
            ? $"<< /Type /Catalog /Pages {_pagesId} 0 R /Outlines {outlinesId} 0 R /PageMode /UseOutlines >>\n"
            : $"<< /Type /Catalog /Pages {_pagesId} 0 R >>\n");
        EndObject();

        BeginObject(_infoId);
        string date = DateTimeOffset.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        WriteAscii($"<< /Title {TextString(_title)} /Producer (Nib) /Creator (Nib) /CreationDate (D:{date}) >>\n");
        EndObject();

        long xref = _pos;
        var x = new StringBuilder();
        x.Append("xref\n0 ").Append(_offsets.Count).Append('\n');
        x.Append("0000000000 65535 f \n");
        for (int i = 1; i < _offsets.Count; i++)
        {
            long off = _offsets[i];
            if (off < 0) x.Append("0000000000 65535 f \n");
            else x.Append(off.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }
        x.Append($"trailer\n<< /Size {_offsets.Count} /Root {_catalogId} 0 R /Info {_infoId} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        WriteAscii(x.ToString());
        _out.Flush();
    }

    private void BeginObject(int id)
    {
        _offsets[id] = _pos;
        Span<byte> buf = stackalloc byte[24];
        int p = WriteInt(buf, id);
        " 0 obj\n"u8.CopyTo(buf[p..]);
        WriteAscii(buf[..(p + 7)]);
    }

    private static int WriteInt(Span<byte> dst, long v)
    {
        v.TryFormat(dst, out int n, default, CultureInfo.InvariantCulture);
        return n;
    }

    private void EndObject() => WriteAscii("endobj\n"u8);

    private void WriteStream(int id, ReadOnlySpan<byte> dictEntries, ReadOnlySpan<byte> data)
    {
        BeginObject(id);
        _hdrBuf.Reset();
        if (data.Length < 512)
        {
            _hdrBuf.Raw("<< "u8);
            if (dictEntries.Length > 0) _hdrBuf.Raw(dictEntries).Raw(" "u8);
            _hdrBuf.Raw("/Length "u8).Int(data.Length).Raw(" >>\nstream\n"u8);
            WriteAscii(_hdrBuf.WrittenSpan);
            _out.Write(data);
            _pos += data.Length;
            WriteAscii("\nendstream\n"u8);
            EndObject();
            return;
        }
        _compressBuf.SetLength(0);
        using (var z = new ZLibStream(_compressBuf, CompressionLevel.Fastest, leaveOpen: true)) z.Write(data);
        int compLen = (int)_compressBuf.Length;
        _hdrBuf.Raw("<< "u8);
        if (dictEntries.Length > 0) _hdrBuf.Raw(dictEntries).Raw(" "u8);
        _hdrBuf.Raw("/Length "u8).Int(compLen).Raw(" /Filter /FlateDecode >>\nstream\n"u8);
        WriteAscii(_hdrBuf.WrittenSpan);
        _out.Write(_compressBuf.GetBuffer().AsSpan(0, compLen));
        _pos += compLen;
        WriteAscii("\nendstream\n"u8);
        EndObject();
    }

    private void WriteAscii(string s)
    {
        int n = s.Length;
        if (n <= 256)
        {
            Span<byte> buf = stackalloc byte[n];
            Encoding.Latin1.GetBytes(s, buf);
            _out.Write(buf);
            _pos += n;
            return;
        }
        var bytes = Encoding.Latin1.GetBytes(s);
        _out.Write(bytes);
        _pos += bytes.Length;
    }

    private void WriteAscii(ReadOnlySpan<byte> bytes)
    {
        _out.Write(bytes);
        _pos += bytes.Length;
    }

    /// <summary>PDF text string: ASCII literal when possible, else UTF-16BE hex with BOM.</summary>
    internal static string TextString(string? s)
    {
        s ??= string.Empty;
        bool ascii = true;
        foreach (char c in s) if (c < 32 || c > 126) { ascii = false; break; }
        if (ascii) return "(" + s.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)") + ")";
        var sb = new StringBuilder("<FEFF");
        foreach (char c in s) sb.Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
        return sb.Append('>').ToString();
    }

    public void Dispose()
    {
        _xobjNames.Dispose();
        _gsBuf.Dispose();
        _hdrBuf.Dispose();
        _formDictBuf.Dispose();
        SharedPageContent.Dispose();
        SharedStrokeContent.Dispose();
        SharedFormsSlab.Dispose();
        _compressBuf.Dispose();
        if (_ownsStream) _out.Dispose();
    }
}

/// <summary>Byte buffer for content streams with compact invariant number formatting.</summary>
public sealed class PdfContent : IDisposable
{
    private byte[] _buf;
    private int _len;
    private readonly bool _pooled;

    public PdfContent(int capacity = 8192) => _buf = new byte[capacity];

    internal PdfContent(int capacity, bool pooled)
    {
        _pooled = pooled;
        _buf = pooled ? ArrayPool<byte>.Shared.Rent(capacity) : new byte[capacity];
    }

    public PdfContent(ReadOnlySpan<byte> initial)
    {
        _buf = initial.ToArray();
        _len = _buf.Length;
    }

    public ReadOnlySpan<byte> WrittenSpan => _buf.AsSpan(0, _len);
    public ReadOnlySpan<byte> Slice(int offset, int length) => _buf.AsSpan(offset, length);
    public int Length => _len;
    public void Reset() => _len = 0;

    public void Dispose()
    {
        if (_pooled && _buf.Length > 0)
        {
            var b = _buf;
            _buf = Array.Empty<byte>();
            _len = 0;
            ArrayPool<byte>.Shared.Return(b);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Ensure(int n)
    {
        if (_len + n > _buf.Length) Grow(n);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int n)
    {
        int newSize = Math.Max(_buf.Length * 2, _len + n);
        if (!_pooled)
        {
            Array.Resize(ref _buf, newSize);
            return;
        }
        var next = ArrayPool<byte>.Shared.Rent(newSize);
        Buffer.BlockCopy(_buf, 0, next, 0, _len);
        ArrayPool<byte>.Shared.Return(_buf);
        _buf = next;
    }

    public PdfContent Int(int v)
    {
        Ensure(16);
        v.TryFormat(_buf.AsSpan(_len), out int n, default, CultureInfo.InvariantCulture);
        _len += n;
        return this;
    }

    public PdfContent NumNoSpace(float v)
    {
        Num(v);
        if (_len > 0 && _buf[_len - 1] == (byte)' ') _len--;
        return this;
    }

    public PdfContent Num(float v)
    {
        Ensure(32);
        if (!float.IsFinite(v))
        {
            _buf[_len++] = (byte)'0';
            _buf[_len++] = (byte)' ';
            return this;
        }
        float abs = MathF.Abs(v);
        if (abs < 0.0005f)
        {
            _buf[_len++] = (byte)'0';
            _buf[_len++] = (byte)' ';
            return this;
        }
        if (abs < 1_000_000f)
        {
            uint scaled = (uint)(abs * 1000.0 + 0.5);
            if (scaled == 0)
            {
                _buf[_len++] = (byte)'0';
                _buf[_len++] = (byte)' ';
                return this;
            }
            int pos = _len;
            byte[] b = _buf;
            if (v < 0f) b[pos++] = (byte)'-';
            uint intPart = scaled / 1000u;
            uint frac = scaled - intPart * 1000u;
            if (intPart == 0)
            {
                b[pos++] = (byte)'0';
            }
            else
            {
                int start = pos;
                while (intPart > 0)
                {
                    uint q = intPart / 10u;
                    b[pos++] = (byte)('0' + (int)(intPart - q * 10u));
                    intPart = q;
                }
                int lo = start, hi = pos - 1;
                while (lo < hi) { (b[lo], b[hi]) = (b[hi], b[lo]); lo++; hi--; }
            }
            if (frac != 0)
            {
                b[pos++] = (byte)'.';
                uint d1 = frac / 100u;
                uint rem = frac - d1 * 100u;
                uint d2 = rem / 10u;
                uint d3 = rem - d2 * 10u;
                b[pos++] = (byte)('0' + (int)d1);
                if (d2 != 0 || d3 != 0)
                {
                    b[pos++] = (byte)('0' + (int)d2);
                    if (d3 != 0) b[pos++] = (byte)('0' + (int)d3);
                }
            }
            b[pos++] = (byte)' ';
            _len = pos;
            return this;
        }
        if (!v.TryFormat(_buf.AsSpan(_len), out int n, "0.###", CultureInfo.InvariantCulture))
        {
            _buf[_len++] = (byte)'0';
        }
        else
        {
            _len += n;
        }
        _buf[_len++] = (byte)' ';
        return this;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public PdfContent Op(byte op)
    {
        Ensure(2);
        _buf[_len] = op;
        _buf[_len + 1] = (byte)'\n';
        _len += 2;
        return this;
    }

    public PdfContent Op(string op)
    {
        Ensure(op.Length + 1);
        for (int i = 0; i < op.Length; i++) _buf[_len++] = (byte)op[i];
        _buf[_len++] = (byte)'\n';
        return this;
    }

    public PdfContent Raw(string s)
    {
        Ensure(s.Length);
        for (int i = 0; i < s.Length; i++) _buf[_len++] = (byte)s[i];
        return this;
    }

    public PdfContent Raw(ReadOnlySpan<byte> bytes)
    {
        Ensure(bytes.Length);
        bytes.CopyTo(_buf.AsSpan(_len));
        _len += bytes.Length;
        return this;
    }
}

/// <summary>
/// Drawing surface for one PDF page. Implements the shared drawing contracts so the same code paths
/// that feed the screen renderer (backgrounds, stroke geometry, tag glyphs) produce the PDF.
/// Coordinates are page units, y down, once <see cref="SetPageTransform"/> has been called.
/// </summary>
public sealed class PdfPageCanvas : IPathSink, IStrokeRunSink, IBackgroundSink, IShapeCanvas
{
    private const float Kappa = 0.5522847498f;
    private static readonly byte[][] s_normBytes = BuildNormBytes();

    private static byte[][] BuildNormBytes()
    {
        var t = new byte[256][];
        for (int i = 0; i < 256; i++)
            t[i] = Encoding.ASCII.GetBytes((i / 255f).ToString("0.###", CultureInfo.InvariantCulture) + " ");
        return t;
    }

    private readonly PdfDocumentBuilder _doc;
    private PdfContent _target;
    private readonly PdfContent _page;
    private readonly PdfContent _strokeBuf;
    internal readonly PdfContent FormsSlab;
    private readonly Dictionary<(float, bool), byte[]> _gstateTokens = new();
    private RectF _groupBounds;
    private float _curX, _curY, _startX, _startY;
    private bool _inMultiplyRun;
    private bool _inTranslucent;
    private int _strokeRuns;
    private bool _inAlphaFill;

    internal readonly List<(int Index, float Alpha, bool Multiply)> GStates = new();
    internal readonly List<(int Index, RectF BBox, int Offset, int Length)> Forms = new();

    public float WidthPt { get; }
    public float HeightPt { get; }
    internal PdfContent Content => _page;

    internal PdfPageCanvas(PdfDocumentBuilder doc, float widthPt, float heightPt)
    {
        _doc = doc;
        WidthPt = widthPt;
        HeightPt = heightPt;
        _page = doc.SharedPageContent;
        _page.Reset();
        _strokeBuf = doc.SharedStrokeContent;
        _strokeBuf.Reset();
        FormsSlab = doc.SharedFormsSlab;
        FormsSlab.Reset();
        _target = _page;
    }

    /// <summary>
    /// Sets the mapping from page units to PDF space: page point (originX, originY) lands at the page's
    /// top-left plus (offsetPtX, offsetPtY), scaled by <paramref name="scale"/>; y is flipped to point down.
    /// </summary>
    public void SetPageTransform(float originX, float originY, float scale, float offsetPtX = 0, float offsetPtY = 0)
    {
        float k = PageUnits.PdfPointsPerUnit * scale;
        _page.Num(k).Num(0).Num(0).Num(-k).Num(offsetPtX - originX * k).Num(HeightPt - offsetPtY + originY * k).Op("cm");
    }

    public void Save() => _target.Op((byte)'q');
    public void Restore() => _target.Op((byte)'Q');

    public void ClipRect(RectF r) => _target.Num(r.Left).Num(r.Top).Num(r.Width).Num(r.Height).Op("re W n");

    internal readonly HashSet<int> ImageIds = new();

    /// <summary>Draws the visible part of a picture into its (turned) frame.</summary>
    public void DrawImage(Nib.Core.Model.ImageItem item, ExportImage data)
    {
        int id = _doc.AddImage(item.AssetId + "#" + item.PageIndex.ToString(CultureInfo.InvariantCulture), data);
        ImageIds.Add(id);
        Save();
        var m = item.RotationMatrix;
        if (!m.IsIdentity) Matrix(m.M11, m.M12, m.M21, m.M22, m.M31, m.M32);
        ClipRect(item.Frame);
        // The whole picture, placed so that its visible part fills the frame. Image space runs upwards, page space downwards.
        float w = item.Frame.Width / item.Crop.Width, h = item.Frame.Height / item.Crop.Height;
        float x = item.Frame.Left - item.Crop.Left * w, y = item.Frame.Top - item.Crop.Top * h;
        Matrix(w, 0, 0, -h, x, y + h);
        _target.Raw("/Im"u8).Int(id).Raw(" Do\n"u8);
        Restore();
    }

    private void Matrix(float a, float b, float c, float d, float e, float f)
    {
        // Rotations need more than the three decimals coordinates get.
        _target.Raw(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{a:0.######} {b:0.######} {c:0.######} {d:0.######} {e:0.###} {f:0.###} cm\n")));
    }

    public void Finish() => _doc.EndPage(this);

    // ---- colors and graphics states ----

    private void SetFill(uint c) =>
        _target.Raw(s_normBytes[ColorUtil.R(c)]).Raw(s_normBytes[ColorUtil.G(c)]).Raw(s_normBytes[ColorUtil.B(c)]).Op("rg");

    private void SetStroke(uint c) =>
        _target.Raw(s_normBytes[ColorUtil.R(c)]).Raw(s_normBytes[ColorUtil.G(c)]).Raw(s_normBytes[ColorUtil.B(c)]).Op("RG");

    private byte[] GStateToken(float alpha, bool multiply)
    {
        alpha = MathF.Round(alpha * 100) / 100f;
        if (!_gstateTokens.TryGetValue((alpha, multiply), out var token))
        {
            int idx = _gstateTokens.Count;
            token = Encoding.ASCII.GetBytes("/GS" + idx + " ");
            _gstateTokens[(alpha, multiply)] = token;
            GStates.Add((idx, alpha, multiply));
        }
        return token;
    }

    // ---- IPathSink (stroke geometry: all figures same orientation, filled non-zero) ----

    public void BeginFigure(float x, float y) { _target.Num(x).Num(y).Op((byte)'m'); _startX = _curX = x; _startY = _curY = y; }
    public void LineTo(float x, float y) { _target.Num(x).Num(y).Op((byte)'l'); _curX = x; _curY = y; }
    public void EndFigure() { _target.Op((byte)'h'); _curX = _startX; _curY = _startY; }

    public void AddCircle(float cx, float cy, float r)
    {
        // Four cubic arcs with increasing angle (matches the polygon orientation).
        float k = r * Kappa;
        _target.Num(cx + r).Num(cy).Op((byte)'m');
        _target.Num(cx + r).Num(cy + k).Num(cx + k).Num(cy + r).Num(cx).Num(cy + r).Op((byte)'c');
        _target.Num(cx - k).Num(cy + r).Num(cx - r).Num(cy + k).Num(cx - r).Num(cy).Op((byte)'c');
        _target.Num(cx - r).Num(cy - k).Num(cx - k).Num(cy - r).Num(cx).Num(cy - r).Op((byte)'c');
        _target.Num(cx + k).Num(cy - r).Num(cx + r).Num(cy - k).Num(cx + r).Num(cy).Op((byte)'c');
        _target.Op((byte)'h');
    }

    // ---- general paths (glyph outlines) ----

    public void MoveTo(float x, float y) => BeginFigure(x, y);

    public void CubicTo(float x1, float y1, float x2, float y2, float x3, float y3)
    {
        _target.Num(x1).Num(y1).Num(x2).Num(y2).Num(x3).Num(y3).Op((byte)'c');
        _curX = x3; _curY = y3;
    }

    public void QuadTo(float x1, float y1, float x2, float y2)
    {
        // Exact quadratic → cubic elevation.
        float c1x = _curX + 2f / 3f * (x1 - _curX), c1y = _curY + 2f / 3f * (y1 - _curY);
        float c2x = x2 + 2f / 3f * (x1 - x2), c2y = y2 + 2f / 3f * (y1 - y2);
        CubicTo(c1x, c1y, c2x, c2y, x2, y2);
    }

    public void ClosePath() => EndFigure();

    /// <summary>Starts a filled path: call path methods, then <see cref="EndFill"/>.</summary>
    public void BeginFill(uint color)
    {
        byte a = ColorUtil.A(color);
        _inAlphaFill = a < 255;
        if (_inAlphaFill) _target.Op((byte)'q').Raw(GStateToken(a / 255f, false)).Op("gs");
        SetFill(color);
    }

    public void EndFill(bool evenOdd = false)
    {
        if (evenOdd) _target.Op("f*"); else _target.Op((byte)'f');
        if (_inAlphaFill) { _target.Op((byte)'Q'); _inAlphaFill = false; }
    }

    // ---- IStrokeRunSink ----

    /// <summary>
    /// Collects a translucent stroke in a single geometry pass: a 1-run stroke writes inline with Multiply,
    /// while multi-run strokes wrap into a knockout transparency group XObject so overlapping runs never darken each other.
    /// </summary>
    public void BeginTranslucentStroke(RectF bounds)
    {
        _strokeBuf.Reset();
        _strokeRuns = 0;
        _groupBounds = bounds;
        _inTranslucent = true;
        _target = _strokeBuf;
    }

    public void EndTranslucentStroke()
    {
        if (!_inTranslucent) return;
        _inTranslucent = false;
        _target = _page;
        if (_strokeRuns == 0 || _strokeBuf.Length == 0) return;
        if (_strokeRuns == 1)
        {
            _page.Op((byte)'q').Raw(GStateToken(1f, true)).Op("gs").Raw(_strokeBuf.WrittenSpan).Op((byte)'Q');
            return;
        }
        int formIdx = Forms.Count;
        int offset = FormsSlab.Length;
        int length = _strokeBuf.Length;
        FormsSlab.Raw(_strokeBuf.WrittenSpan);
        Forms.Add((formIdx, _groupBounds, offset, length));
        _page.Op((byte)'q').Raw(GStateToken(1f, true)).Op("gs").Raw("/Fm"u8).Int(formIdx).Raw(" Do\n"u8).Op((byte)'Q');
    }

    public IPathSink BeginRun(in StrokeRun run)
    {
        if (_inTranslucent)
        {
            _strokeRuns++;
            _inMultiplyRun = false;
        }
        else
        {
            _inMultiplyRun = run.Multiply;
            if (_inMultiplyRun) _target.Op((byte)'q').Raw(GStateToken(1f, true)).Op("gs");
        }
        SetFill(run.FillColor);
        return this;
    }

    public void EndRun()
    {
        _target.Op((byte)'f');
        if (_inMultiplyRun) _target.Op((byte)'Q');
        _inMultiplyRun = false;
    }

    internal void WriteRawStrokeRun(uint fillColor, bool multiply, ReadOnlySpan<byte> pathBytes)
    {
        if (_inTranslucent)
        {
            _strokeRuns++;
            _inMultiplyRun = false;
        }
        else
        {
            _inMultiplyRun = multiply;
            if (_inMultiplyRun) _target.Op((byte)'q').Raw(GStateToken(1f, true)).Op("gs");
        }
        SetFill(fillColor);
        _target.Raw(pathBytes);
        _target.Op((byte)'f');
        if (_inMultiplyRun) _target.Op((byte)'Q');
        _inMultiplyRun = false;
    }

    // ---- IBackgroundSink ----

    private bool BeginAlpha(uint color)
    {
        byte a = ColorUtil.A(color);
        if (a >= 255) return false;
        _target.Op("q").Raw(GStateToken(a / 255f, false)).Op("gs");
        return true;
    }

    public void FillRect(RectF r, uint color)
    {
        bool alpha = BeginAlpha(color);
        SetFill(color);
        _target.Num(r.Left).Num(r.Top).Num(r.Width).Num(r.Height).Op("re f");
        if (alpha) _target.Op("Q");
    }

    public void Line(float x0, float y0, float x1, float y1, float width, uint color)
    {
        bool alpha = BeginAlpha(color);
        SetStroke(color);
        _target.Num(width).Op("w").Op("0 J").Num(x0).Num(y0).Op("m").Num(x1).Num(y1).Op("l S");
        if (alpha) _target.Op("Q");
    }

    public void Dot(float cx, float cy, float radius, uint color)
    {
        bool alpha = BeginAlpha(color);
        SetFill(color);
        AddCircle(cx, cy, radius);
        _target.Op("f");
        if (alpha) _target.Op("Q");
    }

    // ---- IShapeCanvas (tag glyphs) ----

    public void FillPolygon(ReadOnlySpan<Vector2> pts, uint color)
    {
        if (pts.Length < 3) return;
        bool alpha = BeginAlpha(color);
        SetFill(color);
        _target.Num(pts[0].X).Num(pts[0].Y).Op("m");
        for (int i = 1; i < pts.Length; i++) _target.Num(pts[i].X).Num(pts[i].Y).Op("l");
        _target.Op("h f");
        if (alpha) _target.Op("Q");
    }

    public void FillCircle(float cx, float cy, float r, uint color) => Dot(cx, cy, r, color);

    public void StrokePolyline(ReadOnlySpan<Vector2> pts, bool closed, float width, uint color)
    {
        if (pts.Length < 2) return;
        bool alpha = BeginAlpha(color);
        SetStroke(color);
        _target.Num(width).Op("w").Op("1 J 1 j");
        _target.Num(pts[0].X).Num(pts[0].Y).Op("m");
        for (int i = 1; i < pts.Length; i++) _target.Num(pts[i].X).Num(pts[i].Y).Op("l");
        _target.Op(closed ? "h S" : "S");
        if (alpha) _target.Op("Q");
    }
}
