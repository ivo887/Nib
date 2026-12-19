using System;

namespace Nib.Core.Model;

public enum DeletedKind : byte { Notebook = 0, Section = 1, Page = 2 }

/// <summary>One entry of the recycle bin. A section's pages are part of its entry, and so are a notebook's sections.</summary>
/// <param name="Location">Where it was: "Notebook › Section" for a page, the notebook for a section, empty for a notebook.</param>
/// <param name="Pages">Pages inside (1 for a page itself).</param>
public sealed record DeletedItem(DeletedKind Kind, long Id, string Name, string Location, uint Color, DateTimeOffset Deleted, int Pages)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? Kind switch { DeletedKind.Page => "Untitled page", DeletedKind.Section => "Untitled section", _ => "Untitled notebook" }
        : Name;

    /// <summary>"today", "yesterday" or "12 days ago", counted in local calendar days.</summary>
    public string DeletedAgo(DateTimeOffset now)
    {
        int days = (now.ToLocalTime().Date - Deleted.ToLocalTime().Date).Days;
        return days switch { <= 0 => "today", 1 => "yesterday", _ => $"{days} days ago" };
    }
}
