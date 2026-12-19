using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nib.App.Ink;
using Nib.App.Platform;
using Nib.App.Services;
using Nib.App.Shell;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.App;

/// <summary>The layers panel beside the page: which layer to write on, what is on each, and hiding, locking, naming and ordering them.</summary>
public sealed partial class MainWindow
{
    private const double LayersNeedWidth = 720; // with less the panel floats over the page instead of taking room from it
    private const int LayerPictureWidth = 168, LayerPictureHeight = 180; // three times the size on screen
    private LayersPanel? _layers;
    private DispatcherQueueTimer? _layerTimer;
    private readonly Dictionary<int, int> _layerPictures = new(); // what the picture of each layer was made of
    private bool _layersDrawing, _layersDrawAgain;

    private bool LayersOpen => _layers is { Visibility: Visibility.Visible };

    private void ToggleLayers() => ShowLayers(!LayersOpen);

    private void ShowLayers(bool open)
    {
        if (open && _layers is null)
        {
            _layers = new LayersPanel { Visibility = Visibility.Collapsed };
            Grid.SetRow(_layers, 1);
            Canvas.SetZIndex(_layers, 30);
            _layers.ApplyTheme(Root.ActualTheme == ElementTheme.Dark, !Settings.SidebarOnRight); // before it is shown: buttons read their colors once
            ContentColumn.Children.Add(_layers);
            _layers.CloseAsked = () => ShowLayers(false);
            _layers.Asked = (act, id) => OnLayerAsked(act, id);
            _layers.Moved = (id, steps) => ChangeLayers(e => e.MoveLayerAsync(id, steps));
            _layers.Renamed = (id, name) => ChangeLayers(e => e.ChangeLayerAsync(id, l => l with { Name = name }));
            _layerTimer = UiTimers.Create(_ui, 600, () => Run(DrawLayersAsync()));
            ContentColumn.SizeChanged += (_, e) => { if (LayersOpen && e.NewSize.Width != e.PreviousSize.Width) PlaceLayers(); };
        }
        if (_layers is not { } panel || open == LayersOpen) return;
        panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        PlaceLayers();
        if (Settings.LayersOpen != open) { Settings.LayersOpen = open; _settings.SaveSoon(); }
        if (open) RefreshLayers(now: true);
    }

    private void PlaceLayers()
    {
        if (_layers is not { } panel) return;
        bool right = !Settings.SidebarOnRight; // across from the navigator
        bool beside = LayersOpen && ContentColumn.ActualWidth >= LayersNeedWidth;
        LayersLeftCol.Width = new GridLength(beside && !right ? LayersPanel.PanelWidth : 0);
        LayersRightCol.Width = new GridLength(beside && right ? LayersPanel.PanelWidth : 0);
        Grid.SetColumn(panel, beside ? right ? 2 : 0 : 1);
        panel.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        panel.ApplyTheme(Root.ActualTheme == ElementTheme.Dark, right);
    }

    private void OnLayerAsked(LayerAct act, int id)
    {
        switch (act)
        {
            case LayerAct.Use: ChangeLayers(e => e.UseLayerAsync(id)); break;
            case LayerAct.ShowHide: ChangeLayers(e => e.ChangeLayerAsync(id, l => l with { Hidden = !l.Hidden })); break;
            case LayerAct.Lock: ChangeLayers(e => e.ChangeLayerAsync(id, l => l with { Locked = !l.Locked })); break;
            case LayerAct.Duplicate: ChangeLayers(e => e.DuplicateLayerAsync(id)); break;
            case LayerAct.MergeDown: ChangeLayers(e => e.MergeLayerDownAsync(id)); break;
            case LayerAct.Add: ChangeLayers(e => e.AddLayerAsync()); break;
            case LayerAct.Delete:
                ChangeLayers(e => e.DeleteLayerAsync(id));
                ShowToast("Layer deleted", 6000, "Undo", () => Acting?.Undo());
                break;
        }
    }

    private void ChangeLayers(Func<InkEngine, Task<LayersNow?>> act) => Run(async () =>
    {
        if (Acting is not { } engine) return;
        CommitText();
        if (await act(engine) is { } now && engine == Acting) _layers?.Show(now);
        RefreshLayers();
    });

