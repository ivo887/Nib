using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Nib.Core.Writing;
using Xunit;

namespace Nib.Core.Tests;

public class WritingTests
{
    // Simple letters, as tall as a page of writing: x-height 10, foot at y = 0.
    private static Vector2[] Pen(float x, float y, params (float X, float Y)[] p)
    {
        var dense = new List<Vector2>();
        for (int i = 0; i + 1 < p.Length; i++)
            for (int k = 0; k < 6; k++)
                dense.Add(new Vector2(x + p[i].X + (p[i + 1].X - p[i].X) * k / 6f, y + p[i].Y + (p[i + 1].Y - p[i].Y) * k / 6f));
        dense.Add(new Vector2(x + p[^1].X, y + p[^1].Y));
        return dense.ToArray();
    }

    private static Vector2[] Round(float x, float y, float r = 5, float from = -90, float sweep = -360) =>
        Enumerable.Range(0, 25).Select(i => (from + sweep * i / 24f) * MathF.PI / 180).Select(a => new Vector2(x + r + r * MathF.Cos(a), y - r + r * MathF.Sin(a))).ToArray();

    private static Vector2[] N(float x, float y) => Pen(x, y, (0, -10), (0, 0), (0, -7), (3, -10), (6, -9), (7, -6), (7, 0));
    private static Vector2[] L(float x, float y) => Pen(x, y, (0, -20), (0, 0));

    private static List<Vector2[]> Line(float x, float y) => new() { N(x, y), Round(x + 12, y), N(x + 26, y), Round(x + 38, y), L(x + 52, y), N(x + 57, y) };

    [Fact]
    public void Rust_and_managed_letter_model_agree()
    {
        var r = new Random(4);
        var x = Enumerable.Range(0, LetterImage.Size).Select(_ => (float)r.NextDouble()).ToArray();
        var l = LetterNet.Shared.Layers[0];
        var managed = new float[l.Outputs];
        LetterNet.DenseManaged(l.Weights, l.Bias, x, managed, true);
        if (!Nib.Core.Native.NibNative.HasDense) return;
        var rust = new float[l.Outputs];
        unsafe
        {
            fixed (float* w = l.Weights, b = l.Bias, px = x, py = rust) Nib.Core.Native.NibNative.nib_dense(w, b, px, l.Inputs, py, l.Outputs, 1);
        }
        Assert.Equal(managed, rust);
    }

    [Fact]
    public void The_letter_model_survives_its_file()
    {
        var bytes = LetterNet.Shared.Write();
        Assert.Equal(bytes, LetterNet.Read(bytes).Write());
    }

    [Fact]
    public void A_line_cut_in_two_becomes_one_and_other_lines_stay()
    {
        var ink = Line(0, 0).Concat(Line(75, 0)).Concat(Line(0, 50)).ToList();
        var lines = LineMender.Mend(ink, new[] { Enumerable.Range(0, 6).ToArray(), Enumerable.Range(6, 6).ToArray(), Enumerable.Range(12, 6).ToArray() });
        Assert.Equal(2, lines.Count);
        Assert.Equal(Enumerable.Range(0, 12), lines[0]);
        Assert.Equal(Enumerable.Range(12, 6), lines[1]);
    }

    [Fact]
    public void A_letter_taken_for_a_drawing_joins_its_line_and_a_real_drawing_does_not()
    {
        var ink = Line(0, 0).Concat(Line(0, 50)).Append(N(-12, 50)).Append(Pen(0, 0, (0, 8), (90, 130), (200, 20), (0, 8))).ToList();
        var lines = LineMender.Mend(ink, new[] { Enumerable.Range(0, 6).ToArray(), Enumerable.Range(6, 6).ToArray() });
        Assert.DoesNotContain(12, lines[0]);
        Assert.Contains(12, lines[1]);
        Assert.DoesNotContain(lines, l => l.Contains(13));
    }

    [Fact]
    public void Every_stroke_is_in_one_line_at_most()
    {
        var ink = Line(0, 0).Concat(Line(0, 12)).ToList();
        var lines = LineMender.Mend(ink, new[] { Enumerable.Range(0, 8).ToArray(), Enumerable.Range(4, 8).ToArray() });
        var all = lines.SelectMany(l => l).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        Assert.Equal(12, all.Count);
    }

    [Fact]
    public void A_known_word_is_not_replaced_by_something_that_is_none()
    {
        var ink = Line(0, 0);
        var word = new ReadWord(Enumerable.Range(0, 6).ToArray(), new[] { "nonoln", "xxxxxx" });
        var reader = new LineReader(LetterNet.Shared, w => w == "nonoln");
        for (int i = 0; i < 5; i++) reader.Observe(ink, new[] { word });
        Assert.Equal("nonoln", Assert.Single(reader.Read(ink, new[] { word })).Text);
    }

