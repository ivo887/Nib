using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Nib.Core.Geometry;
using Nib.Core.Ink;

namespace Nib.Core.Model;

/// <summary>What is on a page, without the page: a template, a saved element, or a page to be drawn small.</summary>
public sealed record PageContent(PageLayout? Layout, IReadOnlyList<Stroke> Strokes, IReadOnlyList<TextContainer> Texts, IReadOnlyList<ImageItem> Images)
{
    public static readonly PageContent Empty = new(null, Array.Empty<Stroke>(), Array.Empty<TextContainer>(), Array.Empty<ImageItem>());

    public bool IsEmpty => Strokes.Count + Texts.Count + Images.Count == 0;

    /// <summary>Around everything; empty when there is nothing.</summary>
    public RectF Bounds
    {
        get
        {
            var b = RectF.Empty;
            foreach (var s in Strokes) b = b.Union(s.Bounds);
            foreach (var t in Texts) b = b.Union(t.Bounds);
            foreach (var i in Images) b = b.Union(i.Bounds);
            return b;
        }
    }

    /// <summary>A copy that can go on a page next to the original: new ids, the same order.</summary>
    public PageContent Fresh() => this with
    {
        Strokes = Strokes.Select(s => s.Transformed(Matrix3x2.Identity, IdGenerator.Next(), s.Z)).ToArray(),
        Texts = Texts.Select(t => t.With(id: IdGenerator.Next())).ToArray(),
        Images = Images.Select(i => i.With(id: IdGenerator.Next())).ToArray(),
    };
}

public enum SnippetKind : byte
{
    /// <summary>Part of a page, to be put on other pages.</summary>
    Element = 0,
    /// <summary>A whole page with its paper, to start new pages from.</summary>
    Template = 1,
}

public sealed record SnippetInfo(long Id, SnippetKind Kind, string Name);
