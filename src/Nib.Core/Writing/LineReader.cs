using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;

namespace Nib.Core.Writing;

/// <summary>A word as Windows read it: its strokes (indices into the line) and what it may say, the likeliest first.</summary>
public sealed record ReadWord(int[] Strokes, string[] Candidates);

/// <summary>
/// Decides what the words of a line say. Windows proposes readings; the letter model looks at every letter on its own,
/// proposes readings as well (Windows rarely gets formulas right) and tells how well each one matches the ink; and real
/// words are more likely than others.
/// </summary>
public sealed class LineReader(LetterNet net, Func<string, bool> known, OwnLetters? own = null)
{
    /// <summary>Words so common that they are likelier than a rare one that looks the same: "all" and not "ale".</summary>
    private static readonly HashSet<string> s_common = new((
        "I a about above after again against all almost already also always an and another answer any anything are around as assume at " +
        "back base be because been before being below between big book both bread but buy by call called can case class come could day " +
        "did different do does down during each eggs eight email end enough equal equals even evening every everything example false " +
        "few find first five follows food for four from get give given go good great had half hand has have he hello her here high him " +
        "his hold holds home house how however if important in into is it its just know large last left let letter life like line " +
        "lines list little long look make many may me means meeting might milk month more morning most much must my name need needs " +
        "never new next night nine no not note notes nothing now number numbers of off often ok old on once one only or other our out " +
        "over own page part people phone place please point points possible problem prove question read result right same say school " +
        "second see set sets seven shall she should show side sides since six small so solution some something sometimes start step " +
        "still student such sum take ten than thank thanks that the their them then there therefore these they think third this three " +
        "through thus time to today together tomorrow too true two under until up us use used using value values very want was water " +
        "way we week well were what when where which while who why will with within without word words work world would write year yes " +
        "yesterday you your").Split(' '), StringComparer.OrdinalIgnoreCase);

    private const int MostStrokes = 4;       // in one letter
    private const float Worst = -8f;         // no letter counts worse, or one odd letter would decide everything
    private const float Joined = -2.6f;      // for each of several letters written without lifting the pen: says nothing for or against
    private const float WordBonus = 1.5f, RankCost = 0.45f, OwnCost = 2f, OwnOverWord = 5f, OwnOverCommon = 7f, Distrust = 8f, LastRank = 1.8f, CommonBonus = 1.2f, From = 0.55f, FromNew = 0.6f, Weight = 1.2f, Sure = 0.8f;
    private const int Enough = 60; // learned letters, to rely on them

    private float _seen, _matched;
    // A copy: what is picked up on a page is for that page only.
    private readonly OwnLetters _own = own?.Copy() ?? new OwnLetters(net);

    /// <summary>
    /// How far to believe the letter model about this writing, 0 to 1: as far as it recognizes the letters of the words that
    /// Windows is sure of. Someone who joins the letters, or forms them unusually, is read by Windows alone.
    /// </summary>
    internal float Trust => Math.Clamp(1 + (_matched / MathF.Max(1, _seen) + 0.35f) / 1.4f, 0, 1) * _seen / (_seen + 6) + 0.5f * 6 / (_seen + 6);

    /// <summary>Gets to know the writing: call it for all lines of a page before reading the first.</summary>
    public void Observe(IReadOnlyList<Vector2[]> ink, IReadOnlyList<ReadWord> words)
    {
        var frame = LineFrame.Of(ink);
        foreach (var w in words)
        {
            if (w.Candidates.Length == 0 || w.Candidates[0].Length < 3 || !IsWord(w.Candidates[0])) continue;
            string t = Bare(w.Candidates[0]);
            _seen += t.Length;
            var part = new Part(this, ink, frame, w with { Candidates = Array.Empty<string>() });
            float fit = MathF.Max(-3 * t.Length, part.Fit(t));
            _matched += fit;
            // Its letters show how this hand writes them.
            if (_own.Learned < Enough && t.Length >= 4 && fit > -Sure * t.Length && part.Split(t) is { } letters)
                foreach (var (c, strokes) in letters) _own.Add(c, strokes.Select(i => ink[i]).ToArray(), frame);
        }
    }

    public List<(string Text, int[] Strokes)> Read(IReadOnlyList<Vector2[]> ink, IReadOnlyList<ReadWord> words)
    {
        var frame = LineFrame.Of(ink);
        var parts = words.Select(w => new Part(this, ink, frame, w)).ToList();
        // A word that Windows cut in two.
        for (int i = 0; i + 1 < parts.Count; i++)
        {
            Part a = parts[i], b = parts[i + 1];
            string both = a.Text + b.Text;
            if (!Letters(a.Text) || !Letters(b.Text) || b.Left - a.Right > 0.9f * frame.Height || IsWord(a.Text) && IsWord(b.Text) || !IsWord(both)) continue;
            parts[i] = new Part(this, ink, frame, new ReadWord(a.Word.Strokes.Concat(b.Word.Strokes).ToArray(), new[] { both }));
            parts.RemoveAt(i + 1);
            i--;
        }
        return parts.Where(p => p.Text.Length > 0).Select(p => (p.Text, p.Word.Strokes)).ToList();
    }

