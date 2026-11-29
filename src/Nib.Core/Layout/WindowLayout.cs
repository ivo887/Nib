using System;
using System.Collections.Generic;

namespace Nib.Core.Layout;

/// <summary>Integer rectangle in physical screen pixels.</summary>
public readonly record struct RectI(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public RectI Intersect(RectI o)
    {
        int l = Math.Max(X, o.X), t = Math.Max(Y, o.Y), r = Math.Min(Right, o.Right), b = Math.Min(Bottom, o.Bottom);
        return r > l && b > t ? new RectI(l, t, r - l, b - t) : default;
    }

    public bool Contains(RectI o) => !IsEmpty && !o.IsEmpty && o.X >= X && o.Y >= Y && o.Right <= Right && o.Bottom <= Bottom;
}

public enum ScreenEdge { None, Left, Top, Right, Bottom }

/// <summary>Insets in DIPs.</summary>
public readonly record struct Insets(double Left, double Top, double Right, double Bottom)
{
    public static readonly Insets Zero = new(0, 0, 0, 0);
}

/// <summary>Where the toolbar docks. Left/right docking keeps tools away from the writing hand.</summary>
public enum DockSide : byte { Top = 0, Bottom = 1, Left = 2, Right = 3 }

/// <summary>Everything the safe-area calculation needs, captured on the UI thread.</summary>
public readonly record struct ScreenContext(
    RectI ClientRectScreen,
    RectI MonitorRect,
    RectI WorkArea,
    bool IsFullScreen,
    bool IsMaximized,
    ScreenEdge AutoHideTaskbarEdge,
    RectI InputPaneOccluded,
    double RasterizationScale);

/// <summary>
/// Computes the insets that keep the toolbar, sidebar and page edges clear of the taskbar, an auto-hide
/// taskbar's reveal strip, the touch keyboard and the handwriting panel. Pure function, unit-tested
/// for every taskbar edge.
/// </summary>
public static class SafeAreaCalculator
{
    /// <summary>Width of the strip kept free at an auto-hide taskbar edge, in DIPs.</summary>
    public const double AutoHideStrip = 2;

    public static Insets Compute(in ScreenContext c)
    {
        double s = c.RasterizationScale > 0 && double.IsFinite(c.RasterizationScale) ? c.RasterizationScale : 1;
        var client = c.ClientRectScreen;
        if (client.IsEmpty) return Insets.Zero;

        double l = 0, t = 0, r = 0, b = 0;

        // 1. Never lay out under a visible taskbar: any part of the client outside the work area is unsafe.
        //    (A full-screen window covers the taskbar by design, so the monitor rect is the limit there.)
        var safe = c.IsFullScreen ? c.MonitorRect : c.WorkArea;
        if (!safe.IsEmpty)
        {
            l = Math.Max(l, (safe.X - client.X) / s);
            t = Math.Max(t, (safe.Y - client.Y) / s);
            r = Math.Max(r, (client.Right - safe.Right) / s);
            b = Math.Max(b, (client.Bottom - safe.Bottom) / s);
        }

        // 2. Auto-hide taskbar: when our client touches that monitor edge, keep a thin strip free so the
        //    pen or mouse reaching the edge reveals the taskbar instead of pressing one of our buttons.
        if (c.AutoHideTaskbarEdge != ScreenEdge.None && !c.IsFullScreen && !c.MonitorRect.IsEmpty)
        {
            const int touch = 2;
            switch (c.AutoHideTaskbarEdge)
            {
                case ScreenEdge.Left when client.X <= c.MonitorRect.X + touch: l = Math.Max(l, AutoHideStrip); break;
                case ScreenEdge.Top when client.Y <= c.MonitorRect.Y + touch: t = Math.Max(t, AutoHideStrip); break;
                case ScreenEdge.Right when client.Right >= c.MonitorRect.Right - touch: r = Math.Max(r, AutoHideStrip); break;
                case ScreenEdge.Bottom when client.Bottom >= c.MonitorRect.Bottom - touch: b = Math.Max(b, AutoHideStrip); break;
            }
        }

        // 3. Touch keyboard / handwriting panel: inset the side the panel covers.
        var occ = c.InputPaneOccluded.Intersect(client);
        if (!occ.IsEmpty)
        {
            bool spansWidth = occ.Width >= client.Width * 0.6;
            bool spansHeight = occ.Height >= client.Height * 0.6;
            if (spansWidth && occ.Bottom >= client.Bottom - 1) b = Math.Max(b, (client.Bottom - occ.Y) / s);
            else if (spansWidth && occ.Y <= client.Y + 1) t = Math.Max(t, (occ.Bottom - client.Y) / s);
            else if (spansHeight && occ.X <= client.X + 1) l = Math.Max(l, (occ.Right - client.X) / s);
            else if (spansHeight && occ.Right >= client.Right - 1) r = Math.Max(r, (client.Right - occ.X) / s);
            else if (occ.Bottom >= client.Bottom - 1) b = Math.Max(b, (client.Bottom - occ.Y) / s);
            else if (occ.Y <= client.Y + 1) t = Math.Max(t, (occ.Bottom - client.Y) / s);
            else if (occ.X <= client.X + 1) l = Math.Max(l, (occ.Right - client.X) / s);
            else if (occ.Right >= client.Right - 1) r = Math.Max(r, (client.Right - occ.X) / s);
            else b = Math.Max(b, (client.Bottom - occ.Y) / s); // floating panel: assume it covers the lower part
        }

        return new Insets(Round(l), Round(t), Round(r), Round(b));
    }

