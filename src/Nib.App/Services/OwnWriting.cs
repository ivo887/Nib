using System;
using System.Collections.Generic;
using System.Linq;
using Nib.Core.Writing;
using Nib.Storage;

namespace Nib.App.Services;

/// <summary>What Nib learned from corrections: the letters of this person, and words no dictionary has. Kept with the notebooks.</summary>
internal static class OwnWriting
{
    private const string LettersKey = "own_letters", WordsKey = "own_words";
    private const int MostWords = 2000;
    private static readonly Lazy<OwnLetters> s_letters = new(() => new OwnLetters(LetterNet.Shared));
    private static volatile HashSet<string> s_words = new(StringComparer.OrdinalIgnoreCase);

    public static OwnLetters Letters => s_letters.Value;

    public static bool Knows(string word) => s_words.Contains(word);

    /// <summary>Call it on the storage thread.</summary>
    public static void Load(NoteStore s)
    {
        s_words = new HashSet<string>((s.GetMeta(WordsKey) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        if (s.GetMeta(LettersKey) is not { Length: > 0 } stored) return;
        Letters.Clear();
        try { Letters.Decode(Convert.FromBase64String(stored)); }
        catch (FormatException) { /* damaged: learn again */ }
    }

    public static void Save(NoteStore s)
    {
        s.SetMeta(LettersKey, Convert.ToBase64String(Letters.Encode()));
        s.SetMeta(WordsKey, string.Join('\n', s_words));
    }

    /// <summary>Learns the letters of a line from what it really says. The number of letters, 0 when text and ink don't match.</summary>
    public static int Learn(Handwriting.Line line, string text)
    {
        var frame = LineFrame.Of(line.Ink);
        var letters = new LineReader(LetterNet.Shared, _ => false, Letters).Split(line.Ink, text, frame);
        if (letters is null) return 0;
        int n = letters.Count(l => Letters.Add(l.Letter, l.Strokes.Select(i => line.Ink[i]).ToArray(), frame));
        var words = new HashSet<string>(s_words, StringComparer.OrdinalIgnoreCase);
        foreach (string w in text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('(', ')', '"', ',', '.', ':', ';', '!', '?')))
            if (w.Length > 2 && w.All(char.IsLetter) && words.Count < MostWords) words.Add(w);
        s_words = words;
        return n;
    }

    public static void Forget()
    {
        Letters.Clear();
        s_words = new(StringComparer.OrdinalIgnoreCase);
    }
}
