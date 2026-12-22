using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nib.Core.Geometry;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Writing;
using Windows.UI.Input.Inking;
using Windows.UI.Input.Inking.Analysis;

namespace Nib.App.Services;

/// <summary>
/// Turns ink into words with the handwriting recognizers of Windows and, for English, a letter model of its own that learns
/// from corrections. Everything stays on this computer.
/// </summary>
internal static class Handwriting
{
    private const uint GET_MODULE_EX_FLAG_PIN = 0x1;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetModuleHandleExW(uint flags, string moduleName, out IntPtr module);

    private static readonly SemaphoreSlim s_winInkGate = new(1, 1);
    private static InkRecognizerContainer? s_probeContainer;
    private static string[]? s_languages;

    /// <summary>Pins Windows' inking and WinML DLLs so COM never unmaps them while internal worker threads are still running.</summary>
    private static void PinLoadedInkingModules()
    {
        try
        {
            GetModuleHandleExW(GET_MODULE_EX_FLAG_PIN, "Microsoft.Windows.AI.MachineLearning.dll", out _);
            GetModuleHandleExW(GET_MODULE_EX_FLAG_PIN, "mshwrwisp.dll", out _);
        }
        catch (Exception) { }
    }

    private static readonly object s_findingLock = new();
    private static Task<string[]>? s_finding;

    /// <summary>
    /// The installed recognizers, by their Windows names. Asked once and kept. The UI thread calls this, so it waits a few
    /// seconds at most: empty when Windows has not answered by then, and the answer is there for a later call.
    /// </summary>
    public static List<string> Languages()
    {
        if (Volatile.Read(ref s_languages) is { } cached) return new List<string>(cached);
        Task<string[]> finding;
        lock (s_findingLock)
        {
            if (s_finding is null || s_finding.IsCompleted) s_finding = Task.Run(() => AskWindows(() => Task.FromResult(FindLanguages()), default));
            finding = s_finding;
        }
        try { return finding.Wait(LanguagePatience) ? new List<string>(finding.Result) : new List<string>(); }
        catch (AggregateException e) { CrashLog.Write(e.InnerException ?? e); return new List<string>(); }
    }

    /// <summary>Runs on an MTA worker with the gate held, never beside active recognition, to avoid mshwrwisp.dll crashes.</summary>
    private static string[] FindLanguages()
    {
        if (Volatile.Read(ref s_languages) is { } again) return again;
        var names = new List<string>();
        try
        {
            var container = s_probeContainer ??= new InkRecognizerContainer();
            var all = container.GetRecognizers();
            PinLoadedInkingModules();
            for (int i = 0; i < all.Count; i++) names.Add(all[i].Name);
        }
        catch (Exception e) { CrashLog.Write(e); } // none installed
        var arr = names.ToArray();
        Volatile.Write(ref s_languages, arr);
        return arr;
    }

    /// <summary>A line of writing: its strokes as points, and what its words say with the strokes of each.</summary>
    public sealed record Line(Vector2[][] Ink, List<(string Text, int[] Strokes)> Words)
    {
        public string Text => string.Join(' ', Words.Select(w => w.Text));
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LanguagePatience = TimeSpan.FromSeconds(3);
    private const int Tries = 3;

