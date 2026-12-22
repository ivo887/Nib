using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Writing;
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
    private readonly ReadRetries _retries = new();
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
                int wait = _retries.NextIn(Environment.TickCount64) is { } ms ? (int)Math.Min(ms + 50, int.MaxValue) : Timeout.Infinite;
                await _work.WaitAsync(wait, ct); // until a page is saved, or one that failed is due again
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
            foreach (long page in s.PagesToRecognize(1 + _retries.Count))
            {
                long at = s.PageModifiedMs(page); // before loading: a change in between is read again
                if (_retries.IsDue(page, at, Environment.TickCount64)) return (page, at, s.LoadPage(page)?.Strokes.ToArray() ?? Array.Empty<Stroke>());
            }
            return (0L, 0L, Array.Empty<Stroke>());
        }, ct);
        if (id == 0) return false;
        List<InkWord> words;
        try { words = await Handwriting.ReadAsync(strokes, _language(), onlyWriting: false, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Not stored as read: the search keeps the words it had.
            CrashLog.Write(e);
            _retries.Failed(id, modified, Environment.TickCount64);
            return true;
        }
        _retries.Succeeded(id);
        await _storage.Write(s => { s.SetPageInk(id, modified, words); });
        return true;
    }

    public void Dispose()
    {
        _storage.Saved -= OnSaved;
        _stop.Cancel();
    }
}
