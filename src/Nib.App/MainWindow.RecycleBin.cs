using System;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.App.Services;
using Nib.App.Shell;
using Nib.Core.Model;

namespace Nib.App;

/// <summary>The recycle bin, opening a text search result, and the quiet daily chores (backup, clearing old deleted things).</summary>
public sealed partial class MainWindow
{
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _choreTimer;
    private bool _backupFailureShown;

    /// <summary>Starts the daily backup and clean-up a little after start, then looks once an hour (Nib can stay open for days).</summary>
    private void StartHousekeeping()
    {
        if (_options.PerfMode || _options.UiCheckOut is not null) return;
        if (_storage is { } store) Run(store.Read(s => { OwnWriting.Load(s); return true; }));
        ApplyHandwriting();
        _choreTimer = Platform.UiTimers.Create(_ui, 20_000, () =>
        {
            _choreTimer!.Interval = TimeSpan.FromHours(1);
            _choreTimer.Start();
            Run(BackUpIfDueAsync());
            int days = Settings.RecycleBinDays;
            if (_storage is { } st) Run(st.Write(s => { s.AutoPurge(DateTimeOffset.UtcNow, days); }));
        });
        _choreTimer.Start();
    }

    private async Task BackUpIfDueAsync()
    {
        if (_engine is null) return;
        await StorePagesAsync(); // the page being edited goes in too
        try { await AutoBackup.RunIfDueAsync(Settings); }
        catch (Exception e)
        {
            CrashLog.Write(e);
            if (_backupFailureShown) return;
            _backupFailureShown = true; // once per session: it is tried again every hour
            ShowToast("Today's automatic backup didn't work: " + e.Message, 6000);
        }
    }

    private async Task OpenTextHitAsync(TextHit hit)
    {
        await NavigateToPageAsync(hit.PageId);
        _engine?.Reveal(hit.PageId, hit.TextId, hit.Area);
    }

