using System;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Nib.App.Platform;

namespace Nib.App.Shell;

/// <summary>The mouse cursor the page wants (<see cref="Ink.InkEngine.CursorKindChanged"/>).</summary>
public enum CanvasCursorKind { Arrow, Cross, IBeam, Hand, Blank, Resize }

/// <summary>
/// The page surface: wraps only the page's swap-chain panel. It takes the page's mouse input in XAML (the page's own input
/// source takes only pen and touch, so Windows can hand Precision Touchpad pans to the InteractionTracker), and it shows the
/// mouse cursor the page asks for. UI thread only.
/// </summary>
public sealed partial class CanvasSurfaceHost : Grid, IDisposable
{
    private InputCursor? _arrow, _cross, _ibeam, _hand, _blank, _resize;
    private bool _blankTried;
    private CanvasCursorKind? _applied;

    /// <summary>Shows <paramref name="kind"/> while the mouse is over the page (a blank cursor falls back to the cross).</summary>
    public void ApplyCursor(CanvasCursorKind kind)
    {
        if (_applied == kind) return;
        _applied = kind;
        InputCursor? cursor = kind switch
        {
            CanvasCursorKind.Arrow => _arrow ??= InputSystemCursor.Create(InputSystemCursorShape.Arrow),
            CanvasCursorKind.IBeam => _ibeam ??= InputSystemCursor.Create(InputSystemCursorShape.IBeam),
            CanvasCursorKind.Hand => _hand ??= InputSystemCursor.Create(InputSystemCursorShape.Hand),
            CanvasCursorKind.Blank => Blank(),
            CanvasCursorKind.Resize => _resize ??= InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast),
            _ => null,
        };
        ProtectedCursor = cursor ?? (_cross ??= InputSystemCursor.Create(InputSystemCursorShape.Cross));
    }

    private InputCursor? Blank()
    {
        if (!_blankTried)
        {
            _blankTried = true;
            _blank = CursorHider.CreateBlankCursor();
        }
        return _blank;
    }

    public void Dispose()
    {
        try { ProtectedCursor = null; } catch (Exception) { }
        _arrow?.Dispose(); _arrow = null;
        _cross?.Dispose(); _cross = null;
        _ibeam?.Dispose(); _ibeam = null;
        _hand?.Dispose(); _hand = null;
        _blank?.Dispose(); _blank = null;
        _resize?.Dispose(); _resize = null;
        _applied = null;
    }
}
