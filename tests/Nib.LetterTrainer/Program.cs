using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Nib.Core.Writing;

namespace Nib.LetterTrainer;

/// <summary>
/// Nib.LetterTrainer ujipenchars2.txt letters.bin [epochs] [own.txt]
/// own.txt: more letters to train on, one per line: character, writer, then strokes as "x y x y;x y".
/// </summary>
internal static class Program
{
    private sealed record Letter(char Char, string Writer, Vector2[][] Ink);

    private static int Main(string[] a)
    {
        if (a.Length < 2) { Console.WriteLine("Nib.LetterTrainer ujipenchars2.txt letters.bin [epochs] [own.txt]"); return 2; }
        var all = ReadUji(a[0]).Where(l => l.Char is '~' || LetterNet.IndexOf(l.Char) > 0).ToList();
        int epochs = a.Length > 2 ? int.Parse(a[2]) : 60;
        var r = new Random(1);
        all.AddRange(all.Where(l => l.Char == '-').GroupBy(l => l.Writer).SelectMany(g => Symbols(g.First(), all.Where(x => x.Writer == g.Key).ToList(), r)).ToList());
        var train = all.Where(l => l.Writer.StartsWith("trn")).ToList();
        var test = all.Where(l => !l.Writer.StartsWith("trn")).ToList();
        if (a.Contains("all")) train = all; // for the one that ships, after measuring
        if (a.Length > 3 && File.Exists(a[3])) for (int k = 0; k < 3; k++) train.AddRange(ReadOwn(a[3]));
        Console.WriteLine($"{train.Count} letters of {train.Select(l => l.Writer).Distinct().Count()} writers to train on, {test.Count} of {test.Select(l => l.Writer).Distinct().Count()} others to test");

        int classes = LetterNet.Characters.Length;
        var net = new LetterNet(new(LetterImage.Size, 208), new(208, 128), new(128, classes));
        foreach (var l in net.Layers)
            for (int i = 0; i < l.Weights.Length; i++) l.Weights[i] = (float)((r.NextDouble() - 0.5) * 2 * Math.Sqrt(6.0 / (l.Inputs + l.Outputs)));
        var adam = new Trainer(net);
        var trainBy = train.GroupBy(l => l.Writer).ToDictionary(g => g.Key, g => g.ToList());
        var testBy = test.GroupBy(l => l.Writer).ToDictionary(g => g.Key, g => g.ToList());
        var held = Enumerable.Range(0, 2).SelectMany(k => Make(test, testBy, 900 + k, 0.35f)).ToArray();
        for (int e = 0; e < epochs; e++)
        {
            var set = Make(train, trainBy, e, 1).OrderBy(_ => r.Next()).ToArray();
            float rate = 0.0015f * MathF.Min(1, (e + 1) / 3f) * 0.5f * (1 + MathF.Cos(MathF.PI * e / epochs)) + 1e-5f;
            float loss = adam.Epoch(set, rate, 64);
            if (e % 10 == 9 || e == epochs - 1) Console.WriteLine($"{e + 1,4}  loss {loss:0.000}  {Score(net, held)}");
        }
        File.WriteAllBytes(a[1], net.Write());
        Console.WriteLine($"{new FileInfo(a[1]).Length} bytes; as stored: {Score(LetterNet.Read(File.ReadAllBytes(a[1])), held)}");
        return 0;
    }

    private static string Score(LetterNet net, (float[] Image, int Class)[] set)
    {
        int right = 0, loose = 0, three = 0, n = 0, junk = 0, caught = 0;
        var logs = new float[LetterNet.Characters.Length];
        var inner = new float[net.Inner];
        foreach (var (image, c) in set)
        {
            net.Read(image, logs, inner);
            int best = Array.IndexOf(logs, logs.Max());
            if (c == 0) { junk++; if (best == 0) caught++; continue; }
            n++;
            if (best == c) right++;
            if (Like(LetterNet.Characters[best]) == Like(LetterNet.Characters[c])) loose++;
            if (logs.Count(v => v > logs[c]) < 3) three++;
        }
        return $"right {100.0 * right / n:0.0}%, but for look-alikes {100.0 * loose / n:0.0}%, in the first three {100.0 * three / n:0.0}%, non-letters seen {100.0 * caught / Math.Max(1, junk):0.0}%";

        static char Like(char c) => c switch { '0' => 'o', '1' or 'I' or '|' => 'l', ',' => '\'', _ => char.ToLowerInvariant(c) };
    }

