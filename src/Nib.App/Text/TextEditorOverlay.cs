using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Nib.App.Ink;
using Nib.Core.Editing;
using Nib.Core.Input;
using Nib.Core.Model;
using Windows.System;

namespace Nib.App.Text;

/// <summary>
/// The one live text editor: a RichEditBox laid over the ink surface exactly where the container is drawn,
/// scaled with the page. While it is open the ink thread hides that container's text and keeps drawing its
/// tag symbols from the live draft, so Ctrl+1 shows a checkbox immediately.
/// </summary>
internal sealed class TextEditorOverlay
{
    private readonly Canvas _host;
    private readonly InkEngine _engine;
    private readonly DispatcherQueueTimer _draftTimer;
    private readonly CompositeTransform _transform = new();
    private RichEditBox? _box;
    private TextContainer? _container;
    private RichText _model = RichText.Empty;
    // Ranges of the document follow what is typed and deleted around them, so each link stays on its words.
    private readonly List<(ITextRange Range, string Link)> _links = new();
    private bool _committing;

    public bool IsEditing => _box is not null;
    private bool _darkPages;
    private readonly SolidColorBrush _card = new(Microsoft.UI.Colors.Transparent);

    /// <summary>On dark paper the text is edited on a white card, so every ink color stays readable.</summary>
    public bool DarkPages
    {
        get => _darkPages;
        set
        {
            _darkPages = value;
            UpdateCard();
        }
    }

    /// <summary>A sticky note is its own card: the page shows its light paper while it is open.</summary>
    private void UpdateCard() =>
        _card.Color = _darkPages && _container?.IsNote != true ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Transparent;

    public event Action? EditingEnded;
    /// <summary>The caret or selection moved, or its formatting changed (the format bar shows it).</summary>
    public event Action? FormatChanged;
    /// <summary>The editor moved or grew on screen; null when it closed.</summary>
    public event Action<Windows.Foundation.Rect?>? BoundsChanged;
    /// <summary>Set while a popover that works on this text is open: losing the focus to it must not end the edit.</summary>
    public bool HoldOpen { get; set; }

    public TextEditorOverlay(Canvas host, InkEngine engine, DispatcherQueue ui)
    {
        _host = host;
        _engine = engine;
        _draftTimer = Platform.UiTimers.Create(ui, 150, PushDraft);
    }

