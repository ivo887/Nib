using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Nib.App.Ink;
using Nib.App.Platform;
using Nib.App.Shell;
using Nib.App.Text;
using Nib.App.Windowing;
using Nib.Core.Device;
using Nib.Core.Layout;
using Nib.Core.Model;
using Windows.Foundation;

namespace Nib.App;

/// <summary>
/// Two pages side by side. The page on the left is the one the navigator and the title box belong to; the one at the side has its
/// own engine (<see cref="SidePane"/>). Tools belong to both; undo, menus, keys and pasting go to the page touched last.
/// A page is never open twice: it is stored and let go of by one engine before the other one loads it (<see cref="ArrangeAsync"/>).
/// </summary>
public sealed partial class MainWindow
{
    private SidePane? _side;
    private TextFormatBar? _sideFormatBar;
    private Border? _mainMark;
    private bool _sideActive;
    private (bool Undo, bool Redo) _mainUndo;
    private long _mainShown, _lastSidePage;

    private bool SideOpen => _side is { Open: true };
    private bool SideActive => _sideActive && SideOpen;

    // The engine, text editor, surface and page that commands work on.
    private InkEngine? Acting => SideActive ? _side!.Engine : _engine;
    private TextEditorOverlay? ActingEditor => SideActive ? _side!.Editor : _editor;
    private FrameworkElement ActingPanel => SideActive ? _side!.Panel : InkPanel;
    private long ActingPageId => SideActive ? _side!.PageId : _pageId;

    private void EachEngine(Action<InkEngine> act)
    {
        if (_engine is not null) act(_engine);
        if (_side is not null) act(_side.Engine);
    }

    private void CommitText()
    {
        _editor?.Commit();
        _side?.Editor.Commit();
    }

    /// <summary>Stores what was just written on the pages that are open, for what reads them from the database.</summary>
    private async Task StorePagesAsync()
    {
        if (_engine is not null) await _engine.SnapshotCurrentPage();
        if (SideOpen) await _side!.Engine.SnapshotCurrentPage();
    }

    private void ForgetDeleted(long pageId)
    {
        _engine?.ForgetPage(pageId, deleted: true);
        if (_mainShown == pageId) _mainShown = 0;
        if (_lastSidePage == pageId) _lastSidePage = 0;
        if (_side is not { } side || (side.PageId != pageId && side.Held != pageId)) return;
        side.Engine.ForgetPage(pageId, deleted: true);
        if (side.PageId == pageId) CloseSide();
    }

    private void ShowRulerWhereWriting()
    {
        _engine?.ShowRuler(_toolbar.RulerOn && !SideActive);
        _side?.Engine.ShowRuler(_toolbar.RulerOn && SideActive);
    }

    // ---- which page is where ----

    private void ToggleSide()
    {
        if (SideOpen) { CloseSide(); return; }
        OpenSide(_lastSidePage != _pageId && _pages.Any(p => p.Id == _lastSidePage) ? _lastSidePage : OtherPage());
    }

    /// <summary>The page after the open one, else the one before it, else any other.</summary>
    private long OtherPage()
    {
        var here = CurrentSectionPages();
        int i = FindPageIndex(here, _pageId);
        if (i >= 0 && i + 1 < here.Count) return here[i + 1].Id;
        if (i > 0) return here[i - 1].Id;
        return _pages.FirstOrDefault(p => p.Id != _pageId)?.Id ?? 0;
    }

    private void OpenSide(long pageId)
    {
        if (_engine is null || _storage is null || _pictures is null) return;
        if (SideOpen && _side!.PageId == pageId) { UseSide(true); return; }
        if (!SideOpen && !SplitMath.Fits(PageHost.ActualWidth)) { ShowToast("Make the window wider to see two pages side by side"); return; }
        if (pageId == _pageId && SideOpen) { SwapSides(); return; }
        long left = pageId == _pageId ? OtherPage() : _pageId;
        if (pageId == 0 || left == 0) { ShowToast("Add another page first, then open the two side by side"); return; }
        CommitText();
        if (left != _pageId) OpenPage(left);
        var side = _side ??= CreateSide();
        side.PageId = _lastSidePage = pageId;
        side.ShowTitle(_pages.FirstOrDefault(p => p.Id == pageId)?.Title ?? "");
        if (!side.Open)
        {
            side.Open = true;
            ApplySideTheme(Root.ActualTheme == ElementTheme.Dark);
            LayOutSides();
            UiAnimator.FadeIn(side);
            ShowActiveSide();
        }
        Run(ArrangeAsync());
    }

