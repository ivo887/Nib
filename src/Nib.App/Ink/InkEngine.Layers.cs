using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nib.Core.Editing;
using Nib.Core.Model;

namespace Nib.App.Ink;

/// <summary>What the layers panel shows: the layers bottom first, and the one being written on.</summary>
internal sealed record LayersNow(IReadOnlyList<PageLayer> Layers, int Active);

/// <summary>The layers of the open page, for the layers panel.</summary>
internal sealed partial class InkEngine
{
    public Task<LayersNow?> LayersAsync() => OnLayers(_ => { });

    public Task<LayersNow?> UseLayerAsync(int id) => OnLayers(p => p.SetActiveLayer(id));

    /// <summary>A new layer above the one being written on, which then takes its place.</summary>
    public Task<LayersNow?> AddLayerAsync() => OnLayers(p =>
    {
        var after = PageLayers.Add(p.Layout, p.ActiveLayer, out int id);
        if (ReferenceEquals(after, p.Layout)) return;
        ChangeLayers(new LayoutCommand(p.Layout, after));
        p.SetActiveLayer(id);
    });

    public Task<LayersNow?> ChangeLayerAsync(int id, Func<PageLayer, PageLayer> change) => OnLayers(p => ChangeLayers(p, PageLayers.Change(p.Layout, id, change)));

    public Task<LayersNow?> MoveLayerAsync(int id, int steps) => OnLayers(p => ChangeLayers(p, PageLayers.Move(p.Layout, id, steps)));

    public Task<LayersNow?> DeleteLayerAsync(int id) => OnLayers(p =>
    {
        bool active = p.ActiveLayer == id;
        if (LayerOps.Delete(p, id) is not { } cmd) return;
        ChangeLayers(cmd);
        if (active) p.SetActiveLayer(LayerOps.Default(p.Layout));
    });

    public Task<LayersNow?> MergeLayerDownAsync(int id) => OnLayers(p =>
    {
        int at = PageLayers.IndexOf(p.Layout, id);
        if (at == 0) return;
        int below = PageLayers.Of(p.Layout)[at - 1].Id;
        bool active = p.ActiveLayer == id;
        ChangeLayers(LayerOps.MergeDown(p, id)!);
        if (active) p.SetActiveLayer(below);
    });

    public Task<LayersNow?> DuplicateLayerAsync(int id) => OnLayers(p =>
    {
        if (LayerOps.Duplicate(p, id, out int copy) is not { } cmd) return;
        ChangeLayers(cmd);
        p.SetActiveLayer(copy);
    });

    /// <summary>Everything on the open page as it is now. All of it is immutable, so other threads can draw it.</summary>
    public Task<PageContent?> PageNowAsync()
    {
        var tcs = new TaskCompletionSource<PageContent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ink.TryEnqueue(() => tcs.TrySetResult(_page is { } p ? new PageContent(p.Layout, p.Strokes.ToArray(), p.Texts.ToArray(), p.Images.ToArray()) : null))) tcs.TrySetResult(null);
        return tcs.Task;
    }

    public void SelectionToLayer(int id) => _ink.TryEnqueue(() =>
    {
        if (_page is null || _selection.IsEmpty) return;
        if (_page.IsEditable(id)) { ApplyToSelection(SelectionOps.ToLayer(_selection, id)); return; }
        // It can't stay selected where nothing can be changed.
        _page.Execute(SelectionOps.ToLayer(_selection, id));
        ClearSelection();
        RequestRender();
    });

    private void ChangeLayers(Page page, PageLayout after)
    {
        if (after != page.Layout) ChangeLayers(new LayoutCommand(page.Layout, after));
    }

    private void ChangeLayers(IUndoCommand cmd)
    {
        ClearSelection(); // it may be on a layer that is now hidden or locked
        _page!.Execute(cmd);
        RequestRender();
        NotifyScrollState();
    }

    private Task<LayersNow?> OnLayers(Action<Page> act)
    {
        var tcs = new TaskCompletionSource<LayersNow?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ink.TryEnqueue(() =>
        {
            if (_page is null) { tcs.TrySetResult(null); return; }
            DrainCommits();
            try { act(_page); }
            finally { tcs.TrySetResult(new LayersNow(PageLayers.Of(_page.Layout).ToArray(), _page.ActiveLayer)); }
        })) tcs.TrySetResult(null);
        return tcs.Task;
    }
}
