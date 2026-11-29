using System;
using System.Collections.Generic;
using System.Linq;
using Nib.Core.Geometry;
using Nib.Core.Input;
using Nib.Core.Layout;
using Nib.Core.Model;
using Nib.Storage;
using Xunit;

namespace Nib.Core.Tests;

public class UiRedesignTests
{
    [Fact]
    public void NavigatorIsOverlayByDefaultAndInlineOnlyWhenPinnedAndWide()
    {
        // Unpinned navigator never reflows the canvas at any width.
        Assert.False(NavigatorLayoutRules.Decide(2560, wantOpen: true, pinned: false, focusMode: false).Inline);
        Assert.False(NavigatorLayoutRules.Decide(1280, wantOpen: true, pinned: false, focusMode: false).Inline);

        // Pinned becomes inline when wide and not in focus mode.
        Assert.True(NavigatorLayoutRules.Decide(1200, wantOpen: true, pinned: true, focusMode: false).Inline);
        Assert.False(NavigatorLayoutRules.Decide(800, wantOpen: true, pinned: true, focusMode: false).Inline);
        Assert.False(NavigatorLayoutRules.Decide(1920, wantOpen: true, pinned: true, focusMode: true).Inline);
    }

    [Theory]
    [InlineData(500, 40, 1000, 800, DockSide.Top)]
    [InlineData(500, 760, 1000, 800, DockSide.Bottom)]
    [InlineData(40, 400, 1000, 800, DockSide.Left)]
    [InlineData(960, 400, 1000, 800, DockSide.Right)]
    [InlineData(double.NaN, 0, 0, 0, DockSide.Top)]
    public void ToolbarDockMathSnapsToNearestEdge(double x, double y, double w, double h, DockSide expected)
    {
        Assert.Equal(expected, ToolbarDockMath.NearestEdge(x, y, w, h));
    }

    [Fact]
    public void QuickSwitchFilterRanksPrefixOverSubstringAndSupportsModes()
    {
        var now = DateTimeOffset.UtcNow;
        var pages = new List<PageSummary>
        {
            new(1, 10, 100, "Physics", 0xFF8AA8E4, "Optics", 0xFF8AA8E4, "Fourier Notes", 0, false, now.AddHours(-1), now.AddMinutes(-2)),
            new(2, 10, 100, "Physics", 0xFF8AA8E4, "Waves", 0xFF91BAAE, "Intro Fourier", 0, true, now.AddHours(-3), now.AddMinutes(-30)),
            new(3, 20, 100, "Fourier Lab", 0xFF8AA8E4, "Week 1", 0xFFF5A97F, "Lab Report", 0, false, now.AddHours(-2), null),
        };

        var match = QuickSwitchFilter.FilterPages(pages, "fourier");
        Assert.Equal(new long[] { 1, 2, 3 }, match.Select(p => p.PageId));

        var favs = QuickSwitchFilter.FilterPages(pages, null, onlyFavorites: true);
        Assert.Single(favs);
        Assert.Equal(2, favs[0].PageId);

        var recent = QuickSwitchFilter.FilterPages(pages, null, sortByRecent: true);
        Assert.Equal(new long[] { 1, 2, 3 }, recent.Select(p => p.PageId));
    }

    [Fact]
    public void QuickSwitchFilterMatchesTagsAcrossNameSnippetAndLocation()
    {
        var defs = TagDefinition.BuiltIn.ToDictionary(t => t.Id);
        var items = new List<TagItem>
        {
            new(1, 10, 0, TagDefinition.ToDo, false, "Buy capacitors", "Circuit Notes", "Lab", "EE"),
            new(2, 11, 0, TagDefinition.Important, false, "Exam on Friday", "Syllabus", "Overview", "Math"),
        };

        var todo = QuickSwitchFilter.FilterTags(items, defs, "capacitors");
        Assert.Single(todo);
        Assert.Equal(1, todo[0].PageId);

        var important = QuickSwitchFilter.FilterTags(items, defs, "important");
        Assert.Single(important);
        Assert.Equal(2, important[0].PageId);
    }

