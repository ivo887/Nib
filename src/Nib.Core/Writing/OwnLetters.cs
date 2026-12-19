using System;
using System.Collections.Generic;
using System.Numerics;
using Nib.Core.Serialization;

namespace Nib.Core.Writing;

/// <summary>
/// Letters learned from corrections: how this person writes them. A letter that looks like one of them, as the letter model
/// sees it, is more likely to be the same character.
/// </summary>
public sealed class OwnLetters
{
    private const byte Version = 1;
    /// <summary>Of each character. The oldest makes room.</summary>
    public const int MostOfEach = 16;

    private readonly LetterNet _net;
    private readonly List<(int Class, Vector2[][] Ink, LineFrame Line, float[] Inner)> _letters = new();
    private readonly object _lock = new();

    public OwnLetters(LetterNet net) => _net = net;

    /// <summary>How many were there when this copy was made.</summary>
    internal int Learned { get; private set; }

    public int Count { get { lock (_lock) return _letters.Count; } }

    internal OwnLetters Copy()
    {
        var c = new OwnLetters(_net);
        lock (_lock) { c._letters.AddRange(_letters); c.Learned = _letters.Count; }
        return c;
    }

    public void Clear() { lock (_lock) _letters.Clear(); }

    public bool Add(char letter, Vector2[][] ink, LineFrame line)
    {
        int c = LetterNet.IndexOf(letter);
        if (c < 1 || ink.Length == 0) return false;
        Span<float> image = stackalloc float[LetterImage.Size], logs = stackalloc float[LetterNet.Characters.Length];
        var inner = new float[_net.Inner];
        LetterImage.Make(ink, line, image);
        _net.Read(image, logs, inner);
        Normalize(inner);
        lock (_lock)
        {
            int same = 0, oldest = -1;
            for (int i = _letters.Count - 1; i >= 0; i--)
                if (_letters[i].Class == c) { same++; oldest = i; }
            if (same >= MostOfEach) _letters.RemoveAt(oldest);
            _letters.Add((c, ink, line, inner));
        }
        return true;
    }

    /// <summary>Moves the probabilities towards the learned letters that look most alike.</summary>
    internal void Adjust(Span<float> logs, ReadOnlySpan<float> inner)
    {
        lock (_lock)
        {
            if (_letters.Count == 0) return;
            Span<float> x = stackalloc float[inner.Length];
            inner.CopyTo(x);
            Normalize(x);
            // The nearest of every character.
            Span<float> near = stackalloc float[logs.Length];
            near.Clear();
            foreach (var l in _letters)
            {
                float dot = 0;
                for (int i = 0; i < x.Length; i++) dot += x[i] * l.Inner[i];
                near[l.Class] = MathF.Max(near[l.Class], dot);
            }
            float sum = 0, most = 0;
            for (int c = 1; c < near.Length; c++)
            {
                most = MathF.Max(most, near[c]);
                near[c] = near[c] > 0.5f ? MathF.Exp((near[c] - 1) * 30) : 0;
                sum += near[c];
            }
            float trust = Math.Clamp((most - 0.75f) / 0.17f, 0, 1) * 0.7f; // none when nothing learned looks like it
            if (trust <= 0 || sum <= 0) return;
            for (int c = 0; c < logs.Length; c++) logs[c] = MathF.Log((1 - trust) * MathF.Exp(logs[c]) + trust * near[c] / sum + 1e-9f);
        }
    }

    private static void Normalize(Span<float> v)
    {
        float s = 0;
        foreach (float f in v) s += f * f;
        s = s > 0 ? 1 / MathF.Sqrt(s) : 0;
        for (int i = 0; i < v.Length; i++) v[i] *= s;
    }

    public byte[] Encode()
    {
        lock (_lock)
        {
            var w = new VarintWriter(_letters.Count * 200 + 16);
            w.Byte(Version);
            w.UVar((ulong)_letters.Count);
            foreach (var (c, ink, line, _) in _letters)
            {
                w.UVar(LetterNet.Characters[c]);
                w.Single(line.Height); w.Single(line.Base); w.Single(line.Slope);
                w.UVar((ulong)ink.Length);
                foreach (var s in ink)
                {
                    w.UVar((ulong)s.Length);
                    foreach (var p in s) { w.Single(p.X); w.Single(p.Y); }
                }
            }
            return w.WrittenSpan.ToArray();
        }
    }

    /// <summary>Adds the stored letters. Damaged data gives those before the damage.</summary>
    public void Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;
        try
        {
            var r = new VarintReader(data);
            if (r.Byte() != Version) return;
            for (int n = r.Count(); n > 0; n--)
            {
                char c = (char)r.UVar();
                var line = new LineFrame(r.Single(), r.Single(), r.Single());
                var ink = new Vector2[r.Count()][];
                for (int s = 0; s < ink.Length; s++)
                {
                    ink[s] = new Vector2[r.Count()];
                    for (int i = 0; i < ink[s].Length; i++) ink[s][i] = new Vector2(r.Single(), r.Single());
                }
                if (line.Height > 0 && Array.TrueForAll(ink, s => s.Length > 0)) Add(c, ink, line);
            }
        }
        catch (FormatException) { }
    }
}
