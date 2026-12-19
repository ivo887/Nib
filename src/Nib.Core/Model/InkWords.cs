using System;
using System.Collections.Generic;
using System.Text;
using Nib.Core.Geometry;
using Nib.Core.Serialization;

namespace Nib.Core.Model;

/// <summary>One recognized handwritten word and where it is on the page. <see cref="Line"/> groups words into lines.</summary>
public readonly record struct InkWord(string Text, RectF Area, int Line);

/// <summary>The words read on a page, as stored next to it for the search.</summary>
public static class InkWords
{
    private const byte Version = 1;

    /// <summary>Words with spaces, lines with line breaks.</summary>
    public static string Text(IReadOnlyList<InkWord> words)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < words.Count; i++)
        {
            if (i > 0) sb.Append(words[i].Line == words[i - 1].Line ? ' ' : '\n');
            sb.Append(words[i].Text);
        }
        return sb.ToString();
    }

    /// <summary>The letter size, in points, that makes typed text about as tall as the handwriting it replaces.</summary>
    public static float SizePt(IReadOnlyList<InkWord> words)
    {
        var tallest = new SortedDictionary<int, float>(); // per line: a line of only "some moon" has no tall letters
        foreach (var w in words) tallest[w.Line] = MathF.Max(tallest.GetValueOrDefault(w.Line), w.Area.Height);
        if (tallest.Count == 0) return TextStyle.Default.SizePt;
        var h = new List<float>(tallest.Values);
        h.Sort();
        float pt = h[h.Count / 2] * 0.95f * 72f / 96f;
        return float.IsFinite(pt) ? MathF.Round(Math.Clamp(pt, 8f, 60f)) : TextStyle.Default.SizePt;
    }

    public static byte[] Encode(IReadOnlyList<InkWord> words)
    {
        var w = new VarintWriter(words.Count * 32 + 16);
        w.Byte(Version);
        w.UVar((ulong)words.Count);
        foreach (var x in words)
        {
            w.String(x.Text);
            w.Single(x.Area.Left); w.Single(x.Area.Top); w.Single(x.Area.Right); w.Single(x.Area.Bottom);
            w.UVar((ulong)Math.Max(0, x.Line));
        }
        return w.WrittenSpan.ToArray();
    }

    /// <summary>Empty for missing or damaged data: it is derived and will be recognized again.</summary>
    public static List<InkWord> Decode(ReadOnlySpan<byte> data)
    {
        var list = new List<InkWord>();
        if (data.Length == 0) return list;
        try
        {
            var r = new VarintReader(data);
            if (r.Byte() != Version) return list;
            int n = r.Count();
            for (int i = 0; i < n; i++)
            {
                string t = r.String();
                var area = new RectF(r.Single(), r.Single(), r.Single(), r.Single());
                list.Add(new InkWord(t, area, (int)r.UVar()));
            }
        }
        catch (FormatException) { list.Clear(); }
        return list;
    }

    /// <summary>The first word containing one of the searched words, or an empty area.</summary>
    public static RectF FindArea(IReadOnlyList<InkWord> words, string[] tokens)
    {
        foreach (var w in words)
            foreach (string t in tokens)
                if (w.Text.Contains(t, StringComparison.OrdinalIgnoreCase)) return w.Area;
        return RectF.Empty;
    }
}