    [Fact]
    public void MinimapProjectsAndMapsClicksInsideScrollRange()
    {
        var layout = new PageLayout { Mode = PageMode.Fixed, Paper = PaperSize.A4, SheetCount = 3 };
        var v = new ViewController();
        v.SetViewport(800, 600);
        v.SetPage(layout, null);
        v.ZoomAt(2f, 400, 300);
        var ext = RectF.Empty;
        var scroll = CanvasScrollMath.Compute(layout, new RectF(40, 50, 400, 1200), v.State, 800, 600, v.Margin, ref ext, false);

        Assert.True(MinimapMath.Project(scroll, 120, 78, out var map));
        Assert.True(map.HasContent);
        Assert.InRange(map.ViewportRect.X, 0, 120);
        Assert.InRange(map.ViewportRect.Y, 0, 78);

        var (px, py) = MinimapMath.MapPointToScroll(60, 70, 120, 78, scroll);
        Assert.InRange(px, (float)scroll.Horizontal.Minimum - 0.01f, (float)scroll.Horizontal.Maximum + 0.01f);
        Assert.InRange(py, (float)scroll.Vertical.Minimum - 0.01f, (float)scroll.Vertical.Maximum + 0.01f);
    }

    [Fact]
    public void ScrollStateCarriesZoomAndMinimapViewportRemainsLegibleAtHighZoom()
    {
        // Fixed layout preserves exact zoom from ViewState (which starts fit-to-width then scales)
        var fixedLayout = new PageLayout { Mode = PageMode.Fixed, Paper = PaperSize.A4, SheetCount = 2 };
        var vf = new ViewController();
        vf.SetViewport(800, 600);
        vf.SetPage(fixedLayout, null);
        vf.ZoomAt(2.0f, 400, 300);
        var ext = RectF.Empty;
        var fixedScroll = CanvasScrollMath.Compute(fixedLayout, RectF.Empty, vf.State, 800, 600, vf.Margin, ref ext, false);
        Assert.True(vf.State.Zoom > 1.1f);
        Assert.Equal(vf.State.Zoom, fixedScroll.Zoom, 4);

        // Infinite layout preserves exact zoom (both zoomed in and zoomed out)
        var infLayout = new PageLayout { Mode = PageMode.Infinite };
        var vi = new ViewController();
        vi.SetViewport(800, 600);
        vi.SetPage(infLayout, null);
        vi.ZoomAt(1.75f, 400, 300);
        var extInf = RectF.Empty;
        var infIn = CanvasScrollMath.Compute(infLayout, new RectF(0, 0, 2000, 2000), vi.State, 800, 600, vi.Margin, ref extInf, false);
        Assert.Equal(1.75f, vi.State.Zoom, 3);
        Assert.Equal(vi.State.Zoom, infIn.Zoom, 4);

        vi.SetPage(infLayout, null);
        vi.ZoomAt(0.45f, 400, 300);
        extInf = RectF.Empty;
        var infOut = CanvasScrollMath.Compute(infLayout, new RectF(0, 0, 400, 400), vi.State, 800, 600, vi.Margin, ref extInf, false);
        Assert.Equal(0.45f, vi.State.Zoom, 3);
        Assert.Equal(vi.State.Zoom, infOut.Zoom, 4);

        // At high zoom (4.0x), ViewportRect remains at least 6x6 DIPs and stays bounded inside PageRect
        vi.SetPage(infLayout, null);
        vi.ZoomAt(4.0f, 400, 300);
        extInf = RectF.Empty;
        var hiScroll = CanvasScrollMath.Compute(infLayout, new RectF(0, 0, 4000, 4000), vi.State, 800, 600, vi.Margin, ref extInf, false);
        Assert.True(MinimapMath.Project(hiScroll, 120, 78, out var map));
        Assert.True(map.ViewportRect.Width >= 6.0);
        Assert.True(map.ViewportRect.Height >= 6.0);
        Assert.True(map.ViewportRect.X >= map.PageRect.X - 0.001);
        Assert.True(map.ViewportRect.Y >= map.PageRect.Y - 0.001);
        Assert.True(map.ViewportRect.X + map.ViewportRect.Width <= map.PageRect.X + map.PageRect.Width + 0.001);
        Assert.True(map.ViewportRect.Y + map.ViewportRect.Height <= map.PageRect.Y + map.PageRect.Height + 0.001);
    }

