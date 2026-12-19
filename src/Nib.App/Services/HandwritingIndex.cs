using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Storage;

namespace Nib.App.Services;

/// <summary>
/// Reads the pages whose ink changed, one at a time and only while nothing is being written, and stores the words for
/// the search. It sleeps until a page with ink is saved.
/// </summary>
internal sealed class HandwritingIndex : IDisposable
{
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(6);
    private readonly StorageService _storage;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _work = new(0, 1);
    private readonly Func<string?> _language;
    private long _lastSave;

    public HandwritingIndex(StorageService storage, Func<string?> language, TimeSpan firstAfter)
    {
        _storage = storage;
        _language = language;
        storage.Saved += OnSaved;
        _ = Task.Run(() => LoopAsync(firstAfter));
    }

    private void OnSaved(PageChangeSet c)
    {
        Volatile.Write(ref _lastSave, Environment.TickCount64);
        if (c.UpsertStrokes.Count + c.DeleteStrokes.Count > 0) Wake();
    }

    private void Wake()
    {
        try { _work.Release(); }
        catch (SemaphoreFullException) { /* already awake */ }
        catch (ObjectDisposedException) { }
    }

    private async Task LoopAsync(TimeSpan firstAfter)
    {
        var ct = _stop.Token;
        try
        {
            await Task.Delay(firstAfter, ct);
            while (true)
            {
                while (await ReadNextAsync(ct)) await Task.Delay(250, ct);
                await _work.WaitAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { CrashLog.Write(e); } // the search works without handwriting until the next start
    }

    /// <summary>Reads one page. False when there is none left.</summary>
    internal async Task<bool> ReadNextAsync(CancellationToken ct)
    {
        long since = Environment.TickCount64 - Volatile.Read(ref _lastSave);
        while (since < Quiet.TotalMilliseconds && Volatile.Read(ref _lastSave) != 0)
        {
            await Task.Delay((int)(Quiet.TotalMilliseconds - since) + 50, ct);
            since = Environment.TickCount64 - Volatile.Read(ref _lastSave);
        }
        var (id, modified, strokes) = await _storage.Read(s =>
        {
            var next = s.PagesToRecognize(1);
            if (next.Count == 0) return (0L, 0L, Array.Empty<Stroke>());
            long at = s.PageModifiedMs(next[0]); // before loading: a change in between is read again
            return (next[0], at, s.LoadPage(next[0])?.Strokes.ToArray() ?? Array.Empty<Stroke>());
        }, ct);
        if (id == 0) return false;
        List<InkWord> words;
        try { words = await Handwriting.ReadAsync(strokes, _language(), onlyWriting: false, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            CrashLog.Write(e);
            words = new(); // stored as read, or this page would be tried forever
        }
        await _storage.Write(s => { s.SetPageInk(id, modified, words); });
        return true;
    }

    public void Dispose()
    {
        _storage.Saved -= OnSaved;
        _stop.Cancel();
    }
}