    private static double Round(double v) => Math.Max(0, Math.Ceiling(v * 2) / 2);
}

/// <summary>A window position remembered per monitor, relative to that monitor's work area so it survives
/// taskbar moves, resolution and scaling changes.</summary>
public sealed record SavedPlacement(double RelX, double RelY, double RelWidth, double RelHeight, bool Maximized, bool FullScreen);

public static class PlacementCalculator
{
    /// <summary>Smallest window we restore to, physical pixels.</summary>
    public const int MinWidth = 480, MinHeight = 360;

    /// <summary>Moves (and if needed shrinks) a window rect so it lies entirely inside the work area.</summary>
    public static RectI ClampToWorkArea(RectI window, RectI workArea)
    {
        if (workArea.IsEmpty) return window;
        int w = Math.Clamp(window.Width, Math.Min(MinWidth, workArea.Width), workArea.Width);
        int h = Math.Clamp(window.Height, Math.Min(MinHeight, workArea.Height), workArea.Height);
        int x = Math.Clamp(window.X, workArea.X, workArea.Right - w);
        int y = Math.Clamp(window.Y, workArea.Y, workArea.Bottom - h);
        return new RectI(x, y, w, h);
    }

    /// <summary>How far (physical pixels) a window edge may sit from the work area and still count as "filling" it. Covers the invisible resize borders.</summary>
    public const int FillTolerance = 16;

    /// <summary>True if the window covers the work area (within <see cref="FillTolerance"/> on every side).</summary>
    public static bool Fills(RectI window, RectI workArea) =>
        !workArea.IsEmpty
        && Math.Abs(window.X - workArea.X) <= FillTolerance && Math.Abs(window.Y - workArea.Y) <= FillTolerance
        && Math.Abs(window.Right - workArea.Right) <= FillTolerance && Math.Abs(window.Bottom - workArea.Bottom) <= FillTolerance;

    /// <summary>
    /// Where a restored window should go after the work area changed (taskbar moved, resized, auto-hide toggled): if it filled the old
    /// work area it fills the new one (keeping the same margins), otherwise it only moves enough to stay inside.
    /// </summary>
    public static RectI FollowWorkArea(RectI window, RectI oldWork, RectI newWork)
    {
        if (newWork.IsEmpty) return window;
        if (Fills(window, oldWork))
        {
            int w = newWork.Width - (oldWork.Width - window.Width);
            int h = newWork.Height - (oldWork.Height - window.Height);
            if (w > 0 && h > 0)
                return new RectI(newWork.X + (window.X - oldWork.X), newWork.Y + (window.Y - oldWork.Y), w, h);
            return ClampToWorkArea(new RectI(newWork.X, newWork.Y, Math.Max(w, 1), Math.Max(h, 1)), newWork);
        }
        return ClampToWorkArea(window, newWork);
    }

