using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nib.Core.Model;

namespace Nib.Core.Editing;

/// <summary>Tag operations on text containers (Ctrl+1..9 toggles, checkbox clicks) and tag extraction for the summary index.</summary>
public static class TagOps
{
    /// <summary>Toggles a tag on one paragraph. Returns the undoable command, or null if nothing changed.</summary>
    public static IUndoCommand? Toggle(TextContainer container, int paragraph, int tagId)
    {
        if (paragraph < 0 || paragraph >= container.Text.Paragraphs.Length) return null;
        var p = container.Text.Paragraphs[paragraph];
        bool on = !p.TagIds.Contains(tagId);
        var updated = container.WithText(container.Text.ReplaceParagraph(paragraph, p.WithTag(tagId, on)), container.MeasuredHeight);
        return new TextCommand(on ? "Add tag" : "Remove tag", container, updated);
    }

    /// <summary>Removes every tag from a paragraph (Ctrl+0).</summary>
    public static IUndoCommand? ClearTags(TextContainer container, int paragraph)
    {
        if (paragraph < 0 || paragraph >= container.Text.Paragraphs.Length) return null;
        var p = container.Text.Paragraphs[paragraph];
        if (p.TagIds.Length == 0) return null;
        var updated = container.WithText(container.Text.ReplaceParagraph(paragraph, p with { TagIds = p.TagIds.Clear(), Checked = false }), container.MeasuredHeight);
        return new TextCommand("Remove tags", container, updated);
    }

    public static IUndoCommand? SetChecked(TextContainer container, int paragraph, bool isChecked)
    {
        if (paragraph < 0 || paragraph >= container.Text.Paragraphs.Length) return null;
        var p = container.Text.Paragraphs[paragraph];
        if (p.Checked == isChecked) return null;
        var updated = container.WithText(container.Text.ReplaceParagraph(paragraph, p with { Checked = isChecked }), container.MeasuredHeight);
        return new TextCommand(isChecked ? "Check" : "Uncheck", container, updated);
    }

    /// <summary>Rows for the tag index of one container (one per paragraph per tag).</summary>
    public static IEnumerable<(int Paragraph, int TagId, bool Checked, string Snippet)> Extract(TextContainer c)
    {
        for (int i = 0; i < c.Text.Paragraphs.Length; i++)
        {
            var p = c.Text.Paragraphs[i];
            if (p.TagIds.Length == 0) continue;
            string text = p.PlainText;
            string snippet = text.Length > 160 ? text[..160] + "…" : text;
            foreach (int tag in p.TagIds) yield return (i, tag, p.Checked, snippet);
        }
    }

    [ThreadStatic] private static int[]? t_dp;
    [ThreadStatic] private static string[]? t_oldText;
    [ThreadStatic] private static int[]? t_oldHash;
    [ThreadStatic] private static int[]? t_newHash;
    [ThreadStatic] private static bool[]? t_used;
    [ThreadStatic] private static bool[]? t_matched;