    private async Task RecycleBinAsync()
    {
        if (_storage is null) return;
        CommitText();
        var items = await _storage.Read(s => s.ListDeleted());
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        long? openPage = null;
        bool changed = false;

        var list = new StackPanel();
        var note = new TextBlock { FontSize = 12.5, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var empty = new StackPanel { Spacing = 8, Margin = new Thickness(16, 44, 16, 44), HorizontalAlignment = HorizontalAlignment.Center };
        empty.Children.Add(new FontIcon { Glyph = "\uE74D", FontSize = 24, Opacity = 0.4 });
        empty.Children.Add(new TextBlock { Text = "Nothing here", FontSize = 13.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        empty.Children.Add(new TextBlock { Text = "Pages, sections and notebooks you delete can be restored from here.", FontSize = 12.5, Opacity = 0.72, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });

        // WinUI shows one dialog at a time, so "are you sure" happens in place.
        Button Small(string text, bool danger = false)
        {
            var b = new Button { Content = text, Height = 30, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(6) };
            if (danger) b.Foreground = DangerBrush(dark);
            UiAnimator.AttachPressFeedback(b);
            return b;
        }
        var emptyBin = Small("Empty recycle bin");
        var emptyYes = Small("Delete all for good", danger: true);
        var emptyNo = Small("Keep");
        void AskEmpty(bool ask)
        {
            emptyBin.Visibility = ask ? Visibility.Collapsed : Visibility.Visible;
            emptyYes.Visibility = emptyNo.Visibility = ask ? Visibility.Visible : Visibility.Collapsed;
        }
        AskEmpty(false);
        emptyBin.Click += (_, _) => { AskEmpty(true); emptyNo.Focus(FocusState.Programmatic); };
        emptyNo.Click += (_, _) => AskEmpty(false);

        int days = Settings.RecycleBinDays;
        note.Text = days > 0 ? $"Deleted for good after {days} days." : "Kept until you delete them for good.";
        void Refresh()
        {
            bool none = list.Children.Count == 0;
            empty.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
            emptyBin.IsEnabled = !none;
            if (none) AskEmpty(false);
        }

        var dialog = new ContentDialog
        {
            Title = "Recycle bin",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 640.0;
        DesignTokens.ApplyDynamicAccentResources(dialog, dark);

        FrameworkElement Row(DeletedItem item)
        {
            var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 8, 10, 8), MinHeight = 52 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new FontIcon
            {
                Glyph = item.Kind switch { DeletedKind.Notebook => "\uE82D", DeletedKind.Section => "\uE8F1", _ => "\uE7C3" },
                FontSize = 15, Opacity = 0.72, VerticalAlignment = VerticalAlignment.Center,
            });
            var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = item.DisplayName, FontSize = 13.5, FontWeight = FontWeights.SemiBold, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
            string pages = item.Kind == DeletedKind.Page ? "" : $"{item.Pages} page{(item.Pages == 1 ? "" : "s")} · ";
            string place = item.Location.Length > 0 ? " · " + item.Location : "";
            text.Children.Add(new TextBlock { Text = $"{pages}Deleted {item.DeletedAgo(DateTimeOffset.Now)}{place}", FontSize = 11.5, Opacity = 0.68, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(text, 1);
            g.Children.Add(text);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var restore = Small("Restore");
            var remove = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 13 }, Width = 30, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0) };
            UiAnimator.AttachPressFeedback(remove);
            DesignTokens.ApplyGhostButtonResources(remove, dark);
            var yes = Small("Delete for good", danger: true);
            var no = Small("Keep");
            AutomationProperties.SetName(restore, "Restore " + item.DisplayName);
            AutomationProperties.SetName(remove, $"Delete {item.DisplayName} for good");
            ToolTipService.SetToolTip(remove, "Delete for good");
            buttons.Children.Add(restore); buttons.Children.Add(remove); buttons.Children.Add(yes); buttons.Children.Add(no);
            Grid.SetColumn(buttons, 2);
            g.Children.Add(buttons);
            void Ask(bool ask)
            {
                restore.Visibility = remove.Visibility = ask ? Visibility.Collapsed : Visibility.Visible;
                yes.Visibility = no.Visibility = ask ? Visibility.Visible : Visibility.Collapsed;
            }
            Ask(false);
            remove.Click += (_, _) => { Ask(true); no.Focus(FocusState.Programmatic); };
            no.Click += (_, _) => Ask(false);

            var row = new Border { Child = g, BorderBrush = DesignTokens.RowDivider(dark), BorderThickness = new Thickness(0, 0, 0, 1) };
            yes.Click += (_, _) => Run(async () =>
            {
                await _storage.Write(s => { s.PurgeDeleted(item.Kind, item.Id); });
                list.Children.Remove(row);
                Refresh();
            });
            restore.Click += (_, _) => Run(async () =>
            {
                restore.IsEnabled = remove.IsEnabled = false;
                openPage = await _storage.Write(s => s.RestoreDeleted(item.Kind, item.Id));
                changed = true;
                dialog.Hide();
                ShowToast($"Restored {item.DisplayName}");
            });
            return row;
        }

        for (int i = 0; i < items.Count; i++) list.Children.Add(Row(items[i]));
        emptyYes.Click += (_, _) => Run(async () =>
        {
            await _storage.Write(s => { s.PurgeDeletedBefore(null); });
            list.Children.Clear();
            Refresh();
        });
        Refresh();

        var footer = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(note);
        var footerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        footerButtons.Children.Add(emptyBin); footerButtons.Children.Add(emptyYes); footerButtons.Children.Add(emptyNo);
        Grid.SetColumn(footerButtons, 1);
        footer.Children.Add(footerButtons);

        var inside = new Grid();
        inside.Children.Add(new ScrollViewer { Content = list, MaxHeight = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        inside.Children.Add(empty);
        var body = new StackPanel { Width = Math.Clamp(Root.ActualWidth - 120, 320, 560) };
        body.Children.Add(new Border
        {
            Background = DesignTokens.SettingsCardBackground(dark), BorderBrush = DesignTokens.CardBorder(dark),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Child = inside,
        });
        body.Children.Add(footer);
        dialog.Content = body;
        await ShowDialogAsync(dialog);

        if (!changed) return;
        if (openPage is { } page) _engine?.ForgetPage(page);
        await ReloadTreeAsync();
        if (openPage is { } restored) await NavigateToPageAsync(restored);
    }

    /// <summary>Text of a button that deletes for good, readable on the button surface of both themes.</summary>
    private static SolidColorBrush DangerBrush(bool dark) => new(Colors2D.From(dark ? 0xFFFF9A93u : 0xFFB3261Eu));
}