    public static SavedPlacement ToSaved(RectI window, RectI workArea, bool maximized, bool fullScreen) =>
        workArea.IsEmpty
            ? new SavedPlacement(0, 0, 1, 1, maximized, fullScreen)
            : new((window.X - workArea.X) / (double)workArea.Width,
                  (window.Y - workArea.Y) / (double)workArea.Height,
                  window.Width / (double)workArea.Width,
                  window.Height / (double)workArea.Height,
                  maximized, fullScreen);

    public static RectI FromSaved(SavedPlacement p, RectI workArea)
    {
        if (workArea.IsEmpty) return default;
        if (!double.IsFinite(p.RelX) || !double.IsFinite(p.RelY) || !double.IsFinite(p.RelWidth) || !double.IsFinite(p.RelHeight))
            return DefaultFor(workArea);
        var r = new RectI(
            workArea.X + (int)Math.Round(p.RelX * workArea.Width),
            workArea.Y + (int)Math.Round(p.RelY * workArea.Height),
            (int)Math.Round(p.RelWidth * workArea.Width),
            (int)Math.Round(p.RelHeight * workArea.Height));
        return ClampToWorkArea(r, workArea);
    }

    /// <summary>Default first-run placement: 80% of the work area, centered, portrait-friendly on tall screens.</summary>
    public static RectI DefaultFor(RectI workArea)
    {
        int w = (int)(workArea.Width * 0.8), h = (int)(workArea.Height * 0.85);
        return ClampToWorkArea(new RectI(workArea.X + (workArea.Width - w) / 2, workArea.Y + (workArea.Height - h) / 2, w, h), workArea);
    }
}

/// <summary>
/// Single collapsible tree navigator layout rules: overlays by default so opening/closing never reflows the canvas,
/// and supports explicit pinning on wide windows.
/// </summary>
public static class NavigatorLayoutRules
{
    // Two compact columns (sections rail + pages) since the 2026-11-29 side-menu redesign.
    public const double DefaultWidth = 320;
    public const double MinWidthForPinned = 900;

    public readonly record struct Decision(bool Inline, bool IsOpen, double Width);

    public static Decision Decide(double windowWidthDips, bool wantOpen, bool pinned, bool focusMode)
    {
        double w = double.IsFinite(windowWidthDips) ? Math.Max(0, windowWidthDips) : 0;
        double paneW = Math.Clamp(w > 0 ? Math.Min(DefaultWidth, w * 0.86) : DefaultWidth, 280, 340);
        bool inline = !focusMode && pinned && w >= MinWidthForPinned;
        return new Decision(inline, wantOpen, paneW);
    }
}

/// <summary>Edge-snapping math for dragging the floating toolbar dock toward any canvas edge.</summary>
public static class ToolbarDockMath
{
    public static DockSide NearestEdge(double x, double y, double width, double height)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(width) || !double.IsFinite(height) || width <= 1 || height <= 1)
            return DockSide.Top;

        double nx = Math.Clamp(x / width, 0.0, 1.0);
        double ny = Math.Clamp(y / height, 0.0, 1.0);
        double dTop = ny;
        double dBottom = 1.0 - ny;
        double dLeft = nx;
        double dRight = 1.0 - nx;

        double min = dTop;
        DockSide side = DockSide.Top;
        if (dBottom < min) { min = dBottom; side = DockSide.Bottom; }
        if (dLeft < min) { min = dLeft; side = DockSide.Left; }
        if (dRight < min) { side = DockSide.Right; }
        return side;
    }
}

