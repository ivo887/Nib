using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Nib.App.Ink;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>A popover with a search box and the pages, to choose one.</summary>
internal static class PagePicker
{
    public static Flyout Show(FrameworkElement at, IReadOnlyList<PageSummary> pages, Action<long> chosen)
    {
        var root = new StackPanel { Spacing = 8, Width = 280 };
        var find = new TextBox { PlaceholderText = "Find a page", CornerRadius = new CornerRadius(6) };
        var list = new ListView { MaxHeight = 320, SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true };
        list.ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection(); // rows swap at once while typing
        var none = new TextBlock { Text = "No page with that name", FontSize = 12.5, Opacity = 0.62, Margin = new Thickness(4, 8, 4, 8) };
        root.Children.Add(find);
        root.Children.Add(list);
        root.Children.Add(none);
        var flyout = new Flyout { Content = root, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var shown = new List<long>();

        void Fill()
        {
            list.Items.Clear();
            shown.Clear();
            var hits = QuickSwitchFilter.FilterPages(pages, find.Text.Trim(), false, false);
            for (int i = 0; i < hits.Count && i < 40; i++)
            {
                var p = hits[i];
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(new TextBlock { Text = p.DisplayTitle, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap });
                text.Children.Add(new TextBlock { Text = p.Breadcrumb, FontSize = 11, Opacity = 0.62, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap });
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 5, 0, 5), Tag = p.PageId };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(new Ellipse { Width = 9, Height = 9, Margin = new Thickness(3.5, 0, 3.5, 0), Fill = new SolidColorBrush(Colors2D.From(p.SectionColor)), VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(text, 1);
                row.Children.Add(text);
                AutomationProperties.SetName(row, p.DisplayTitle + ", " + p.Breadcrumb);
                shown.Add(p.PageId);
                list.Items.Add(row);
            }
            none.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void Choose(long id) { flyout.Hide(); chosen(id); }
        find.TextChanged += (_, _) => Fill();
        find.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter || shown.Count == 0) return;
            e.Handled = true;
            Choose(shown[0]);
        };
        list.ItemClick += (_, e) => { if (e.ClickedItem is FrameworkElement { Tag: long id }) Choose(id); };
        Fill();
        root.Loaded += (_, _) => DesignTokens.ApplyDynamicAccentResources(root, root.ActualTheme == ElementTheme.Dark);
        flyout.ShowAt(at);
        return flyout;
    }
}