    /// <summary>Every letter once, on a line of other letters of its writer, drawn a little differently each time, and a third as many that are none.</summary>
    private static IEnumerable<(float[], int)> Make(List<Letter> letters, Dictionary<string, List<Letter>> by, int seed, float change)
    {
        var made = new (float[], int)[letters.Count + letters.Count / 3];
        Parallel.For(0, made.Length, i =>
        {
            var r = new Random(seed * 1000003 + i);
            bool junk = i >= letters.Count;
            var l = junk ? letters[r.Next(letters.Count)] : letters[i];
            var mates = by[l.Writer];
            float In(float a, float b) => a + (float)r.NextDouble() * (b - a);
            // The line it stands on: letters as often as in a text.
            const string Common = "eeeeeetttttaaaaooooiiinnnnssshhhrrrddlluccmmwwffggyyppbbvkTSAI0123";
            var line = new List<Vector2[]>(l.Ink);
            for (int k = r.Next(4, 14); k > 0; k--)
            {
                char c = Common[r.Next(Common.Length)];
                if (mates[r.Next(mates.Count)] is var m && mates.Where(x => x.Char == c).ToList() is { Count: > 0 } same) m = same[r.Next(same.Count)];
                line.AddRange(m.Ink);
            }
            var frame = LineFrame.Of(line) with { Slope = 0 };
            var ink = l.Ink;
            if (junk)
            {
                var other = mates[r.Next(mates.Count)];
                if (l.Ink.Length > 1 && r.Next(3) == 0) ink = l.Char is '=' or '"' or ':' or ';' or '!' or 'i' or 'j' or '?' or '%' or '≤' or '≥' ? Beside(l, other) : l.Ink.Take(r.Next(1, l.Ink.Length)).ToArray();
                else ink = Beside(l, other);
                // Half of a letter that is a letter of its own (an l from a d) would teach nonsense.
                if (ink.Length < l.Ink.Length && l.Ink[0].Length > 0 && l.Char is 'K' or 'k' or 'd' or 'q' or 'b' or 'p' or 'h' or 'B' or 'D' or 'P' or 'R' or 'E' or 'F' or 'T' or 't' or 'f' or 'J' or 'I' or 'x' or 'X' or 'y' or 'Y' or 'Q' or 'G') ink = Beside(l, other);
            }
            Vector2[][] Beside(Letter p, Letter q)
            {
                float right = p.Ink.Max(s => s.Max(v => v.X)), left = q.Ink.Min(s => s.Min(v => v.X));
                var by = new Vector2(right - left + In(-0.05f, 0.5f) * frame.Height, 0);
                return p.Ink.Concat(q.Ink.Select(s => s.Select(v => v + by).ToArray())).ToArray();
            }
            // Tilted, slanted, stretched, bent.
            float turn = In(-0.1f, 0.1f) * change, slant = In(-0.28f, 0.28f) * change, wide = MathF.Exp(In(-0.2f, 0.2f) * change), tall = MathF.Exp(In(-0.12f, 0.12f) * change);
            float bend = In(-0.14f, 0.14f) * change, bend2 = In(-0.14f, 0.14f) * change, shake = 0.018f * change * frame.Height;
            float cx = ink.Average(s => s.Average(v => v.X)), h = frame.Height;
            var drawn = ink.Select(s =>
            {
                var off = new Vector2(In(-0.05f, 0.05f), In(-0.05f, 0.05f)) * h * change;
                return s.Select(v =>
                {
                    float x = (v.X - cx) / h, y = (v.Y - frame.Base) / h;
                    (x, y) = (x * wide + bend * y * y, y * tall + bend2 * x * x);
                    x -= slant * y;
                    return new Vector2(x - turn * y, y + turn * x) * h + off + new Vector2(In(-shake, shake), In(-shake, shake));
                }).ToArray();
            }).ToArray();
            // Some small and raised or lowered, as in formulas.
            if (change >= 1 && r.Next(7) == 0)
            {
                float small = In(0.5f, 0.8f), up = r.Next(2) == 0 ? In(-1.1f, -0.5f) : In(0.1f, 0.5f);
                foreach (var s in drawn) for (int k = 0; k < s.Length; k++) s[k] = s[k] * small + new Vector2(0, up * h);
            }
            var f = new LineFrame(h * MathF.Exp(In(-0.12f, 0.12f) * change), In(-0.1f, 0.1f) * h * change, 0);
            var image = new float[LetterImage.Size];
            LetterImage.Make(drawn, f, image);
            made[i] = (image, junk || l.Char == '~' ? 0 : LetterNet.IndexOf(l.Char));
        });
        return made;
    }