    private async Task AddLayerAsync()
    {
        if (Acting is not { } engine) return;
        CommitText();
        if (await engine.AddLayerAsync() is not { } now) return;
        _layers?.Show(now);
        RefreshLayers();
        if (!LayersOpen) ShowToast("Writing on " + now.Layers.First(l => l.Id == now.Active).Name);
    }

    /// <summary>The page changed, or another one is worked on: the list is brought up to date now, the pictures when the pen rests.</summary>
    private void RefreshLayers(bool now = false)
    {
        if (!LayersOpen || _layers is not { } panel || _layerTimer is null) return;
        Run(async () => { if (Acting is { } engine && await engine.LayersAsync() is { } l && engine == Acting) panel.Show(l); });
        _layerTimer.Stop();
        if (now) Run(DrawLayersAsync()); else _layerTimer.Start();
    }

    private async Task DrawLayersAsync()
    {
        if (_layersDrawing) { _layersDrawAgain = true; return; }
        _layersDrawing = true;
        try
        {
            do
            {
                _layersDrawAgain = false;
                if (!LayersOpen || _layers is not { } panel || _pagePictures is null || Acting is not { } engine || await engine.PageNowAsync() is not { } page) return;
                var look = Look;
                var layers = PageLayers.Of(page.Layout!);
                var parts = await Task.Run(() => SplitLayers(page, look.Key));
                for (int i = 0; i < layers.Count; i++)
                {
                    int id = layers[i].Id;
                    if (_layerPictures.TryGetValue(id, out int known) && known == parts[i].Key) continue;
                    if (await _pagePictures.LayerAsync(page, parts[i].Content, LayerPictureWidth, LayerPictureHeight, look) is not { } png || engine != Acting) break;
                    panel.SetPicture(id, await ToBitmapAsync(png), look.Dark ? look.TrueBlack ? 0u : look.PaperDark : 0xFFFFFFu);
                    _layerPictures[id] = parts[i].Key;
                }
            } while (_layersDrawAgain);
        }
        finally { _layersDrawing = false; }
    }

    /// <summary>The content of each layer, with a number that changes when the layer would look different.</summary>
    private static (PageContent Content, int Key)[] SplitLayers(PageContent page, int look)
    {
        int n = PageLayers.Of(page.Layout!).Count;
        var ink = new List<Stroke>[n];
        var text = new List<TextContainer>[n];
        var images = new List<ImageItem>[n];
        var keys = new HashCode[n];
        var around = PagePictures.LayerArea(page, LayerPictureWidth, LayerPictureHeight);
        for (int i = 0; i < n; i++)
        {
            (ink[i], text[i], images[i]) = (new(), new(), new());
            keys[i].Add(look);
            keys[i].Add(around);
        }
        // Nothing on a page is ever changed in place, so another object is another look.
        foreach (var s in page.Strokes) { int l = PageLayers.IndexOf(page.Layout!, s.Layer); ink[l].Add(s); keys[l].Add(RuntimeHelpers.GetHashCode(s)); }
        foreach (var t in page.Texts) { int l = PageLayers.IndexOf(page.Layout!, t.Layer); text[l].Add(t); keys[l].Add(RuntimeHelpers.GetHashCode(t)); }
        foreach (var m in page.Images) { int l = PageLayers.IndexOf(page.Layout!, m.Layer); images[l].Add(m); keys[l].Add(RuntimeHelpers.GetHashCode(m)); }
        var parts = new (PageContent, int)[n];
        for (int i = 0; i < n; i++) parts[i] = (new PageContent(page.Layout, ink[i], text[i], images[i]), keys[i].ToHashCode());
        return parts;
    }

    /// <summary>"Move to layer" in the menu of a selection, when the page has more than one.</summary>
    private void FillMoveToLayer(MenuFlyout menu)
    {
        if (Acting is not { } engine) return;
        var sub = MenuKit.Sub(menu, "Move to layer", "\uE81E");
        sub.Visibility = Visibility.Collapsed;
        Run(async () =>
        {
            if (await engine.LayersAsync() is not { Layers.Count: > 1 } now) return;
            for (int i = now.Layers.Count - 1; i >= 0; i--)
            {
                var layer = now.Layers[i];
                MenuKit.Item(sub, layer.Name, null, () => engine.SelectionToLayer(layer.Id));
            }
            sub.Visibility = Visibility.Visible;
        });
    }
}