    [Fact]
    public void NoteStoreLoadsTreeDataAndJoinedPageContextCleanly()
    {
        using var tmp = new TempDb();
        using var store = new NoteStore(tmp.Path);
        var nb = store.CreateNotebook("Work", 0xFF8AA8E4);
        var sec = store.CreateSection(nb.Id, null, "Meetings", 0xFF91BAAE);
        var p1 = store.CreatePage(sec.Id, "Standup", new PageLayout());
        var p2 = store.CreatePage(sec.Id, "Deleted", new PageLayout());
        store.SetFavorite(p1.Id, true);
        store.MarkOpened(p1.Id);
        store.DeletePage(p2.Id);

        var tree = store.ListAllTreeData();
        Assert.Single(tree.Notebooks);
        Assert.Single(tree.Sections);
        Assert.Single(tree.Pages);
        Assert.Equal("Standup", tree.Pages[0].Title);

        var ctx = store.ListAllPagesWithContext();
        Assert.Single(ctx);
        Assert.Equal("Work › Meetings", ctx[0].Breadcrumb);
        Assert.True(ctx[0].Favorite);
        Assert.NotNull(ctx[0].Opened);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DynamicThemeMathProducesDistinctOpaqueGradientStops(bool dark)
    {
        var p = DynamicThemeMath.ComputeSearchGradient(0xFF2B6CB0, 0xFF7A5AF8, 0xFFF5A97F, dark);
        Assert.Equal(0xFFu, p.Stop0 >> 24);
        Assert.Equal(0xFFu, p.Stop1 >> 24);
        Assert.Equal(0xFFu, p.Stop2 >> 24);
        Assert.Equal(0xFFu, p.Stop3 >> 24);
        Assert.NotEqual(p.Stop0, p.Stop1);
        Assert.NotEqual(p.Stop1, p.Stop2);
        Assert.NotEqual(p.Stop2, p.Stop3);

        // Identical inputs still spread cleanly across distinct stops
        var flat = DynamicThemeMath.ComputeSearchGradient(0xFF333333, 0xFF333333, 0xFF333333, dark);
        Assert.NotEqual(flat.Stop0, flat.Stop1);
        Assert.NotEqual(flat.Stop1, flat.Stop2);
    }

    [Fact]
    public void WallpaperColorExtractionExtractsProminentChromaticHues()
    {
        // Build a synthetic BGRA buffer: mostly dark/gray background + vibrant blue primary + coral secondary
        var pixels = new byte[40 * 4];
        for (int i = 0; i < 40; i++)
        {
            int o = i * 4;
            if (i < 15) { pixels[o] = 20; pixels[o + 1] = 20; pixels[o + 2] = 20; } // near-black (skipped)
            else if (i < 22) { pixels[o] = 180; pixels[o + 1] = 180; pixels[o + 2] = 180; } // gray (skipped)
            else if (i < 34) { pixels[o] = 235; pixels[o + 1] = 110; pixels[o + 2] = 40; } // blue primary (12 px)
            else { pixels[o] = 70; pixels[o + 1] = 120; pixels[o + 2] = 240; } // coral secondary (6 px)
            pixels[o + 3] = 255;
        }

        var (primary, secondary) = DynamicThemeMath.ExtractWallpaperColors(pixels, 0xFF112233, 0xFF445566);
        Assert.True((primary & 0xFF) > ((primary >> 16) & 0xFF)); // dominant blue
        Assert.True(((secondary >> 16) & 0xFF) > (secondary & 0xFF)); // coral secondary

        // Empty or purely grayscale buffer falls back cleanly
        Assert.Equal((0xFF112233u, 0xFF445566u), DynamicThemeMath.ExtractWallpaperColors(ReadOnlySpan<byte>.Empty, 0xFF112233, 0xFF445566));
        var gray = new byte[] { 128, 128, 128, 255, 250, 250, 250, 255 };
        Assert.Equal((0xFF112233u, 0xFF445566u), DynamicThemeMath.ExtractWallpaperColors(gray, 0xFF112233, 0xFF445566));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SearchGradientBlendsWindowsAccentAndWallpaperColors(bool dark)
    {
        var p = DynamicThemeMath.ComputeSearchGradient(0xFF0078D4, 0xFF60CDFF, 0xFF286EEB, 0xFFF07846, dark);
        Assert.Equal(0xFFu, p.Stop0 >> 24);
        Assert.Equal(0xFFu, p.Stop1 >> 24);
        Assert.Equal(0xFFu, p.Stop2 >> 24);
        Assert.Equal(0xFFu, p.Stop3 >> 24);
        Assert.NotEqual(p.Stop0, p.Stop1);
        Assert.NotEqual(p.Stop1, p.Stop2);
        Assert.NotEqual(p.Stop2, p.Stop3);
    }

    [Fact]
    public void TreeReorderMathReordersWithinAndAcrossContainers()
    {
        var ids = new long[] { 10, 20, 30 };
        Assert.Equal(new long[] { 20, 30, 10 }, TreeReorderMath.ReorderIds(ids, 10, 30, insertAfter: true));
        Assert.Equal(new long[] { 30, 10, 20 }, TreeReorderMath.ReorderIds(ids, 30, 10, insertAfter: false));
        Assert.Null(TreeReorderMath.ReorderIds(ids, 20, 20, insertAfter: false));
        Assert.Null(TreeReorderMath.ReorderIds(ids, 10, 20, insertAfter: false)); // already right before 20

        Assert.Equal(new long[] { 10, 99, 20, 30 }, TreeReorderMath.InsertIntoList(ids, 99, 20, insertAfter: false));
        Assert.Equal(new long[] { 10, 20, 30, 99 }, TreeReorderMath.InsertIntoList(ids, 99, null, insertAfter: true));
    }

    [Fact]
    public void TreeReorderMathPreservesSubpageBlocksAndRejectsDescendantDrops()
    {
        var pages = new (long Id, int Level)[] { (1, 0), (2, 1), (3, 0), (4, 1) };

        Assert.True(TreeReorderMath.IsDescendantPage(pages, 1, 2));
        Assert.False(TreeReorderMath.IsDescendantPage(pages, 1, 3));
        Assert.False(TreeReorderMath.IsDescendantPage(pages, 2, 1));

        // Dropping parent 1 after parent 3 moves [1, 2] together after 3's subpage 4
        Assert.Equal(new long[] { 3, 4, 1, 2 }, TreeReorderMath.ReorderPageBlock(pages, 1, 3, insertAfter: true));
        // Dropping parent 1 onto its own subpage 2 is rejected
        Assert.Null(TreeReorderMath.ReorderPageBlock(pages, 1, 2, insertAfter: true));
        // Dropping parent 3 before parent 1 moves [3, 4] together before 1
        Assert.Equal(new long[] { 3, 4, 1, 2 }, TreeReorderMath.ReorderPageBlock(pages, 3, 1, insertAfter: false));

        // Cross-section insert after a parent places moved block after that parent's subpage group
        Assert.Equal(
            new long[] { 1, 2, 100, 101, 3, 4 },
            TreeReorderMath.InsertBlockIntoPages(pages, new long[] { 100, 101 }, 1, insertAfter: true));
        Assert.Equal(
            new long[] { 100, 101, 1, 2, 3, 4 },
            TreeReorderMath.InsertBlockIntoPages(pages, new long[] { 100, 101 }, 1, insertAfter: false));
    }

    [Fact]
    public void TopBarLayoutRulesPreventOverflowAcrossWidths()
    {
        var ultraNarrow = TopBarLayoutRules.Decide(380);
        Assert.True(ultraNarrow.CompactSearch);
        Assert.True(ultraNarrow.CompactZoom);
        Assert.False(ultraNarrow.ShowDivider);
        Assert.True(ultraNarrow.MaxSummaryWidth <= 120);
        Assert.Equal(32, ultraNarrow.MaxSearchWidth);

        var narrow = TopBarLayoutRules.Decide(480);
        Assert.True(narrow.CompactSearch);
        Assert.False(narrow.CompactZoom);
        Assert.False(narrow.ShowSearchText);
        Assert.False(narrow.ShowDivider);
        Assert.Equal(32, narrow.MaxSearchWidth);

        var medium = TopBarLayoutRules.Decide(720);
        Assert.False(medium.CompactSearch);
        Assert.False(medium.CompactZoom);
        Assert.True(medium.ShowSearchText);
        Assert.False(medium.ShowSearchHint);

        var wide = TopBarLayoutRules.Decide(1440);
        Assert.False(wide.CompactSearch);
        Assert.False(wide.CompactZoom);
        Assert.True(wide.ShowSearchText);
        Assert.True(wide.ShowSearchHint);
        Assert.True(wide.ShowDivider);
        Assert.True(wide.MaxSearchWidth <= 420);
    }

    [Fact]
    public void NoteStoreGetPageInfoAndLoadPageRespectDeletedAncestors()
    {
        using var tmp = new TempDb();
        using var store = new NoteStore(tmp.Path);

        var nb1 = store.CreateNotebook("Work", 0xFF8AA8E4);
        var sec1 = store.CreateSection(nb1.Id, null, "ActiveSec", 0xFF91BAAE);
        var pageInDeletedSec = store.CreatePage(sec1.Id, "Page A", new PageLayout());

        Assert.NotNull(store.GetPageInfo(pageInDeletedSec.Id));
        Assert.NotNull(store.LoadPage(pageInDeletedSec.Id));

        store.DeleteSection(sec1.Id);
        Assert.Null(store.GetPageInfo(pageInDeletedSec.Id));
        Assert.Null(store.LoadPage(pageInDeletedSec.Id));

        var nb2 = store.CreateNotebook("Archive", 0xFFF5A97F);
        var sec2 = store.CreateSection(nb2.Id, null, "Sec B", 0xFFEBAACB);
        var pageInDeletedNb = store.CreatePage(sec2.Id, "Page B", new PageLayout());

        Assert.NotNull(store.GetPageInfo(pageInDeletedNb.Id));
        Assert.NotNull(store.LoadPage(pageInDeletedNb.Id));

        store.DeleteNotebook(nb2.Id);
        Assert.Null(store.GetPageInfo(pageInDeletedNb.Id));
        Assert.Null(store.LoadPage(pageInDeletedNb.Id));
    }

    [Fact]
    public void TreeReorderMathMovePageBlockPreservesSubpagesAndRespectsParentBounds()
    {
        var pages = new (long Id, int Level)[] { (1, 0), (2, 1), (3, 1), (4, 0), (5, 1) };

        Assert.Equal(new long[] { 4, 5, 1, 2, 3 }, TreeReorderMath.MovePageBlock(pages, 1, +1));
        Assert.Equal(new long[] { 4, 5, 1, 2, 3 }, TreeReorderMath.MovePageBlock(pages, 4, -1));
        Assert.Null(TreeReorderMath.MovePageBlock(pages, 1, -1));
        Assert.Null(TreeReorderMath.MovePageBlock(pages, 4, +1));

        // Subpages move among their own parent's children without escaping across parent boundaries.
        Assert.Equal(new long[] { 1, 3, 2, 4, 5 }, TreeReorderMath.MovePageBlock(pages, 2, +1));
        Assert.Null(TreeReorderMath.MovePageBlock(pages, 2, -1));
        Assert.Null(TreeReorderMath.MovePageBlock(pages, 3, +1));
    }

    [Fact]
    public void ViewStateInterpolatePreservesAnchorAndUsesExponentialZoom()
    {
        // Pure zoom around an off-center cursor (220, 170) keeps that page point fixed and uses geometric mean at t=0.5.
        var from = new ViewState(1.0f, 40f, -80f);
        var vc = new ViewController();
        vc.SetViewport(1200, 800);
        vc.SetPage(new PageLayout { Mode = PageMode.Infinite }, from);
        vc.ZoomAt(2.25f, 220f, 170f);
        var to = vc.State;

        var expectedAnchor = from.ToPage(220f, 170f);
        Assert.Equal(from, ViewState.Interpolate(from, to, 220f, 170f, 0f));
        Assert.Equal(to, ViewState.Interpolate(from, to, 220f, 170f, 1f));

        var mid = ViewState.Interpolate(from, to, 220f, 170f, 0.5f);
        Assert.Equal(MathF.Sqrt(from.Zoom * to.Zoom), mid.Zoom, 4);

        foreach (float t in new[] { 0.25f, 0.5f, 0.75f })
        {
            var v = ViewState.Interpolate(from, to, 220f, 170f, t);
            var screen = v.ToScreen(expectedAnchor.X, expectedAnchor.Y);
            Assert.InRange(MathF.Abs(screen.X - 220f), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(screen.Y - 170f), 0f, 1e-3f);
        }

        // Pure pan (constant zoom): linear midpoint offset.
        var panTo = new ViewState(1.0f, -160f, 120f);
        var panMid = ViewState.Interpolate(from, panTo, 600f, 400f, 0.5f);
        Assert.Equal(1.0f, panMid.Zoom, 4);
        Assert.Equal(-60f, panMid.OffsetX, 3);
        Assert.Equal(20f, panMid.OffsetY, 3);

        // Combined pan + zoom: exact endpoints and monotonic zoom progression.
        var comboFrom = new ViewState(0.8f, 10f, 20f);
        var comboTo = new ViewState(2.4f, -310f, -440f);
        Assert.Equal(comboFrom, ViewState.Interpolate(comboFrom, comboTo, 500f, 300f, 0f));
        Assert.Equal(comboTo, ViewState.Interpolate(comboFrom, comboTo, 500f, 300f, 1f));
        float prevZ = comboFrom.Zoom;
        foreach (float t in new[] { 0.25f, 0.5f, 0.75f, 1.0f })
        {
            float z = ViewState.Interpolate(comboFrom, comboTo, 500f, 300f, t).Zoom;
            Assert.True(z >= prevZ);
            prevZ = z;
        }
    }

    [Fact]
    public void AnimationSettingsRespectProfileSpeedAndCategoryToggles()
    {
        Assert.Equal(120, new AnimationSettings { Speed = AnimationSpeed.Snappy }.DurationMs);
        Assert.Equal(175, new AnimationSettings { Speed = AnimationSpeed.Normal }.DurationMs);
        Assert.Equal(250, new AnimationSettings { Speed = AnimationSpeed.Relaxed }.DurationMs);

        var allOn = new AnimationSettings();
        Assert.False(allOn.AllowPanes(PerformanceProfile.UltraFast));
        Assert.False(allOn.AllowOverlays(PerformanceProfile.UltraFast));
        Assert.False(allOn.AllowCanvas(PerformanceProfile.UltraFast));
        Assert.False(allOn.AllowMicro(PerformanceProfile.UltraFast));

        var disabled = new AnimationSettings { Enabled = false };
        foreach (var profile in new[] { PerformanceProfile.Auto, PerformanceProfile.Balanced })
        {
            Assert.False(disabled.AllowPanes(profile));
            Assert.False(disabled.AllowOverlays(profile));
            Assert.False(disabled.AllowCanvas(profile));
            Assert.False(disabled.AllowMicro(profile));
        }

        var onlyPanes = new AnimationSettings { OverlaysAndPopups = false, CanvasMotion = false, MicroInteractions = false };
        Assert.True(onlyPanes.AllowPanes(PerformanceProfile.Auto));
        Assert.False(onlyPanes.AllowOverlays(PerformanceProfile.Auto));
        Assert.False(onlyPanes.AllowCanvas(PerformanceProfile.Auto));
        Assert.False(onlyPanes.AllowMicro(PerformanceProfile.Auto));

        var noPanes = new AnimationSettings { PaneTransitions = false };
        Assert.False(noPanes.AllowPanes(PerformanceProfile.Balanced));
        Assert.True(noPanes.AllowOverlays(PerformanceProfile.Balanced));
        Assert.True(noPanes.AllowCanvas(PerformanceProfile.Balanced));
        Assert.True(noPanes.AllowMicro(PerformanceProfile.Balanced));
    }

    [Fact]
    public void ComputeUserAccentThemeBlendsWindowsAndWallpaperAndGuaranteesContrast()
    {
        // Chromatic Windows blue + warm coral wallpaper shifts hue harmoniously between them and stays opaque.
        var blended = DynamicThemeMath.ComputeUserAccentTheme(0xFF0078D4u, 0xFFF07846u, 0xFF34A853u);
        Assert.Equal(0xFFu, blended.PrimaryLight >> 24);
        Assert.Equal(0xFFu, blended.PrimaryDark >> 24);
        Assert.Equal(0xFFu, blended.DeskLight >> 24);
        Assert.Equal(0xFFu, blended.DeskDark >> 24);
        Assert.NotEqual(0xFF0078D4u, blended.PrimaryLight);
        Assert.NotEqual(blended.PrimaryLight, blended.SecondaryLight);

        // Extreme bright yellow Windows accent must clamp down for readable contrast on light surfaces.
        var bright = DynamicThemeMath.ComputeUserAccentTheme(0xFFFFF100u, 0xFFFFEA00u);
        Assert.InRange(DynamicThemeMath.PerceptualLuminance(bright.PrimaryLight), 0.16f, 0.42f);

        // Extreme dark navy Windows accent must clamp up for readable contrast on dark surfaces.
        var deep = DynamicThemeMath.ComputeUserAccentTheme(0xFF050A30u, 0xFF080E3Fu);
        Assert.InRange(DynamicThemeMath.PerceptualLuminance(deep.PrimaryDark), 0.50f, 0.78f);

        // Null wallpaper falls back cleanly to Windows preferred color; grayscale inputs stay neutral.
        var noWall = DynamicThemeMath.ComputeUserAccentTheme(0xFF2B6CB0u, null);
        Assert.InRange(DynamicThemeMath.PerceptualLuminance(noWall.PrimaryLight), 0.16f, 0.42f);
        Assert.InRange(DynamicThemeMath.PerceptualLuminance(noWall.PrimaryDark), 0.50f, 0.78f);

        var neutral = DynamicThemeMath.ComputeUserAccentTheme(0xFF707070u, 0xFF888888u);
        Assert.Equal(0xFFu, neutral.PrimaryLight >> 24);
        Assert.Equal(0xFFu, neutral.PrimaryDark >> 24);

        // Dark tonal hierarchy must step monotonically from Desk < Paper < Shell < Well < Surface < Popover
        // with restrained surface chroma so chrome never clashes with Mica or dark paper.
        var purpleUser = DynamicThemeMath.ComputeUserAccentTheme(0xFF8E24AAu, 0xFF6A1B9Au);
        Assert.True(DynamicThemeMath.PerceptualLuminance(purpleUser.DeskDark) < DynamicThemeMath.PerceptualLuminance(purpleUser.PaperDark));
        Assert.True(DynamicThemeMath.PerceptualLuminance(purpleUser.PaperDark) < DynamicThemeMath.PerceptualLuminance(purpleUser.ShellDark));
        Assert.True(DynamicThemeMath.PerceptualLuminance(purpleUser.ShellDark) < DynamicThemeMath.PerceptualLuminance(purpleUser.WellDark));
        Assert.True(DynamicThemeMath.PerceptualLuminance(purpleUser.WellDark) <= DynamicThemeMath.PerceptualLuminance(purpleUser.SurfaceDark));
        Assert.True(DynamicThemeMath.PerceptualLuminance(purpleUser.SurfaceDark) < DynamicThemeMath.PerceptualLuminance(purpleUser.PopoverDark));
    }
}