/// <summary>2D projection and hit-mapping math for the canvas boundary & viewport minimap.</summary>
public static class MinimapMath
{
    public readonly record struct Rect2D(double X, double Y, double Width, double Height);

    public readonly record struct Layout(
        Rect2D WorldPageRect,
        Rect2D PageRect,
        Rect2D ContentRect,
        Rect2D ViewportRect,
        bool HasContent);

    public static bool ComputeWorld(in Input.ScrollState scroll, out Geometry.RectF world)
    {
        var h = scroll.Horizontal;
        var v = scroll.Vertical;
        double vw = Math.Max(1.0, h.ViewportSize);
        double vh = Math.Max(1.0, v.ViewportSize);
        var vis = new Geometry.RectF((float)h.Value, (float)v.Value, (float)(h.Value + vw), (float)(v.Value + vh));

        if (!scroll.IsInfinite && !scroll.PageBounds.IsEmpty)
        {
            world = scroll.PageBounds;
            if (!scroll.ContentBounds.IsEmpty) world = world.Union(scroll.ContentBounds);
            return world.Width > 0 && world.Height > 0;
        }

        double left = Math.Min(h.Minimum, vis.Left);
        double right = Math.Max(h.Maximum + vw, vis.Right);
        double top = Math.Min(v.Minimum, vis.Top);
        double bottom = Math.Max(v.Maximum + vh, vis.Bottom);
        world = new Geometry.RectF((float)left, (float)top, (float)right, (float)bottom);
        if (!scroll.ContentBounds.IsEmpty) world = world.Union(scroll.ContentBounds);
        return world.Width > 0 && world.Height > 0;
    }

    public static bool Project(
        in Input.ScrollState scroll,
        double mapWidth,
        double mapHeight,
        out Layout layout,
        double padding = 6.0)
    {
        layout = default;
        if (mapWidth <= padding * 2 || mapHeight <= padding * 2 || !ComputeWorld(scroll, out var world))
            return false;

        double availW = mapWidth - padding * 2;
        double availH = mapHeight - padding * 2;
        double scale = Math.Min(availW / world.Width, availH / world.Height);
        if (!double.IsFinite(scale) || scale <= 0) return false;

        double ox = padding + (availW - world.Width * scale) * 0.5;
        double oy = padding + (availH - world.Height * scale) * 0.5;

        Rect2D Map(Geometry.RectF r) => new(
            ox + (r.Left - world.Left) * scale,
            oy + (r.Top - world.Top) * scale,
            Math.Max(2.0, r.Width * scale),
            Math.Max(2.0, r.Height * scale));

        var vis = new Geometry.RectF(
            (float)scroll.Horizontal.Value,
            (float)scroll.Vertical.Value,
            (float)(scroll.Horizontal.Value + Math.Max(1.0, scroll.Horizontal.ViewportSize)),
            (float)(scroll.Vertical.Value + Math.Max(1.0, scroll.Vertical.ViewportSize)));
        // Clamp viewport visual box cleanly within world+small margin so fixed pages fitting an axis highlight the whole axis.
        var clampedVis = new Geometry.RectF(
            Math.Max(world.Left, vis.Left),
            Math.Max(world.Top, vis.Top),
            Math.Min(world.Right, vis.Right),
            Math.Min(world.Bottom, vis.Bottom));
        if (clampedVis.Width <= 0 || clampedVis.Height <= 0) clampedVis = vis;

        var pageRect = !scroll.PageBounds.IsEmpty ? Map(scroll.PageBounds) : Map(world);
        bool hasContent = !scroll.ContentBounds.IsEmpty;
        var contentRect = hasContent ? Map(scroll.ContentBounds) : default;
        var rawVp = Map(clampedVis);
        double minW = Math.Min(6.0, pageRect.Width);
        double minH = Math.Min(6.0, pageRect.Height);
        double vpW = Math.Clamp(rawVp.Width, minW, pageRect.Width);
        double vpH = Math.Clamp(rawVp.Height, minH, pageRect.Height);
        double vpX = Math.Clamp(rawVp.X + (rawVp.Width - vpW) * 0.5, pageRect.X, pageRect.X + pageRect.Width - vpW);
        double vpY = Math.Clamp(rawVp.Y + (rawVp.Height - vpH) * 0.5, pageRect.Y, pageRect.Y + pageRect.Height - vpH);
        layout = new Layout(
            WorldPageRect: new Rect2D(world.Left, world.Top, world.Width, world.Height),
            PageRect: pageRect,
            ContentRect: contentRect,
            ViewportRect: new Rect2D(vpX, vpY, vpW, vpH),
            HasContent: hasContent);
        return true;
    }