    /// <summary>Which strokes make each letter of a text, for learning them. Null when they don't match well enough.</summary>
    public List<(char Letter, int[] Strokes)>? Split(IReadOnlyList<Vector2[]> ink, string text, LineFrame frame)
    {
        string t = Bare(text);
        if (t.Length == 0 || ink.Count == 0) return null;
        var part = new Part(this, ink, frame, new ReadWord(Enumerable.Range(0, ink.Count).ToArray(), Array.Empty<string>()));
        return part.Split(t);
    }

    private static string Bare(string s) => s.Replace(" ", "").Replace("^", "");

    private static bool Letters(string s) => s.Length > 0 && s.All(char.IsLetter);

    private readonly Dictionary<string, bool> _known = new();

    private static string Trimmed(string text) => text.Trim('(', ')', '"', '\'', ',', '.', ':', ';', '!', '?', '-', '[', ']');

    private bool IsWord(string text)
    {
        string t = Trimmed(text);
        if (t.Length < 2 && t is not ("a" or "I") || !t.All(c => char.IsLetter(c) || c is '\'' or '-')) return false;
        if (!_known.TryGetValue(t, out bool yes)) _known[t] = yes = known(t);
        return yes;
    }

    private sealed class Part
    {
        private readonly LineReader _r;
        private readonly int[][] _pieces; // strokes from left to right, marks above a letter with that letter
        private readonly float[]?[,] _logs;
        private readonly IReadOnlyList<Vector2[]> _ink;
        private readonly LineFrame _frame;
        public readonly ReadWord Word;
        public readonly float Left, Right;
        public readonly string Text;

        public Part(LineReader reader, IReadOnlyList<Vector2[]> ink, LineFrame frame, ReadWord word)
        {
            (_r, _ink, _frame, Word) = (reader, ink, frame, word);
            var boxes = word.Strokes.Select(i => LetterImage.Box(ink[i])).ToArray();
            (Left, Right) = boxes.Length == 0 ? (0, 0) : (boxes.Min(b => b.Min.X), boxes.Max(b => b.Max.X));
            _pieces = Pieces(word.Strokes, boxes, frame.Height);
            _logs = new float[_pieces.Length, MostStrokes][];
            Text = word.Candidates.Length == 0 ? "" : Choose();
        }

        private static int[][] Pieces(int[] strokes, (Vector2 Min, Vector2 Max)[] boxes, float h)
        {
            var order = Enumerable.Range(0, strokes.Length).OrderBy(i => boxes[i].Min.X + boxes[i].Max.X).ToList();
            var pieces = order.Select(i => new List<int> { i }).ToList();
            foreach (int i in order)
            {
                var (min, max) = boxes[i];
                if (max.X - min.X > 0.4f * h || max.Y - min.Y > 0.45f * h) continue;
                // A dot above something.
                int under = -1;
                float near = 0.45f * h;
                foreach (int k in order)
                {
                    if (k == i || boxes[k].Min.Y < max.Y - 0.05f * h || boxes[k].Max.Y - boxes[k].Min.Y < 0.35f * h) continue;
                    float off = MathF.Abs((boxes[k].Min.X + boxes[k].Max.X - min.X - max.X) / 2);
                    if (off < near) { near = off; under = k; }
                }
                if (under < 0) continue;
                var from = pieces.First(p => p.Contains(i));
                if (from.Count > 1) continue;
                pieces.Remove(from);
                pieces.First(p => p.Contains(under)).Add(i);
            }
            return pieces.Select(p => p.Select(i => strokes[i]).ToArray()).ToArray();
        }

        /// <summary>How likely pieces from..from+count are each character.</summary>
        private float[] Logs(int from, int count)
        {
            ref var l = ref _logs[from, count - 1];
            if (l is not null) return l;
            var strokes = _pieces.AsSpan(from, count).ToArray().SelectMany(p => p).Select(i => _ink[i]).ToArray();
            l = new float[LetterNet.Characters.Length];
            Span<float> image = stackalloc float[LetterImage.Size], inner = stackalloc float[_r.Net.Inner];
            LetterImage.Make(strokes, _frame, image);
            _r.Net.Read(image, l, inner);
            _r.Own.Adjust(l, inner);
            return l;
        }

        private string Choose()
        {
            string best = Word.Candidates[0];
            float from = _r.Own.Learned >= Enough ? From : FromNew, trust = Math.Clamp((_r.Trust - from) / (0.9f - from), 0, 1);
            // Windows knows its words: then it takes a lot to say otherwise, and it can only be another word or a formula.
            bool word = _r.IsWord(best), common = s_common.Contains(Trimmed(best));
            float own = (common ? OwnOverCommon : word ? OwnOverWord : OwnCost) + (1 - trust) * Distrust;
            float most = float.MinValue;
            int rank = 0;
            var seen = new HashSet<string>();
            foreach (string c in Word.Candidates)
            {
                if (c.Trim().Length == 0) continue;
                seen.Add(c);
                Offer(c.Trim(), -RankCost * MathF.Min(rank++, LastRank / RankCost));
            }
            if (trust > 0)
                foreach (string free in Free())
                {
                    string c = Zeros(free);
                    if (seen.Add(c) && (!word || _r.IsWord(c) || !Letters(Trimmed(c)))) Offer(c, -own);
                }
            return best;

            void Offer(string text, float score)
            {
                score += Fit(Bare(text)) * Weight * trust;
                if (_r.IsWord(text)) score += WordBonus * trust;
                if (s_common.Contains(Trimmed(text))) score += CommonBonus * trust;
                if (score > most) { most = score; best = text; }
            }
        }

