using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Nib.App.Services;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.App.Ink;

/// <summary>What is selected: the selection bar and menus show the actions that fit. Immutable, read by the UI thread.</summary>
internal sealed record SelectionInfo(int Strokes, int Texts, int Notes, int Pictures, bool Cropping, uint NoteColor, long SinglePicture,
    int Tapes = 0, uint TapeColor = 0, bool TapeLifted = false, long EditableText = 0)
{
    public static readonly SelectionInfo None = new(0, 0, 0, 0, false, 0, 0);
    public bool IsEmpty => Strokes + Texts + Notes + Pictures + Tapes == 0;
}

/// <summary>What is under the place that was right-clicked or held.</summary>
internal sealed record ContextTarget(long LockedPicture, bool HasTape, bool AnyTapeLifted, string? Link);

/// <summary>A picture or PDF page to put on the page; its data is already in the notebook.</summary>
internal readonly record struct PictureToAdd(string AssetId, int PageIndex, float Width, float Height);

/// <summary>Sticky notes, pictures, tape, tapping things to select them, cropping and stacking. Runs on the ink thread.</summary>
internal sealed partial class InkEngine
{
    private SelectionInfo _selectionInfo = SelectionInfo.None;
    private ContextTarget _context = new(0, false, false, null);
    public SelectionInfo SelectionInfo => Volatile.Read(ref _selectionInfo);
    public ContextTarget Context => Volatile.Read(ref _context);

    /// <summary>Pictures of the notebook, for this page and for exports.</summary>
    public ImageStore Pictures { get; }

    private void UpdateSelectionInfo()
    {
        var s = _selection;
        var info = SelectionInfo.None;
        if (!s.IsEmpty)
        {
            int notes = 0;
            uint paper = 0;
            foreach (var t in s.Texts) if (t.IsNote) { notes++; paper = t.Paper; }
            int tapes = 0;
            uint tapeColor = 0;
            bool lifted = false;
            foreach (var k in s.Strokes)
                if (k.IsTape) { tapes++; tapeColor = k.Color; lifted |= _renderer?.Lifted.Contains(k.Id) == true; }
            info = new SelectionInfo(s.Strokes.Count - tapes, s.Texts.Count - notes, notes, s.Images.Count, _renderer?.Cropping is not null, paper, s.SingleImage?.Id ?? 0,
                tapes, tapeColor, lifted, OneText()?.Id ?? 0);
        }
        Volatile.Write(ref _selectionInfo, info);
    }

    /// <summary>Shows the frame around what <see cref="_selection"/> now holds.</summary>
    private void ShowSelection()
    {
        if (_renderer is null || _selection.IsEmpty) return;
        _renderer.SelectionBounds = _selection.Bounds;
        _renderer.SelectionTransform = Matrix3x2.Identity;
        ShareSelection();
        PostSelection();
        RequestRender();
    }

    private void ShareSelection()
    {
        _renderer!.SelectionStrokes = _selection.Strokes;
        _renderer.SelectionTexts = _selection.Texts;
        _renderer.SelectionImages = _selection.Images;
    }

    /// <summary>
    /// A tap with the lasso takes the one thing under it. Ink wins over the text and pictures it is written on;
    /// <paramref name="cardsOnly"/> leaves ink out (a right click next to some writing should not grab a letter).
    /// </summary>
    private bool SelectAt(Vector2 p, bool cardsOnly = false)
    {
        var page = _page!;
        DrainCommits();
        ClearSelection();
        if (SelectTapeAt(p)) return true;
        Stroke? ink = null;
        if (!cardsOnly)
        {
            var touched = new List<Stroke>();
            _eraser.FindTouched(page, p.X, p.Y, p.X, p.Y, 7f / MathF.Max(_view.State.Zoom, 0.01f), touched);
            foreach (var s in touched)
                if (ink is null || (s.IsBackground == ink.IsBackground ? s.Z > ink.Z : ink.IsBackground)) ink = s;
        }
        var picture = page.ImageAt(p.X, p.Y);
        HitText(p, out var text); // never one that a picture or note covers
        if (text is not null && !page.IsEditable(text.Layer)) text = null;
        if (ink is { IsBackground: false }) _selection.Strokes.Add(ink);
        else if (text is { IsNote: true }) { SelectNote(text); return true; }
        else if (text is not null) _selection.Texts.Add(text);
        else if (ink is not null) _selection.Strokes.Add(ink);
        else if (picture is not null) _selection.Images.Add(picture);
        else return false;
        ShowSelection();
        return true;
    }

