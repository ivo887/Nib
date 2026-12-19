using System;
using System.Globalization;

namespace Nib.Core.Model;

/// <summary>Links in text: <c>nib:page/123</c> opens a page of these notebooks, http, https and mailto addresses open outside.</summary>
public static class PageLink
{
    private const string Prefix = "nib:page/";

    public static string To(long pageId) => Prefix + pageId.ToString(CultureInfo.InvariantCulture);

    public static bool TryPage(string? link, out long pageId)
    {
        pageId = 0;
        return link is not null && link.StartsWith(Prefix, StringComparison.Ordinal)
               && long.TryParse(link.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out pageId) && pageId > 0;
    }

    /// <summary>The address to open outside Nib, or null: only web pages and mail, never files or programs.</summary>
    public static Uri? Web(string? link)
    {
        if (string.IsNullOrWhiteSpace(link)) return null;
        string s = link.Trim();
        if (!s.Contains(':') && s.Contains('.') && !s.Contains(' ')) s = "https://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme is "http" or "https" or "mailto") ? u : null;
    }
}
