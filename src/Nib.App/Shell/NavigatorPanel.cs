using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Nib.App.Ink;
using Nib.Core.Model;
using Windows.ApplicationModel.DataTransfer;

namespace Nib.App.Shell;

public enum NavigatorView { Notebooks = 0, Recent = 1, Favorites = 2, Tags = 3 }

/// <summary>
/// The side menu, built as two columns (the Windows 11 OneNote model):
/// <list type="bullet">
/// <item>Left, the <b>rail</b>: a notebook switcher, the smart lists (Recent, Starred, Tags) and the notebook's sections.</item>
/// <item>Right, the <b>pages</b> of whatever the rail has selected, as two-line rows (title + when it was last edited).</item>
/// </list>
/// Choosing a section only shows its pages (browse without leaving the current page); choosing a page opens it. One search
/// box on top searches every notebook. Pages drag to reorder or onto a rail section to move; sections drag to reorder.
/// Rows activate through <see cref="ActivateRow"/>, which also catches touchpad clicks that start a micro-drag.
/// 100% code-constructed and Native AOT safe.
/// </summary>
public sealed partial class NavigatorPanel : UserControl
{
    private enum RowKind { Smart, Section, Page, QuickPage, QuickTag, Header, Empty }

    private sealed class Row
    {
        public required RowKind Kind { get; init; }
        public NavigatorView Smart { get; init; }
        public SectionInfo? Section { get; init; }
        public PageInfo? Page { get; init; }
        public long? QuickPageId { get; init; }
        public TextBlock? TitleText { get; set; }
    }

    private static readonly char NL = (char)10;
    private static string Lines(params string[] parts) => string.Join(NL, parts);

    private static readonly SolidColorBrush s_transparentBrush = new(Microsoft.UI.Colors.Transparent);
    private static readonly SolidColorBrush s_starGoldBrush = new(Colors2D.From(0xFFE0A100));
    private static readonly SolidColorBrush s_badgeFgDarkBrush = new(Colors2D.From(0xE618181B));
    private static readonly SolidColorBrush s_badgeFgLightBrush = new(Colors2D.From(0xFFFFFFFF));
    private static readonly SolidColorBrush s_guideBrush = new(Microsoft.UI.Colors.Gray);

    public const double RailWidth = 124;

    // ---------------------------------------------------------------- chrome
    private readonly Border _border = new() { Background = s_transparentBrush, BorderThickness = new Thickness(0, 0, 1, 0) };
    private readonly TextBox _filterBox = new() { PlaceholderText = "Search all notebooks…", FontSize = 12.5, Height = 30, MinHeight = 0, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
    private readonly Button _clearFilterBtn = new() { Width = 26, Height = 26, Padding = new Thickness(0), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(0), Background = s_transparentBrush, Visibility = Visibility.Collapsed, Content = new FontIcon { Glyph = "\uE711", FontSize = 10 } };
    private readonly ToggleButton _pinButton = new() { Width = 30, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0), Background = s_transparentBrush, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _pinIcon = new() { Glyph = "\uE840", FontSize = 13 };
    private readonly Button _closeButton = new() { Width = 30, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0), Background = s_transparentBrush, VerticalAlignment = VerticalAlignment.Center, Content = new FontIcon { Glyph = "\uE711", FontSize = 11 } };

    // Rail
    private readonly Border _railHost = new() { CornerRadius = new CornerRadius(8), Padding = new Thickness(3) };
    private readonly Button _notebookButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 34, Padding = new Thickness(5, 3, 4, 3), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0), Background = s_transparentBrush };
    private readonly Border _nbBadge = new() { Width = 20, Height = 20, CornerRadius = new CornerRadius(5), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _nbBadgeText = new() { FontSize = 10.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _nbName = new() { FontSize = 12, LineHeight = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly ListView _railList = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, Padding = new Thickness(0, 2, 0, 4) };
    private readonly Button _binButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Height = 28, Padding = new Thickness(8, 0, 6, 0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0), Background = s_transparentBrush, Opacity = 0.8 };
    private readonly Button _addSectionButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Height = 28, Padding = new Thickness(8, 0, 6, 0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0), Background = s_transparentBrush };

    // Pages
    private readonly Grid _pagesHost = new() { RowSpacing = 2 };
    private readonly TextBlock _pagesTitle = new() { FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _pagesCount = new() { FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
    private readonly Ellipse _pagesDot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) };
    private readonly ListView _pagesList = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, Padding = new Thickness(0, 2, 0, 8) };
    private readonly SplitButton _newPageButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Height = 30, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 0, 10, 0) };

    private readonly List<ButtonBase> _ghostButtons = new();

    // ---------------------------------------------------------------- data
    private readonly List<NotebookInfo> _notebooks = new();
    private readonly List<SectionInfo> _sections = new();
    private readonly List<PageInfo> _pages = new();
    private readonly List<PageSummary> _quickPages = new();
    private readonly List<TagItem> _quickTags = new();
    private Dictionary<int, TagDefinition> _tagDefs = new();
    private readonly Dictionary<DependencyObject, Row> _rowLookup = new();
    private readonly HashSet<long> _collapsedNotebooks = new();
    private readonly HashSet<long> _collapsedSections = new();

    private NavigatorView _activeView = NavigatorView.Notebooks;
    private long _activeNotebookId, _activeSectionId, _activePageId;
    private long _viewNotebookId, _viewSectionId; // what the rail / page column show (may differ from the open page while browsing)
    private bool _suppressSelection, _pinned, _awaitingQuickLists;
    private Row? _activePageRow, _dragRow;
    private Border? _dropHighlightTarget;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer? _filterDebounce;

    public NavigatorView ActiveView => _activeView;

    public event Action<long>? PageSelected;
    public event Action<long?, int>? CreatePageRequested;
    public event Action<long?>? CreateSectionRequested;
    public event Action? CreateNotebookRequested;
    public event Action<long, string>? NotebookCommand;
    public event Action<SectionInfo, string>? SectionCommand;
    public event Action<PageInfo, string>? PageCommand;
    public event Action<bool>? PinToggled;
    public event Action? CloseRequested;
    public event Action? RecycleBinRequested;
    public event Action<bool>? ThumbnailsToggled;
    public event Action<long?>? TemplateRequested;
#pragma warning disable CS0067 // kept for the window's wiring; the two-column layout has no collapsible tree or notebook drag
    public event Action<List<long>, List<long>>? CollapseStateChanged;
    public event Action<List<long>>? NotebooksReordered;