    // ---- sticky notes ----

    /// <summary>The note under the point, when it can be changed.</summary>
    private TextContainer? NoteUnder(Vector2 p) => HitText(p, out var hit) && hit!.IsNote && _page!.IsEditable(hit.Layer) ? hit : null;

    /// <summary>Selects a note together with what is written on it by hand.</summary>
    private void SelectNote(TextContainer note)
    {
        DrainCommits();
        ClearSelection();
        _selection.Texts.Add(note);
        _selection.Strokes.AddRange(SelectionOps.WritingOn(_page!, note));
        ShowSelection();
    }

    /// <summary>The selected text box or note, when it is the only thing selected (writing on the note aside).</summary>
    private TextContainer? OneText()
    {
        if (_selection.Texts.Count != 1 || _selection.Images.Count > 0) return null;
        var t = _selection.Texts[0];
        if (_selection.Strokes.Count == 0) return t;
        if (!t.IsNote) return null;
        var paper = t.NoteRect;
        foreach (var s in _selection.Strokes) if (!paper.Contains(s.Bounds.CenterX, s.Bounds.CenterY)) return null;
        return t;
    }

    /// <summary>A tap on something selected: a note or text box opens to type in, tape lifts or sticks again.</summary>
    private void TapSelection(Vector2 p)
    {
        if (OneText() is { } t) BeginTextEdit(t, isNew: false, caretParagraph: ParagraphAt(t, p.Y));
        else if (_selection is { Texts.Count: 0, Images.Count: 0, Strokes: [{ IsTape: true }] }) PeekSelectedTape();
    }

    public void EditSelectedText() => _ink.TryEnqueue(() =>
    {
        if (_page is not null && OneText() is { } t) BeginTextEdit(t, isNew: false, caretParagraph: Math.Max(0, t.Text.Paragraphs.Length - 1));
    });

    public void SelectAll() => _ink.TryEnqueue(() =>
    {
        if (_page is null || _renderer is null || _mode != Mode.None) return;
        DrainCommits();
        ClearSelection();
        SelectionOps.SelectAll(_page, _selection);
        ShowSelection();
    });

    /// <summary>Moves the selection a step, for the arrow keys.</summary>
    public void NudgeSelection(float dx, float dy) => _ink.TryEnqueue(() =>
    {
        if (_page is null || _selection.IsEmpty || _mode != Mode.None || _renderer?.Cropping is not null) return;
        float unit = 1f / MathF.Max(_view.State.Zoom, 0.01f);
        ApplyToSelection(SelectionOps.Transform(_selection, Matrix3x2.CreateTranslation(dx * unit, dy * unit), "Move"));
    });

    /// <summary>Puts a new note under the point and opens it.</summary>
    private void NoteAt(Vector2 p)
    {
        if (_editingId != 0 || !CanWriteHere()) return; // a tap beside an open note only closes it
        var page = _page!;
        const float size = TextContainer.NoteSize;
        float x = p.X - size / 2, y = p.Y - size / 2;
        if (page.Layout.Mode == PageMode.Fixed)
        {
            x = Math.Clamp(x, 0f, MathF.Max(0f, page.Layout.SheetWidth - size));
            y = MathF.Max(0f, y);
        }
        BeginTextEdit(TextContainer.Note(IdGenerator.Next(), page.NextZ(), x, y, Tool.NoteColor).With(layer: page.ActiveLayer), isNew: true, caretParagraph: 0);
    }

    /// <summary>False, with a word to the user, when the layer being written on is hidden or locked.</summary>
    private bool CanWriteHere()
    {
        if (_page!.IsEditable(_page.ActiveLayer)) return true;
        bool hidden = !_page.IsVisible(_page.ActiveLayer);
        _host.Post(_ui, h => h.OnStatus(hidden ? "This layer is hidden. Show it to write on it" : "This layer is locked. Unlock it to write on it"));
        return false;
    }