    [Fact]
    public void Writing_the_letter_model_cannot_follow_is_left_to_Windows()
    {
        // One joined stroke for a whole word.
        var ink = new List<Vector2[]> { Pen(0, 0, (0, -10), (0, 0), (6, -10), (9, 0), (14, -9), (18, 0), (22, -10), (27, 0), (33, -8), (40, 0)) };
        var word = new ReadWord(new[] { 0 }, new[] { "winner", "winter" });
        var reader = new LineReader(LetterNet.Shared, _ => true);
        reader.Observe(ink, new[] { word });
        Assert.Equal("winner", Assert.Single(reader.Read(ink, new[] { word })).Text);
    }

    [Fact]
    public void A_correction_teaches_a_sign_the_model_took_for_another()
    {
        // This person's "g" looks like an n with a long tail.
        Vector2[] G(float x, float wobble) => Pen(x, 0, (0, -10), (0, 0), (0, -7 + wobble), (3, -10), (7, -8), (7 + wobble, 0), (6, 9));
        var net = LetterNet.Shared;
        var line = new LineFrame(10, 0, 0);
        int g = LetterNet.IndexOf('g');
        float[] Read(Vector2[] s, OwnLetters? own)
        {
            var image = new float[LetterImage.Size];
            var logs = new float[LetterNet.Characters.Length];
            var inner = new float[net.Inner];
            LetterImage.Make(new[] { s }, line, image);
            net.Read(image, logs, inner);
            own?.Adjust(logs, inner);
            return logs;
        }
        var learned = new OwnLetters(net);
        for (int i = 0; i < 4; i++) Assert.True(learned.Add('g', new[] { G(0, i * 0.2f) }, line));
        var before = Read(G(0, 0.5f), null);
        var after = Read(G(0, 0.5f), learned);
        Assert.True(after[g] > before[g] || before[g] > -0.1f);
        Assert.Equal(g, Array.IndexOf(after, after.Max()));
    }

    [Fact]
    public void Learned_letters_are_stored_and_damage_costs_only_the_rest()
    {
        var net = LetterNet.Shared;
        var own = new OwnLetters(net);
        var line = new LineFrame(10, 0, 0);
        for (int i = 0; i < OwnLetters.MostOfEach + 5; i++) own.Add('n', new[] { N(i, 0) }, line);
        own.Add('l', new[] { L(0, 0) }, line);
        Assert.False(own.Add('\u0436', new[] { L(0, 0) }, line));
        Assert.Equal(OwnLetters.MostOfEach + 1, own.Count);
        var data = own.Encode();
        var back = new OwnLetters(net);
        back.Decode(data);
        Assert.Equal(own.Count, back.Count);
        Assert.Equal(data, back.Encode());
        var half = new OwnLetters(net);
        half.Decode(data.AsSpan(0, data.Length / 2));
        Assert.InRange(half.Count, 1, own.Count - 1);
        half.Decode(new byte[] { 9, 9, 9 });
    }

    [Fact]
    public void The_letters_of_a_corrected_line_are_found()
    {
        var ink = Line(0, 0);
        var split = new LineReader(LetterNet.Shared, _ => false).Split(ink, "no noln", LineFrame.Of(ink));
        Assert.NotNull(split);
        Assert.Equal("nonoln", string.Concat(split.Select(s => s.Letter)));
        Assert.Equal(Enumerable.Range(0, 6), split.SelectMany(s => s.Strokes));
        Assert.Null(new LineReader(LetterNet.Shared, _ => false).Split(ink, "", LineFrame.Of(ink)));
    }

    [Fact]
    public void A_page_that_could_not_be_read_is_tried_again_later_but_not_forever()
    {
        var r = new Nib.Core.Writing.ReadRetries();
        long now = 0;
        Assert.True(r.IsDue(7, 100, now));
        Assert.Null(r.NextIn(now));
        for (int i = 1; i < Nib.Core.Writing.ReadRetries.Tries; i++)
        {
            r.Failed(7, 100, now);
            Assert.False(r.IsDue(7, 100, now));
            Assert.True(r.IsDue(8, 100, now)); // the others don't wait for it
            now += r.NextIn(now)!.Value;
            Assert.True(r.IsDue(7, 100, now));
        }
        r.Failed(7, 100, now);
        Assert.False(r.IsDue(7, 100, now + 100_000_000));
        Assert.Null(r.NextIn(now));
        Assert.True(r.IsDue(7, 101, now)); // changed since
        r.Failed(7, 101, now);
        Assert.NotNull(r.NextIn(now));
        r.Succeeded(7);
        Assert.Equal(0, r.Count);
    }
}
