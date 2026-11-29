using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Nib.App.Ink;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>The section tab strip. On narrow windows it shows a single dropdown instead of the tabs.</summary>
public sealed partial class SectionTabs : UserControl
{
    private bool _suppress, _compact;

    public ObservableCollection<SectionItem> Sections { get; } = new();

    public event Action<SectionItem>? SectionSelected;
    public event Action? AddSectionRequested;
    public event Action<SectionItem, string>? SectionCommand;
    public event Action<IReadOnlyList<SectionItem>>? SectionsReordered;

    public SectionTabs()
    {
        InitializeComponent();
        TabList.ItemsSource = Sections;
        UiAnimator.AttachPressFeedback(CompactButton, 0.96f);
        UiAnimator.AttachPressFeedback(AddSectionButton, 0.94f);
        Loaded += (_, _) => RefreshTheme(solid: false);
        ActualThemeChanged += (_, _) => RefreshTheme(_solid);
    }

    private bool _solid;

    public void RefreshTheme(bool solid)
    {
        _solid = solid;
        bool dark = ActualTheme == ElementTheme.Dark;
        DesignTokens.ApplyDynamicAccentResources(StripRoot, dark);
        DesignTokens.ApplyGhostButtonResources(CompactButton, dark);
        DesignTokens.ApplyGhostButtonResources(AddSectionButton, dark);
        StripRoot.Background = DesignTokens.ShellChrome(dark); // follows the window material, like the title bar above it
        StripRoot.BorderBrush = DesignTokens.SubtleBorder(dark);
    }

    /// <summary>Collapse the tabs into one dropdown (narrow windows).</summary>
    public bool Compact
    {
        get => _compact;
        set
        {
            _compact = value;
            TabList.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            CompactButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            RefreshCompact();
        }
    }

    public void Select(long id)
    {
        _suppress = true;
        try { TabList.SelectedItem = Sections.FirstOrDefault(s => s.Id == id); }
        finally { _suppress = false; }
        RefreshCompact();
        if (TabList.SelectedItem is { } item) TabList.ScrollIntoView(item);
    }

    private void RefreshCompact()
    {
        var current = TabList.SelectedItem as SectionItem;
        CompactText.Text = current?.Name ?? "Sections";
        CompactColor.Fill = current?.ColorBrush ?? new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors2D.From(0xFF8A8A8A));
    }

    private void TabList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppress && TabList.SelectedItem is SectionItem s)
            SectionSelected?.Invoke(s);
        RefreshCompact();
    }

    private void AddSection_Click(object sender, RoutedEventArgs e) =>
        AddSectionRequested?.Invoke();

    private void TabList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) =>
        SectionsReordered?.Invoke(Sections.ToList());

    private void CompactButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        foreach (var section in Sections)
        {
            var s = section;
            var mi = MenuKit.Item(menu, s.Name, "\uE91F", () => { Select(s.Id); SectionSelected?.Invoke(s); });
            if (mi.Icon is FontIcon dot) dot.Foreground = s.ColorBrush;
            if (ReferenceEquals(TabList.SelectedItem, s)) mi.KeyboardAcceleratorTextOverride = "\u2713";
        }
        MenuKit.Separator(menu);
        MenuKit.Item(menu, "New section", "\uE710", () => AddSectionRequested?.Invoke(), "NewSection");
        menu.ShowAt(CompactButton);
    }

    private void TabList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not SectionItem item) return;
        // Same grouping as the navigator's section menu, so a section offers the same commands wherever it is shown.
        var menu = new MenuFlyout();
        MenuKit.Item(menu, "Rename", "\uE8AC", () => SectionCommand?.Invoke(item, "rename"));
        MenuKit.ColorSub(menu, "Color", item.Info.Color, idx => SectionCommand?.Invoke(item, "color:" + idx));
        MenuKit.Item(menu, "Move to notebook…", "\uE8DE", () => SectionCommand?.Invoke(item, "move"));
        MenuKit.Separator(menu);
        MenuKit.Item(menu, "Page defaults…", "\uE771", () => SectionCommand?.Invoke(item, "defaults"));
        MenuKit.Item(menu, "Export section…", "\uEA90", () => SectionCommand?.Invoke(item, "export"));
        MenuKit.Separator(menu);
        MenuKit.Item(menu, "Delete section", "\uE74D", () => SectionCommand?.Invoke(item, "delete"));
        menu.ShowAt(TabList, e.GetPosition(TabList));
        e.Handled = true;
    }
}