        /// <summary>A round sign in a formula is a zero: "n≥0", "10+3".</summary>
        private string Zeros(string t)
        {
            if (t.AsSpan().IndexOfAny("=≥≤+0123456789") < 0 || t.AsSpan().IndexOfAny('o', 'O') < 0 || _r.IsWord(t)) return t;
            var c = t.ToCharArray();
            for (int i = 0; i < c.Length; i++)
                if (c[i] is 'o' or 'O' && (i == 0 || !char.IsLetter(c[i - 1]) || i == 1 || !char.IsLetter(c[i - 2])) && (i + 1 == c.Length || !char.IsLetter(c[i + 1]))) c[i] = '0';
            return new string(c);
        }

        /// <summary>The best way to share the pieces out over the letters of a text.</summary>
        public float Fit(string text) => Walk(text, null);

        public List<(char, int[])>? Split(string text)
        {
            var steps = new List<(char, int[])>();
            return Walk(text, steps) > -4.5f * text.Length - 2 && steps.Count > 0 ? steps : null;
        }

        private float Walk(string text, List<(char, int[])>? steps)
        {
            int n = _pieces.Length, m = text.Length;
            float joined = steps is null ? Joined : 1.8f * Joined; // to learn from it, an odd letter is likelier than joined ones
            var score = new float[n + 1, m + 1];
            var from = new (int Pieces, int Letters)[n + 1, m + 1];
            for (int i = 0; i <= n; i++) for (int k = 0; k <= m; k++) score[i, k] = float.MinValue;
            score[0, 0] = 0;
            for (int i = 0; i < n; i++)
                for (int k = 0; k < m; k++)
                {
                    float s = score[i, k];
                    if (s == float.MinValue) continue;
                    int c = LetterNet.IndexOf(text[k]);
                    for (int g = 1; g <= MostStrokes && i + g <= n; g++)
                        Step(i + g, k + 1, s + (c < 0 ? Worst / 2 : MathF.Max(Worst, Logs(i, g)[c])), g, 1);
                    for (int j = 2; j <= 12 && k + j <= m; j++) Step(i + 1, k + j, s + joined * j, 1, j);

                    void Step(int i2, int k2, float v, int pieces, int letters)
                    {
                        if (v <= score[i2, k2]) return;
                        score[i2, k2] = v;
                        from[i2, k2] = (pieces, letters);
                    }
                }
            // Strokes or letters left over.
            float end = score[n, m];
            if (end == float.MinValue)
            {
                if (steps is not null) return float.MinValue;
                for (int i = 0; i <= n; i++)
                    for (int k = 0; k <= m; k++)
                        if ((i == n || k == m) && score[i, k] > float.MinValue) end = MathF.Max(end, score[i, k] + Worst * (n - i + m - k));
                return end;
            }
            if (steps is not null)
                for (int i = n, k = m; i > 0;)
                {
                    var (pieces, letters) = from[i, k];
                    (i, k) = (i - pieces, k - letters);
                    if (letters == 1) steps.Insert(0, (text[k], _pieces.AsSpan(i, pieces).ToArray().SelectMany(p => p).ToArray()));
                }
            return end;
        }

        /// <summary>The likeliest readings of the letters alone.</summary>
        private IEnumerable<string> Free()
        {
            const int Keep = 40;
            int n = _pieces.Length;
            if (n == 0) yield break;
            var at = new List<(float Score, string Text)>[n + 1];
            for (int i = 0; i <= n; i++) at[i] = new();
            at[0].Add((0, ""));
            for (int i = 0; i < n; i++)
            {
                if (at[i].Count == 0) continue;
                at[i] = at[i].GroupBy(x => x.Text).Select(g => g.MaxBy(x => x.Score)).OrderByDescending(x => x.Score).Take(Keep).ToList();
                for (int g = 1; g <= MostStrokes && i + g <= n; g++)
                {
                    var l = Logs(i, g);
                    var top = Enumerable.Range(1, l.Length - 1).Where(c => l[c] > -5).OrderByDescending(c => l[c]).Take(4).ToArray();
                    foreach (var (s, t) in at[i])
                        foreach (int c in top) at[i + g].Add((s + l[c], t + LetterNet.Characters[c]));
                }
            }
            foreach (var x in at[n].GroupBy(x => x.Text).Select(g => g.MaxBy(x => x.Score)).OrderByDescending(x => x.Score).Take(Keep)) yield return x.Text;
        }
    }

    private LetterNet Net => net;
    private OwnLetters Own => _own;
}