    public void Begin(TextContainer container, ViewState view, int caretParagraph)
    {
        if (_box is not null) Commit();
        _container = container;
        _model = container.Text;
        UpdateCard();
        var box = new RichEditBox
        {
            Width = container.Width,
            MinHeight = Math.Max(22, container.MinHeight),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            TextWrapping = TextWrapping.Wrap,
            IsSpellCheckEnabled = true,
            RequestedTheme = ElementTheme.Light,
            Foreground = new SolidColorBrush(Colors2D.From(TextStyle.Default.Color)),
            FontFamily = new FontFamily(TextVisual.DefaultFont),
            FontSize = TextStyle.Default.SizeUnits,
            RenderTransformOrigin = new Windows.Foundation.Point(0, 0),
        };
        // Lightweight styling: no chrome, no focus background, so the text sits exactly on the page.
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused" })
            box.Resources[key] = _card;
        foreach (var key in new[] { "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            box.Resources[key] = clear;
        // The control paints all its text in the brush of its state (pointer over, focused): another brush there would turn
        // colored words black as soon as the editor gains or loses the focus. One brush for every state never repaints.
        foreach (var key in new[] { "TextControlForeground", "TextControlForegroundPointerOver", "TextControlForegroundFocused", "TextControlForegroundDisabled" })
            box.Resources[key] = box.Foreground;
        box.Resources["TextControlThemeMinHeight"] = 22.0;
        box.Resources["TextControlThemePadding"] = new Thickness(0);
        AutomationProperties_SetName(box, "Note text");

        _box = box;
        box.RenderTransform = _transform;
        _lastDraftTicks = Stopwatch.GetTimestamp();
        _host.Children.Add(box);
        UpdateView(view);
        RichTextBridge.Load(box, container.Text, caretParagraph);
        _links.Clear();
        foreach (var s in TextLinks.Of(container.Text)) _links.Add((box.Document.GetRange(s.Start, s.End), s.Link));
        box.Paste += OnPaste;
        box.TextChanged += (_, _) => OnTextChanged();
        box.SelectionChanged += (_, _) => FormatChanged?.Invoke();
        box.SizeChanged += (_, _) => ReportBounds();
        // The "…" menu (paragraph styles, tags) takes the focus while it is open: the text it acts on has to stay open.
        box.LostFocus += (_, _) =>
        {
            if (HoldOpen) return;
            if (box.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is MenuFlyoutItemBase or MenuFlyoutPresenter) return;
            Commit();
        };
        box.PreviewKeyDown += OnPreviewKeyDown;
        box.Focus(FocusState.Programmatic);
    }

    private RichText ReadText() => TextLinks.With(RichTextBridge.Read(_box!, _model), LinkSpans());

    private List<LinkSpan> LinkSpans()
    {
        var spans = new List<LinkSpan>(_links.Count);
        foreach (var (range, link) in _links)
            if (range.EndPosition > range.StartPosition) spans.Add(new LinkSpan(range.StartPosition, range.EndPosition, link));
        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        return spans;
    }

    private static bool Touches(ITextRange range, int start, int end) =>
        start == end ? range.StartPosition <= start && start <= range.EndPosition : range.StartPosition < end && start < range.EndPosition;

    /// <summary>Where the link at the caret or in the selection goes, or null.</summary>
    public string? LinkAtCaret()
    {
        if (_box is null) return null;
        var sel = _box.Document.Selection;
        foreach (var (range, link) in _links)
            if (range.EndPosition > range.StartPosition && Touches(range, sel.StartPosition, sel.EndPosition)) return link;
        return null;
    }

    /// <summary>Links the selected words. With nothing selected, changes the link at the caret, or writes <paramref name="title"/> as a link.</summary>
    public void SetLink(string link, string title)
    {
        if (_box is null) return;
        var doc = _box.Document;
        int start = doc.Selection.StartPosition, end = doc.Selection.EndPosition;
        if (start == end)
        {
            int at = _links.FindIndex(l => l.Range.EndPosition > l.Range.StartPosition && Touches(l.Range, start, start));
            if (at >= 0) (start, end) = (_links[at].Range.StartPosition, _links[at].Range.EndPosition);
        }
        if (start == end)
        {
            title = title.Replace('\r', ' ').Replace('\n', ' ');
            doc.GetRange(start, start).SetText(TextSetOptions.None, title);
            end = start + title.Length;
        }
        ClearLinks(start, end);
        var range = doc.GetRange(start, end);
        range.CharacterFormat.ForegroundColor = Colors2D.From(TextLinks.Color);
        range.CharacterFormat.Underline = UnderlineType.Single;
        _links.Add((range, link));
        // What is typed after the link is plain again.
        doc.Selection.SetRange(end, end);
        doc.Selection.CharacterFormat.ForegroundColor = Colors2D.From(TextStyle.Default.Color);
        doc.Selection.CharacterFormat.Underline = UnderlineType.None;
        PushDraft();
        FormatChanged?.Invoke();
    }

    /// <summary>The words stay, the link and its look go.</summary>
    public void RemoveLink()
    {
        if (_box is null) return;
        var sel = _box.Document.Selection;
        int start = sel.StartPosition, end = sel.EndPosition;
        foreach (var (range, _) in _links.ToArray())
        {
            if (range.EndPosition <= range.StartPosition || !Touches(range, start, end)) continue;
            range.CharacterFormat.ForegroundColor = Colors2D.From(TextStyle.Default.Color);
            range.CharacterFormat.Underline = UnderlineType.None;
        }
        _links.RemoveAll(l => Touches(l.Range, start, end));
        PushDraft();
        FormatChanged?.Invoke();
    }

    /// <summary>Takes these characters out of every link; what is left on either side stays linked.</summary>
    private void ClearLinks(int start, int end)
    {
        var doc = _box!.Document;
        foreach (var (range, link) in _links.ToArray())
        {
            int s = range.StartPosition, e = range.EndPosition;
            if (e <= start || s >= end) continue;
            _links.Remove((range, link));
            if (s < start) _links.Add((doc.GetRange(s, start), link));
            if (e > end) _links.Add((doc.GetRange(end, e), link));
        }
    }

    /// <summary>The title of a page, or null when it is gone. Set by the window.</summary>
    public Func<long, System.Threading.Tasks.Task<string?>>? PageTitle { get; set; }

    /// <summary>A copied page link is pasted as the title of the page, and a web address as a link.</summary>
    private async void OnPaste(object sender, TextControlPasteEventArgs e)
    {
        try
        {
            var view = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (!view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)) return;
            // Formatted text from other apps keeps its look: only a bare address is taken over here.
            bool own = view.Contains(NibLinkFormat);
            if (!own && view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Rtf)) return;
            var reading = view.GetTextAsync().AsTask();
            // The paste has to be stopped before the first wait, so this only takes text that is there at once.
            if (!reading.IsCompleted && !own) return;
            if (own) e.Handled = true;
            string text = (await reading).Trim();
            if (PageLink.TryPage(text, out long id))
            {
                e.Handled = true;
                string? title = PageTitle is null ? null : await PageTitle(id);
                if (ReferenceEquals(_box, sender)) SetLink(text, title ?? "Page link");
            }
            else if (text.Contains("://", StringComparison.Ordinal) && !text.Contains(' ') && !text.Contains('\n') && PageLink.Web(text) is not null)
            {
                e.Handled = true;
                SetLink(text, text);
            }
        }
        catch (Exception) { /* another app holds the clipboard: the box pastes what it can */ }
    }