    /// <summary>Signs the collection lacks, put together from what the same hand wrote.</summary>
    private static IEnumerable<Letter> Symbols(Letter dash, List<Letter> own, Random r)
    {
        float In(float a, float b) => a + (float)r.NextDouble() * (b - a);
        var line = LineFrame.Of(own.SelectMany(l => l.Ink).ToList());
        float h = line.Height, foot = line.Base;
        var d = dash.Ink[0];
        var (lo, hi) = LetterImage.Box(d);
        Vector2[] Dash(float width, float x, float y, float turn = 0) => d.Select(v => (v - (lo + hi) / 2) * (width / MathF.Max(1, hi.X - lo.X))).Select(v => new Vector2(v.X - turn * v.Y, v.Y + turn * v.X) * h + new Vector2(x, foot + y * h)).ToArray();
        Vector2[] Line(params float[] p) { var c = Enumerable.Range(0, p.Length / 2).Select(i => new Vector2(p[2 * i] + In(-0.05f, 0.05f), p[2 * i + 1] + In(-0.05f, 0.05f))).ToArray(); return Enumerable.Range(0, (c.Length - 1) * 8 + 1).Select(i => i == (c.Length - 1) * 8 ? c[^1] : Vector2.Lerp(c[i / 8], c[i / 8 + 1], i % 8 / 8f)).Select(v => v * h + new Vector2(0, foot)).ToArray(); }
        for (int k = 0; k < 4; k++)
        {
            float w = In(0.5f, 1.1f), m = In(-0.65f, -0.35f), g = In(0.2f, 0.45f);
            yield return new('=', dash.Writer, new[] { Dash(w, 0, m - g / 2), Dash(w * In(0.8f, 1.2f), In(-0.1f, 0.1f) * h, m + g / 2) });
            // Two lines without lifting the pen.
            yield return new('=', dash.Writer, new[] { Line(-w / 2, m - g / 2, w / 2, m - g / 2, In(-0.5f, -0.2f) * w, m + g / 2, w / 2, m + g / 2) });
            yield return new('+', dash.Writer, new[] { Dash(w, 0, m), Line(In(-0.05f, 0.05f), m - w * In(0.4f, 0.6f), In(-0.05f, 0.05f), m + w * In(0.4f, 0.6f)) });
            float t = In(1.2f, 2), b = In(-0.1f, 0.4f), lean = In(0.25f, 0.8f);
            yield return new('/', dash.Writer, new[] { Line(lean, b - t, 0, b) });
            yield return new('|', dash.Writer, new[] { Line(In(-0.06f, 0.06f), b - t - 0.2f, In(-0.06f, 0.06f), b + 0.2f) });
            yield return new('[', dash.Writer, new[] { Line(0.3f, b - t, 0, b - t, 0, b, 0.3f, b) });
            yield return new(']', dash.Writer, new[] { Line(0, b - t, 0.3f, b - t, 0.3f, b, 0, b) });
            yield return new('≤', dash.Writer, new[] { Line(w / 2, m - 0.4f, -w / 2, m, w / 2, m + 0.3f), Dash(w, 0, m + In(0.42f, 0.6f)) });
            yield return new('≥', dash.Writer, new[] { Line(-w / 2, m - 0.4f, w / 2, m, -w / 2, m + 0.3f), Dash(w, 0, m + In(0.42f, 0.6f)) });
            var round = Enumerable.Range(0, 21).Select(i => (80 + i * 10) * MathF.PI / 180).Select(u => new Vector2(0.45f * MathF.Cos(u) * w / 0.8f, m - 0.45f * MathF.Sin(u)) * h + new Vector2(0, foot)).ToArray();
            yield return new('∈', dash.Writer, new[] { round, Dash(w * 0.5f, -0.05f * h, m) });
        }
    }

    private static List<Letter> ReadUji(string path)
    {
        var list = new List<Letter>();
        string? c = null, w = null;
        var ink = new List<Vector2[]>();
        foreach (string line in File.ReadLines(path).Append("WORD end e-0"))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 0 || f[0] == "//") continue;
            if (f[0] == "WORD")
            {
                if (c is { Length: 1 } && ink.Count > 0) list.Add(new Letter(c[0], w!, ink.ToArray()));
                c = f[1];
                w = f[2][..f[2].LastIndexOf('-')];
                ink.Clear();
            }
            else if (f[0] == "POINTS")
                ink.Add(Enumerable.Range(0, int.Parse(f[1])).Select(i => new Vector2(int.Parse(f[3 + 2 * i]), int.Parse(f[4 + 2 * i])) / 40f).ToArray());
        }
        return list;
    }

    private static IEnumerable<Letter> ReadOwn(string path) => File.ReadLines(path).Select(l => l.Split('\t')).Select(f => new Letter(f[0][0], f[1],
        f[2].Split(';').Select(s => s.Split(' ').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToArray()).Select(v => Enumerable.Range(0, v.Length / 2).Select(i => new Vector2(v[2 * i], v[2 * i + 1])).ToArray()).ToArray()));
}

