using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Nib.Core.Model;

namespace Nib.App.Shell;

/// <summary>Page previews in the page list. A row asks for its picture when it scrolls into view.</summary>
public sealed partial class NavigatorPanel
{
    private const int ThumbWidth = 60, ThumbHeight = 80;
    private const int MaxKept = 120;

    private readonly ToggleButton _thumbsButton = new() { Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center, Content = new FontIcon { Glyph = "\uE91B", FontSize = 13 } };
    private bool _thumbnails;
    private readonly Dictionary<long, Image> _thumbImages = new();
    private readonly Dictionary<long, BitmapImage> _thumbsKept = new(); // a rebuilt row shows the last picture at once

    /// <summary>Makes the picture of a page: id, largest width and height in pixels, and whether it is still wanted.</summary>
    internal Func<long, int, int, Func<bool>, Task<byte[]?>>? PagePicture { get; set; }

    public void SetThumbnails(bool on)
    {
        _thumbsButton.IsChecked = on;
        if (_thumbnails == on) return;
        _thumbnails = on;
        _shownPages = default; // other rows: build them all again
        RebuildPages(animate: false);
    }

    public void RefreshThumbnail(long pageId)
    {
        if (_thumbnails && _thumbImages.TryGetValue(pageId, out var image)) LoadThumbnail(pageId, image);
        else _thumbsKept.Remove(pageId);
    }

    public void RefreshAllThumbnails()
    {
        _thumbsKept.Clear();
        if (!_thumbnails) return;
        foreach (var (id, image) in _thumbImages) LoadThumbnail(id, image);
    }

    private void AddThumbnail(Grid row, TextBlock title, PageInfo page)
    {
        var image = new Image { Stretch = Stretch.Uniform, MaxWidth = ThumbWidth, MaxHeight = ThumbHeight };
        if (_thumbsKept.TryGetValue(page.Id, out var last)) image.Source = last;
        long id = page.Id;
        image.Loaded += (_, _) => { _thumbImages[id] = image; LoadThumbnail(id, image); };
        image.Unloaded += (_, _) => { if (_thumbImages.TryGetValue(id, out var now) && ReferenceEquals(now, image)) _thumbImages.Remove(id); };
        var paper = new Border
        {
            Child = image, BorderThickness = new Thickness(1), BorderBrush = DesignTokens.SubtleBorder(ActualTheme == ElementTheme.Dark),
            CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        paper.ActualThemeChanged += (_, _) => paper.BorderBrush = DesignTokens.SubtleBorder(paper.ActualTheme == ElementTheme.Dark);
        var host = new Grid { Width = ThumbWidth + 2, Height = ThumbHeight + 2 };
        host.Children.Add(paper);

        // The preview goes before the title: the rest moves one column to the right.
        row.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i < row.Children.Count; i++)
            if (row.Children[i] is FrameworkElement fe && fe is not Microsoft.UI.Xaml.Shapes.Rectangle) Grid.SetColumn(fe, Grid.GetColumn(fe) + 1);
        row.ColumnSpacing = 10;
        row.Padding = new Thickness(row.Padding.Left, 5, row.Padding.Right, 5);
        StackPanel? texts = null;
        for (int i = 0; i < row.Children.Count; i++) texts ??= row.Children[i] as StackPanel;
        row.Children.Add(host);
        title.MaxLines = 2;
        title.TextWrapping = TextWrapping.Wrap;
        texts?.Children.Add(new TextBlock { Text = RelativeDate(page.Modified), FontSize = 11, Opacity = 0.6, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
    }

    private async void LoadThumbnail(long id, Image image)
    {
        try
        {
            if (PagePicture is null) return;
            double scale = XamlRoot?.RasterizationScale ?? 1;
            // Asked from the worker thread: the dictionary is the UI thread's.
            bool gone = false;
            void Left(object s, RoutedEventArgs e) => System.Threading.Volatile.Write(ref gone, true);
            image.Unloaded += Left;
            var png = await PagePicture(id, (int)(ThumbWidth * scale), (int)(ThumbHeight * scale), () => !System.Threading.Volatile.Read(ref gone));
            image.Unloaded -= Left;
            if (png is null) return;
            var b = await MainWindow.ToBitmapAsync(png);
            if (_thumbsKept.Count >= MaxKept) _thumbsKept.Clear();
            _thumbsKept[id] = b;
            image.Source = b;
        }
        catch (Exception e) { Services.CrashLog.Write(e); }
    }
}