    /// <summary>Marks a copied page link on the clipboard.</summary>
    public const string NibLinkFormat = "Nib.PageLink";

    private static void AutomationProperties_SetName(DependencyObject o, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(o, name);

    public void UpdateView(ViewState v)
    {
        if (_box is null || _container is null) return;
        _transform.ScaleX = v.Zoom;
        _transform.ScaleY = v.Zoom;
        _transform.TranslateX = _container.X * v.Zoom + v.OffsetX;
        _transform.TranslateY = _container.Y * v.Zoom + v.OffsetY;
        ReportBounds();
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Commit(select: true);
            return;
        }
        // AltGr arrives as Ctrl+Alt: on many European keyboards AltGr+digit types a character (@, €, {).
        var alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (e.Key == VirtualKey.Tab && !ctrl && !alt)
        {
            bool back = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            // Like other note apps: Tab indents at the start of a line and anywhere in a list.
            if (back || CaretStartsParagraph() || Format().Kind is ParagraphKind.Bullet or ParagraphKind.Numbered)
            {
                e.Handled = true;
                ChangeIndent(back ? -1 : 1);
            }
            return;
        }
        if (!ctrl || alt) return;
        // Ctrl+1..9 are tags (RichEdit would use them for line spacing); Ctrl+0 clears tags.
        if (e.Key >= VirtualKey.Number0 && e.Key <= VirtualKey.Number9)
        {
            int n = e.Key - VirtualKey.Number0;
            e.Handled = true;
            if (n == 0) ClearTags();
            else ToggleTag(n);
        }
    }

    /// <summary>Applies tag <paramref name="shortcut"/> (1..9) to the paragraph with the caret.</summary>
    public void ToggleTag(int tagId)
    {
        if (_box is null) return;
        _model = ReadText();
        if (_model.Paragraphs.Length == 0) return;
        int para = Math.Clamp(RichTextBridge.CaretParagraph(_box), 0, _model.Paragraphs.Length - 1);
        var p = _model.Paragraphs[para];
        _model = _model.ReplaceParagraph(para, p.WithTag(tagId, !p.TagIds.Contains(tagId)));
        _engine.UpdateTextDraft(_container!.Id, _model);
    }

    private void ClearTags()
    {
        if (_box is null) return;
        _model = ReadText();
        if (_model.Paragraphs.Length == 0) return;
        int para = Math.Clamp(RichTextBridge.CaretParagraph(_box), 0, _model.Paragraphs.Length - 1);
        var p = _model.Paragraphs[para];
        _model = _model.ReplaceParagraph(para, p with { TagIds = p.TagIds.Clear(), Checked = false });
        _engine.UpdateTextDraft(_container!.Id, _model);
    }

    private void ReportBounds()
    {
        if (_box is null) return;
        BoundsChanged?.Invoke(new Windows.Foundation.Rect(_transform.TranslateX, _transform.TranslateY,
            _box.Width * _transform.ScaleX, Math.Max(_box.ActualHeight, _box.MinHeight) * _transform.ScaleY));
    }

    /// <summary>The formatting at the caret or of the selection. Mixed selections report the default for what differs.</summary>
    public TextFormat Format() => _box is null ? default : RichTextBridge.FormatAt(_box);

    /// <summary>Changes the characters of the selection, or what is typed next when nothing is selected.</summary>
    public void FormatText(Action<Microsoft.UI.Text.ITextCharacterFormat> change)
    {
        if (_box is null) return;
        change(_box.Document.Selection.CharacterFormat);
        PushDraft();
        FormatChanged?.Invoke();
    }

    /// <summary>Back to plain text: no bold, colors, highlight, own font or size. Lists and headings keep their look.</summary>
    public void ClearFormatting()
    {
        var kind = Format().Kind;
        FormatText(f => RichTextBridge.SetPlain(f, kind));
    }

