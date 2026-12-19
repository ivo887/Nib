using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nib.Core.Editing;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.App.Ink;

/// <summary>Turning selected handwriting into typed text.</summary>
internal sealed partial class InkEngine
{
    public Task<Stroke[]> SelectedInkAsync()
    {
        var tcs = new TaskCompletionSource<Stroke[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ink.TryEnqueue(() => tcs.TrySetResult(_selection.Strokes.Where(s => !s.IsBackground && !s.IsTape).ToArray()))) tcs.TrySetResult(Array.Empty<Stroke>());
        return tcs.Task;
    }

    /// <summary>Copies of everything selected.</summary>
    public Task<PageContent> SelectedContentAsync()
    {
        var tcs = new TaskCompletionSource<PageContent>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ink.TryEnqueue(() => tcs.TrySetResult(new PageContent(null, _selection.Strokes.ToArray(), _selection.Texts.ToArray(), _selection.Images.ToArray())))) tcs.TrySetResult(PageContent.Empty);
        return tcs.Task;
    }

    /// <summary>Puts a saved element in the middle of what is in view and selects it.</summary>
    public void InsertContent(PageContent c) => _ink.TryEnqueue(() =>
    {
        if (_page is null || c.IsEmpty) return;
        DrainCommits();
        var b = c.Bounds;
        var view = _view.VisiblePageRect;
        var area = _page.Layout.Mode == PageMode.Fixed && view.Intersect(_page.Layout.Bounds) is { IsEmpty: false } onPage ? onPage : view;
        float x = area.CenterX - b.CenterX, y = area.CenterY - b.CenterY;
        if (_page.Layout.Mode == PageMode.Fixed) { x = System.MathF.Max(x, -b.Left); y = System.MathF.Max(y, -b.Top); }
        PasteAndSelect(c.Strokes.ToList(), c.Texts.ToList(), c.Images.ToList(), x, y, "Element");
    });

    /// <summary>Puts the words where the ink was, about as tall, in its color. One undo step brings the ink back.</summary>
    public void ReplaceInkWithText(IReadOnlyList<Stroke> ink, IReadOnlyList<InkWord> words) => _ink.TryEnqueue(() =>
    {
        if (_page is null || _renderer is null || words.Count == 0) return;
        DrainCommits();
        var page = _page;
        var now = ink.Select(s => page.FindStroke(s.Id)).OfType<Stroke>().ToArray();
        if (now.Length != ink.Count) return; // the page was changed or switched while it was read
        var area = RectF.Empty;
        foreach (var s in now) area = area.IsEmpty ? s.Bounds : area.Union(s.Bounds);
        uint color = now.GroupBy(s => s.Color).OrderByDescending(g => g.Count()).First().Key | 0xFF000000u;
        var style = TextStyle.Default with { Color = color, SizePt = InkWords.SizePt(words) };
        var box = new TextContainer(IdGenerator.Next(), page.NextZ(), area.Left, area.Top, MathF.Max(area.Width * 1.25f, 120f), RichText.FromPlain(InkWords.Text(words), style)) { Layer = now[0].Layer };
        var cmd = new CompositeCommand("Turn into text");
        cmd.Add(new StrokesCommand(cmd.Name, now, null));
        cmd.Add(new TextCommand(cmd.Name, null, box));
        ClearSelection();
        page.Execute(cmd);
        _selection.Texts.Add(page.FindText(box.Id) ?? box);
        ShowSelection();
        NotifyScrollState();
    });
}
