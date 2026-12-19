using System;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Nib.Core.Editing;

namespace Nib.App.Ink;

/// <summary>Two engines, one for each page side by side. A page is only ever open in one of them.</summary>
internal sealed partial class InkEngine
{
    /// <summary>Ink thread: a pen, finger or mouse button went down on this page.</summary>
    public Action? Pressed { get; set; }

    /// <summary>The page was given away or deleted and the next one isn't here yet: nothing written now would be kept.</summary>
    private bool PageIsGone => _page is not null && _page.Id == _forgottenActivePageId;

    /// <summary>
    /// Stores the page and lets go of it, so that another engine can open it. Done when everything is in the database; the result
    /// is its undo history. A page on screen stays there, without taking input, until the next one is shown.
    /// </summary>
    public async Task<UndoStack?> ReleasePageAsync(long pageId)
    {
        var tcs = new TaskCompletionSource<(Task Saved, UndoStack? Undo)>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_ink.TryEnqueue(() =>
        {
            try
            {
                var saved = Task.CompletedTask;
                UndoStack? undo = null;
                if (_page?.Id == pageId)
                {
                    if (!PageIsGone)
                    {
                        FinishActiveInput();
                        EndTextEditImmediately();
                        ClearSelection();
                        _viewMemory[pageId] = _view.State;
                        saved = FlushAutosave();
                        _page.Undo.Changed -= OnUndoChanged;
                        undo = _page.Undo;
                        _page.Undo = new UndoStack();
                    }
                }
                else if (_cache.TryGetValue(pageId, out var cached)) undo = cached.Undo;
                else if (_evictedUndo.TryGetValue(pageId, out var evicted)) undo = evicted.Undo;
                ForgetPageOnInk(pageId, deleted: true, keepView: true);
                tcs.TrySetResult((saved, undo));
            }
            catch (Exception e) { tcs.TrySetException(e); }
        })) return null;
        var (written, history) = await tcs.Task;
        await written;
        await _storage.Write(_ => { }); // and everything queued before it
        return history;
    }

    /// <summary>The page is this engine's now: a copy it loaded earlier is out of date, and the history made elsewhere goes on.</summary>
    public void TakeOver(long pageId, UndoStack? undo) => _ink.TryEnqueue(() =>
    {
        if (_page?.Id == pageId && !PageIsGone) return;
        if (_page?.Id != pageId) ForgetPageOnInk(pageId, deleted: false, keepView: true);
        if (undo is not null) KeepEvictedUndo(pageId, undo);
    });
}