    /// <summary>Moves the selected paragraphs one step in or out.</summary>
    public void ChangeIndent(int steps)
    {
        if (_box is null) return;
        var doc = _box.Document;
        int start = doc.Selection.StartPosition, end = doc.Selection.EndPosition;
        RichTextBridge.ForEachParagraph(_box, start, end, range =>
        {
            int indent = RichTextBridge.IndentOf(range.ParagraphFormat);
            RichTextBridge.SetIndent(range.ParagraphFormat, Math.Clamp(indent + steps, 0, 8));
        });
        PushDraft();
        FormatChanged?.Invoke();
    }

    /// <summary>Puts the selection somewhere for the UI check.</summary>
    internal RichText UiCheckText() => ReadText();
    internal void UiCheckType(string text) => _box?.Document.Selection.TypeText(text);

    internal void UiCheckSelect(int start, int end) => _box?.Document.Selection.SetRange(start, end);

    private bool CaretStartsParagraph()
    {
        if (_box is null) return false;
        var sel = _box.Document.Selection;
        if (sel.StartPosition != sel.EndPosition) return true;
        if (sel.StartPosition == 0) return true;
        _box.Document.GetRange(sel.StartPosition - 1, sel.StartPosition).GetText(Microsoft.UI.Text.TextGetOptions.None, out string before);
        return before is "\r" or "\n";
    }

    /// <summary>Applies a paragraph style to the paragraphs of the selection.</summary>
    public void SetParagraphKind(ParagraphKind kind)
    {
        if (_box is null) return;
        var doc = _box.Document;
        var range = doc.Selection;
        int savedStart = range.StartPosition, savedEnd = range.EndPosition;
        bool wasHeading = Format().Kind is ParagraphKind.Heading1 or ParagraphKind.Heading2 or ParagraphKind.Heading3;
        range.Expand(Microsoft.UI.Text.TextRangeUnit.Paragraph);
        range.ParagraphFormat.ListType = kind switch
        {
            ParagraphKind.Bullet => Microsoft.UI.Text.MarkerType.Bullet,
            ParagraphKind.Numbered => Microsoft.UI.Text.MarkerType.Arabic,
            _ => Microsoft.UI.Text.MarkerType.None,
        };
        bool heading = kind is ParagraphKind.Heading1 or ParagraphKind.Heading2 or ParagraphKind.Heading3;
        // A heading is bold and large; turning text into a list keeps the bold words and sizes it has.
        if (heading || wasHeading)
        {
            range.CharacterFormat.Bold = heading ? Microsoft.UI.Text.FormatEffect.On : Microsoft.UI.Text.FormatEffect.Off;
            range.CharacterFormat.Size = RichTextBridge.HeadingPt(kind);
        }
        range.SetRange(savedStart, savedEnd);
        PushDraft();
        FormatChanged?.Invoke();
    }

    private static readonly TimeSpan MaxDraftDelay = TimeSpan.FromSeconds(2);
    private long _lastDraftTicks;

    /// <summary>
    /// The draft goes to the page 150 ms after typing pauses, and at least every <see cref="MaxDraftDelay"/> while it does not:
    /// the engine keeps it on the page and autosave writes it from there.
    /// </summary>
    private void OnTextChanged()
    {
        if (Stopwatch.GetElapsedTime(_lastDraftTicks) >= MaxDraftDelay) { PushDraft(); return; }
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private void PushDraft()
    {
        if (_box is null || _container is null) return;
        _lastDraftTicks = Stopwatch.GetTimestamp();
        _model = ReadText();
        _engine.UpdateTextDraft(_container.Id, _model);
    }

    /// <summary>Removes the box being edited; undo brings it back with its text.</summary>
    public void Delete()
    {
        if (_box is null) return;
        Commit(select: true);
        _engine.DeleteSelection();
    }

    /// <param name="select">The box stays selected on the page.</param>
    public void Commit(bool select = false)
    {
        if (_box is null || _container is null || _committing) return;
        _committing = true;
        try
        {
            _draftTimer.Stop();
            _model = ReadText();
            _engine.CommitTextEdit(_container.Id, _model, select);
            Close();
        }
        finally
        {
            _committing = false;
        }
    }

    /// <summary>Puts the caret back after a menu that worked on this text has closed.</summary>
    public void Refocus() => _box?.Focus(FocusState.Programmatic);

    /// <summary>Closes without committing (the engine already ended the edit).</summary>
    public void Close()
    {
        _draftTimer.Stop();
        if (_box is null) return;
        var box = _box;
        _box = null;
        _links.Clear();
        _container = null;
        _host.Children.Remove(box);
        HoldOpen = false;
        BoundsChanged?.Invoke(null);
        EditingEnded?.Invoke();
    }
}
