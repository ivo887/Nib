using System;
using System.Collections.Generic;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Nib.App.Ink;
using Nib.Core.Model;
using Windows.System;

namespace Nib.App.Shell;

public enum PaletteTab { All = 0, Text = 1, Recent = 2, Favorites = 3, Tags = 4, Commands = 5 }

public sealed record PaletteCommand(string Id, string Title, string Subtitle, string Glyph, string? Shortcut = null);

/// <summary>
/// Quick-switch command palette (Ctrl+K) for jumping to any page, recent pages, favorites, tagged items, or actions.
/// 100% code-constructed and Native AOT safe.
/// </summary>
public sealed partial class CommandPalette : UserControl
{
    private enum EntryKind { Page, Text, Tag, Command }

    private sealed class Entry
    {
        public required EntryKind Kind { get; init; }
        public PageSummary? Page { get; init; }
        public TextHit? Text { get; init; }
        public TagItem? Tag { get; init; }
        public PaletteCommand? Command { get; init; }
    }

    // One left rail for the whole card: every leading glyph (search icon, section dot, tag icon, command icon) is centered
    // in an IconColumn-wide column starting RowInset from the card's content edge, so all text starts on the same x.
    // (Rows used to size the column to each glyph: page titles started ~5 px left of command titles, the query a third x.)
    private const double RowInset = 10;      // ListViewItem padding (6) + row grid padding (4)
    private const double IconColumn = 18;
    private const double IconGap = 10;
    private const double TrailingInset = 12; // ListViewItem padding (6) + row grid padding (6): keycaps share one right edge

