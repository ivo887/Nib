using System.Collections.Generic;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.Core.Editing;

/// <summary>Changes of a page's layers that also touch what is on them.</summary>
public static class LayerOps
{
    /// <summary>Removes a layer together with everything on it, as one undo step. Null when it is the only one.</summary>
    public static IUndoCommand? Delete(Page page, int id)
    {
        var after = PageLayers.Remove(page.Layout, id);
        if (ReferenceEquals(after, page.Layout)) return null;
        const string name = "Delete layer";
        int at = PageLayers.IndexOf(page.Layout, id);
        bool On(int layer) => PageLayers.IndexOf(page.Layout, layer) == at;
        var cmd = new CompositeCommand(name);
        var strokes = new List<Stroke>();
        foreach (var s in page.Strokes) if (On(s.Layer)) strokes.Add(s);
        if (strokes.Count > 0) cmd.Add(new StrokesCommand(name, strokes.ToArray(), null));
        foreach (var t in page.Texts) if (On(t.Layer)) cmd.Add(new TextCommand(name, t, null));
        foreach (var i in page.Images) if (On(i.Layer)) cmd.Add(new ImageCommand(name, i, null));
        cmd.Add(new LayoutCommand(page.Layout, after));
        return cmd;
    }

    /// <summary>Everything on a layer in paint order.</summary>
    private static List<(long Z, object Item)> ItemsOn(Page page, int id)
    {
        int at = PageLayers.IndexOf(page.Layout, id);
        bool On(int layer) => PageLayers.IndexOf(page.Layout, layer) == at;
        var all = new List<(long Z, object Item)>();
        foreach (var i in page.Images) if (On(i.Layer)) all.Add((i.Z, i));
        foreach (var t in page.Texts) if (On(t.Layer)) all.Add((t.Z, t));
        foreach (var s in page.Strokes) if (On(s.Layer)) all.Add((s.Z, s));
        var sorted = new List<(long Z, object Item)>(all.Count);
        sorted.AddRange(System.Linq.Enumerable.OrderBy(all, static x => x.Z)); // stable: cards come before ink of the same z
        return sorted;
    }

    /// <summary>Puts everything on a layer on top of the one below it and removes the layer. Null for the bottom one.</summary>
    public static IUndoCommand? MergeDown(Page page, int id)
    {
        int at = PageLayers.IndexOf(page.Layout, id);
        if (at == 0) return null;
        int below = PageLayers.Of(page.Layout)[at - 1].Id;
        var cmd = new CompositeCommand("Merge layers");
        Put(page, cmd, ItemsOn(page, id), below, copy: false);
        cmd.Add(new LayoutCommand(page.Layout, PageLayers.Remove(page.Layout, id)));
        return cmd;
    }

    /// <summary>A copy of a layer right above it. Null when there are too many.</summary>
    public static IUndoCommand? Duplicate(Page page, int id, out int copy)
    {
        var from = PageLayers.Of(page.Layout)[PageLayers.IndexOf(page.Layout, id)];
        var after = PageLayers.Add(page.Layout, id, out copy);
        if (ReferenceEquals(after, page.Layout)) return null;
        after = PageLayers.Change(after, copy, l => l with { Name = from.Name + " copy" });
        var cmd = new CompositeCommand("Duplicate layer");
        cmd.Add(new LayoutCommand(page.Layout, after));
        Put(page, cmd, ItemsOn(page, id), copy, copy: true);
        return cmd;
    }

    private static void Put(Page page, CompositeCommand cmd, List<(long Z, object Item)> items, int layer, bool copy)
    {
        var old = new List<Stroke>();
        var now = new List<Stroke>();
        foreach (var (_, item) in items)
        {
            long z = page.NextZ();
            long? fresh = copy ? IdGenerator.Next() : null;
            switch (item)
            {
                case Stroke s: old.Add(s); now.Add(s.WithZ(z, fresh).WithLayer(layer)); break;
                case TextContainer t: cmd.Add(new TextCommand(cmd.Name, copy ? null : t, t.With(id: fresh, z: z, layer: layer))); break;
                case ImageItem i: cmd.Add(new ImageCommand(cmd.Name, copy ? null : i, i.With(id: fresh, z: z, layer: layer))); break;
            }
        }
        if (now.Count > 0) cmd.Add(new StrokesCommand(cmd.Name, copy ? null : old.ToArray(), now.ToArray()));
    }

    /// <summary>The layer to write on when a page opens: the top one that can be written on, else the top one.</summary>
    public static int Default(PageLayout layout)
    {
        var l = PageLayers.Of(layout);
        for (int i = l.Count - 1; i >= 0; i--) if (l[i] is { Hidden: false, Locked: false }) return l[i].Id;
        return l[^1].Id;
    }
}