    /// <summary>
    /// Tags are not part of an editor's text, so after free-form editing they are carried over by paragraph:
    /// unchanged paragraphs keep theirs (matched by text, nearest position first); edited paragraphs keep the
    /// tags of the paragraph that was at the same position; new paragraphs get none.
    /// </summary>
    public static (ImmutableArray<int> Tags, bool Checked)[] CarryTags(RichText previous, string[] texts)
    {
        var result = new (ImmutableArray<int>, bool)[texts.Length];
        for (int i = 0; i < texts.Length; i++) result[i] = (ImmutableArray<int>.Empty, false);
        var old = previous.Paragraphs;
        if (old.Length == 0 || texts.Length == 0) return result;

        int m = old.Length, n = texts.Length;
        if (t_used is null || t_used.Length < m) t_used = new bool[Math.Max(m, 128)];
        if (t_matched is null || t_matched.Length < n) t_matched = new bool[Math.Max(n, 128)];
        if (t_oldText is null || t_oldText.Length < m) t_oldText = new string[Math.Max(m, 128)];
        var used = t_used;
        var matched = t_matched;
        var oldText = t_oldText;
        Array.Clear(used, 0, m);
        Array.Clear(matched, 0, n);
        for (int j = 0; j < m; j++) oldText[j] = old[j].PlainText;

        int prefix = 0;
        int minLen = Math.Min(m, n);
        while (prefix < minLen && string.Equals(oldText[prefix], texts[prefix], StringComparison.Ordinal))
        {
            used[prefix] = true;
            matched[prefix] = true;
            result[prefix] = (old[prefix].TagIds, old[prefix].Checked);
            prefix++;
        }
        int suffix = 0;
        while (prefix + suffix < minLen && string.Equals(oldText[m - 1 - suffix], texts[n - 1 - suffix], StringComparison.Ordinal))
        {
            int oi = m - 1 - suffix, ni = n - 1 - suffix;
            used[oi] = true;
            matched[ni] = true;
            result[ni] = (old[oi].TagIds, old[oi].Checked);
            suffix++;
        }

        int m2 = m - prefix - suffix;
        int n2 = n - prefix - suffix;

        // Longest Common Subsequence matches unchanged paragraphs in order (preserving tag order across duplicate lines).
        if (m2 > 0 && n2 > 0)
        {
            if ((long)m2 * n2 <= 250_000)
            {
                if (t_oldHash is null || t_oldHash.Length < m2) t_oldHash = new int[Math.Max(m2, 128)];
                if (t_newHash is null || t_newHash.Length < n2) t_newHash = new int[Math.Max(n2, 128)];
                var oldHash = t_oldHash;
                var newHash = t_newHash;
                for (int j = 0; j < m2; j++) oldHash[j] = string.GetHashCode(oldText[prefix + j], StringComparison.Ordinal);
                for (int i = 0; i < n2; i++) newHash[i] = string.GetHashCode(texts[prefix + i], StringComparison.Ordinal);

                int cols = n2 + 1;
                int dpLen = (m2 + 1) * cols;
                if (t_dp is null || t_dp.Length < dpLen) t_dp = new int[Math.Max(dpLen, 16384)];
                var dp = t_dp;
                Array.Clear(dp, m2 * cols, cols);
                ref int dpRef = ref MemoryMarshal.GetArrayDataReference(dp);
                ref int oldHRef = ref MemoryMarshal.GetArrayDataReference(oldHash);
                ref int newHRef = ref MemoryMarshal.GetArrayDataReference(newHash);
                ref string oldTRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(oldText), prefix);
                ref string newTRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(texts), prefix);

                for (int j = m2 - 1; j >= 0; j--)
                {
                    string ojText = Unsafe.Add(ref oldTRef, j);
                    int oh = Unsafe.Add(ref oldHRef, j);
                    int curRow = j * cols;
                    int nextRow = curRow + cols;
                    Unsafe.Add(ref dpRef, curRow + n2) = 0;
                    for (int i = n2 - 1; i >= 0; i--)
                    {
                        if (oh == Unsafe.Add(ref newHRef, i) && string.Equals(ojText, Unsafe.Add(ref newTRef, i), StringComparison.Ordinal))
                        {
                            Unsafe.Add(ref dpRef, curRow + i) = Unsafe.Add(ref dpRef, nextRow + i + 1) + 1;
                        }
                        else
                        {
                            int down = Unsafe.Add(ref dpRef, nextRow + i);
                            int right = Unsafe.Add(ref dpRef, curRow + i + 1);
                            Unsafe.Add(ref dpRef, curRow + i) = down >= right ? down : right;
                        }
                    }
                }

                int oj = 0, ti = 0;
                while (oj < m2 && ti < n2)
                {
                    if (Unsafe.Add(ref oldHRef, oj) == Unsafe.Add(ref newHRef, ti)
                        && string.Equals(Unsafe.Add(ref oldTRef, oj), Unsafe.Add(ref newTRef, ti), StringComparison.Ordinal))
                    {
                        int absO = prefix + oj, absT = prefix + ti;
                        used[absO] = true;
                        matched[absT] = true;
                        result[absT] = (old[absO].TagIds, old[absO].Checked);
                        oj++; ti++;
                    }
                    else if (Unsafe.Add(ref dpRef, (oj + 1) * cols + ti) >= Unsafe.Add(ref dpRef, oj * cols + ti + 1)) oj++;
                    else ti++;
                }
            }
            else
            {
                for (int i = prefix; i < prefix + n2; i++)
                {
                    int best = -1, bestDist = int.MaxValue;
                    for (int j = prefix; j < prefix + m2; j++)
                    {
                        if (used[j] || oldText[j] != texts[i]) continue;
                        int d = Math.Abs(j - i);
                        if (d < bestDist) { best = j; bestDist = d; }
                    }
                    if (best >= 0)
                    {
                        used[best] = true;
                        matched[i] = true;
                        result[i] = (old[best].TagIds, old[best].Checked);
                    }
                }
            }
        }
        Array.Clear(oldText, 0, m);

        // Edited paragraphs keep the tags of the unmatched paragraph at the same position.
        for (int i = 0; i < n; i++)
        {
            if (matched[i] || i >= m || used[i]) continue;
            used[i] = true;
            result[i] = (old[i].TagIds, old[i].Checked);
        }
        return result;
    }
}