    private void CloseSide()
    {
        if (_side is not { Open: true } side) return;
        CommitText();
        UseSide(false);
        side.Open = false;
        side.PageId = 0;
        UiAnimator.Cancel(side);
        side.Visibility = Visibility.Collapsed;
        LayOutSides();
        ShowActiveSide();
        Run(ArrangeAsync());
    }

    private void SwapSides()
    {
        if (SideOpen) OpenPage(_side!.PageId);
    }

    /// <summary>Opens the page on the left. A page that is at the side changes places with the one it replaces.</summary>
    private void ShowInMain(long pageId)
    {
        long before = _mainShown;
        _mainShown = pageId;
        if (SideOpen && _side!.PageId == pageId)
        {
            if (before == 0 || before == pageId) { CloseSide(); return; }
            _side.PageId = _lastSidePage = before;
            _side.ShowTitle(_pages.FirstOrDefault(p => p.Id == before)?.Title ?? "");
            Run(ArrangeAsync());
        }
        else if (_arranging || _side?.Held == pageId) Run(ArrangeAsync());
        else _engine?.ShowPage(pageId);
    }

    private bool _arranging, _arrangeAgain;

    /// <summary>
    /// Brings the engines in line with the pages wanted on the left and at the side. One hand-over at a time; whatever was asked
    /// for meanwhile is done by the next round.
    /// </summary>
    private async Task ArrangeAsync()
    {
        _arrangeAgain = true;
        if (_arranging || _side is not { } side || _engine is not { } main) return;
        _arranging = true;
        try
        {
            while (_arrangeAgain)
            {
                _arrangeAgain = false;
                long want = side.PageId, held = side.Held;
                if (want != held)
                {
                    if (want != 0) await side.Ready;
                    var back = held != 0 ? await side.Engine.ReleasePageAsync(held) : null;
                    var over = want != 0 ? await main.ReleasePageAsync(want) : null;
                    if (held != 0) main.TakeOver(held, back);
                    if (want != 0) side.Engine.TakeOver(want, over);
                    side.Held = want;
                }
                if (_mainShown != 0 && _mainShown != side.Held) main.ShowPage(_mainShown);
                if (want != 0) side.Engine.ShowPage(want);
            }
        }
        finally { _arranging = false; }
    }

    // ---- the pane ----

    private async Task StartTouchpadAsync(SidePane side)
    {
        await side.Ready; // laid out: the tracker's surface has its size
        side.Touchpad.Start(() => CursorIn(side.Panel), Settings.Animations.AllowCanvas(Settings.PerformanceProfile));
    }

