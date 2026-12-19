using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Rendering;

namespace Nib.Core.Export;

/// <summary>
/// Exports a page sheet as a standalone SVG: the same vector geometry as the PDF export (so ink looks identical at any
/// zoom), paper patterns, and text as outlines. Translucent inks (pencil, marker, highlighter, watercolor) use the
/// "darken" blend so overlaps never stack, exactly like on screen.
/// </summary>
public static class SvgExporter
{
    [ThreadStatic] private static StrokeGeometryBuilder? t_builder;

    /// <summary>Writes one sheet (see <see cref="PdfExporter.Paginate"/>) as an SVG document.</summary>
    public static void WriteSheet(ExportPage page, PdfExporter.Sheet sheet, bool includeBackground, ITextOutliner? text, TextWriter output, string? title = null, IExportImages? images = null)
    {
        float k = PageUnits.PdfPointsPerUnit * sheet.Scale;
        float originX = sheet.Origin.Left - sheet.MarginUnits, originY = sheet.Origin.Top - sheet.MarginUnits;
        float viewW = sheet.WidthPt / k, viewH = sheet.HeightPt / k;
        float pxW = sheet.WidthPt / PageUnits.PdfPointsPerUnit * 1f, pxH = sheet.HeightPt / PageUnits.PdfPointsPerUnit * 1f;

        using var c = new SvgCanvas(output);
        output.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        output.Write(string.Create(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{Num(pxW)}\" height=\"{Num(pxH)}\" viewBox=\"{Num(originX)} {Num(originY)} {Num(viewW)} {Num(viewH)}\" style=\"isolation:isolate\">\n"));
        if (!string.IsNullOrWhiteSpace(title)) output.Write($"<title>{Escape(title)}</title>\n");
        output.Write(string.Create(CultureInfo.InvariantCulture,
            $"<defs><clipPath id=\"sheet\"><rect x=\"{Num(sheet.Origin.Left)}\" y=\"{Num(sheet.Origin.Top)}\" width=\"{Num(sheet.Origin.Width)}\" height=\"{Num(sheet.Origin.Height)}\"/></clipPath></defs>\n"));
        if (includeBackground)
            output.Write(string.Create(CultureInfo.InvariantCulture,
                $"<rect x=\"{Num(sheet.Origin.Left)}\" y=\"{Num(sheet.Origin.Top)}\" width=\"{Num(sheet.Origin.Width)}\" height=\"{Num(sheet.Origin.Height)}\" fill=\"#FFFFFF\" clip-path=\"url(#sheet)\"/>\n"));
        output.Write("<g clip-path=\"url(#sheet)\">\n");

        if (includeBackground) BackgroundPattern.Emit(page.Layout, sheet.Origin, 1f, c);

        var builder = t_builder ??= new StrokeGeometryBuilder();
        new PaintOrder().Paint(page.Layout, page.Strokes, page.Texts, page.Images, new Painter(sheet.Origin, c, builder, text, images));

        c.Flush();
        output.Write("</g>\n</svg>\n");
    }

    private sealed class Painter(RectF region, SvgCanvas c, StrokeGeometryBuilder builder, ITextOutliner? text, IExportImages? images) : IPagePainter
    {
        public void Stroke(Stroke s)
        {
            if (s.Bounds.Intersects(region)) DrawStroke(s, c, builder);
        }

        public void Text(TextContainer t)
        {
            if (!t.Bounds.Intersects(region)) return;
            if (t.IsNote) c.FillRect(t.NoteRect, t.Paper);
            text?.Outline(t, c.Vector);
        }

        public void Image(ImageItem i)
        {
            if (i.Bounds.Intersects(region) && images?.Load(i) is { } data) c.Image(i, data);
        }
    }

    private static unsafe void DrawStroke(Stroke s, SvgCanvas c, StrokeGeometryBuilder builder)
    {
        c.BeginStroke();
        if (!s.IsFill && Native.NibNative.IsAvailable)
        {
            var pts = s.Points;
            if (pts.Length > 0)
            {
                var curve = s.Dynamics.Curve;
                fixed (float* pLut = curve.DangerousGetLut())
                fixed (InkPoint* pPts = pts)
                {
                    var np = new Native.NibNative.NativePenParams
                    {
                        Kind = (byte)s.Kind,
                        Flags = (byte)s.Flags,
                        PressureEnabled = s.Dynamics.PressureEnabled ? (byte)1 : (byte)0,
                        Color = s.Color,
                        Width = s.Width,
                        MinWidthRatio = s.Dynamics.MinWidthRatio,
                        TiltSensitivity = s.Dynamics.TiltSensitivity,
                        SpeedSensitivity = s.Dynamics.SpeedSensitivity,
                        InputMin = curve.InputMin,
                        InvSpan = curve.InvSpan,
                        Lut = pLut,
                    };
                    var res = Native.NibNative.nib_build_stroke_svg(&np, pPts, pts.Length);
                    for (int r = 0; r < res.RunCount; r++)
                    {
                        ref readonly var run = ref res.Runs[r];
                        c.WriteRawStrokeRun(run.FillColor, run.Multiply != 0, new ReadOnlySpan<byte>(res.Bytes + run.ByteStart, (int)run.ByteLen));
                    }
                }
            }
        }
        else
        {
            builder.Build(s, c);
        }
        c.EndStroke();
    }