    public void SetNoteColor(uint paper) => _ink.TryEnqueue(() =>
    {
        if (_page is null) return;
        paper |= 0xFF000000u;
        if (_editingId != 0 && _page.FindText(_editingId) is { IsNote: true } open)
        {
            _page.PutText(open.With(paper: paper)); // part of the running edit: one undo step with the words
            RequestRender();
            return;
        }
        var cmd = new CompositeCommand("Note color");
        bool any = false;
        foreach (var t in _selection.Texts)
            if (t.IsNote && t.Paper != paper) { cmd.Add(new TextCommand(cmd.Name, t, t.With(paper: paper))); any = true; }
        if (any) ApplyToSelection(cmd);
    });

    /// <summary>Runs a change of the selected things and keeps them selected.</summary>
    private void ApplyToSelection(IUndoCommand cmd)
    {
        _page!.Execute(cmd);
        _selection.Refresh(_page);
        if (_selection.IsEmpty) ClearSelection(); else ShowSelection();
        RequestRender();
        NotifyScrollState();
    }

    public void Deselect() => _ink.TryEnqueue(() => { ClearSelection(); RequestRender(); });

    /// <summary>Text from another app, in a box at the last touched point.</summary>
    public void InsertText(string text, string? link = null) => _ink.TryEnqueue(() =>
    {
        if (_page is null || string.IsNullOrWhiteSpace(text) || !CanWriteHere()) return;
        var at = InsertionPoint();
        var box = new TextContainer(IdGenerator.Next(), _page.NextZ(), at.X, at.Y, DefaultTextWidth(at.X), RichText.FromPlain(text.Replace("\r\n", "\n").Replace('\r', '\n'), link is null ? null : TextLinks.Style(link))) { Layer = _page.ActiveLayer };
        _page.Execute(new TextCommand("Paste", null, box));
        ClearSelection();
        _selection.Texts.Add(box);
        ShowSelection();
        NotifyScrollState();
    });

    public void RestackSelection(bool front) => _ink.TryEnqueue(() =>
    {
        if (_page is not null && SelectionOps.Restack(_page, _selection, front) is { } cmd) ApplyToSelection(cmd);
    });

    /// <summary>A copy next to the original, selected.</summary>
    public void DuplicateSelection() => _ink.TryEnqueue(() =>
    {
        if (_page is null || _selection.IsEmpty) return;
        PasteAndSelect(_selection.Strokes.ToList(), _selection.Texts.ToList(), _selection.Images.ToList(), 24f, 24f, "Duplicate");
    });

    private void PasteAndSelect(List<Stroke> strokes, List<TextContainer> texts, List<ImageItem> images, float dx, float dy, string name)
    {
        var page = _page!;
        if (!CanWriteHere()) return;
        long before = page.NextZ();
        page.Execute(SelectionOps.PasteCopies(page, strokes, texts, dx, dy, images, name));
        ClearSelection();
        foreach (var s in page.Strokes) if (s.Z > before) _selection.Strokes.Add(s);
        foreach (var t in page.Texts) if (t.Z > before) _selection.Texts.Add(t);
        foreach (var i in page.Images) if (i.Z > before && !i.Locked) _selection.Images.Add(i);
        ShowSelection();
        RequestRender();
        NotifyScrollState();
    }

    // ---- pictures ----

    /// <summary>Adds pictures at a place on screen (where they were dropped), or in the middle of what is in view, and selects them.</summary>
    public void InsertPictures(IReadOnlyList<PictureToAdd> pictures, Vector2? screen = null) => _ink.TryEnqueue(() =>
    {
        if (_page is null || _renderer is null || pictures.Count == 0 || !CanWriteHere()) return;
        DrainCommits();
        ClearSelection();
        var view = _view.VisiblePageRect;
        var layout = _page.Layout;
        var area = layout.Mode == PageMode.Fixed && view.Intersect(layout.Bounds) is { IsEmpty: false } onPage ? onPage : view;
        var center = screen is { } s ? _view.State.ToPage(s.X, s.Y) : new Vector2(area.CenterX, area.CenterY);
        float roomW = MathF.Max(area.Width * 0.7f, 80f), roomH = MathF.Max(area.Height * 0.7f, 80f);
        var cmd = new CompositeCommand(pictures.Count == 1 ? "Picture" : "Pictures");
        for (int k = 0; k < pictures.Count; k++)
        {
            var p = pictures[k];
            var (w, h) = ImageItem.FitSize(p.Width, p.Height, roomW, roomH);
            var at = center + new Vector2(24f * k, 24f * k);
            if (layout.Mode == PageMode.Fixed)
            {
                at.X = Math.Clamp(at.X, w / 2, MathF.Max(w / 2, layout.SheetWidth - w / 2));
                at.Y = MathF.Max(at.Y, h / 2);
            }
            var item = new ImageItem(IdGenerator.Next(), _page.NextZ(), p.AssetId, p.PageIndex, RectF.FromCenter(at.X, at.Y, w / 2, h / 2)) { Layer = _page.ActiveLayer };
            cmd.Add(new ImageCommand(cmd.Name, null, item));
            _selection.Images.Add(item);
        }
        _page.Execute(cmd);
        _lastPagePoint = center;
        ShowSelection();
        NotifyScrollState();
    });