/// <summary>Adam on the mean cross entropy, a batch spread over the processors.</summary>
internal sealed class Trainer
{
    private readonly LetterNet _net;
    private readonly float[][] _m, _v, _g;
    private int _step;

    public Trainer(LetterNet net)
    {
        _net = net;
        float[][] New() => net.Layers.SelectMany(l => new[] { new float[l.Weights.Length], new float[l.Bias.Length] }).ToArray();
        _m = New(); _v = New(); _g = New();
    }

    public float Epoch((float[] Image, int Class)[] set, float rate, int batch)
    {
        double loss = 0;
        int workers = Math.Min(8, Environment.ProcessorCount);
        var grads = Enumerable.Range(0, workers).Select(_ => _g.Select(x => new float[x.Length]).ToArray()).ToArray();
        for (int b = 0; b + batch <= set.Length; b += batch)
        {
            var losses = new double[workers];
            Parallel.For(0, workers, w =>
            {
                foreach (var g in grads[w]) Array.Clear(g);
                var r = new Random(_step * 31 + w);
                for (int i = b + w; i < b + batch; i += workers) losses[w] += Back(set[i].Image, set[i].Class, grads[w], r);
            });
            loss += losses.Sum();
            _step++;
            float c1 = 1 - MathF.Pow(0.9f, _step), c2 = 1 - MathF.Pow(0.999f, _step);
            Parallel.For(0, _g.Length, k =>
            {
                var p = k % 2 == 0 ? _net.Layers[k / 2].Weights : _net.Layers[k / 2].Bias;
                for (int i = 0; i < p.Length; i++)
                {
                    float g = 0;
                    for (int w = 0; w < workers; w++) g += grads[w][k][i];
                    g /= batch;
                    _m[k][i] = 0.9f * _m[k][i] + 0.1f * g;
                    _v[k][i] = 0.999f * _v[k][i] + 0.001f * g * g;
                    p[i] -= rate * (_m[k][i] / c1 / (MathF.Sqrt(_v[k][i] / c2) + 1e-7f) + (k % 2 == 0 ? 0.02f * p[i] : 0));
                }
            });
        }
        return (float)(loss / set.Length);
    }

    private double Back(float[] image, int label, float[][] g, Random r)
    {
        var layers = _net.Layers;
        var x = new float[layers.Length + 1][];
        x[0] = image;
        for (int l = 0; l < layers.Length; l++)
        {
            var y = x[l + 1] = new float[layers[l].Outputs];
            for (int o = 0; o < y.Length; o++)
            {
                float v = layers[l].Bias[o] + Wide.Dot(layers[l].Weights, o * x[l].Length, x[l]);
                if (l < layers.Length - 1) v = v > 0 && r.NextDouble() > 0.2 ? v / 0.8f : 0; // a fifth left out at random
                y[o] = v;
            }
        }
        var top = x[^1];
        float most = top.Max(), sum = 0;
        var d = new float[top.Length];
        for (int i = 0; i < d.Length; i++) sum += d[i] = MathF.Exp(top[i] - most);
        double loss = 0;
        const float Smooth = 0.06f;
        for (int i = 0; i < d.Length; i++)
        {
            d[i] /= sum;
            if (i == label) loss = -Math.Log(Math.Max(d[i], 1e-12));
            d[i] -= (i == label ? 1 - Smooth : 0) + Smooth / d.Length;
        }
        for (int l = layers.Length - 1; l >= 0; l--)
        {
            var below = new float[layers[l].Inputs];
            for (int o = 0; o < d.Length; o++)
            {
                float e = d[o];
                if (e == 0 || l < layers.Length - 1 && x[l + 1][o] == 0) continue;
                g[2 * l + 1][o] += e;
                Wide.Add(g[2 * l], o * below.Length, x[l], e);
                if (l > 0) Wide.Add(below, 0, layers[l].Weights.AsSpan(o * below.Length, below.Length), e);
            }
            d = below;
        }
        return loss;
    }
}

internal static class Wide
{
    public static float Dot(float[] w, int at, float[] x)
    {
        var s = Vector<float>.Zero;
        int i = 0;
        for (; i <= x.Length - Vector<float>.Count; i += Vector<float>.Count) s += new Vector<float>(w, at + i) * new Vector<float>(x, i);
        float v = Vector.Sum(s);
        for (; i < x.Length; i++) v += w[at + i] * x[i];
        return v;
    }

    public static void Add(float[] to, int at, ReadOnlySpan<float> x, float by)
    {
        int i = 0;
        for (; i <= x.Length - Vector<float>.Count; i += Vector<float>.Count) (new Vector<float>(to, at + i) + new Vector<float>(x[i..]) * by).CopyTo(to, at + i);
        for (; i < x.Length; i++) to[at + i] += x[i] * by;
    }
}