    /// <summary>The letter model knows the letters of English, so the other languages are read by Windows alone.</summary>
    public static bool KnowsLetters(string? language) =>
        language?.Contains("English", StringComparison.OrdinalIgnoreCase)
        ?? (System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en" || Languages() is { Count: > 0 } all && all.TrueForAll(l => l.Contains("English", StringComparison.OrdinalIgnoreCase)));

    /// <param name="onlyWriting">Everything given is writing (it was picked by hand), so nothing is taken for a drawing.</param>
    public static async Task<List<InkWord>> ReadAsync(IReadOnlyList<Stroke> strokes, string? language, bool onlyWriting, CancellationToken ct = default)
    {
        var words = new List<InkWord>();
        var lines = await ReadLinesAsync(strokes, language, onlyWriting, ct).ConfigureAwait(false);
        for (int l = 0; l < lines.Count; l++)
            foreach (var (text, parts) in lines[l].Words)
            {
                Vector2 min = new(float.MaxValue), max = new(float.MinValue);
                foreach (int i in parts) { var (a, b) = LetterImage.Box(lines[l].Ink[i]); min = Vector2.Min(min, a); max = Vector2.Max(max, b); }
                if (!string.IsNullOrWhiteSpace(text) && max.X >= min.X) words.Add(new InkWord(text.Trim(), new RectF(min.X, min.Y, max.X, max.Y), l));
            }
        return words;
    }

    public static async Task<List<Line>> ReadLinesAsync(IReadOnlyList<Stroke> strokes, string? language, bool onlyWriting, CancellationToken ct = default)
    {
        var ink = new List<Vector2[]>();
        foreach (var s in strokes)
        {
            if (s.IsBackground || s.IsTape || s.PointCount == 0) continue;
            var p = s.Points;
            var points = new Vector2[p.Length];
            for (int i = 0; i < points.Length; i++) points[i] = new Vector2(p[i].X, p[i].Y);
            ink.Add(points);
        }
        if (ink.Count == 0) return new();

        // The analyzer finds the lines, a recognizer reads them: the analyzer only knows the language of Windows, and its
        // words can't be read in the AOT build (nothing there knows the type of a node).
        var found = LineMender.Mend(ink, await AskWindows(() => FindLinesAsync(ink, onlyWriting, ct), ct).ConfigureAwait(false));
        var read = new List<(Vector2[][] Ink, List<ReadWord> Words)>();
        foreach (var line in found)
        {
            ct.ThrowIfCancellationRequested();
            var points = line.Select(i => ink[i]).ToArray();
            read.Add((points, await AskWindows(() => ReadLineAsync(points, language, ct), ct).ConfigureAwait(false)));
        }

        if (!KnowsLetters(language)) return read.Select(r => new Line(r.Ink, r.Words.Select(w => (w.Candidates[0], w.Strokes)).ToList())).ToList();
        using var dictionary = Platform.SpellCheck.Open("en-US") ?? Platform.SpellCheck.Open("en-GB");
        var reader = new LineReader(LetterNet.Shared, w => OwnWriting.Knows(w) || dictionary?.Knows(w) == true, OwnWriting.Letters);
        foreach (var r in read) reader.Observe(r.Ink, r.Words);
        return read.Select(r => new Line(r.Ink, reader.Read(r.Ink, r.Words))).ToList();
    }

    /// <summary>
    /// Asks Windows' handwriting for one thing at a time. Windows now and then never answers: then the gate is opened again, or
    /// nothing could be read until the next start, and asking again with new objects helps. The wait for the gate doesn't count.
    /// </summary>
    private static async Task<T> AskWindows<T>(Func<Task<T>> ask, CancellationToken ct)
    {
        for (int i = 1; ; i++)
        {
            await s_winInkGate.WaitAsync(ct).ConfigureAwait(false);
            // On a worker of its own: Windows can also hang before it returns something to wait for.
            var asked = Task.Run(ask, CancellationToken.None);
            try
            {
                // Not given up on when canceled: "ask" cancels Windows itself, and the next one must not start beside it.
                return await asked.WaitAsync(Patience, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!asked.IsFaulted)
            {
                _ = asked.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // may still fail, unheard
                ct.ThrowIfCancellationRequested();
                if (i >= Tries) throw;
            }
            finally { s_winInkGate.Release(); }
        }
    }

    private static async Task<List<IReadOnlyList<int>>> FindLinesAsync(List<Vector2[]> ink, bool onlyWriting, CancellationToken ct)
    {
        var builder = new InkStrokeBuilder();
        var analyzer = new InkAnalyzer();
        var index = new Dictionary<uint, int>();
        for (int i = 0; i < ink.Count; i++)
        {
            var s = builder.CreateStrokeFromInkPoints(Thin(ink[i]), Matrix3x2.Identity);
            index[s.Id] = i;
            analyzer.AddDataForStroke(s);
            if (onlyWriting) analyzer.SetStrokeDataKind(s.Id, InkAnalysisStrokeKind.Writing);
        }
        await analyzer.AnalyzeAsync().AsTask(ct).ConfigureAwait(false);
        PinLoadedInkingModules();
        var lines = new List<IReadOnlyList<int>>();
        var nodes = analyzer.AnalysisRoot.FindNodes(InkAnalysisNodeKind.Line);
        for (int l = 0; l < nodes.Count; l++)
        {
            var ids = nodes[l].GetStrokeIds();
            var line = new List<int>();
            for (int i = 0; i < ids.Count; i++) if (index.TryGetValue(ids[i], out int at)) line.Add(at);
            lines.Add(line);
        }
        return lines;
    }

    private static async Task<List<ReadWord>> ReadLineAsync(Vector2[][] ink, string? language, CancellationToken ct)
    {
        // A new recognizer for every line, because it refuses to read a second time.
        var chosen = (language is null ? null : Choose(language)) ?? new InkRecognizerContainer();
        var builder = new InkStrokeBuilder();
        var container = new InkStrokeContainer();
        foreach (var s in ink) container.AddStroke(builder.CreateStrokeFromInkPoints(Thin(s), Matrix3x2.Identity));
        var index = new Dictionary<uint, int>();
        var all = container.GetStrokes();
        for (int i = 0; i < all.Count; i++) index[all[i].Id] = i;
        var words = new List<ReadWord>();
        var read = await chosen.RecognizeAsync(container, InkRecognitionTarget.All).AsTask(ct).ConfigureAwait(false);
        PinLoadedInkingModules();
        for (int w = 0; w < read.Count; w++)
        {
            var texts = read[w].GetTextCandidates();
            var candidates = new List<string>();
            for (int i = 0; i < texts.Count; i++) if (!string.IsNullOrWhiteSpace(texts[i])) candidates.Add(texts[i]);
            var strokes = read[w].GetStrokes();
            var parts = new List<int>();
            for (int i = 0; i < strokes.Count; i++) if (index.TryGetValue(strokes[i].Id, out int at)) parts.Add(at);
            if (candidates.Count > 0 && parts.Count > 0) words.Add(new ReadWord(parts.ToArray(), candidates.ToArray()));
        }
        return words;
    }

    private static InkRecognizerContainer? Choose(string language)
    {
        var c = new InkRecognizerContainer();
        var all = c.GetRecognizers();
        for (int i = 0; i < all.Count; i++)
            if (all[i].Name == language) { c.SetDefaultRecognizer(all[i]); return c; }
        return null; // its language pack was removed
    }

    /// <summary>A pen reports far more points than reading needs.</summary>
    private static List<Windows.UI.Input.Inking.InkPoint> Thin(Vector2[] p)
    {
        var list = new List<Windows.UI.Input.Inking.InkPoint>(Math.Min(p.Length, 256));
        var last = new Vector2(float.MinValue, 0);
        for (int i = 0; i < p.Length; i++)
        {
            if (i > 0 && i < p.Length - 1 && Vector2.DistanceSquared(p[i], last) < 0.6f) continue;
            last = p[i];
            list.Add(new(new Windows.Foundation.Point(last.X, last.Y), 0.5f));
        }
        return list;
    }
}
