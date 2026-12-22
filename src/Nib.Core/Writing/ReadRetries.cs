using System;
using System.Collections.Generic;

namespace Nib.Core.Writing;

/// <summary>
/// Pages whose handwriting could not be read. Such a page keeps the words it had and is tried again later, a few times until
/// it changes or Nib starts again, and the other pages don't wait for it. Times are in milliseconds.
/// </summary>
public sealed class ReadRetries
{
    public const int Tries = 3;
    private const long FirstWaitMs = 60_000;

    private readonly record struct Failure(long Modified, int Count, long NotBefore);
    private readonly Dictionary<long, Failure> _failed = new();

    /// <summary>Pages that may have to be passed over: ask the store for one more than this.</summary>
    public int Count => _failed.Count;

    /// <summary>The page may be read now, as it was at <paramref name="modified"/>.</summary>
    public bool IsDue(long page, long modified, long now) =>
        !_failed.TryGetValue(page, out var f) || f.Modified != modified || f.Count < Tries && now >= f.NotBefore;

    public void Failed(long page, long modified, long now)
    {
        int count = _failed.TryGetValue(page, out var f) && f.Modified == modified ? f.Count + 1 : 1;
        _failed[page] = new(modified, count, now + (FirstWaitMs << (2 * (count - 1)))); // after 1 minute, then 4
    }

    public void Succeeded(long page) => _failed.Remove(page);

    /// <summary>How long until a page that failed may be tried again, or null when none is left to try.</summary>
    public long? NextIn(long now)
    {
        long? next = null;
        foreach (var f in _failed.Values)
            if (f.Count < Tries && (next is null || f.NotBefore - now < next)) next = Math.Max(0, f.NotBefore - now);
        return next;
    }
}