#pragma warning restore CS0067
    public event Action? QuickListsRequested;
    public event Action<long, long, List<long>>? SectionMovedOrReordered;
    public event Action<long, long, List<long>>? PageMovedOrReordered;

    public NavigatorPanel()
    {
        var root = new Grid { Padding = new Thickness(6), RowSpacing = 6 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ---- Row 0: search across everything + pin / close
        var dq = DispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (dq is not null)
        {
            _filterDebounce = Platform.UiTimers.Create(dq, 40, () => RebuildPages(animate: false));
        }
        _filterBox.Padding = new Thickness(28, 5, 26, 0); // text box content ignores vertical centering; 5 px centers 12.5 px text in 30
        _filterBox.TextChanged += (_, _) =>
        {
            bool hasText = !string.IsNullOrWhiteSpace(_filterBox.Text);
            if (hasText)
            {
                if (_clearFilterBtn.Visibility != Visibility.Visible || UiAnimator.IsHiding(_clearFilterBtn))
                    UiAnimator.ShowOverlay(_clearFilterBtn, slideY: 0f, slideX: 4f);
            }
            else if (_clearFilterBtn.Visibility == Visibility.Visible && !UiAnimator.IsHiding(_clearFilterBtn))
            {
                UiAnimator.HideOverlay(_clearFilterBtn, slideY: 0f, slideX: 4f);
            }
            if (!hasText || _filterDebounce is null)
            {
                _filterDebounce?.Stop();
                RebuildPages(animate: false);
                return;
            }
            _filterDebounce.Stop();
            _filterDebounce.Start();
        };
        _filterBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape && !string.IsNullOrEmpty(_filterBox.Text)) { _filterBox.Text = ""; e.Handled = true; }
        };
        var searchGlyph = new FontIcon { Glyph = "\uE721", FontSize = 12.5, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), IsHitTestVisible = false };
        _clearFilterBtn.HorizontalAlignment = HorizontalAlignment.Right;
        _clearFilterBtn.VerticalAlignment = VerticalAlignment.Center;
        _clearFilterBtn.Margin = new Thickness(0, 0, 4, 0);
        _clearFilterBtn.Click += (_, _) => _filterBox.Text = "";
        AutomationProperties.SetName(_filterBox, "Search all notebooks");
        AutomationProperties.SetName(_clearFilterBtn, "Clear search");
        var filterHost = new Grid();
        filterHost.Children.Add(_filterBox);
        filterHost.Children.Add(searchGlyph);
        filterHost.Children.Add(_clearFilterBtn);
        _ghostButtons.Add(_clearFilterBtn);

        _pinButton.Content = _pinIcon;
        UiAnimator.AttachPressFeedback(_pinButton, 0.94f);
        ToolTipService.SetToolTip(_pinButton, "Pin navigator beside canvas");
        AutomationProperties.SetName(_pinButton, "Pin navigator");
        _pinButton.Click += (_, _) => PinToggled?.Invoke(!_pinned);
        UiAnimator.AttachPressFeedback(_closeButton, 0.94f);
        ToolTipService.SetToolTip(_closeButton, "Close navigator (Esc)");
        AutomationProperties.SetName(_closeButton, "Close navigator");
        _closeButton.Click += (_, _) => CloseRequested?.Invoke();
        _ghostButtons.Add(_closeButton);

        var top = new Grid { ColumnSpacing = 2 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _pinButton.Margin = new Thickness(4, 0, 0, 0);
        Grid.SetColumn(_pinButton, 1);
        Grid.SetColumn(_closeButton, 2);
        top.Children.Add(filterHost);
        top.Children.Add(_pinButton);
        top.Children.Add(_closeButton);
        root.Children.Add(top);

        // ---- Row 1: rail | pages
        var body = new Grid { ColumnSpacing = 6 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RailWidth) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        body.Children.Add(BuildRail());
        var pages = BuildPagesColumn();
        Grid.SetColumn(pages, 1);
        body.Children.Add(pages);

        _border.Child = root;
        Content = _border;
        ActualThemeChanged += (_, _) => UpdateThemeVisuals();
        Loaded += (_, _) => UpdateThemeVisuals();
    }

    private FrameworkElement BuildRail()
    {
        var rail = new Grid { RowSpacing = 2 };
        rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rail.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Notebook switcher: the notebook's badge and name; opens a menu of notebooks and the notebook's own commands.
        _nbBadge.Child = _nbBadgeText;
        var nbContent = new Grid { ColumnSpacing = 6 };
        nbContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nbContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nbContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nbContent.Children.Add(_nbBadge);
        Grid.SetColumn(_nbName, 1);
        nbContent.Children.Add(_nbName);
        var chevron = new FontIcon { Glyph = "\uE70D", FontSize = 9, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 2);
        nbContent.Children.Add(chevron);
        _notebookButton.Content = nbContent;
        _notebookButton.Click += (_, _) => ShowNotebookMenu();
        _notebookButton.RightTapped += (_, e) => { ShowNotebookMenu(); e.Handled = true; };
        UiAnimator.AttachPressFeedback(_notebookButton, 0.97f);
        ToolTipService.SetToolTip(_notebookButton, "Switch notebook");
        AutomationProperties.SetName(_notebookButton, "Switch notebook");
        _ghostButtons.Add(_notebookButton);
        rail.Children.Add(_notebookButton);

        _railList.ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection();
        _railList.ItemClick += (_, e) => OnItemClick(e);
        _railList.Tapped += OnListTapped;
        _railList.ContextRequested += OnListContextRequested;
        _railList.Holding += OnListHolding;
        AutomationProperties.SetName(_railList, "Sections");
        Grid.SetRow(_railList, 1);
        rail.Children.Add(_railList);

        var addSec = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addSec.Children.Add(new FontIcon { Glyph = "\uE710", FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        addSec.Children.Add(new TextBlock { Text = "Section", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        _addSectionButton.Content = addSec;
        _addSectionButton.Opacity = 0.8;
        _addSectionButton.Click += (_, _) => CreateSectionRequested?.Invoke(_viewNotebookId != 0 ? _viewNotebookId : null);
        UiAnimator.AttachPressFeedback(_addSectionButton, 0.96f);
        AutomationProperties.SetName(_addSectionButton, "New section");
        _ghostButtons.Add(_addSectionButton);
        Grid.SetRow(_addSectionButton, 2);
        rail.Children.Add(_addSectionButton);

        var bin = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bin.Children.Add(new FontIcon { Glyph = "\uE74D", FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        bin.Children.Add(new TextBlock { Text = "Recycle bin", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        _binButton.Content = bin;
        _binButton.Click += (_, _) => RecycleBinRequested?.Invoke();
        UiAnimator.AttachPressFeedback(_binButton, 0.96f);
        AutomationProperties.SetName(_binButton, "Recycle bin");
        ToolTipService.SetToolTip(_binButton, "Restore deleted pages, sections and notebooks");
        _ghostButtons.Add(_binButton);
        Grid.SetRow(_binButton, 3);
        rail.Children.Add(_binButton);

        _railHost.Child = rail;
        return _railHost;
    }

    private FrameworkElement BuildPagesColumn()
    {
        _pagesHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _pagesHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _pagesHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header: what the column is showing, and how much of it.
        var header = new Grid { Height = 32, Padding = new Thickness(6, 0, 4, 0), ColumnSpacing = 7 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(_pagesDot);
        Grid.SetColumn(_thumbsButton, 2);
        header.Children.Add(_thumbsButton);
        UiAnimator.AttachPressFeedback(_thumbsButton, 0.94f);
        _thumbsButton.Click += (_, _) => { SetThumbnails(_thumbsButton.IsChecked == true); ThumbnailsToggled?.Invoke(_thumbnails); };
        ToolTipService.SetToolTip(_thumbsButton, "Page previews");
        AutomationProperties.SetName(_thumbsButton, "Page previews");
        var titles = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
        titles.Children.Add(_pagesTitle);
        titles.Children.Add(_pagesCount);
        // A horizontal StackPanel never limits its children, so a long section name ran under the edge instead of ending in "…".
        void FitTitle()
        {
            double room = header.ActualWidth - header.Padding.Left - header.Padding.Right - _pagesCount.ActualWidth - titles.Spacing
                - (_thumbsButton.Visibility == Visibility.Visible ? _thumbsButton.ActualWidth + header.ColumnSpacing : 0)
                - (_pagesDot.Visibility == Visibility.Visible ? _pagesDot.ActualWidth + header.ColumnSpacing : 0);
            double max = Math.Max(48, Math.Floor(room));
            if (Math.Abs(_pagesTitle.MaxWidth - max) > 0.5) _pagesTitle.MaxWidth = max;
        }
        header.SizeChanged += (_, _) => FitTitle();
        _pagesCount.SizeChanged += (_, _) => FitTitle();
        _pagesDot.SizeChanged += (_, _) => FitTitle();
        _thumbsButton.SizeChanged += (_, _) => FitTitle();
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);
        _pagesHost.Children.Add(header);

        _pagesList.ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection
        {
            new Microsoft.UI.Xaml.Media.Animation.ReorderThemeTransition(),
        };
        _pagesList.ItemClick += (_, e) => OnItemClick(e);
        _pagesList.Tapped += OnListTapped;
        _pagesList.ContextRequested += OnListContextRequested;
        _pagesList.Holding += OnListHolding;
        AutomationProperties.SetName(_pagesList, "Pages");
        Grid.SetRow(_pagesList, 1);
        _pagesHost.Children.Add(_pagesList);

        var newContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        newContent.Children.Add(new FontIcon { Glyph = "\uE710", FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        newContent.Children.Add(new TextBlock { Text = "New page", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
        _newPageButton.Content = newContent;
        _newPageButton.Click += (_, _) => CreatePageRequested?.Invoke(TargetSectionForNewPage(), 0);
        AutomationProperties.SetName(_newPageButton, "New page; more create options");
        _newPageButton.Margin = new Thickness(0, 3, 0, 0);
        Grid.SetRow(_newPageButton, 2);
        _pagesHost.Children.Add(_newPageButton);
        return _pagesHost;
    }

    /// <summary>
    /// Tooltips and the New menu with the current shortcuts. The window calls it once the key map is loaded (this panel is
    /// built before that, so the menu used to show none) and again when shortcuts change.
    /// </summary>
    public void RefreshShortcuts()
    {
        var newMenu = new MenuFlyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight };
        MenuKit.Item(newMenu, "New page", "\uE7C3", () => CreatePageRequested?.Invoke(TargetSectionForNewPage(), 0), "NewPage");
        MenuKit.Item(newMenu, "Page from a template…", "\uE7C3", () => TemplateRequested?.Invoke(TargetSectionForNewPage()));
        MenuKit.Item(newMenu, "New subpage", "\uE8A5", () => CreatePageRequested?.Invoke(TargetSectionForNewPage(), 1), "NewSubpage");
        MenuKit.Separator(newMenu);
        MenuKit.Item(newMenu, "New section", "\uE8F1", () => CreateSectionRequested?.Invoke(_viewNotebookId != 0 ? _viewNotebookId : null), "NewSection");
        MenuKit.Item(newMenu, "New notebook", "\uE82D", () => CreateNotebookRequested?.Invoke());
        _newPageButton.Flyout = newMenu;
        ToolTipService.SetToolTip(_newPageButton, MenuKit.WithShortcut("New page", "NewPage"));
        ToolTipService.SetToolTip(_addSectionButton, MenuKit.WithShortcut("New section", "NewSection"));
    }

    /// <summary>New pages go to the section on show (so browsing a section and pressing New page puts it there).</summary>
    private long? TargetSectionForNewPage() =>
        _activeView == NavigatorView.Notebooks && _viewSectionId != 0 ? _viewSectionId : null;

    // ================================================================ public API (unchanged for the window)

    public void SetBorderSide(bool onRight) =>
        _border.BorderThickness = onRight ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);

    public void SetPinned(bool pinned, bool canPin)
    {
        _pinned = pinned;
        _pinButton.IsChecked = pinned;
        _pinButton.IsEnabled = canPin;
        _pinIcon.Glyph = pinned ? "\uE718" : "\uE840";
        ToolTipService.SetToolTip(_pinButton, !canPin
            ? "Pinning beside the canvas needs a wider window"
            : (pinned ? "Unpin navigator (overlay mode)" : "Pin navigator beside canvas"));
        _closeButton.Visibility = pinned ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Kept for settings compatibility: the two-column layout has nothing to collapse.</summary>
    public void LoadCollapseState(IEnumerable<long>? collapsedNotebooks, IEnumerable<long>? collapsedSections)
    {
        _collapsedNotebooks.Clear();
        if (collapsedNotebooks is not null) foreach (long id in collapsedNotebooks) _collapsedNotebooks.Add(id);
        _collapsedSections.Clear();
        if (collapsedSections is not null) foreach (long id in collapsedSections) _collapsedSections.Add(id);
    }

    public void SwitchView(NavigatorView view)
    {
        bool switched = view != _activeView;
        _activeView = view;
        SelectRailRow();
        if (view != NavigatorView.Notebooks)
        {
            bool hasCached = _quickPages.Count > 0 || _quickTags.Count > 0;
            _awaitingQuickLists = !hasCached;
            QuickListsRequested?.Invoke();
        }
        else
        {
            _awaitingQuickLists = false;
        }
        RebuildPages(animate: switched);
    }

    public void SetQuickLists(
        IReadOnlyList<PageSummary> pagesWithContext,
        IReadOnlyList<TagItem> tags,
        IReadOnlyDictionary<int, TagDefinition> tagDefs)
    {
        _quickPages.Clear();
        _quickPages.AddRange(pagesWithContext);
        _quickTags.Clear();
        _quickTags.AddRange(tags);
        _tagDefs = new Dictionary<int, TagDefinition>(tagDefs);
        _awaitingQuickLists = false;
        if (_activeView != NavigatorView.Notebooks) RebuildPages(animate: false);
    }

    public void SetTreeData(
        IReadOnlyList<NotebookInfo> notebooks,
        IReadOnlyList<SectionInfo> sections,
        IReadOnlyList<PageInfo> pages,
        long activeNotebookId,
        long activeSectionId,
        long activePageId)
    {
        _notebooks.Clear(); _notebooks.AddRange(notebooks);
        _sections.Clear(); _sections.AddRange(sections);
        _pages.Clear(); _pages.AddRange(pages);
        _activeNotebookId = activeNotebookId;
        _activeSectionId = activeSectionId;
        _activePageId = activePageId;
        // Keep browsing where the user is if that notebook / section still exists; otherwise follow the open page.
        if (_viewNotebookId == 0 || !_notebooks.Any(n => n.Id == _viewNotebookId)) _viewNotebookId = activeNotebookId;
        if (_viewSectionId == 0 || !_sections.Any(s => s.Id == _viewSectionId && s.NotebookId == _viewNotebookId))
            _viewSectionId = _viewNotebookId == activeNotebookId ? activeSectionId : FirstSectionOf(_viewNotebookId);
        RebuildAll(animate: false);
    }

    public void SetActive(long notebookId, long sectionId, long pageId)
    {
        bool changed = sectionId != _activeSectionId || notebookId != _activeNotebookId
            || _viewNotebookId != notebookId || _viewSectionId != sectionId;
        _activeNotebookId = notebookId;
        _activeSectionId = sectionId;
        _activePageId = pageId;
        // Opening a page brings the columns back to it.
        _viewNotebookId = notebookId;
        _viewSectionId = sectionId;
        if (changed && _activeView == NavigatorView.Notebooks) { RebuildAll(animate: false); return; }
        if (changed) { UpdateNotebookButton(); RebuildRail(); }
        SelectActivePageRow();
    }

    public void UpdatePageTitle(long pageId, string title)
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].Id != pageId) continue;
            _pages[i] = _pages[i] with { Title = title };
            break;
        }
        for (int i = 0; i < _quickPages.Count; i++)
        {
            if (_quickPages[i].PageId != pageId) continue;
            _quickPages[i] = _quickPages[i] with { PageTitle = title };
            break;
        }
        if (_activePageRow?.TitleText is { } tb && (_activePageRow.Page?.Id ?? _activePageRow.QuickPageId) == pageId)
        {
            tb.Text = string.IsNullOrWhiteSpace(title) ? "Untitled page" : SanitizeSingleLine(title);
            tb.Opacity = string.IsNullOrWhiteSpace(title) ? 0.6 : 1.0;
        }
    }

    public void RefreshTheme() => UpdateThemeVisuals();

    /// <summary>For the --ui-check run only: types into the search box.</summary>
    internal void UiCheckSearch(string text) => _filterBox.Text = text;

    internal void UiCheckRebuild() => RebuildPages(animate: false);

    internal string UiCheckScroll() =>
        FindScroller(_pagesList) is { } sv ? $"scrolled to {sv.VerticalOffset:0} of {sv.ScrollableHeight:0}, selected row {_pagesList.SelectedIndex}" : "no scroller";

    internal string UiCheckState() =>
        $"view={_activeView} notebook={_viewNotebookId} section={_viewSectionId} activePage={_activePageId} header='{_pagesTitle.Text}' rail={_railList.Items.Count} pages={_pagesList.Items.Count} railSel={_railList.SelectedIndex} pageSel={_pagesList.SelectedIndex}";

    /// <summary>For the --ui-check run only: opens the context menu of the n-th section / page row and reports what it holds.</summary>
    internal string UiCheckContextMenu(bool section, int ordinal)
    {
        var list = section ? _railList : _pagesList;
        int n = 0;
        for (int i = 0; i < list.Items.Count; i++)
        {
            if (list.Items[i] is not ListViewItem lvi || !_rowLookup.TryGetValue(lvi, out var r)) continue;
            if (r.Kind != (section ? RowKind.Section : RowKind.Page)) continue;
            if (n++ != ordinal) continue;
            ShowRowMenu(r, list, new Windows.Foundation.Point(40, 40));
            var names = new List<string>();
            if (_rowMenu is not null)
                for (int k = 0; k < _rowMenu.Items.Count; k++) // no LINQ over WinRT collections under AOT
                    names.Add(_rowMenu.Items[k] is MenuFlyoutItem m ? m.Text : _rowMenu.Items[k] is MenuFlyoutSubItem sub ? sub.Text + " >" : "-");
            string items = string.Join(" | ", names);
            bool open = _rowMenu?.IsOpen == true;
            _rowMenu?.Hide();
            return $"open={open} items: {items}";
        }
        return "no row";
    }

    /// <summary>For the --ui-check run only: activates the n-th row of a kind through the same path clicks and taps use.</summary>
    internal bool UiCheckActivate(bool section, int ordinal)
    {
        var list = section ? _railList : _pagesList;
        int n = 0;
        for (int i = 0; i < list.Items.Count; i++)
        {
            if (list.Items[i] is not ListViewItem lvi || !_rowLookup.TryGetValue(lvi, out var r)) continue;
            if (r.Kind != (section ? RowKind.Section : RowKind.Page)) continue;
            if (n++ != ordinal) continue;
            _lastActivatedRow = null;
            ActivateRow(r);
            return true;
        }
        return false;
    }

    // ================================================================ building

    private long FirstSectionOf(long notebookId)
    {
        for (int i = 0; i < _sections.Count; i++) if (_sections[i].NotebookId == notebookId) return _sections[i].Id;
        return 0;
    }

    private void RebuildAll(bool animate)
    {
        UpdateNotebookButton();
        RebuildRail();
        RebuildPages(animate);
    }

    private void UpdateNotebookButton()
    {
        var nb = _notebooks.FirstOrDefault(n => n.Id == _viewNotebookId) ?? _notebooks.FirstOrDefault();
        string name = nb?.Name ?? "No notebook";
        string trimmed = name.Trim();
        _nbName.Text = name;
        _nbBadgeText.Text = trimmed.Length == 0 ? "?" : StringInfo.GetNextTextElement(trimmed).ToUpperInvariant();
        uint color = nb is null ? 0xFF9AA0A6 : NotebookColor(nb);
        _nbBadge.Background = new SolidColorBrush(Colors2D.From(color));
        _nbBadgeText.Foreground = DesignTokens.IsLightColor(color) ? s_badgeFgDarkBrush : s_badgeFgLightBrush;
        ToolTipService.SetToolTip(_notebookButton, $"{name} · switch notebook");
    }

    private static uint NotebookColor(NotebookInfo nb) =>
        (nb.Color & 0x00FFFFFF) != 0 ? nb.Color | 0xFF000000 : SectionColors.ForIndex((int)(nb.Id % SectionColors.Palette.Length));

    private void RebuildRail()
    {
        _suppressSelection = true;
        double offset = _shownRailNotebook == _viewNotebookId ? FindScroller(_railList)?.VerticalOffset ?? 0 : 0;
        _shownRailNotebook = _viewNotebookId;
        try
        {
            ClearList(_railList);
            AddSmartRow(NavigatorView.Recent, "Recent", "\uE823");
            AddSmartRow(NavigatorView.Favorites, "Starred", "\uE734");
            AddSmartRow(NavigatorView.Tags, "Tags", "\uE8EC");

            var hdr = new TextBlock { Text = "Sections", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Opacity = 0.6, Margin = new Thickness(8, 8, 6, 2) };
            AddNonSelectable(_railList, hdr, RowKind.Header);

            bool any = false;
            for (int i = 0; i < _sections.Count; i++)
            {
                var sec = _sections[i];
                if (sec.NotebookId != _viewNotebookId) continue;
                any = true;
                AddItem(_railList, BuildSectionRow(sec));
            }
            if (!any)
            {
                var none = new TextBlock { Text = "No sections yet", FontSize = 12, Opacity = 0.55, Margin = new Thickness(10, 4, 8, 4) };
                AddNonSelectable(_railList, none, RowKind.Empty);
            }
        }
        finally { _suppressSelection = false; }
        RestoreScroll(_railList, offset);
        SelectRailRow();
    }

    private (NavigatorView View, long Section, string Query) _shownPages;
    private long _shownRailNotebook, _scrolledToPage;

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv || (sv = FindScroller(child)!) is not null) return sv;
        }
        return null;
    }

    private static void RestoreScroll(ListView list, double offset)
    {
        if (offset <= 0 || FindScroller(list) is not { } sv) return;
        list.UpdateLayout(); // the extent of the new rows has to exist before it can be scrolled
        sv.ChangeView(null, offset, null, disableAnimation: true);
    }

    private void AddSmartRow(NavigatorView view, string label, string glyph)
    {
        var g = new Grid { Height = 28, Padding = new Thickness(6, 0, 4, 0), ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center });
        var t = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        var wrap = new Border { Child = g, Background = s_transparentBrush, CornerRadius = new CornerRadius(6) };
        AutomationProperties.SetName(wrap, label);
        AddItem(_railList, (wrap, new Row { Kind = RowKind.Smart, Smart = view }));
    }

    private (FrameworkElement Element, Row Row) BuildSectionRow(SectionInfo sec)
    {
        var g = new Grid { Height = 28, Padding = new Thickness(6, 0, 4, 0), ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(Colors2D.From(sec.Color)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        var name = new TextBlock { Text = sec.Name, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(g, sec.Name);
        Grid.SetColumn(name, 1);
        g.Children.Add(name);
        var row = new Row { Kind = RowKind.Section, Section = sec };
        return (WrapDraggableRow(g, row, enabled: true), row);
    }

    private void RebuildPages(bool animate)
    {
        _suppressSelection = true;
        string q = _filterBox.Text?.Trim() ?? "";
        // The same list again (a rename, a star, a new page): stay where it was scrolled to.
        var shown = (_activeView, _viewSectionId, q);
        double offset = shown == _shownPages ? FindScroller(_pagesList)?.VerticalOffset ?? 0 : 0;
        bool same = shown == _shownPages;
        _shownPages = shown;
        // Only a section's own list has previews.
        _thumbsButton.Visibility = q.Length == 0 && _activeView == NavigatorView.Notebooks ? Visibility.Visible : Visibility.Collapsed;
        if (same && q.Length == 0 && _activeView == NavigatorView.Notebooks && TryUpdateSectionPages())
        {
            _suppressSelection = false;
            SelectActivePageRow();
            return;
        }
        _sectionRows.Clear();
        try
        {
            ClearList(_pagesList);
            _activePageRow = null;
            if (q.Length > 0) BuildSearchResults(q);
            else switch (_activeView)
            {
                case NavigatorView.Recent: BuildQuickPagesView(onlyFavorites: false, sortByRecent: true); break;
                case NavigatorView.Favorites: BuildQuickPagesView(onlyFavorites: true, sortByRecent: false); break;
                case NavigatorView.Tags: BuildTagsView(); break;
                default: BuildSectionPages(); break;
            }
        }
        finally { _suppressSelection = false; }
        RestoreScroll(_pagesList, offset);
        SelectActivePageRow();
        if (animate) UiAnimator.RevealPane(_pagesList, offsetX: 10f, offsetY: 0f); // content arrives from the rail's side
    }

    private void SetPagesHeader(string title, string count, uint? dotColor)
    {
        _pagesTitle.Text = title;
        _pagesCount.Text = count;
        if (dotColor is { } c)
        {
            _pagesDot.Fill = new SolidColorBrush(Colors2D.From(c));
            _pagesDot.Visibility = Visibility.Visible;
        }
        else _pagesDot.Visibility = Visibility.Collapsed;
    }

    private static string CountLabel(int n, string one, string many) => n switch { 0 => "", 1 => $"1 {one}", _ => $"{n} {many}" };

    private void BuildSectionPages()
    {
        var sec = _sections.FirstOrDefault(s => s.Id == _viewSectionId);
        if (sec is null)
        {
            SetPagesHeader(_notebooks.Count == 0 ? "Welcome" : "No section", "", null);
            AddEmptyHint(_pagesList, _notebooks.Count == 0 ? "Create a notebook to begin" : Lines("This notebook has no sections yet", "Add one with + Section"), "\uE8F1");
            return;
        }
        int count = 0;
        for (int i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].SectionId != sec.Id) continue;
            count++;
            AddItem(_pagesList, BuildPageRow(_pages[i], canReorder: true));
            _sectionRows.Add(_pages[i]);
        }
        SetPagesHeader(sec.Name, CountLabel(count, "page", "pages"), sec.Color);
        if (count == 0) AddEmptyHint(_pagesList, Lines("No pages yet", "Press New page to start writing"), "\uE7C3");
    }

    /// <summary>The pages whose rows the list shows, in order; empty while it shows anything other than a section's pages.</summary>
    private readonly List<PageInfo> _sectionRows = new();

    /// <summary>
    /// The same section again (a rename, a star, a new or moved page): only the rows that differ are replaced. Rebuilding
    /// every row took most of a second in a section with 1000 pages.
    /// </summary>
    private bool TryUpdateSectionPages()
    {
        var sec = _sections.FirstOrDefault(s => s.Id == _viewSectionId);
        if (sec is null || _sectionRows.Count == 0 || _pagesList.Items.Count != _sectionRows.Count) return false;
        var now = new List<PageInfo>(_sectionRows.Count + 1);
        foreach (var p in _pages) if (p.SectionId == sec.Id) now.Add(p);
        if (now.Count == 0) return false;

        int head = 0, tail = 0;
        while (head < now.Count && head < _sectionRows.Count && now[head] == _sectionRows[head]) head++;
        while (tail < now.Count - head && tail < _sectionRows.Count - head && now[^(tail + 1)] == _sectionRows[^(tail + 1)]) tail++;
        for (int i = _sectionRows.Count - tail - 1; i >= head; i--)
        {
            ForgetRow(_pagesList.Items[i]);
            _pagesList.Items.RemoveAt(i);
        }
        for (int i = head; i < now.Count - tail; i++) InsertItem(_pagesList, i, BuildPageRow(now[i], canReorder: true));
        _sectionRows.Clear();
        _sectionRows.AddRange(now);
        SetPagesHeader(sec.Name, CountLabel(now.Count, "page", "pages"), sec.Color);
        return true;
    }

    private const int MaxSearchRows = 100;

    private void BuildSearchResults(string q)
    {
        int count = 0;
        foreach (var nb in _notebooks)
        {
            bool nbMatch = nb.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
            foreach (var sec in _sections)
            {
                if (sec.NotebookId != nb.Id) continue;
                bool secMatch = nbMatch || sec.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
                bool headerAdded = false;
                foreach (var page in _pages)
                {
                    if (page.SectionId != sec.Id) continue;
                    if (!secMatch && !page.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                    if (++count > MaxSearchRows) continue; // counted, not built: one letter can match every page there is
                    if (!headerAdded)
                    {
                        var hdr = DotLine(sec.Color, 7, 6, new TextBlock { Text = $"{SanitizeSingleLine(nb.Name)} › {SanitizeSingleLine(sec.Name)}", FontSize = 11.5, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis });
                        hdr.Margin = new Thickness(8, count == 1 ? 2 : 10, 8, 2);
                        AddNonSelectable(_pagesList, hdr, RowKind.Header);
                        headerAdded = true;
                    }
                    AddItem(_pagesList, BuildPageRow(page, canReorder: false));
                }
            }
        }
        SetPagesHeader("Results", CountLabel(count, "page", "pages"), null);
        if (count > MaxSearchRows)
            AddNonSelectable(_pagesList, new TextBlock { Text = $"Showing the first {MaxSearchRows}. Type more to narrow it down.", FontSize = 11.5, Opacity = 0.65, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 10, 8, 8) }, RowKind.Header);
        if (count == 0) AddEmptyHint(_pagesList, $"Nothing matches “{q}”", "\uE721");
    }

    private void BuildQuickPagesView(bool onlyFavorites, bool sortByRecent)
    {
        var items = QuickSwitchFilter.FilterPages(_quickPages, "", onlyFavorites, sortByRecent);
        if (sortByRecent) items = items.Where(p => p.Opened.HasValue).Take(30).ToList();
        SetPagesHeader(onlyFavorites ? "Starred" : "Recent", _awaitingQuickLists ? "" : CountLabel(items.Count, "page", "pages"), null);
        if (items.Count == 0)
        {
            if (_awaitingQuickLists) return;
            AddEmptyHint(_pagesList,
                onlyFavorites ? Lines("No starred pages yet", "Right-click a page and choose Add to Starred") : "No recently opened pages",
                onlyFavorites ? "\uE734" : "\uE823");
            return;
        }
        foreach (var p in items)
        {
            var g = TwoLineRow(SanitizeSingleLine(p.DisplayTitle), SanitizeSingleLine(p.Breadcrumb), p.SectionColor, p.Favorite, string.IsNullOrWhiteSpace(p.PageTitle), 0, out var title);
            ToolTipService.SetToolTip(g, Lines(SanitizeSingleLine(p.DisplayTitle), SanitizeSingleLine(p.Breadcrumb)));
            var row = new Row { Kind = RowKind.QuickPage, QuickPageId = p.PageId, TitleText = title };
            if (p.PageId == _activePageId) _activePageRow = row;
            AddItem(_pagesList, (new Border { Child = g, Background = s_transparentBrush, CornerRadius = new CornerRadius(6) }, row));
        }
    }

    private void BuildTagsView()
    {
        var items = QuickSwitchFilter.FilterTags(_quickTags, _tagDefs, "");
        SetPagesHeader("Tags", _awaitingQuickLists ? "" : CountLabel(items.Count, "note", "notes"), null);
        if (items.Count == 0)
        {
            if (_awaitingQuickLists) return;
            AddEmptyHint(_pagesList, Lines("No tags yet", $"{MenuKit.Shortcut("Tag1")} To-Do", $"{MenuKit.Shortcut("Tag2")} Important", $"{MenuKit.Shortcut("Tag3")} Question"), "\uE8EC");
            return;
        }
        bool dark = ActualTheme == ElementTheme.Dark;
        foreach (var group in items.GroupBy(t => t.TagId))
        {
            _tagDefs.TryGetValue(group.Key, out var def);
            var hdr = new TextBlock { Text = def?.Name ?? "Tag", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Opacity = 0.65, Margin = new Thickness(8, 8, 8, 2) };
            AddNonSelectable(_pagesList, hdr, RowKind.Header);
            foreach (var item in group)
            {
                var g = new Grid { Padding = new Thickness(8, 6, 8, 6), ColumnSpacing = 10 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.Children.Add(new FontIcon
                {
                    Glyph = def?.IsCheckbox == true ? (item.Checked ? "\uE73A" : "\uE739") : "\uE8EC",
                    FontSize = 13,
                    Foreground = new SolidColorBrush(Colors2D.From(def?.Color ?? DesignTokens.AccentArgb(dark))),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 0, 0),
                });
                string snippet = string.IsNullOrWhiteSpace(item.Snippet) ? "(empty)" : SanitizeSingleLine(item.Snippet);
                string pageTitle = SanitizeSingleLine(string.IsNullOrWhiteSpace(item.PageTitle) ? "Untitled page" : item.PageTitle);
                string crumb = $"{SanitizeSingleLine(item.NotebookName)} › {SanitizeSingleLine(item.SectionName)} › {pageTitle}";
                var text = new StackPanel { Spacing = 1 };
                text.Children.Add(new TextBlock { Text = snippet, FontSize = 13, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
                text.Children.Add(new TextBlock { Text = crumb, FontSize = 11.5, Opacity = 0.6, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
                ToolTipService.SetToolTip(g, Lines(snippet, crumb));
                Grid.SetColumn(text, 1);
                g.Children.Add(text);
                AddItem(_pagesList, (new Border { Child = g, Background = s_transparentBrush, CornerRadius = new CornerRadius(6) }, new Row { Kind = RowKind.QuickTag, QuickPageId = item.PageId }));
            }
        }
    }

    /// <summary>Apple Notes-style page row: the title, and under it when the page was last edited.</summary>
    private (FrameworkElement Element, Row Row) BuildPageRow(PageInfo page, bool canReorder)
    {
        var g = TwoLineRow(SanitizeSingleLine(page.DisplayTitle), null, null, page.Favorite, string.IsNullOrWhiteSpace(page.Title),
            Math.Clamp(page.Level, 0, PageInfo.MaxLevel), out var title);
        ToolTipService.SetToolTip(g, Lines(SanitizeSingleLine(page.DisplayTitle), "Edited " + RelativeDate(page.Modified)));
        if (_thumbnails) AddThumbnail(g, title, page);
        var row = new Row { Kind = RowKind.Page, Page = page, TitleText = title };
        if (page.Id == _activePageId) _activePageRow = row;
        return (WrapDraggableRow(g, row, canReorder), row);
    }

    private static Grid TwoLineRow(string titleText, string? subtitle, uint? dotColor, bool favorite, bool untitled, int level, out TextBlock title)
    {
        var g = new Grid { MinHeight = 28, Padding = new Thickness(12 + level * 12, 3, 6, 3), ColumnSpacing = 6 }; // 12: clear of the selection pill
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (level > 0)
        {
            // Subpages hang off a short guide line, so the hierarchy reads without icons.
            g.Children.Add(new Rectangle { Width = 1.5, RadiusX = 0.75, RadiusY = 0.75, Opacity = 0.3, Fill = s_guideBrush, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-7, 2, 0, 2) });
        }
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        title = new TextBlock { Text = titleText, FontSize = 12.5, FontWeight = subtitle is null ? FontWeights.Normal : FontWeights.Medium, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = untitled ? 0.6 : 1.0 };
        text.Children.Add(title);
        if (subtitle is not null)
        {
            text.Children.Add(DotLine(dotColor, 6, 5, new TextBlock { Text = subtitle, FontSize = 11, Opacity = 0.6, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis }));
        }
        g.Children.Add(text);
        if (favorite)
        {
            var star = new FontIcon { Glyph = "\uE735", FontSize = 11, Foreground = s_starGoldBrush, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(star, 1);
            g.Children.Add(star);
        }
        return g;
    }

    /// <summary>A color dot and one line of text that ends in "…" when it does not fit.</summary>
    private static Grid DotLine(uint? dot, double size, double gap, TextBlock text)
    {
        var line = new Grid { ColumnSpacing = dot is null ? 0 : gap };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (dot is { } c) line.Children.Add(new Ellipse { Width = size, Height = size, Fill = new SolidColorBrush(Colors2D.From(c)), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(text, 1);
        line.Children.Add(text);
        return line;
    }

    private static string RelativeDate(DateTimeOffset when)
    {
        var local = when.ToLocalTime();
        var today = DateTime.Now.Date;
        var day = local.Date;
        if (day == today) return "Today " + local.ToString("t", CultureInfo.CurrentCulture);
        if (day == today.AddDays(-1)) return "Yesterday";
        if (day > today.AddDays(-7)) return local.ToString("dddd", CultureInfo.CurrentCulture);
        return day.Year == today.Year ? local.ToString("d MMM", CultureInfo.CurrentCulture) : local.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    private static string SanitizeSingleLine(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Replace((char)13, ' ').Replace(NL, ' ').Trim();
    }

    // ================================================================ list plumbing

    private void ClearList(ListView list)
    {
        for (int i = 0; i < list.Items.Count; i++) ForgetRow(list.Items[i]);
        list.Items.Clear();
    }

    private void ForgetRow(object item)
    {
        if (item is not ListViewItem lvi) return;
        _rowLookup.Remove(lvi);
        if (lvi.Content is DependencyObject c)
        {
            _rowLookup.Remove(c);
            if (ReferenceEquals(_dropHighlightTarget, c)) ClearDropHighlight();
        }
    }

    private void AddItem(ListView list, (FrameworkElement Element, Row Row) pair) => InsertItem(list, list.Items.Count, pair);

    private void InsertItem(ListView list, int index, (FrameworkElement Element, Row Row) pair)
    {
        var lvi = new ListViewItem
        {
            Content = pair.Element,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 1, 0, 1),
            MinHeight = 0,
            CornerRadius = new CornerRadius(6),
        };
        _rowLookup[lvi] = pair.Row;
        _rowLookup[pair.Element] = pair.Row;
        list.Items.Insert(index, lvi);
    }

    private void AddNonSelectable(ListView list, FrameworkElement el, RowKind kind)
    {
        var lvi = new ListViewItem { Content = el, IsEnabled = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0), MinHeight = 0 };
        var row = new Row { Kind = kind };
        _rowLookup[lvi] = row;
        _rowLookup[el] = row;
        list.Items.Add(lvi);
    }

    private void AddEmptyHint(ListView list, string msg, string glyph)
    {
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(12, 28, 12, 12), HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(new FontIcon { Glyph = glyph, FontSize = 20, Opacity = 0.38, HorizontalAlignment = HorizontalAlignment.Center });
        stack.Children.Add(new TextBlock { Text = msg, FontSize = 12, Opacity = 0.62, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
        AddNonSelectable(list, stack, RowKind.Empty);
    }

    private void SelectRailRow()
    {
        _suppressSelection = true;
        try
        {
            int idx = -1;
            for (int i = 0; i < _railList.Items.Count; i++)
            {
                if (_railList.Items[i] is not ListViewItem lvi || !_rowLookup.TryGetValue(lvi, out var r)) continue;
                bool hit = _activeView == NavigatorView.Notebooks
                    ? r.Kind == RowKind.Section && r.Section?.Id == _viewSectionId
                    : r.Kind == RowKind.Smart && r.Smart == _activeView;
                if (hit) { idx = i; break; }
            }
            _railList.SelectedIndex = idx;
        }
        finally { _suppressSelection = false; }
    }

    private void SelectActivePageRow()
    {
        _suppressSelection = true;
        try
        {
            int idx = -1;
            for (int i = 0; i < _pagesList.Items.Count; i++)
            {
                if (_pagesList.Items[i] is not ListViewItem lvi || !_rowLookup.TryGetValue(lvi, out var r)) continue;
                if (r.Kind is not (RowKind.Page or RowKind.QuickPage)) continue;
                if ((r.Page?.Id ?? r.QuickPageId) == _activePageId) { idx = i; _activePageRow = r; break; }
            }
            _pagesList.SelectedIndex = idx;
            // Opening another page (Ctrl+PageDown, the palette, a new page) brings its row into view; a rebuild does not move the list.
            if (idx >= 0 && _scrolledToPage != _activePageId)
            {
                _scrolledToPage = _activePageId;
                _pagesList.ScrollIntoView(_pagesList.Items[idx]);
            }
        }
        finally { _suppressSelection = false; }
    }

    // ================================================================ activation (mouse, touch, pen, touchpad)

    private void OnItemClick(ItemClickEventArgs e)
    {
        if (_suppressSelection) return;
        if (e.ClickedItem is DependencyObject d && _rowLookup.TryGetValue(d, out var row)) ActivateRow(row);
    }

    /// <summary>
    /// Backstop for input that never becomes an ItemClick (a touchpad tap on a draggable row). <see cref="ActivateRow"/> drops
    /// the second of two activations of one row, so a tap that also produced an ItemClick still acts once.
    /// </summary>
    private void OnListTapped(object sender, TappedRoutedEventArgs e)
    {
        if (_suppressSelection) return;
        for (var cur = e.OriginalSource as DependencyObject; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is ButtonBase) return;
            if (_rowLookup.TryGetValue(cur, out var row)) { ActivateRow(row); return; }
        }
    }

    private Row? _lastActivatedRow;
    private long _lastActivatedTicks, _dragStartTicks;

    private void ActivateRow(Row row)
    {
        long now = Environment.TickCount64;
        if (ReferenceEquals(row, _lastActivatedRow) && now - _lastActivatedTicks < 450) return;
        _lastActivatedRow = row;
        _lastActivatedTicks = now;
        switch (row.Kind)
        {
            case RowKind.Smart:
                if (!string.IsNullOrEmpty(_filterBox.Text)) _filterBox.Text = "";
                SwitchView(row.Smart);
                break;
            case RowKind.Section when row.Section is { } sec:
                ShowSection(sec.Id);
                break;
            case RowKind.Page when row.Page is { } page:
                PageSelected?.Invoke(page.Id);
                break;
            case RowKind.QuickPage or RowKind.QuickTag when row.QuickPageId is { } qid:
                PageSelected?.Invoke(qid);
                break;
        }
    }

    /// <summary>Shows a section's pages without opening any (browse first, open with a click on a page).</summary>
    private void ShowSection(long sectionId)
    {
        bool changed = sectionId != _viewSectionId || _activeView != NavigatorView.Notebooks;
        _viewSectionId = sectionId;
        _activeView = NavigatorView.Notebooks;
        _awaitingQuickLists = false;
        SelectRailRow();
        if (!string.IsNullOrEmpty(_filterBox.Text)) _filterBox.Text = ""; // its TextChanged rebuilds the pages
        else RebuildPages(animate: changed);
    }

    private void ShowNotebook(long notebookId)
    {
        if (notebookId == _viewNotebookId && _activeView == NavigatorView.Notebooks) return;
        _viewNotebookId = notebookId;
        _viewSectionId = notebookId == _activeNotebookId ? _activeSectionId : FirstSectionOf(notebookId);
        _activeView = NavigatorView.Notebooks;
        UpdateNotebookButton();
        RebuildRail();
        RebuildPages(animate: true);
    }

    private void ShowNotebookMenu()
    {
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var nb in _notebooks)
        {
            long id = nb.Id;
            var mi = MenuKit.Item(menu, nb.Name, "\uE91F", () => ShowNotebook(id), shortcutText: id == _viewNotebookId ? "\u2713" : null);
            if (mi.Icon is FontIcon dot) dot.Foreground = new SolidColorBrush(Colors2D.From(NotebookColor(nb)));
        }
        if (_notebooks.Count > 0) MenuKit.Separator(menu);
        MenuKit.Item(menu, "New notebook", "\uE710", () => CreateNotebookRequested?.Invoke());
        if (_notebooks.FirstOrDefault(n => n.Id == _viewNotebookId) is { } cur)
        {
            long id = cur.Id;
            var opts = MenuKit.Sub(menu, "This notebook", "\uE8F1");
            MenuKit.Item(opts, "Rename", "\uE8AC", () => NotebookCommand?.Invoke(id, "rename"));
            MenuKit.ColorSub(opts, "Color", cur.Color, idx => NotebookCommand?.Invoke(id, "color:" + idx));
            MenuKit.Item(opts, "Move up", "\uE70E", () => NotebookCommand?.Invoke(id, "move-up"));
            MenuKit.Item(opts, "Move down", "\uE70D", () => NotebookCommand?.Invoke(id, "move-down"));
            MenuKit.Separator(opts);
            MenuKit.Item(opts, "Page defaults…", "\uE771", () => NotebookCommand?.Invoke(id, "defaults"));
            MenuKit.Item(opts, "Export notebook…", "\uEA90", () => NotebookCommand?.Invoke(id, "export"));
            MenuKit.Separator(opts);
            MenuKit.Item(opts, "Delete notebook", "\uE74D", () => NotebookCommand?.Invoke(id, "delete"));
        }
        menu.ShowAt(_notebookButton);
    }

    // ================================================================ context menus

    /// <summary>
    /// Right-click, pen barrel button, Shift+F10 / the Menu key, and touch-and-hold where Windows reports it. (The lists used
    /// RightTapped, which keyboard never raised.) Without a pointer position the menu opens at the row.
    /// </summary>
    private void OnListContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (FindRow(e.OriginalSource as DependencyObject) is not { } found) return;
        var anchor = (FrameworkElement)sender;
        if (e.TryGetPosition(anchor, out var at)) ShowRowMenu(found.Row, anchor, at);
        else ShowRowMenu(found.Row, found.Element, new Windows.Foundation.Point(found.Element.ActualWidth / 2, found.Element.ActualHeight / 2));
        e.Handled = true;
    }

    /// <summary>
    /// Touch and pen press-and-hold. The rows are draggable, so a resting finger that wobbles a pixel starts a drag and the
    /// context gesture never completes; the hold itself is the reliable signal, so the menu opens as soon as it registers.
    /// </summary>
    private void OnListHolding(object sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != Microsoft.UI.Input.HoldingState.Started) return;
        if (FindRow(e.OriginalSource as DependencyObject) is not { } found) return;
        var anchor = (FrameworkElement)sender;
        ShowRowMenu(found.Row, anchor, e.GetPosition(anchor));
        e.Handled = true;
    }

    private (Row Row, FrameworkElement Element)? FindRow(DependencyObject? start)
    {
        for (var cur = start; cur is not null; cur = VisualTreeHelper.GetParent(cur))
            if (cur is FrameworkElement fe && _rowLookup.TryGetValue(cur, out var row)) return (row, fe);
        return null;
    }

    private MenuFlyout? _rowMenu;

    private void ShowRowMenu(Row row, FrameworkElement anchor, Windows.Foundation.Point at)
    {
        if (_rowMenu is { IsOpen: true }) return; // hold + the context gesture after it: one menu

        var menu = new MenuFlyout();
        switch (row.Kind)
        {
            case RowKind.Section when row.Section is { } sec:
                MenuKit.Item(menu, "New page", "\uE710", () => CreatePageRequested?.Invoke(sec.Id, 0));
                MenuKit.Separator(menu);
                MenuKit.Item(menu, "Rename", "\uE8AC", () => SectionCommand?.Invoke(sec, "rename"));
                MenuKit.ColorSub(menu, "Color", sec.Color, idx => SectionCommand?.Invoke(sec, "color:" + idx));
                MenuKit.Item(menu, "Move to notebook…", "\uE8DE", () => SectionCommand?.Invoke(sec, "move"));
                MenuKit.Item(menu, "Move up", "\uE70E", () => SectionCommand?.Invoke(sec, "move-up"));
                MenuKit.Item(menu, "Move down", "\uE70D", () => SectionCommand?.Invoke(sec, "move-down"));
                MenuKit.Separator(menu);
                MenuKit.Item(menu, "Page defaults…", "\uE771", () => SectionCommand?.Invoke(sec, "defaults"));
                MenuKit.Item(menu, "Export section…", "\uEA90", () => SectionCommand?.Invoke(sec, "export"));
                MenuKit.Separator(menu);
                MenuKit.Item(menu, "Delete section", "\uE74D", () => SectionCommand?.Invoke(sec, "delete"));
                break;
            case RowKind.Page when row.Page is { } page:
                AddPageContextMenu(menu, page);
                break;
            case RowKind.QuickPage when row.QuickPageId is { } qid:
                if (_pages.FirstOrDefault(p => p.Id == qid) is not { } qPage) return;
                AddPageContextMenu(menu, qPage);
                break;
            default:
                return;
        }
        _rowMenu = menu;
        menu.ShowAt(anchor, at);
    }

    private void AddPageContextMenu(MenuFlyout menu, PageInfo page)
    {
        MenuKit.Item(menu, page.Favorite ? "Remove from Starred" : "Add to Starred", page.Favorite ? "\uE8D9" : "\uE734", () => PageCommand?.Invoke(page, "favorite"));
        MenuKit.Item(menu, "Open at the side", "\uE89F", () => PageCommand?.Invoke(page, "open-side"));
        MenuKit.Item(menu, "New subpage", "\uE710", () => PageCommand?.Invoke(page, "subpage"));
        MenuKit.Separator(menu);
        MenuKit.Item(menu, "Rename", "\uE8AC", () => PageCommand?.Invoke(page, "rename"));
        MenuKit.Item(menu, "Move to section…", "\uE8DE", () => PageCommand?.Invoke(page, "move"));
        MenuKit.Item(menu, "Copy link to page", "\uE71B", () => PageCommand?.Invoke(page, "copy-link"));
        MenuKit.Item(menu, "Save as template…", "\uE74E", () => PageCommand?.Invoke(page, "template"));
        MenuKit.Separator(menu);
        if (CanDemote(page)) MenuKit.Item(menu, "Make subpage", "\uE76C", () => PageCommand?.Invoke(page, "demote"));
        if (page.Level > 0) MenuKit.Item(menu, "Promote subpage", "\uE76B", () => PageCommand?.Invoke(page, "promote"));
        MenuKit.Item(menu, "Move up", "\uE70E", () => PageCommand?.Invoke(page, "move-up"));
        MenuKit.Item(menu, "Move down", "\uE70D", () => PageCommand?.Invoke(page, "move-down"));
        MenuKit.Separator(menu);
        MenuKit.Item(menu, "Delete page", "\uE74D", () => PageCommand?.Invoke(page, "delete"));
    }

    /// <summary>A page can go one level below the page above it, so the first page of a section can't become a subpage.</summary>
    private bool CanDemote(PageInfo page)
    {
        PageInfo? above = null;
        for (int i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].SectionId != page.SectionId) continue;
            if (_pages[i].Id == page.Id) return above is not null && page.Level < Math.Min(PageInfo.MaxLevel, above.Level + 1);
            above = _pages[i];
        }
        return false;
    }

    // ================================================================ drag and drop

    private Border WrapDraggableRow(Grid content, Row row, bool enabled)
    {
        var wrap = new Border
        {
            Child = content,
            Background = s_transparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            CanDrag = enabled,
            AllowDrop = enabled,
        };
        if (!enabled) return wrap;

        wrap.DragStarting += (_, e) =>
        {
            _dragRow = row;
            _dragStartTicks = Environment.TickCount64;
            e.Data.SetText("nib-nav-drag");
            e.Data.RequestedOperation = DataPackageOperation.Move;
        };
        wrap.DropCompleted += (_, e) =>
        {
            _dragRow = null;
            ClearDropHighlight();
            // A touchpad click nudges the cursor a pixel or two between press and release, which starts a drag on these
            // draggable rows and swallows the click. A drag that ends almost at once without dropping anywhere was a click.
            if (e.DropResult == DataPackageOperation.None && Environment.TickCount64 - _dragStartTicks < 500)
                ActivateRow(row);
        };
        wrap.DragOver += (_, e) =>
        {
            if (!CanDrop(_dragRow, row, out bool intoContainer)) { e.AcceptedOperation = DataPackageOperation.None; return; }
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.IsGlyphVisible = false;
            e.DragUIOverride.Caption = "";
            if (intoContainer) ShowDropHighlight(wrap, new Thickness(1.5));
            else
            {
                double h = wrap.ActualHeight > 0 ? wrap.ActualHeight : 32;
                bool after = e.GetPosition(wrap).Y > h * 0.5;
                ShowDropHighlight(wrap, after ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0));
            }
            e.Handled = true;
        };
        wrap.DragLeave += (_, _) => { if (ReferenceEquals(_dropHighlightTarget, wrap)) ClearDropHighlight(); };
        wrap.Drop += (_, e) =>
        {
            var dragged = _dragRow;
            _dragRow = null;
            ClearDropHighlight();
            if (!CanDrop(dragged, row, out bool intoContainer)) return;
            double h = wrap.ActualHeight > 0 ? wrap.ActualHeight : 32;
            HandleDrop(dragged!, row, e.GetPosition(wrap).Y > h * 0.5, intoContainer);
            e.Handled = true;
        };
        return wrap;
    }

    private void ShowDropHighlight(Border target, Thickness thickness)
    {
        if (!ReferenceEquals(_dropHighlightTarget, target)) ClearDropHighlight();
        _dropHighlightTarget = target;
        target.BorderBrush = DesignTokens.AccentBrush(ActualTheme == ElementTheme.Dark);
        target.BorderThickness = thickness;
    }

    private void ClearDropHighlight()
    {
        if (_dropHighlightTarget is null) return;
        _dropHighlightTarget.BorderThickness = new Thickness(0);
        _dropHighlightTarget.BorderBrush = null;
        _dropHighlightTarget = null;
    }

    /// <summary>Sections reorder among themselves; pages reorder within a section or drop onto a rail section to move there.</summary>
    private bool CanDrop(Row? dragged, Row target, out bool intoContainer)
    {
        intoContainer = false;
        if (dragged is null) return false;
        switch (dragged.Kind)
        {
            case RowKind.Section when dragged.Section is { } secSrc:
                return target.Kind == RowKind.Section && target.Section is { } secDst && secSrc.Id != secDst.Id && secSrc.NotebookId == secDst.NotebookId;
            case RowKind.Page when dragged.Page is { } pageSrc:
                if (target.Kind == RowKind.Page && target.Page is { } pageDst && pageSrc.Id != pageDst.Id && pageSrc.SectionId == pageDst.SectionId)
                {
                    var secPages = _pages.Where(p => p.SectionId == pageSrc.SectionId).Select(p => (p.Id, p.Level)).ToList();
                    return !TreeReorderMath.IsDescendantPage(secPages, pageSrc.Id, pageDst.Id);
                }
                if (target.Kind == RowKind.Section && target.Section is { } secDst2 && pageSrc.SectionId != secDst2.Id)
                {
                    intoContainer = true;
                    return true;
                }
                return false;
            default:
                return false;
        }
    }

    private void HandleDrop(Row dragged, Row target, bool after, bool intoContainer)
    {
        switch (dragged.Kind)
        {
            case RowKind.Section when dragged.Section is { } secSrc && target.Section is { } secDst:
            {
                var siblings = _sections.Where(s => s.NotebookId == secSrc.NotebookId).Select(s => s.Id).ToList();
                var next = TreeReorderMath.ReorderIds(siblings, secSrc.Id, secDst.Id, after);
                if (next is not null) SectionMovedOrReordered?.Invoke(secSrc.Id, secSrc.NotebookId, next);
                break;
            }
            case RowKind.Page when dragged.Page is { } pageSrc:
            {
                long targetSecId = intoContainer ? target.Section!.Id : target.Page!.SectionId;
                var targetSecPages = _pages.Where(p => p.SectionId == targetSecId).Select(p => (p.Id, p.Level)).ToList();
                if (!intoContainer)
                {
                    var next = TreeReorderMath.ReorderPageBlock(targetSecPages, pageSrc.Id, target.Page!.Id, after);
                    if (next is not null) PageMovedOrReordered?.Invoke(pageSrc.Id, targetSecId, next);
                }
                else
                {
                    var srcSecPages = _pages.Where(p => p.SectionId == pageSrc.SectionId).ToList();
                    int srcIdx = srcSecPages.FindIndex(p => p.Id == pageSrc.Id);
                    var blockIds = new List<long> { pageSrc.Id };
                    if (srcIdx >= 0)
                    {
                        int baseLevel = srcSecPages[srcIdx].Level;
                        for (int i = srcIdx + 1; i < srcSecPages.Count && srcSecPages[i].Level > baseLevel; i++) blockIds.Add(srcSecPages[i].Id);
                    }
                    var next = TreeReorderMath.InsertBlockIntoPages(targetSecPages, blockIds, null, after);
                    PageMovedOrReordered?.Invoke(pageSrc.Id, targetSecId, next);
                }
                break;
            }
        }
    }

    // ================================================================ theme

    private void UpdateThemeVisuals()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        DesignTokens.ApplyDynamicAccentResources(_border, dark);
        DesignTokens.ApplySubtleToggleResources(_pinButton, dark);
        DesignTokens.ApplySubtleToggleResources(_thumbsButton, dark);
        foreach (var b in _ghostButtons) DesignTokens.ApplyGhostButtonResources(b, dark);
        _border.BorderBrush = DesignTokens.SubtleBorder(dark);
        _filterBox.BorderBrush = DesignTokens.SubtleBorder(dark);
        // The rail is a recessed well inside the pane (a sidebar within the sidebar, like Windows 11 OneNote's section list),
        // so the two columns read as two levels without a divider line.
        _railHost.Background = DesignTokens.RecessedTrack(dark);
        s_guideBrush.Color = dark ? Windows.UI.Color.FromArgb(0xFF, 0xC8, 0xC8, 0xCC) : Windows.UI.Color.FromArgb(0xFF, 0x50, 0x50, 0x58);
    }
}