    /// <summary>Locked pictures stay behind the writing: only the menu of the picture itself touches them.</summary>
    public void LockSelectedPictures() => _ink.TryEnqueue(() =>
    {
        if (_page is null || _selection.Images.Count == 0) return;
        var cmd = new CompositeCommand("Lock picture");
        foreach (var i in _selection.Images) cmd.Add(new ImageCommand(cmd.Name, i, i.With(locked: true)));
        _page.Execute(cmd);
        ClearSelection();
        RequestRender();
    });

    public void UnlockPicture(long id) => _ink.TryEnqueue(() =>
    {
        if (_page?.FindImage(id) is not { Locked: true } i) return;
        ClearSelection();
        _page.Execute(new ImageCommand("Unlock picture", i, i.With(locked: false)));
        if (_page.FindImage(id) is { } now) _selection.Images.Add(now);
        ShowSelection();
    });

    // ---- cropping ----

    private ImageItem? _cropFrom, _cropPress;
    private int _cropHandle;

    public void BeginCrop() => _ink.TryEnqueue(() =>
    {
        if (_renderer is null || _selection.SingleImage is not { } i || _renderer.Cropping is not null) return;
        _cropFrom = i;
        _renderer.Cropping = i;
        _renderer.Hide(i);
        PostSelection();
        RequestRender();
    });

    public void EndCrop(bool keep) => _ink.TryEnqueue(() => FinishCrop(keep));

    private void FinishCrop(bool keep)
    {
        if (_renderer?.Cropping is not { } now || _cropFrom is not { } was) return;
        _renderer.Cropping = null;
        _cropFrom = _cropPress = null;
        if (_mode == Mode.Crop) _mode = Mode.None;
        _renderer.UnhideAll();
        if (keep && _page is not null && !now.Crop.Equals(was.Crop) && ReferenceEquals(_page.FindImage(was.Id), was))
        {
            _page.Execute(new ImageCommand("Crop", was, now));
            _selection.Refresh(_page);
            NotifyScrollState();
        }
        ShowSelection();
        RequestRender();
    }

    private void PressWhileCropping(Vector2 screen, Vector2 pagePt)
    {
        var i = _renderer!.Cropping!;
        Span<Vector2> handles = stackalloc Vector2[8];
        PageRenderer.FillCropHandles(i, handles);
        int best = -1;
        float near = 18f;
        for (int k = 0; k < handles.Length; k++)
        {
            float d = Vector2.Distance(_view.State.ToScreen(handles[k].X, handles[k].Y), screen);
            if (d < near) { near = d; best = k; }
        }
        if (best < 0 && i.Contains(pagePt.X, pagePt.Y)) best = 8; // inside: the kept part moves over the picture
        if (best < 0) { FinishCrop(keep: true); return; }
        _cropHandle = best;
        _cropPress = i;
        _mode = Mode.Crop;
    }

    private void DragCrop(Vector2 pagePt)
    {
        if (_renderer?.Cropping is null || _cropPress is not { } from) return;
        var d = from.ToFrame(pagePt) - from.ToFrame(_pressPage);
        float w = from.Frame.Width / from.Crop.Width, h = from.Frame.Height / from.Crop.Height;
        _renderer.Cropping = from.Cropped(CropMath.Drag(from.Crop, _cropHandle, d.X / w, d.Y / h, MathF.Min(0.9f, 16f / w), MathF.Min(0.9f, 16f / h)));
        PostSelection();
    }