    public static (float PageX, float PageY) MapPointToScroll(
        double mx,
        double my,
        double mapWidth,
        double mapHeight,
        in Input.ScrollState scroll,
        double padding = 6.0)
    {
        if (!ComputeWorld(scroll, out var world) || mapWidth <= padding * 2 || mapHeight <= padding * 2)
            return ((float)scroll.Horizontal.Value, (float)scroll.Vertical.Value);

        double availW = mapWidth - padding * 2;
        double availH = mapHeight - padding * 2;
        double scale = Math.Min(availW / world.Width, availH / world.Height);
        if (!double.IsFinite(scale) || scale <= 0)
            return ((float)scroll.Horizontal.Value, (float)scroll.Vertical.Value);

        double ox = padding + (availW - world.Width * scale) * 0.5;
        double oy = padding + (availH - world.Height * scale) * 0.5;
        double cx = (mx - ox) / scale + world.Left;
        double cy = (my - oy) / scale + world.Top;
        double tx = cx - scroll.Horizontal.ViewportSize * 0.5;
        double ty = cy - scroll.Vertical.ViewportSize * 0.5;
        tx = Math.Clamp(tx, scroll.Horizontal.Minimum, scroll.Horizontal.Maximum);
        ty = Math.Clamp(ty, scroll.Vertical.Minimum, scroll.Vertical.Maximum);
        return ((float)tx, (float)ty);
    }
}

/// <summary>Responsive stepping for the redesigned top bar so app functions never overlap native window caption buttons.</summary>
public static class TopBarLayoutRules
{
    public readonly record struct Mode(
        bool ShowSearchText,
        bool ShowSearchHint,
        bool CompactSearch,
        bool ShowDivider,
        bool CompactZoom,
        double MaxSummaryWidth,
        double MaxSearchWidth);

    public static Mode Decide(double windowWidthDips)
    {
        double w = double.IsFinite(windowWidthDips) ? Math.Max(0, windowWidthDips) : 0;
        if (w < 460)
            return new Mode(ShowSearchText: false, ShowSearchHint: false, CompactSearch: true, ShowDivider: false, CompactZoom: true, MaxSummaryWidth: 110, MaxSearchWidth: 32);
        if (w < 580)
            return new Mode(ShowSearchText: false, ShowSearchHint: false, CompactSearch: true, ShowDivider: false, CompactZoom: false, MaxSummaryWidth: 180, MaxSearchWidth: 32);
        if (w < 880)
            return new Mode(ShowSearchText: true, ShowSearchHint: false, CompactSearch: false, ShowDivider: true, CompactZoom: false, MaxSummaryWidth: 220, MaxSearchWidth: 300);
        return new Mode(ShowSearchText: true, ShowSearchHint: true, CompactSearch: false, ShowDivider: true, CompactZoom: false, MaxSummaryWidth: 260, MaxSearchWidth: 420);
    }
}

/// <summary>Per-monitor placement memory keyed by a stable monitor identity string.</summary>
public sealed class PlacementStore
{
    public Dictionary<string, SavedPlacement> ByMonitor { get; set; } = new();
    public string? LastMonitor { get; set; }

    public void Remember(string monitorKey, SavedPlacement placement)
    {
        ByMonitor[monitorKey] = placement;
        LastMonitor = monitorKey;
    }
}
