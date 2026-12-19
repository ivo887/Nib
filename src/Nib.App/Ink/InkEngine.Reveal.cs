using System;
using Microsoft.UI.Dispatching;
using Nib.Core.Geometry;

namespace Nib.App.Ink;

internal sealed partial class InkEngine
{
    private (long Page, long Text, RectF Area) _reveal;
    private DispatcherQueueTimer? _revealTimer;

    /// <summary>Scrolls to a text box (or <paramref name="area"/> when <paramref name="textId"/> is 0) and marks it for a moment. Waits until the page is open.</summary>
    public void Reveal(long pageId, long textId, RectF area) => _ink.TryEnqueue(() =>
    {
        _reveal = (pageId, textId, area);
        ApplyReveal();
    });

    /// <summary>For the --ui-check run only: draws the page view into a picture file.</summary>
    internal void UiCheckRender(string path, Action done)
    {
        if (!_ink.TryEnqueue(async () =>
        {
            try
            {
                if (_renderer is not null && _device is not null)
                {
                    using var shot = new Microsoft.Graphics.Canvas.CanvasRenderTarget(_device, _w, _h, 96 * _scale);
                    _renderer.RenderTo(shot);
                    await shot.SaveAsync(path);
                }
            }
            catch (Exception e) { Services.CrashLog.Write(e); }
            finally { done(); }
        })) done();
    }

    /// <summary>For the --ui-check run only: opens a text box for typing.</summary>
    internal void UiCheckEditText(long id) => _ink.TryEnqueue(() =>
    {
        if (_page?.FindText(id) is { } c) BeginTextEdit(c, isNew: false, caretParagraph: 0);
    });

    private void ApplyReveal()
    {
        if (_page is null || _renderer is null || _reveal.Page != _page.Id) return;
        var area = _reveal.Text != 0 ? _page.FindText(_reveal.Text)?.Bounds ?? RectF.Empty : _reveal.Area;
        _reveal = default;
        if (area.IsEmpty) return;
        var visible = _view.VisiblePageRect;
        // Already in view: marking it is enough, moving the page would only disorient.
        if (area.Left < visible.Left || area.Right > visible.Right || area.Top < visible.Top || area.Bottom > visible.Bottom)
        {
            float zoom = _view.State.Zoom;
            float x = area.Width > visible.Width ? area.Left - 24 : (area.Left + area.Right - visible.Width) / 2;
            float y = area.Height > visible.Height ? area.Top - 24 : (area.Top + area.Bottom) / 2 - visible.Height / 3;
            ScrollViewTo(-x * zoom, -y * zoom, dragging: false, glide: true);
        }
        _renderer.Marked = area;
        RequestRender();
        if (_revealTimer is null)
        {
            _revealTimer = _ink.CreateTimer();
            _revealTimer.IsRepeating = false;
            _revealTimer.Interval = TimeSpan.FromMilliseconds(1600);
            _revealTimer.Tick += (_, _) =>
            {
                if (_renderer is null) return;
                _renderer.Marked = RectF.Empty;
                RequestRender();
            };
        }
        _revealTimer.Stop();
        _revealTimer.Start();
    }
}
