using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nib.Core.Diagnostics;
using Nib.Core.Ink;
using Nib.Core.Model;

namespace Nib.Storage;

/// <summary>
/// Collects page changes on the ink thread (as an <see cref="IPageObserver"/>) and hands out compact
/// change sets: only strokes and text boxes that changed, last write wins per id.
/// Costs a dictionary insert per change on the ink thread; encoding and disk I/O happen elsewhere.
/// </summary>
public sealed class AutosaveTracker : IPageObserver
{
    private readonly Dictionary<long, Stroke?> _strokes = new();   // null = deleted
    private readonly Dictionary<long, TextContainer?> _texts = new();
    private readonly Dictionary<long, ImageItem?> _images = new();
    private PageLayout? _layout;
    private string? _title;

    public long PageId { get; }
    public bool HasChanges => _strokes.Count > 0 || _texts.Count > 0 || _images.Count > 0 || _layout is not null || _title is not null;
    /// <summary>Raised on the ink thread after each change (the app debounces the flush).</summary>
    public event Action<AutosaveTracker>? Changed;

    public AutosaveTracker(long pageId) => PageId = pageId;

    public void OnStrokesChanged(Page page, IReadOnlyList<Stroke> removed, IReadOnlyList<Stroke> added)
    {
        // Last write wins per id. Deleting a stroke that never reached the disk is a harmless no-op,
        // which keeps this correct through any sequence of edits, undos and redos.
        for (int i = 0; i < removed.Count; i++) _strokes[removed[i].Id] = null;
        for (int i = 0; i < added.Count; i++) _strokes[added[i].Id] = added[i];
        Changed?.Invoke(this);
    }

    public void OnTextChanged(Page page, TextContainer? oldText, TextContainer? newText)
    {
        if (newText is not null) _texts[newText.Id] = newText;
        else if (oldText is not null) _texts[oldText.Id] = null;
        Changed?.Invoke(this);
    }

    public void OnImageChanged(Page page, ImageItem? oldImage, ImageItem? newImage)
    {
        if (newImage is not null) _images[newImage.Id] = newImage;
        else if (oldImage is not null) _images[oldImage.Id] = null;
        Changed?.Invoke(this);
    }

    public void OnLayoutChanged(Page page, PageLayout oldLayout)
    {
        _layout = page.Layout;
        Changed?.Invoke(this);
    }

    public void OnTitleChanged(Page page)
    {
        _title = page.Title;
        Changed?.Invoke(this);
    }

    /// <summary>Returns the pending changes and clears the tracker. Ink thread only.</summary>
    public PageChangeSet TakeChanges()
    {
        var up = new List<Stroke>();
        var del = new List<long>();
        foreach (var (id, s) in _strokes)
        {
            if (s is null) del.Add(id); else up.Add(s);
        }
        var upT = new List<TextContainer>();
        var delT = new List<long>();
        foreach (var (id, t) in _texts)
        {
            if (t is null) delT.Add(id); else upT.Add(t);
        }
        var upI = new List<ImageItem>();
        var delI = new List<long>();
        foreach (var (id, i) in _images)
        {
            if (i is null) delI.Add(id); else upI.Add(i);
        }
        var set = new PageChangeSet
        {
            PageId = PageId,
            UpsertStrokes = up,
            DeleteStrokes = del,
            UpsertTexts = upT,
            DeleteTexts = delT,
            UpsertImages = upI,
            DeleteImages = delI,
            Layout = _layout,
            Title = _title,
        };
        _strokes.Clear();
        _texts.Clear();
        _images.Clear();
        _layout = null;
        _title = null;
        return set;
    }
}

/// <summary>
/// Page saves that have not reached the disk yet, written strictly oldest first. A save that fails for a reason that can
/// clear up (disk full, file locked or read-only, I/O error) stays queued with everything after it, so an older version can
/// never overwrite a newer one, and is retried later; before this, a failed save was simply lost. A change set that can never
/// be written (it breaks a database constraint) is dropped and reported, so it cannot block every later save.
/// Not thread-safe: the storage writer thread owns it.
/// </summary>
public sealed class SaveQueue
{
    private readonly List<PageChangeSet> _pending = new();

