using System.Collections.Generic;
using System.Collections.Immutable;

namespace Nib.Core.Model;

/// <summary>Linked words by position, counted like a text editor does: every paragraph is its characters plus one for its end.</summary>
public readonly record struct LinkSpan(int Start, int End, string Link);

/// <summary>Reads and sets the links of a text. The editor keeps them beside its own document, which knows nothing about pages.</summary>
public static class TextLinks
{
    /// <summary>Readable on white paper, and the dark page turns it into a light blue.</summary>
    public const uint Color = 0xFF1A5FB4;

    /// <summary>The look of linked text.</summary>
    public static TextStyle Style(string link, TextStyle? on = null)
    {
        var s = on ?? TextStyle.Default;
        return s with { Flags = s.Flags | TextStyleFlags.Underline, Color = Color, Link = link };
    }

    public static List<LinkSpan> Of(RichText text)
    {
        var spans = new List<LinkSpan>();
        int pos = 0;
        foreach (var p in text.Paragraphs)
        {
            foreach (var run in p.Runs)
            {
                int end = pos + run.Text.Length;
                if (run.Style.Link is { } link && end > pos)
                {
                    // Words of one link can differ in look, such as a bold one in the middle.
                    if (spans.Count > 0 && spans[^1] is var last && last.End == pos && last.Link == link) spans[^1] = last with { End = end };
                    else spans.Add(new LinkSpan(pos, end, link));
                }
                pos = end;
            }
            pos++;
        }
        return spans;
    }

    /// <summary>The same text with exactly these links.</summary>
    public static RichText With(RichText text, IReadOnlyList<LinkSpan> spans)
    {
        var paragraphs = text.Paragraphs.ToBuilder();
        int pos = 0;
        for (int i = 0; i < paragraphs.Count; i++)
        {
            var p = paragraphs[i];
            var runs = ImmutableArray.CreateBuilder<TextRun>(p.Runs.Length);
            foreach (var run in p.Runs)
            {
                int end = pos + run.Text.Length;
                if (run.Text.Length == 0) runs.Add(run with { Style = run.Style with { Link = null } });
                for (int at = pos; at < end;)
                {
                    string? link = null;
                    int to = end;
                    foreach (var s in spans)
                    {
                        if (s.End <= s.Start) continue;
                        if (s.Start <= at && at < s.End) { link = s.Link; to = System.Math.Min(to, s.End); break; }
                        if (s.Start > at) to = System.Math.Min(to, s.Start);
                    }
                    var style = run.Style with { Link = link };
                    string part = run.Text.Substring(at - pos, to - at);
                    if (runs.Count > 0 && runs[^1].Style == style) runs[^1] = new TextRun(runs[^1].Text + part, style);
                    else runs.Add(new TextRun(part, style));
                    at = to;
                }
                pos = end;
            }
            pos++;
            paragraphs[i] = p with { Runs = runs.ToImmutable() };
        }
        return new RichText { Paragraphs = paragraphs.ToImmutable() };
    }
}