    // ---- menus and links ----

    private void UpdateContext(Vector2 p)
    {
        var page = _page!;
        bool tape = false, lifted = false;
        foreach (var s in page.Strokes)
        {
            if (!s.IsTape) continue;
            tape = true;
            if (_renderer!.Lifted.Contains(s.Id)) { lifted = true; break; }
        }
        long locked = page.ImageAt(p.X, p.Y, includeLocked: true) is { Locked: true } i ? i.Id : 0;
        Volatile.Write(ref _context, new ContextTarget(locked, tape, lifted, LinkAt(p)));
    }

    /// <summary>The address of linked text under the point, or null.</summary>
    private string? LinkAt(Vector2 p)
    {
        if (_renderer is null || !HitText(p, out var t)) return null;
        var v = _renderer.GetTextVisual(t!);
        string? link = v.HitLink(p.X, p.Y);
        if (!ReferenceEquals(t!.RenderCache, v) && !ReferenceEquals(_page!.FindText(t.Id)?.RenderCache, v)) v.Dispose();
        return link;
    }

    /// <summary>Raised on the ink thread when linked text is tapped with a finger.</summary>
    public Action<string>? LinkOpened { get; set; }

    // ---- tape ----

    private Stroke? TapeAt(Vector2 p)
    {
        var hits = new List<Stroke>(8);
        _page!.StrokeIndex.Query(RectF.FromCenter(p.X, p.Y, 0.5f, 0.5f), hits);
        Stroke? best = null;
        foreach (var s in hits)
            if (s.IsTape && (best is null || s.Z > best.Z) && _page.IsVisible(s.Layer) && FillShape.Contains(s, p.X, p.Y) && !_page.IsCovered(s.Z, s.Layer, p.X, p.Y)) best = s;
        return best;
    }

    private bool SelectTapeAt(Vector2 p)
    {
        if (TapeAt(p) is not { } tape || !_page!.IsEditable(tape.Layer)) return false;
        ClearSelection();
        _selection.Strokes.Add(tape);
        ShowSelection();
        return true;
    }

    /// <summary>Lifts the selected tape, or puts it back.</summary>
    public void PeekTape() => _ink.TryEnqueue(() => { if (_page is not null && _renderer is not null) PeekSelectedTape(); });

    private void PeekSelectedTape()
    {
        bool lift = !SelectionInfo.TapeLifted;
        foreach (var s in _selection.Strokes)
            if (s.IsTape && _renderer!.Lifted.Contains(s.Id) != lift) _renderer.ToggleTape(s);
        ShowSelection();
    }

    public void SetTapeColor(uint color) => _ink.TryEnqueue(() =>
    {
        if (_page is not null && SelectionInfo.Tapes > 0) ApplyToSelection(SelectionOps.Recolor(_selection, color | 0xFF000000u, tape: true));
    });

    private bool ToggleTapeAt(Vector2 p)
    {
        if (TapeAt(p) is not { } tape) return false;
        _renderer!.ToggleTape(tape);
        RequestRender();
        return true;
    }

    private float TapeWidth => Math.Clamp(Tool.TapeWidth, 8f, 120f);

    private void DragTape(Vector2 p) =>
        _renderer!.TapePreview = Vector2.Distance(p, _pressPage) * _view.State.Zoom < 8f ? null : TapeStrip.Create(-1, 0, Tool.TapeColor, _pressPage, p, TapeWidth);

    private void FinishTape(Vector2 p)
    {
        bool tap = _renderer!.TapePreview is null;
        _renderer.TapePreview = null;
        if (tap) { SelectTapeAt(_pressPage); return; } // other tools peek; this one takes it, to move, color or delete it
        if (TapeStrip.Create(IdGenerator.Next(), _page!.NextZ(), Tool.TapeColor, _pressPage, p, TapeWidth) is not { } tape) return;
        _page.Execute(new StrokesCommand("Tape", null, new[] { tape.WithLayer(_page.ActiveLayer) }));
        NotifyScrollState();
    }

