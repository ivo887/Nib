using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Nib.Core.Export;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Xunit;

namespace Nib.Core.Tests;

/// <summary>The Rust hot paths (nib_native) must give the same result as the C# code the screen still uses.</summary>
public sealed class NativeParityTests
{
    private sealed class RunSink : IStrokeRunSink, IPathSink
    {
        public readonly List<uint> Fills = new();
        public IPathSink BeginRun(in StrokeRun run) { Fills.Add(run.FillColor); return this; }
        public void EndRun() { }
        public void BeginFigure(float x, float y) { }
        public void LineTo(float x, float y) { }
        public void EndFigure() { }
        public void AddCircle(float cx, float cy, float r) { }
    }

    [Fact]
    public void Exported_translucent_colors_match_the_screen()
    {
        var pts = new InkPoint[200];
        for (int i = 0; i < pts.Length; i++) pts[i] = new InkPoint(20 + i, 40, i / 199f, i * 0.4f, 0, -1, i * 4);
        foreach (var kind in new[] { PenKind.Pencil, PenKind.Highlighter, PenKind.Marker, PenKind.Watercolor })
        foreach (uint color in new[] { 0xFF1E3A5Fu, 0xFF3A3A3Au, 0xFFFFE135u, 0xFFC62828u, 0xFF000000u })
        {
            var (width, dyn) = PenPreset.DefaultsFor(kind);
            var s = new Stroke(1, 1, kind, color, width, dyn, StrokeFlags.HasPressure | StrokeFlags.HasTilt, pts);
            var sink = new RunSink();
            new StrokeGeometryBuilder().Build(s, sink);

            var page = new ExportPage("t", new PageLayout(), new[] { s }, Array.Empty<TextContainer>());
            var svg = new StringWriter();
            SvgExporter.WriteSheet(page, PdfExporter.Paginate(page, new PdfExportOptions())[0], false, null, svg);
            var fills = Regex.Matches(svg.ToString(), "<path [^>]*fill=\"#([0-9A-Fa-f]{6})\"").Select(m => Convert.ToUInt32(m.Groups[1].Value, 16) | 0xFF000000u);
            Assert.Equal(sink.Fills, fills);
        }
    }

    [Fact]
    public void Codec_rounds_ties_like_the_managed_code()
    {
        var pts = new InkPoint[64];
        for (int i = 0; i < pts.Length; i++) pts[i] = new InkPoint((i + 0.5f) / 64f, (i + 100.5f) / 64f, 0.5f, i + 0.25f, 0, -1, i);
        var s = new Stroke(1, 1, PenKind.Pencil, 0xFF000000, 2f, PenDynamics.Default, StrokeFlags.HasPressure | StrokeFlags.HasTilt, pts);
        var back = InkCodec.Decode(1, 1, InkCodec.Encode(s)).Points;
        for (int i = 0; i < pts.Length; i++)
        {
            Assert.Equal(MathF.Round(pts[i].X * 64f) / 64f, back[i].X);
            Assert.Equal(MathF.Round(pts[i].Y * 64f) / 64f, back[i].Y);
            Assert.Equal(MathF.Round(pts[i].TiltX * 10f) * 0.1f, back[i].TiltX);
        }
    }
}
