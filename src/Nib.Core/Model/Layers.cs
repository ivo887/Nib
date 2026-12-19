using System;
using System.Collections.Generic;

namespace Nib.Core.Model;

/// <summary>A layer of a page. Ink, text and pictures carry the id of their layer.</summary>
public sealed record PageLayer
{
    public int Id { get; init; }
    public string Name { get; init; } = "Layer";
    public bool Hidden { get; init; }
    public bool Locked { get; init; }
}

/// <summary>
/// The layers of a page, bottom first. A page without a list has the one layer 0, and anything whose layer is not in the list
/// belongs to the bottom one, so content can never get lost.
/// </summary>
public static class PageLayers
{
    public const int Max = 16;
    private static readonly PageLayer[] s_single = { new() { Id = 0, Name = "Layer 1" } };

    public static IReadOnlyList<PageLayer> Of(PageLayout layout) => layout.Layers is { Length: > 0 } l ? l : s_single;

    public static int IndexOf(PageLayout layout, int id)
    {
        var l = Of(layout);
        for (int i = 0; i < l.Count; i++) if (l[i].Id == id) return i;
        return 0;
    }

    public static PageLayout With(PageLayout layout, PageLayer[] layers) =>
        layout with { Layers = layers.Length == 1 && layers[0] is { Id: 0, Hidden: false, Locked: false, Name: "Layer 1" } ? null : layers };

    /// <summary>A new layer on top of <paramref name="above"/>.</summary>
    public static PageLayout Add(PageLayout layout, int above, out int id)
    {
        var l = new List<PageLayer>(Of(layout));
        id = 0;
        foreach (var x in l) id = Math.Max(id, x.Id + 1);
        if (l.Count >= Max) { id = above; return layout; }
        int n = l.Count + 1;
        while (l.Exists(x => x.Name == "Layer " + n)) n++;
        l.Insert(IndexOf(layout, above) + 1, new PageLayer { Id = id, Name = "Layer " + n });
        return With(layout, l.ToArray());
    }

    public static PageLayout Change(PageLayout layout, int id, Func<PageLayer, PageLayer> change)
    {
        var l = new List<PageLayer>(Of(layout));
        int i = l.FindIndex(x => x.Id == id);
        if (i < 0) return layout;
        l[i] = change(l[i]) with { Id = id };
        return With(layout, l.ToArray());
    }

    /// <summary>Moves a layer up (+1) or down (-1) in the stack.</summary>
    public static PageLayout Move(PageLayout layout, int id, int steps)
    {
        var l = new List<PageLayer>(Of(layout));
        int i = l.FindIndex(x => x.Id == id);
        if (i < 0) return layout;
        int to = Math.Clamp(i + steps, 0, l.Count - 1);
        if (to == i) return layout;
        var x = l[i];
        l.RemoveAt(i);
        l.Insert(to, x);
        return With(layout, l.ToArray());
    }

    public static PageLayout Remove(PageLayout layout, int id)
    {
        var l = new List<PageLayer>(Of(layout));
        int i = l.FindIndex(x => x.Id == id);
        if (i < 0 || l.Count == 1) return layout;
        l.RemoveAt(i);
        return With(layout, l.ToArray());
    }
}