    /// <summary>Lifts every strip on the page, or puts all of them back.</summary>
    public void LiftAllTape(bool lift) => _ink.TryEnqueue(() =>
    {
        if (_page is null || _renderer is null) return;
        foreach (var s in _page.Strokes)
            if (s.IsTape && _renderer.Lifted.Contains(s.Id) != lift) _renderer.ToggleTape(s);
        RequestRender();
    });

    // ---- for the UI check ----

    /// <summary>Runs something on the ink thread and waits for it.</summary>
    internal Task UiCheckOnInk(Action<InkEngine> act)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ink.TryEnqueue(() =>
        {
            try { act(this); RequestRender(); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
        })) done.TrySetResult();
        return done.Task;
    }

    internal string UiCheckTiles() => $"zoom {_view.State.Zoom} snapped {Nib.Core.Rendering.TileMath.SnapZoom(_view.State.Zoom, _scale)} scale {_scale} sheets {_page?.Layout.SheetCount} y {_view.State.OffsetY}";
    /// <summary>A mouse press, drag and release through the same handlers as the real mouse.</summary>
    internal System.Threading.Tasks.Task UiCheckMouse(Vector2[] path) => UiCheckOnInk(e =>
    {
        ulong t = (ulong)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
        InputPoint At(Vector2 v, bool down) => InputPoint.ForUiCheck(v.X, v.Y, t += 8000, down);
        e.HandlePointerPressed(null, At(path[0], true));
        for (int i = 1; i < path.Length; i++) { var p = At(path[i], true); e.HandlePointerMoved(null, p, new[] { p }); }
        var last = At(path[^1], false);
        e.HandlePointerReleased(null, last, new[] { last });
    });
    /// <summary>False while the page is handed over and the next one isn't here yet: ink is refused then, not lost.</summary>
    internal bool UiCheckTakesInk => _page is not null && !PageIsGone;
    internal Nib.Core.Input.Ruler? UiCheckRuler => _renderer?.Ruler;
    internal Nib.Core.Input.ViewState UiCheckView => _view.State;
    internal RectF UiCheckSelectionOnScreen { get { var b = _selection.Bounds; var a = _view.State.ToScreen(b.Left, b.Top); var c = _view.State.ToScreen(b.Right, b.Bottom); return new RectF(a.X, a.Y, c.X, c.Y); } }

    /// <summary>Fingers through the same handlers as real ones: each step is a finger, what it does (down, move, up) and where.</summary>
    internal Task UiCheckTouch(params (uint Finger, char What, Vector2 At)[] steps) => UiCheckOnInk(e =>
    {
        ulong t = (ulong)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
        foreach (var (finger, what, at) in steps)
        {
            var p = InputPoint.ForUiCheck(at.X, at.Y, t += 8000, what != 'u', finger + 100);
            if (what == 'd') e.HandlePointerPressed(null, p);
            else if (what == 'm') e.HandlePointerMoved(null, p, null);
            else e.HandlePointerReleased(null, p, null);
        }
    });

    internal void UiCheckSelectAll() { ClearSelection(); foreach (var s in _page!.Strokes) if (_page.IsEditable(s.Layer)) _selection.Strokes.Add(s); ShowSelection(); }
    internal void UiCheckExecute(Func<Page, IUndoCommand> make) { _page!.Execute(make(_page)); }
    internal bool UiCheckSelectAt(Vector2 p) => SelectAt(p);
    internal void UiCheckNoteAt(Vector2 p) => NoteAt(p);
    internal bool UiCheckTapeAt(Vector2 p) => ToggleTapeAt(p);
    internal void UiCheckTape(Vector2 a, Vector2 b) { _pressPage = a; DragTape(b); FinishTape(b); }

    internal void UiCheckDragSelection(Vector2 by, bool drop = true)
    {
        _pressPage = new Vector2(_selection.Bounds.CenterX, _selection.Bounds.CenterY);
        BeginSelectionDrag(SelectionHit.Move, _pressPage);
        DragSelection(_pressPage + by);
        if (!drop) return;
        CommitSelectionDrag();
        _mode = Mode.None;
    }

    internal void UiCheckCrop(int handle, Vector2 by)
    {
        _cropHandle = handle;
        _cropPress = _renderer!.Cropping;
        _pressPage = Vector2.Zero;
        DragCrop(by);
        _cropPress = null;
    }

    internal bool PicturesLoading => _renderer?.Images.Busy == true;
}