    private const string HexDigits = "0123456789ABCDEF";

    internal static string Num(float v) =>
        (!float.IsFinite(v) || MathF.Abs(v) < 0.0005f ? 0f : v).ToString("0.###", CultureInfo.InvariantCulture);

    internal static string Hex(uint argb) => "#" + (argb & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);

    internal static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c < 0x20 && c is not ('\t' or '\n' or '\r')) continue; // strip XML 1.0 illegal control characters
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Collects and streams SVG markup for everything drawn on a sheet.</summary>
    internal sealed class SvgCanvas : IPathSink, IStrokeRunSink, IBackgroundSink, IShapeCanvas, IDisposable
    {
        private readonly TextWriter _output;
        private char[] _buf;
        private int _len;
        private StrokeRun _run;
        private bool _inRun;
        private bool _hasPathData;
        public IVectorTarget Vector { get; }

        public SvgCanvas(TextWriter output)
        {
            _output = output;
            _buf = ArrayPool<char>.Shared.Rent(65536);
            Vector = new VectorTarget(this);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Ensure(int needed)
        {
            if (_len + needed <= _buf.Length) return;
            FlushOrGrow(needed);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FlushOrGrow(int needed)
        {
            if (_len > 0) Flush();
            if (needed > _buf.Length)
            {
                var next = ArrayPool<char>.Shared.Rent(Math.Max(_buf.Length * 2, needed));
                ArrayPool<char>.Shared.Return(_buf);
                _buf = next;
            }
        }

        private void FlushIfLarge()
        {
            if (_len >= 48 * 1024) Flush();
        }

        public void Flush()
        {
            if (_len == 0) return;
            _output.Write(_buf, 0, _len);
            _len = 0;
        }

        public void Dispose()
        {
            Flush();
            var b = _buf;
            if (b.Length > 0)
            {
                _buf = Array.Empty<char>();
                ArrayPool<char>.Shared.Return(b);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Ch(char c) { Ensure(1); _buf[_len++] = c; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Str(string s)
        {
            int n = s.Length;
            Ensure(n);
            s.CopyTo(0, _buf, _len, n);
            _len += n;
        }

        private void Num(float v)
        {
            Ensure(32);
            if (!float.IsFinite(v)) { _buf[_len++] = '0'; return; }
            float abs = MathF.Abs(v);
            if (abs < 0.0005f) { _buf[_len++] = '0'; return; }
            if (abs < 1_000_000f)
            {
                uint scaled = (uint)(abs * 1000.0 + 0.5);
                if (scaled == 0) { _buf[_len++] = '0'; return; }
                int pos = _len;
                char[] b = _buf;
                if (v < 0f) b[pos++] = '-';
                uint intPart = scaled / 1000u;
                uint frac = scaled - intPart * 1000u;
                if (intPart == 0)
                {
                    b[pos++] = '0';
                }
                else
                {
                    int start = pos;
                    while (intPart > 0)
                    {
                        uint q = intPart / 10u;
                        b[pos++] = (char)('0' + (int)(intPart - q * 10u));
                        intPart = q;
                    }
                    int lo = start, hi = pos - 1;
                    while (lo < hi) { (b[lo], b[hi]) = (b[hi], b[lo]); lo++; hi--; }
                }
                if (frac != 0)
                {
                    b[pos++] = '.';
                    uint d1 = frac / 100u;
                    uint rem = frac - d1 * 100u;
                    uint d2 = rem / 10u;
                    uint d3 = rem - d2 * 10u;
                    b[pos++] = (char)('0' + (int)d1);
                    if (d2 != 0 || d3 != 0)
                    {
                        b[pos++] = (char)('0' + (int)d2);
                        if (d3 != 0) b[pos++] = (char)('0' + (int)d3);
                    }
                }
                _len = pos;
                return;
            }
            if (v.TryFormat(_buf.AsSpan(_len), out int n, "0.###", CultureInfo.InvariantCulture)) _len += n;
            else Str(v.ToString("0.###", CultureInfo.InvariantCulture));
        }

        private void Hex(uint argb)
        {
            Ensure(7);
            _buf[_len++] = '#';
            for (int shift = 20; shift >= 0; shift -= 4)
                _buf[_len++] = HexDigits[(int)((argb >> shift) & 0xF)];
        }

        private void Opacity(uint argb, string kind)
        {
            Ch('"');
            uint a = argb >> 24;
            if (a < 255)
            {
                Ch(' '); Str(kind); Str("-opacity=\"");
                Num(a / 255f);
                Ch('"');
            }
        }

        // ---- strokes (IStrokeRunSink / IPathSink) ----

        public void BeginStroke() => Str("<g>\n");
        public void EndStroke() { Str("</g>\n"); FlushIfLarge(); }

        public IPathSink BeginRun(in StrokeRun run)
        {
            _run = run;
            _inRun = true;
            _hasPathData = false;
            return this;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsurePathOpen()
        {
            if (_hasPathData) return;
            _hasPathData = true;
            Str("<path d=\"");
        }

        public void EndRun()
        {
            if (!_inRun) return;
            _inRun = false;
            if (!_hasPathData) return;
            _hasPathData = false;
            Str("\" fill=\"");
            Hex(_run.FillColor);
            Ch('"');
            if (_run.Multiply) Str(" style=\"mix-blend-mode:darken\"");
            Str("/>\n");
            FlushIfLarge();
        }

        internal void WriteRawStrokeRun(uint fillColor, bool multiply, ReadOnlySpan<byte> pathAscii)
        {
            if (pathAscii.IsEmpty) return;
            Str("<path d=\"");
            Ensure(pathAscii.Length);
            Encoding.ASCII.GetChars(pathAscii, _buf.AsSpan(_len, pathAscii.Length));
            _len += pathAscii.Length;
            Str("\" fill=\"");
            Hex(fillColor);
            Ch('"');
            if (multiply) Str(" style=\"mix-blend-mode:darken\"");
            Str("/>\n");
            FlushIfLarge();
        }

        public void BeginFigure(float x, float y) { EnsurePathOpen(); Ensure(66); _buf[_len++] = 'M'; Num(x); Ch(' '); Num(y); }
        public void LineTo(float x, float y) { Ensure(66); _buf[_len++] = 'L'; Num(x); Ch(' '); Num(y); }
        public void EndFigure() => Ch('Z');

        public void AddCircle(float cx, float cy, float r)
        {
            EnsurePathOpen();
            // Two arcs with sweep flag 1 (increasing angle), the same orientation as the polygons, so the non-zero fill unions them.
            Ch('M'); Num(cx - r); Ch(' '); Num(cy);
            Ch('A'); Num(r); Ch(' '); Num(r); Str(" 0 1 1 "); Num(cx + r); Ch(' '); Num(cy);
            Ch('A'); Num(r); Ch(' '); Num(r); Str(" 0 1 1 "); Num(cx - r); Ch(' '); Num(cy);
            Ch('Z');
        }

        // ---- paper (IBackgroundSink) ----

        public void FillRect(RectF r, uint color)
        {
            Str("<rect x=\""); Num(r.Left); Str("\" y=\""); Num(r.Top);
            Str("\" width=\""); Num(r.Width); Str("\" height=\""); Num(r.Height);
            Str("\" fill=\""); Hex(color); Opacity(color, "fill"); Str("/>\n");
            FlushIfLarge();
        }

        public void Line(float x0, float y0, float x1, float y1, float width, uint color)
        {
            Str("<line x1=\""); Num(x0); Str("\" y1=\""); Num(y0);
            Str("\" x2=\""); Num(x1); Str("\" y2=\""); Num(y1);
            Str("\" stroke=\""); Hex(color); Str("\" stroke-width=\""); Num(width);
            Opacity(color, "stroke"); Str("/>\n");
            FlushIfLarge();
        }

        public void Dot(float cx, float cy, float radius, uint color)
        {
            Str("<circle cx=\""); Num(cx); Str("\" cy=\""); Num(cy);
            Str("\" r=\""); Num(radius); Str("\" fill=\""); Hex(color);
            Opacity(color, "fill"); Str("/>\n");
            FlushIfLarge();
        }

        public void Image(ImageItem i, ExportImage data)
        {
            float w = i.Frame.Width / i.Crop.Width, h = i.Frame.Height / i.Crop.Height;
            Flush();
            // A nested <svg> shows just the visible part; the group around it turns it.
            string turn = i.Rotation == 0f ? "" : $" transform=\"rotate({SvgExporter.Num(i.Rotation * 180f / MathF.PI)} {SvgExporter.Num(i.Frame.CenterX)} {SvgExporter.Num(i.Frame.CenterY)})\"";
            _output.Write($"<g{turn}><svg x=\"{SvgExporter.Num(i.Frame.Left)}\" y=\"{SvgExporter.Num(i.Frame.Top)}\" width=\"{SvgExporter.Num(i.Frame.Width)}\" height=\"{SvgExporter.Num(i.Frame.Height)}\" overflow=\"hidden\">");
            _output.Write($"<image x=\"{SvgExporter.Num(-i.Crop.Left * w)}\" y=\"{SvgExporter.Num(-i.Crop.Top * h)}\" width=\"{SvgExporter.Num(w)}\" height=\"{SvgExporter.Num(h)}\" preserveAspectRatio=\"none\" href=\"data:image/{(data.Jpeg is null ? "png" : "jpeg")};base64,");
            _output.Write(Convert.ToBase64String(data.Jpeg ?? data.ToPng()));
            _output.Write("\"/></svg></g>\n");
        }

        // ---- tag glyphs (IShapeCanvas) ----

        public void FillPolygon(ReadOnlySpan<Vector2> points, uint color)
        {
            Str("<polygon points=\"");
            for (int i = 0; i < points.Length; i++) { Num(points[i].X); Ch(','); Num(points[i].Y); Ch(' '); }
            Str("\" fill=\""); Hex(color); Opacity(color, "fill"); Str("/>\n");
            FlushIfLarge();
        }

        public void FillCircle(float cx, float cy, float r, uint color) => Dot(cx, cy, r, color);

        public void StrokePolyline(ReadOnlySpan<Vector2> points, bool closed, float width, uint color)
        {
            Str(closed ? "<polygon" : "<polyline"); Str(" points=\"");
            for (int i = 0; i < points.Length; i++) { Num(points[i].X); Ch(','); Num(points[i].Y); Ch(' '); }
            // Attribute order matters here: Opacity() supplies the closing quote of the last attribute written.
            Str("\" fill=\"none\" stroke-width=\""); Num(width);
            Str("\" stroke-linecap=\"round\" stroke-linejoin=\"round\" stroke=\""); Hex(color);
            Opacity(color, "stroke"); Str("/>\n");
            FlushIfLarge();
        }

        // ---- text outlines (IVectorTarget) ----

        private sealed class VectorTarget : IVectorTarget
        {
            private readonly SvgCanvas _c;
            private uint _color;
            private bool _open;
            private bool _hasData;
            public VectorTarget(SvgCanvas c) => _c = c;
            public IShapeCanvas Shapes => _c;

            public void BeginFill(uint color)
            {
                _color = color; _open = true; _hasData = false;
            }

            private void EnsureOpen()
            {
                if (_hasData) return;
                _hasData = true;
                _c.Str("<path d=\"");
            }

            public void MoveTo(float x, float y) { EnsureOpen(); _c.Ch('M'); _c.Num(x); _c.Ch(' '); _c.Num(y); }
            public void LineTo(float x, float y) { EnsureOpen(); _c.Ch('L'); _c.Num(x); _c.Ch(' '); _c.Num(y); }
            public void CubicTo(float x1, float y1, float x2, float y2, float x3, float y3)
            {
                EnsureOpen();
                _c.Ch('C'); _c.Num(x1); _c.Ch(' '); _c.Num(y1); _c.Ch(' ');
                _c.Num(x2); _c.Ch(' '); _c.Num(y2); _c.Ch(' ');
                _c.Num(x3); _c.Ch(' '); _c.Num(y3);
            }
            public void QuadTo(float x1, float y1, float x2, float y2)
            {
                EnsureOpen();
                _c.Ch('Q'); _c.Num(x1); _c.Ch(' '); _c.Num(y1); _c.Ch(' ');
                _c.Num(x2); _c.Ch(' '); _c.Num(y2);
            }
            public void ClosePath() { if (_hasData) _c.Ch('Z'); }

            public void EndFill(bool evenOdd)
            {
                if (!_open) return;
                _open = false;
                if (!_hasData) return;
                _hasData = false;
                _c.Str("\" fill=\"");
                _c.Hex(_color);
                _c.Opacity(_color, "fill");
                _c.Str(evenOdd ? " fill-rule=\"evenodd\"/>\n" : "/>\n");
                _c.FlushIfLarge();
            }

            public void FillRect(RectF rect, uint color) => _c.FillRect(rect, color);
        }
    }
}