    private readonly Grid _scrim = new() { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x52, 0x00, 0x00, 0x00)) };
    private readonly Border _card = new()
    {
        MaxWidth = 560,
        CornerRadius = new CornerRadius(12),
        BorderThickness = new Thickness(1),
        Margin = new Thickness(24, 68, 24, 24),
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Top,
        Padding = new Thickness(12),
    };
    private readonly TextBox _queryBox = new()
    {
        PlaceholderText = "Search pages, words in your notes, tags and commands…",
        FontSize = 14,
        BorderThickness = new Thickness(0),
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Border _tabTrack = new() { CornerRadius = new CornerRadius(9), Padding = new Thickness(3), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _tabBar = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly Button[] _tabButtons = new Button[6];
    private readonly TextBlock[] _tabLabels = new TextBlock[6];
    private readonly Border _escBadge = DesignTokens.CreateKeycap("Esc", dark: false);
    private readonly ListView _results = new() { MaxHeight = 360, SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true };
    private readonly StackPanel _emptyPanel = new()
    {
        Spacing = 6,
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 28, 0, 28),
        Visibility = Visibility.Collapsed,
    };

    private readonly TextBlock _emptyText = new() { FontSize = 12.5, Opacity = 0.62, HorizontalAlignment = HorizontalAlignment.Center };

    private IReadOnlyList<PageSummary> _pages = Array.Empty<PageSummary>();
    private IReadOnlyList<TagItem> _tags = Array.Empty<TagItem>();
    private IReadOnlyDictionary<int, TagDefinition> _tagDefs = new Dictionary<int, TagDefinition>();
    private IReadOnlyList<PaletteCommand> _commands = Array.Empty<PaletteCommand>();
    private readonly List<Entry> _entries = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer? _queryDebounce;
    private PaletteTab _activeTab = PaletteTab.All;
    private bool _solidChrome, _isOpen, _suppressQuery;

    public bool IsOpen => _isOpen;

    public bool SolidChrome
    {
        get => _solidChrome;
        set { if (_solidChrome != value) { _solidChrome = value; UpdateThemeVisuals(); } }
    }

    public event Action<long>? PageChosen;
    public event Action<string>? CommandChosen;
    public event Action<TextHit>? TextChosen;
    /// <summary>Finds words inside the notes: the query, the most results wanted, and whether the search is still wanted.</summary>
    public Func<string, int, Func<bool>, System.Threading.Tasks.Task<IReadOnlyList<TextHit>>>? TextSearcher { get; set; }
    private int _searchId;
    public event Action? Closed;

    public CommandPalette()
    {
        Visibility = Visibility.Collapsed;
        _scrim.Tapped += (_, _) => Close();

        var cardStack = new StackPanel { Spacing = 8 };

        // Top search box row
        var searchRow = new Grid { ColumnSpacing = IconGap, Margin = new Thickness(RowInset, 0, TrailingInset, 0) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IconColumn) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var searchIcon = new FontIcon { Glyph = "\uE721", FontSize = 15, Opacity = 0.72, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(searchIcon, 0);
        searchRow.Children.Add(searchIcon);

        var dq = DispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        if (dq is not null)
        {
            _queryDebounce = Platform.UiTimers.Create(dq, 35, () => { if (_isOpen) RebuildResults(); });
        }
        _queryBox.TextChanged += (_, _) =>
        {
            if (_suppressQuery) return;
            if (string.IsNullOrEmpty(_queryBox.Text) || _queryDebounce is null)
            {
                _queryDebounce?.Stop();
                RebuildResults();
                return;
            }
            _queryDebounce.Stop();
            _queryDebounce.Start();
        };
        _card.PreviewKeyDown += QueryBox_PreviewKeyDown;
        DesignTokens.ApplyChromelessTextBoxResources(_queryBox);
        // No left padding: the typed query starts on the same x as every result title below it.
        _queryBox.Padding = new Thickness(0, 5, 6, 6);
        AutomationProperties.SetName(_queryBox, "Quick switch search");
        Grid.SetColumn(_queryBox, 1);
        searchRow.Children.Add(_queryBox);

        Grid.SetColumn(_escBadge, 2);
        searchRow.Children.Add(_escBadge);
        cardStack.Children.Add(searchRow);

        cardStack.Children.Add(new Rectangle { Height = 1, Fill = Toolbar.Divider(), Opacity = 0.7 });

        // Recessed segmented filter pills
        string[] labels = { "All", "In notes", "Recent", "Starred", "Tags", "Commands" };
        for (int i = 0; i < labels.Length; i++)
        {
            var tab = (PaletteTab)i;
            var lbl = new TextBlock { Text = labels[i], FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            _tabLabels[i] = lbl;
            var btn = new Button
            {
                Content = lbl,
                Height = 26,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
            };
            UiAnimator.AttachPressFeedback(btn, 0.96f);
            btn.Click += (_, _) => { SetTab(tab); _queryBox.Focus(FocusState.Programmatic); };
            _tabButtons[i] = btn;
            _tabBar.Children.Add(btn);
        }
        _tabTrack.Child = _tabBar;
        cardStack.Children.Add(_tabTrack);

        // Results + Empty state
        _emptyPanel.Children.Add(new FontIcon { Glyph = "\uE721", FontSize = 20, Opacity = 0.38, HorizontalAlignment = HorizontalAlignment.Center });
        _emptyPanel.Children.Add(_emptyText);
        // Results are rebuilt on every keystroke: ListView's default add/delete/entrance transitions made each character
        // animate the whole list (laggy on integrated GPUs, and noise on a 100+/day surface). Results swap instantly.
        _results.ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection();
        _results.ItemClick += (_, e) =>
        {
            int idx = _results.Items.IndexOf(e.ClickedItem);
            if (idx >= 0 && idx < _entries.Count) InvokeEntry(_entries[idx]);
        };
        AutomationProperties.SetName(_results, "Quick switch results");
        cardStack.Children.Add(_results);
        cardStack.Children.Add(_emptyPanel);

        var hint = new TextBlock
        {
            Text = "↑↓ navigate · Enter open · Tab switch view · Esc close",
            FontSize = 11,
            Opacity = 0.58,
            Margin = new Thickness(RowInset, 2, TrailingInset, 0),
        };
        cardStack.Children.Add(hint);

        _card.Child = cardStack;
        var root = new Grid();
        root.Children.Add(_scrim);
        root.Children.Add(_card);
        Content = root;

        ActualThemeChanged += (_, _) => UpdateThemeVisuals();
        Loaded += (_, _) => UpdateThemeVisuals();
    }

    public void Open(
        PaletteTab initialTab,
        IReadOnlyList<PageSummary> pages,
        IReadOnlyList<TagItem> tags,
        IReadOnlyDictionary<int, TagDefinition> tagDefs,
        IReadOnlyList<PaletteCommand> commands,
        bool fromKeyboard = false)
    {
        _pages = pages;
        _tags = tags;
        _tagDefs = tagDefs;
        _commands = commands;
        _queryDebounce?.Stop();
        _suppressQuery = true;
        _queryBox.Text = "";
        _suppressQuery = false;
        _activeTab = initialTab;
        UpdateThemeVisuals();
        RebuildResults();
        _isOpen = true;
        IsHitTestVisible = true;
        Visibility = Visibility.Visible;
        UiAnimator.FadeIn(_scrim, isPane: false, instant: fromKeyboard);
        UiAnimator.ShowModal(_card, slideY: -5f, instant: fromKeyboard);
        _queryBox.Focus(FocusState.Programmatic);
        (DispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread())?.TryEnqueue(() =>
        {
            if (_isOpen) _queryBox.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>For the --ui-check run only: types a query.</summary>
    internal void UiCheckQuery(string text) => _queryBox.Text = text;

    public void Close(bool instant = false)
    {
        if (!_isOpen) return;
        _isOpen = false;
        System.Threading.Interlocked.Increment(ref _searchId);
        IsHitTestVisible = false;
        Closed?.Invoke();
        UiAnimator.HideModal(_card, slideY: -4f, instant: instant);
        UiAnimator.FadeOut(_scrim, isPane: false, onCollapsed: () =>
        {
            if (!_isOpen) Visibility = Visibility.Collapsed;
        }, instant: instant);
    }

    private void SetTab(PaletteTab tab)
    {
        _activeTab = tab;
        UpdateThemeVisuals();
        RebuildResults();
    }

    private void QueryBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Escape:
                Close();
                e.Handled = true;
                break;
            case VirtualKey.Tab:
                bool back = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                SetTab((PaletteTab)(((int)_activeTab + (back ? _tabButtons.Length - 1 : 1)) % _tabButtons.Length));
                e.Handled = true;
                break;
            case VirtualKey.Down:
                MoveSelection(+1);
                e.Handled = true;
                break;
            case VirtualKey.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case VirtualKey.Enter:
                if (_queryDebounce?.IsRunning == true) { _queryDebounce.Stop(); RebuildResults(); }
                int sel = _results.SelectedIndex;
                if (sel >= 0 && sel < _entries.Count) InvokeEntry(_entries[sel]);
                else if (_entries.Count > 0) InvokeEntry(_entries[0]);
                e.Handled = true;
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        if (_entries.Count == 0) return;
        int cur = _results.SelectedIndex;
        int next = cur < 0 ? 0 : (cur + delta + _entries.Count) % _entries.Count;
        _results.SelectedIndex = next;
        if (next >= 0 && next < _results.Items.Count) _results.ScrollIntoView(_results.Items[next]);
    }

    private void InvokeEntry(Entry entry)
    {
        Close(instant: true);
        switch (entry.Kind)
        {
            case EntryKind.Page when entry.Page is { } p:
                PageChosen?.Invoke(p.PageId);
                break;
            case EntryKind.Text when entry.Text is { } h:
                TextChosen?.Invoke(h);
                break;
            case EntryKind.Tag when entry.Tag is { } t:
                PageChosen?.Invoke(t.PageId);
                break;
            case EntryKind.Command when entry.Command is { } c:
                CommandChosen?.Invoke(c.Id);
                break;
        }
    }

    private void RebuildResults()
    {
        _results.Items.Clear();
        _entries.Clear();
        string q = _queryBox.Text?.Trim() ?? "";

        if (_activeTab is PaletteTab.All or PaletteTab.Recent or PaletteTab.Favorites)
        {
            bool onlyFav = _activeTab == PaletteTab.Favorites;
            bool sortRecent = _activeTab == PaletteTab.Recent;
            var filteredPages = QuickSwitchFilter.FilterPages(_pages, q, onlyFav, sortRecent);
            int cap = _activeTab == PaletteTab.All ? (string.IsNullOrEmpty(q) ? 12 : 24) : 40;
            for (int i = 0; i < filteredPages.Count && i < cap; i++)
                AddPageRow(filteredPages[i]);
        }

        if (_activeTab is PaletteTab.All or PaletteTab.Tags)
        {
            if (_activeTab == PaletteTab.Tags || !string.IsNullOrEmpty(q))
            {
                var filteredTags = QuickSwitchFilter.FilterTags(_tags, _tagDefs, q);
                int cap = _activeTab == PaletteTab.Tags ? 50 : 6;
                for (int i = 0; i < filteredTags.Count && i < cap; i++)
                    AddTagRow(filteredTags[i]);
            }
        }

        if (_activeTab is PaletteTab.All or PaletteTab.Commands)
        {
            var matchedCmds = FilterCommands(_commands, q);
            int cap = _activeTab == PaletteTab.Commands ? 40 : (string.IsNullOrEmpty(q) ? 5 : 8);
            for (int i = 0; i < matchedCmds.Count && i < cap; i++)
                AddCommandRow(matchedCmds[i]);
        }

        bool searchable = q.Length >= TextSearch.MinQueryLength;
        ShowEmpty(_activeTab == PaletteTab.Text && !searchable ? "Type a word that is in your notes" : "No matches found");
        if (_entries.Count > 0) _results.SelectedIndex = 0;

        int id = System.Threading.Interlocked.Increment(ref _searchId);
        if (_activeTab is PaletteTab.All or PaletteTab.Text && searchable && TextSearcher is not null)
            _ = AddTextHitsAsync(q, id, _entries.FindIndex(e => e.Kind is EntryKind.Tag or EntryKind.Command));
    }

    private void ShowEmpty(string message)
    {
        _emptyText.Text = message;
        _emptyPanel.Visibility = _entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _results.Visibility = _entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Words inside the notes come from the database a moment later. They go in after the page titles; the selected row stays
    /// selected, so Enter still opens what was highlighted.
    /// </summary>
    private async System.Threading.Tasks.Task AddTextHitsAsync(string q, int id, int insertAt)
    {
        IReadOnlyList<TextHit> hits;
        try { hits = await TextSearcher!(q, _activeTab == PaletteTab.Text ? 60 : 12, () => id == System.Threading.Volatile.Read(ref _searchId)); }
        catch (Exception e) { Services.CrashLog.Write(e); return; }
        if (id != _searchId || !_isOpen || hits.Count == 0) return;
        bool wasEmpty = _entries.Count == 0;
        int at = insertAt < 0 ? _entries.Count : insertAt;
        for (int i = 0; i < hits.Count; i++)
        {
            _entries.Insert(at + i, new Entry { Kind = EntryKind.Text, Text = hits[i] });
            _results.Items.Insert(at + i, WrapResultRow(BuildTextRow(hits[i])));
        }
        ShowEmpty("");
        if (wasEmpty) _results.SelectedIndex = 0;
    }

    private Grid BuildTextRow(TextHit hit)
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        var g = new Grid { Padding = new Thickness(4, 6, 6, 6), ColumnSpacing = IconGap };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IconColumn) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new FontIcon
        {
            Glyph = hit.IsInk ? "\uE70F" : "\uE8D2", FontSize = 14, Opacity = 0.72,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        });
        var line = new TextBlock { FontSize = 13, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis };
        int s = Math.Clamp(hit.MatchStart, 0, hit.Snippet.Length), e = Math.Clamp(s + hit.MatchLength, s, hit.Snippet.Length);
        line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = hit.Snippet[..s] });
        line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = hit.Snippet[s..e], FontWeight = FontWeights.SemiBold, Foreground = DesignTokens.AccentText(dark) });
        line.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = hit.Snippet[e..] });
        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(line);
        text.Children.Add(new TextBlock
        {
            Text = SanitizeSingleLine($"{hit.DisplayTitle} · {hit.NotebookName} › {hit.SectionName}"),
            FontSize = 11.5, Opacity = 0.65, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 1);
        g.Children.Add(text);
        return g;
    }

    private static List<PaletteCommand> FilterCommands(IReadOnlyList<PaletteCommand> cmds, string q)
    {
        if (string.IsNullOrWhiteSpace(q)) return new List<PaletteCommand>(cmds);
        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = new List<PaletteCommand>();
        for (int i = 0; i < cmds.Count; i++)
        {
            var c = cmds[i];
            bool ok = true;
            for (int t = 0; t < tokens.Length; t++)
            {
                string tok = tokens[t];
                if (!c.Title.Contains(tok, StringComparison.OrdinalIgnoreCase)
                    && !c.Subtitle.Contains(tok, StringComparison.OrdinalIgnoreCase))
                {
                    ok = false;
                    break;
                }
            }
            if (ok) list.Add(c);
        }
        return list;
    }

    private void AddPageRow(PageSummary p)
    {
        var g = new Grid { Padding = new Thickness(4, 6, 6, 6), ColumnSpacing = IconGap };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IconColumn) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Ellipse { Width = 9, Height = 9, Fill = new SolidColorBrush(Colors2D.From(p.SectionColor)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(dot, 0);
        g.Children.Add(dot);

        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock { Text = SanitizeSingleLine(p.DisplayTitle), FontSize = 13.5, FontWeight = FontWeights.SemiBold, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = SanitizeSingleLine(p.Breadcrumb), FontSize = 11.5, Opacity = 0.65, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        g.Children.Add(text);

        if (p.Favorite)
        {
            var star = new FontIcon { Glyph = "\uE735", FontSize = 12, Foreground = new SolidColorBrush(Colors2D.From(0xFFE0A100)), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(star, 2);
            g.Children.Add(star);
        }

        _entries.Add(new Entry { Kind = EntryKind.Page, Page = p });
        _results.Items.Add(WrapResultRow(g));
    }

    private void AddTagRow(TagItem item)
    {
        _tagDefs.TryGetValue(item.TagId, out var def);
        var g = new Grid { Padding = new Thickness(4, 6, 6, 6), ColumnSpacing = IconGap };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IconColumn) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        bool dark = ActualTheme == ElementTheme.Dark;
        var icon = new FontIcon
        {
            Glyph = def?.IsCheckbox == true ? (item.Checked ? "\uE73A" : "\uE739") : "\uE8EC",
            FontSize = 14,
            Foreground = new SolidColorBrush(Colors2D.From(def?.Color ?? DesignTokens.AccentArgb(dark))),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(icon, 0);
        g.Children.Add(icon);

        string snippetText = string.IsNullOrWhiteSpace(item.Snippet) ? "(empty)" : SanitizeSingleLine(item.Snippet);
        string pageName = SanitizeSingleLine(string.IsNullOrWhiteSpace(item.PageTitle) ? "Untitled page" : item.PageTitle);
        string breadcrumb = $"{SanitizeSingleLine(item.NotebookName)} › {SanitizeSingleLine(item.SectionName)} › {pageName}";
        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock { Text = snippetText, FontSize = 13, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = breadcrumb, FontSize = 11.5, Opacity = 0.65, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        g.Children.Add(text);

        if (def is not null)
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                MaxWidth = 128,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, (byte)(def.Color >> 16), (byte)(def.Color >> 8), (byte)def.Color)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = SanitizeSingleLine(def.Name), FontSize = 11, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis },
            };
            Grid.SetColumn(pill, 2);
            g.Children.Add(pill);
        }

        _entries.Add(new Entry { Kind = EntryKind.Tag, Tag = item });
        _results.Items.Add(WrapResultRow(g));
    }

    private void AddCommandRow(PaletteCommand cmd)
    {
        var g = new Grid { Padding = new Thickness(4, 6, 6, 6), ColumnSpacing = IconGap };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(IconColumn) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon { Glyph = cmd.Glyph, FontSize = 14, Opacity = 0.85, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(icon, 0);
        g.Children.Add(icon);

        var text = new StackPanel { Spacing = 1 };
        text.Children.Add(new TextBlock { Text = cmd.Title, FontSize = 13, FontWeight = FontWeights.SemiBold, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrWhiteSpace(cmd.Subtitle))
            text.Children.Add(new TextBlock { Text = cmd.Subtitle, FontSize = 11.5, Opacity = 0.65, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 1);
        g.Children.Add(text);

        if (!string.IsNullOrWhiteSpace(cmd.Shortcut))
        {
            var kbd = DesignTokens.CreateKeycap(cmd.Shortcut, ActualTheme == ElementTheme.Dark);
            Grid.SetColumn(kbd, 2);
            g.Children.Add(kbd);
        }

        _entries.Add(new Entry { Kind = EntryKind.Command, Command = cmd });
        _results.Items.Add(WrapResultRow(g));
    }

    private static ListViewItem WrapResultRow(Grid content) => new()
    {
        Content = content,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Padding = new Thickness(6, 2, 6, 2),
        Margin = new Thickness(0, 1, 0, 1),
        MinHeight = 0,
        CornerRadius = new CornerRadius(6),
    };

    private static string SanitizeSingleLine(string? value)
        => string.IsNullOrEmpty(value) ? string.Empty : value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    public void RefreshTheme() => UpdateThemeVisuals();

    private void UpdateThemeVisuals()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        DesignTokens.ApplyDynamicAccentResources(_card, dark);
        _card.Background = DesignTokens.FloatingPopover(dark, _solidChrome);
        double radius = DesignTokens.PanelRadius(12, 22);
        _card.CornerRadius = new CornerRadius(radius);
        GlassEffects.AttachPanel(_card, (float)radius);
        _card.BorderBrush = DesignTokens.CardBorder(dark);
        _tabTrack.Background = DesignTokens.RecessedTrack(dark);

        var keySample = DesignTokens.CreateKeycap("Esc", dark);
        _escBadge.Background = keySample.Background;
        _escBadge.BorderBrush = keySample.BorderBrush;
        if (_escBadge.Child is TextBlock escText && keySample.Child is TextBlock sampleText)
            escText.Foreground = sampleText.Foreground;

        for (int i = 0; i < _tabButtons.Length; i++)
        {
            bool active = i == (int)_activeTab;
            DesignTokens.ApplySegmentedTabResources(_tabButtons[i], dark, active);
            if (_tabLabels[i] is { } lbl)
            {
                lbl.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                lbl.Opacity = active ? 1.0 : 0.72;
            }
        }
    }
}