    private SidePane CreateSide()
    {
        var side = new SidePane(_ui, _storage!, _pictures!, CurrentToolState());
        Grid.SetColumn(side, 1);
        Canvas.SetZIndex(side, 10);

        var e = side.Engine;
        e.SetTags(_tags.Values);
        e.SetDarkMode(_darkPages, Settings.OledBlackPages);
        e.SetThemeColors(DesignTokens.DeskArgb(false), DesignTokens.DeskArgb(true), DesignTokens.AccentArgb(false), DesignTokens.AccentArgb(true), _paperDark);
        e.SetRefreshRate(Win32.RefreshRate(_windows.Hwnd));
        e.SetLowLatencyMode(Settings.LowLatencyMode, Settings.VerticalSync);
        e.SetAntiAliasing(Settings.AntiAliasing);
        e.SetWheelScrollScale(Win32.WheelScrollScale());
        e.ConfigureDevice(Settings.PerformanceModeWhileWriting, CpuTopology.PerformanceCores(_device.Cores), _tuning);
        e.SetCanvasMotion(Settings.Animations.AllowCanvas(Settings.PerformanceProfile), Settings.Animations.DurationMs);
        Run(StartTouchpadAsync(side));
        e.ColorPicked = color => OnUi(() => OnColorPicked(color));
        e.LinkOpened = link => OnUi(() =>
        {
            if (!PageLink.TryPage(link, out long id)) OpenLink(link);
            else if (id == _pageId) UseSide(false); // it is the page next to this one
            else if (_pages.Any(p => p.Id == id)) OpenSide(id);
            else ShowToast("That page is no longer there");
        });
        e.RulerClosed = () => _toolbar.RulerOn = false;
        e.Pressed = () => OnUi(() => UseSide(true));
        _engine!.Pressed = () => OnUi(() => UseSide(false));

        side.Editor.DarkPages = _darkPages;
        side.Editor.EditingEnded += () => SetPageShortcutsEnabled(true);
        side.Editor.PageTitle = PageTitleAsync;
        var bar = new Border
        {
            Visibility = Visibility.Collapsed, Padding = new Thickness(6, 4, 6, 4), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };
        Grid.SetColumnSpan(bar, 2);
        Canvas.SetZIndex(bar, 26);
        _sideFormatBar = new TextFormatBar(bar, PageHost, EdgeToolbarHost, side.Editor)
        {
            Origin = () => side.Origin(PageHost),
            Pages = async () => await _storage!.Read(s => s.ListAllPagesWithContext()),
        };

        side.Swap = SwapSides;
        side.CloseAsked = CloseSide;
        side.PickPage = at => Run(PickSidePageAsync(at));
        side.HistoryChanged = () => { if (!SideActive) return; _toolbar.SetUndoState(side.History.Undo, side.History.Redo); RefreshLayers(); };
        side.Selected = bounds =>
        {
            if (!SideActive) return;
            if (bounds is { } r)
            {
                var o = side.Origin(PageHost);
                bounds = new Rect(r.X + o.X, r.Y + o.Y, r.Width, r.Height);
            }
            ShowSelectionBar(bounds);
        };
        side.MenuAsked = (at, hasSelection, canPaste) => { UseSide(true); ShowPageMenu(at, hasSelection, canPaste); };
        side.Status = message => ShowToast(message);
        side.EditStarted = () => { UseSide(true); SetPageShortcutsEnabled(false); };
        side.Zoomed = zoom => { if (SideActive) SyncZoomIndicator(zoom, allowShow: true); };
        side.Dragged = width =>
        {
            if (width <= 0) { CloseSide(); return; }
            Settings.SplitRatio = SplitMath.Clamp(1 - width / Math.Max(1, PageHost.ActualWidth), PageHost.ActualWidth);
            _settings.SaveSoon();
            LayOutSides();
        };
        side.EvenOut = () => { Settings.SplitRatio = 0.5; _settings.SaveSoon(); LayOutSides(); };

        _mainMark = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Opacity = 0 };
        Canvas.SetZIndex(_mainMark, 12);
        PageHost.Children.Add(_mainMark);
        PageHost.Children.Add(side);
        PageHost.Children.Add(bar);
        PageHost.SizeChanged += (_, _) => { if (SideOpen) LayOutSides(); };
        return side;
    }

    private async Task PickSidePageAsync(FrameworkElement at)
    {
        if (_storage is null) return;
        var pages = await _storage.Read(s => s.ListAllPagesWithContext());
        if (SideOpen) PagePicker.Show(at, pages.Where(p => p.PageId != _side!.PageId).ToList(), OpenSide);
    }

    private void LayOutSides()
    {
        double left = SideOpen ? SplitMath.Clamp(Settings.SplitRatio, PageHost.ActualWidth) : 1;
        MainPaneCol.Width = new GridLength(left, GridUnitType.Star);
        SidePaneCol.Width = SideOpen ? new GridLength(1 - left, GridUnitType.Star) : new GridLength(0);
        PlaceToolbarBelowHeader();
    }

    /// <summary>The floating toolbar is centered over both pages: at the top it stays clear of the header at the side.</summary>
    private void PlaceToolbarBelowHeader()
    {
        if (Settings.ToolbarDock != DockSide.Top) return;
        EdgeToolbarHost.Margin = new Thickness(12, SideOpen ? 12 + SidePane.HeaderHeight : 12, 12, 12);
    }

    private void ApplySideTheme(bool dark)
    {
        if (_side is null) return;
        _side.ApplyTheme(dark);
        _sideFormatBar?.ApplyTheme(dark, _tuning.SolidOverlays);
        if (_mainMark is not null) _mainMark.Background = DesignTokens.AccentBrush(dark);
    }

    private void UseSide(bool side)
    {
        if (_side is null || (side && !SideOpen) || _sideActive == side) return;
        ActingEditor?.Commit();
        Acting?.Deselect();
        ShowSelectionBar(null);
        _sideActive = side;
        var (undo, redo) = side ? _side.History : _mainUndo;
        _toolbar.SetUndoState(undo, redo);
        if (_toolbar.RulerOn) ShowRulerWhereWriting();
        ShowActiveSide();
        RefreshLayers(now: true);
    }

    /// <summary>A line at the top of one page says that the tools, menus and keys work on it.</summary>
    private void ShowActiveSide()
    {
        _side?.ShowActive(SideActive);
        if (_mainMark is not null) _mainMark.Opacity = SideOpen && !SideActive ? 1 : 0;
    }
}
