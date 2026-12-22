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

    /// <summary>Every call a sink gets, optionally joined by the C# code first.</summary>
    private sealed class CallSink(bool join) : IStrokeRunSink, IPathSink
    {
        private readonly OutlineMerger _merger = new();
        public readonly List<(char Call, float X, float Y, float R)> Calls = new();
        public IPathSink BeginRun(in StrokeRun run) { Calls.Add(('r', run.FillColor, run.Strength, run.Multiply ? 1 : 0)); return join ? _merger.Begin(this) : this; }
        public void EndRun() { if (join) _merger.Finish(); }
        public void BeginFigure(float x, float y) => Calls.Add(('b', x, y, 0));
        public void LineTo(float x, float y) => Calls.Add(('l', x, y, 0));
        public void EndFigure() => Calls.Add(('e', 0, 0, 0));
        public void AddCircle(float cx, float cy, float r) => Calls.Add(('c', cx, cy, r));
    }

    [Fact]
    public void Outlines_are_joined_like_the_managed_code()
    {
        Assert.True(Nib.Core.Native.NibNative.HasPaths);
        var rnd = new Random(11);
        foreach (var kind in Enum.GetValues<PenKind>())
        foreach (float width in new[] { 0.3f, 1.2f, 4f, 18f })
        {
            var (_, dyn) = PenPreset.DefaultsFor(kind);
            for (int shape = 0; shape < 5; shape++)
            {
                var pts = new InkPoint[shape == 0 ? 1 : 160];
                float x = 100, y = 100;
                for (int i = 0; i < pts.Length; i++)
                {
                    float t = i * 0.12f;
                    (x, y) = shape switch
                    {
                        1 => (100 + i * 1.7f, 100 + 12 * MathF.Sin(t * 2)),
                        2 => (100 + 6 * MathF.Cos(t * 5), 100 + 6 * MathF.Sin(t * 5)), // turns tighter than a wide nib
                        3 => (100 + (i / 10 % 2 == 0 ? i % 10 : 10 - i % 10) * 4f, 100 + i * 0.05f), // back and forth over itself
                        _ => (x + (rnd.NextSingle() - 0.5f) * 5, y + (rnd.NextSingle() - 0.5f) * 5),
                    };
                    pts[i] = new InkPoint(x, y, 0.5f + 0.5f * MathF.Sin(t), 40 * MathF.Sin(t * 0.7f), 30 * MathF.Cos(t), -1, i * 5);
                }
                var s = new Stroke(1, 1, kind, 0xFF1E3A5F, width, dyn, StrokeFlags.HasPressure | StrokeFlags.HasTilt, pts);
                CallSink managed = new(join: true), native = new(join: false);
                new StrokeGeometryBuilder().Build(s, managed);
                StrokeGeometryBuilder.BuildJoined(s, native);
                Assert.True(managed.Calls.Count == native.Calls.Count, $"{kind} {width} shape {shape}: {managed.Calls.Count} calls, {native.Calls.Count} native");
                for (int i = 0; i < native.Calls.Count; i++)
                {
                    var (m, n) = (managed.Calls[i], native.Calls[i]);
                    Assert.True(m.Call == n.Call && MathF.Abs(m.X - n.X) < 1e-3f && MathF.Abs(m.Y - n.Y) < 1e-3f && MathF.Abs(m.R - n.R) < 1e-3f, $"{kind} {width} shape {shape} call {i}: {m} {n}");
                }
            }
        }
    }
}