    /// <summary>Change sets still waiting to be written.</summary>
    public int Count => _pending.Count;

    /// <summary>Raised for a change set that was dropped because it can never be written.</summary>
    public event Action<PageChangeSet, Exception>? Discarded;

    /// <summary>
    /// Queues <paramref name="next"/> (if any) behind everything still pending and writes oldest first.
    /// Returns null when everything is written, or the error that stopped it (the rest stays queued for a retry).
    /// </summary>
    public Exception? Drain(PageChangeSet? next, Action<PageChangeSet> write)
    {
        if (next is not null && next.ChangeCount > 0) _pending.Add(next);
        while (_pending.Count > 0)
        {
            var head = _pending[0];
            try { write(head); }
            catch (Exception e) when (IsTransient(e)) { return e; }
            catch (Exception e)
            {
                _pending.RemoveAt(0);
                Discarded?.Invoke(head, e);
                continue;
            }
            _pending.RemoveAt(0);
        }
        return null;
    }

    /// <summary>Errors worth retrying: the condition can clear up while Nib keeps running.</summary>
    public static bool IsTransient(Exception e) => e switch
    {
        // BUSY, LOCKED, NOMEM, READONLY, IOERR, CORRUPT, FULL, CANTOPEN, PROTOCOL, NOTADB (primary or extended codes).
        SqliteException s => (s.Code & 0xFF) is 5 or 6 or 7 or 8 or 10 or 11 or 13 or 14 or 15 or 26,
        System.IO.IOException or UnauthorizedAccessException or OutOfMemoryException => true,
        _ => false,
    };
}

/// <summary>
/// Two dedicated storage threads, each with its own SQLite connection: a writer (saves, structure edits)
/// and a reader (page loads, lists, tag summary). WAL mode lets them run in parallel, so preloading the
/// next page never waits behind an autosave. Nothing here ever runs on the UI or ink thread.
/// </summary>
public sealed class StorageService : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly Worker _writer;
    private readonly Worker _reader;
    private readonly SaveQueue _saves = new(); // writer thread only
    private bool _failing;                     // writer thread only
    private readonly object _retryGate = new();
    private Timer? _retry;
    private bool _disposed;
    private int _unsaved;

    public string DatabasePath { get; }

    /// <summary>Saves started failing; the changes are kept and retried every few seconds. Raised on the storage writer thread.</summary>
    public event Action<Exception>? SaveFailed;
    /// <summary>Everything that was waiting reached the disk again after a failure. Raised on the storage writer thread.</summary>
    public event Action? SaveRecovered;
    /// <summary>A change set that can never be written was dropped. Raised on the storage writer thread.</summary>
    public event Action<Exception>? ChangesDiscarded;

    /// <summary>A change set reached the disk. Raised on the storage writer thread.</summary>
    public event Action<PageChangeSet>? Saved;

    /// <summary>Change sets not on disk yet because saving is failing (read from any thread; may lag by one save).</summary>
    public int UnsavedCount => Volatile.Read(ref _unsaved);

    public StorageService(string databasePath)
    {
        DatabasePath = databasePath;
        // The writer creates/migrates the schema before the reader opens.
        _writer = new Worker("Nib storage writer", () => new NoteStore(databasePath));
        try
        {
            _writer.WaitReady();
            _reader = new Worker("Nib storage reader", () => new NoteStore(databasePath));
            _reader.WaitReady();
        }
        catch
        {
            _reader?.Dispose();
            _writer.Dispose();
            throw;
        }
        _saves.Discarded += (_, e) => Raise(() => ChangesDiscarded?.Invoke(e));
    }

    public Task<T> Read<T>(Func<NoteStore, T> work, CancellationToken ct = default) => _reader.Enqueue(work, ct);
    public Task<T> Write<T>(Func<NoteStore, T> work, CancellationToken ct = default) => _writer.Enqueue(work, ct);
    public Task Write(Action<NoteStore> work) => _writer.Enqueue<object?>(s => { work(s); return null; }, default);

    /// <summary>Writes one page's changes after any that are still waiting. The task never faults: failures are kept and retried.</summary>
    public Task Save(PageChangeSet changes)
    {
        if (changes.ChangeCount == 0) return Task.CompletedTask;
        return Write(s => SaveQueued(s, changes));
    }

    /// <summary>Writer thread: drains the save queue (with <paramref name="next"/> at its end) and reports failure and recovery.</summary>
    private void SaveQueued(NoteStore store, PageChangeSet? next)
    {
        var error = _saves.Drain(next, c =>
        {
            var sw = Stopwatch.StartNew();
            store.Save(c);
            NibEventSource.Log.Autosave(c.ChangeCount, sw.Elapsed.TotalMilliseconds);
            Raise(() => Saved?.Invoke(c));
        });
        Volatile.Write(ref _unsaved, _saves.Count);
        if (error is null)
        {
            if (!_failing) return;
            _failing = false;
            Raise(() => SaveRecovered?.Invoke());
            return;
        }
        ScheduleRetry();
        if (_failing) return;
        _failing = true;
        Raise(() => SaveFailed?.Invoke(error));
    }

    private void ScheduleRetry()
    {
        lock (_retryGate)
        {
            if (_disposed) return;
            _retry ??= new Timer(_ =>
            {
                try { _writer.Enqueue<object?>(s => { SaveQueued(s, null); return null; }, default); }
                catch (InvalidOperationException) { /* shutting down */ }
            });
            _retry.Change(RetryDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A listener that throws must not stop the save queue.</summary>
    private static void Raise(Action raise)
    {
        try { raise(); }
        catch (Exception) { }
    }

    /// <summary>Blocks until all queued writes are on disk (app exit, suspend). Changes that still cannot be written stay counted in <see cref="UnsavedCount"/>.</summary>
    public void Flush(TimeSpan timeout)
    {
        lock (_retryGate) { if (_disposed) return; }
        try
        {
            _writer.Enqueue<object?>(s =>
            {
                SaveQueued(s, null); // one last try for anything a failure left waiting
                try { s.Checkpoint(); }
                catch (SqliteException) { /* the data is in the WAL either way */ }
                return null;
            }, default).Wait(timeout);
        }
        catch (InvalidOperationException) { /* shutting down */ }
    }

    public void Dispose()
    {
        lock (_retryGate)
        {
            if (_disposed) return;
            _disposed = true;
            _retry?.Dispose();
            _retry = null;
        }
        _reader.Dispose();
        _writer.Dispose();
    }

    private sealed class Worker : IDisposable
    {
        private readonly BlockingCollection<Action<NoteStore?>> _queue = new(new ConcurrentQueue<Action<NoteStore?>>());
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new(false);
        private volatile Exception? _openError;
        private int _disposed;

        public Worker(string name, Func<NoteStore> open)
        {
            _thread = new Thread(() => Run(open)) { IsBackground = true, Name = name, Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }

        public void WaitReady()
        {
            _ready.Wait();
            if (_openError is not null) throw new InvalidOperationException("Could not open the notebook database.", _openError);
        }

        private void Run(Func<NoteStore> open)
        {
            NoteStore store;
            try { store = open(); }
            catch (Exception e)
            {
                _openError = e;
                _ready.Set();
                // Drain and fault any work that slipped in before _openError became visible.
                while (_queue.TryTake(out var pending)) pending(null);
                return;
            }
            _ready.Set();
            using (store)
            {
                foreach (var work in _queue.GetConsumingEnumerable()) work(store);
            }
        }

        public Task<T> Enqueue<T>(Func<NoteStore, T> work, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_openError is { } err) { tcs.SetException(err); return tcs.Task; }
            _queue.Add(store =>
            {
                if (store is null) { tcs.TrySetException(_openError ?? new InvalidOperationException("Storage failed to open.")); return; }
                if (ct.IsCancellationRequested) { tcs.TrySetCanceled(ct); return; }
                try { tcs.TrySetResult(work(store)); }
                catch (Exception e) { tcs.TrySetException(e); }
            });
            return tcs.Task;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
            _ready.Dispose();
        }
    }
}
