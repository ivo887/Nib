using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Nib.Core.Diagnostics;

namespace Nib.PerfRunner;

/// <summary>
/// --frames: frame times and hitches while writing, erasing, scrolling, zooming, filling and switching pages with emulated pen and
/// touch, on a copy of a real data folder. Nib logs every frame together with the display refresh that showed it
/// (frames.csv), so a hitch here is a picture that really stayed on screen too long, not an estimate from the app's own clock.
/// Every hitch is written to hitches.csv with the frame's cost and what was going on.
/// </summary>
internal static class FrameChecks
{
    private static readonly double Tick = 1000.0 / Stopwatch.Frequency;

    private sealed record Frame(long Start, long Drawn, long Presented, double InputAge, int Activity, int Gc, uint Id, uint ShownId, uint Refresh, long Sync);

    private static readonly string[] Steps =
    {
        "pen:Ballpoint", "pen after a pause", "quick strokes", "pen:Pencil", "pen:Brush", "highlighter", "eraser:stroke", "eraser:pixel", "finger drawing",
        "slow scroll", "flings", "mouse wheel", "touchpad scroll", "touchpad flicks", "touchpad pinch", "zoom", "fill", "page switch",
        "second page: touchpad", "second page: flicks", "second page: fingers", "second page: pen",
    };

    /// <summary>--vsync: the frame rate modes above the display's rate wait for it.</summary>
    public static bool VerticalSync;

    public static int Run(string app, string outDir, string notes, string? only, int rounds, bool maximize, Nib.Core.Model.LowLatencyMode lowLatency, Func<string, string, string, Action<IntPtr, JsonElement>?, PerfMeasurements> runApp)
    {
        var csv = new StringBuilder("step,round,atMs,shownForMs,missedRefreshes,frameMs,drawMs,presentMs,activity,tiles,gc,uiStallMs,inputGapMs" + Environment.NewLine);
        Console.WriteLine($"Low-latency mode: {lowLatency}");
        Console.WriteLine($"{"Step",-20} {"frames",6} {"fps",5} {"frame work p50/p95/p99/max ms",-30} {"> 8 ms",6}  {"hitches",7} {"longest",8} {"hitch ms/s",10} {"missed",7}  {"input>screen p50/p95/max",-24}");
        foreach (var step in Steps)
        {
            if (only is not null && !step.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
            var work = new List<double>(); var shownAge = new List<double>(); var activeFps = new List<double>();
            int hitches = 0, missed = 0, refreshes = 0; double longest = 0, hitchMs = 0, activeMs = 0; string? failed = null;
            for (int round = 0; round < rounds; round++)
            {
                string data = Path.Combine(outDir, "framedata");
                if (Directory.Exists(data)) Directory.Delete(data, true);
                Directory.CreateDirectory(data);
                foreach (var file in Directory.GetFiles(notes)) File.Copy(file, Path.Combine(data, Path.GetFileName(file)));
                string sf = Path.Combine(data, "settings.json");
                var node = File.Exists(sf)
                    ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(sf))!.AsObject()
                    : new System.Text.Json.Nodes.JsonObject();
                string llKey = node.FirstOrDefault(p => p.Key.Equals("lowLatencyMode", StringComparison.OrdinalIgnoreCase)).Key ?? "LowLatencyMode";
                node[llKey] = lowLatency.ToString();
                string vsKey = node.FirstOrDefault(p => p.Key.Equals("verticalSync", StringComparison.OrdinalIgnoreCase)).Key ?? "VerticalSync";
                node[vsKey] = VerticalSync;
                if (step == "finger drawing")
                {
                    string key = node.FirstOrDefault(p => p.Key.Equals("fingerDraws", StringComparison.OrdinalIgnoreCase)).Key ?? "FingerDraws";
                    node[key] = true;
                }
                File.WriteAllText(sf, node.ToJsonString());
                string folder = Path.Combine(outDir, "frames-" + step.Replace(':', '-').Replace(' ', '-') + (round > 0 ? "-" + round : ""));
                Injection.Sent.Clear();
                try { runApp(app, data, folder, (hwnd, s) => Drive(step, folder, maximize ? Keys.Maximize(hwnd, s) : s)); }
                catch (InvalidOperationException e)
                {
                    failed = e.Message;
                    if (!e.Message.Contains("exited")) { Console.Error.WriteLine(e.Message); return 2; }
                    if (!File.Exists(Path.Combine(folder, "frames.csv"))) continue;
                }
                Analyse(step, round, folder, csv, work, shownAge, activeFps, ref hitches, ref missed, ref refreshes, ref longest, ref hitchMs, ref activeMs);
            }
            if (work.Count == 0) { Console.WriteLine($"{step,-20} FAILED: {failed}"); continue; }
            string P(List<double> l, params double[] ps) => l.Count == 0 ? "-" : string.Join("/", ps.Select(p => PerfVerdict.Percentile(l, p).ToString("0.0", CultureInfo.InvariantCulture)));
            string fpsText = activeFps.Count == 0 ? "-" : activeFps.Average().ToString("0", CultureInfo.InvariantCulture);
            Console.WriteLine($"{step,-20} {work.Count,6} {fpsText,5} {P(work, 50, 95, 99, 100),-30} {work.Count(w => w > 8),6}  {hitches,7} {longest,8:0.0} {(activeMs > 0 ? hitchMs / activeMs * 1000 : 0),10:0.0} {100.0 * missed / Math.Max(1, refreshes),6:0.0}%  {P(shownAge, 50, 95, 100),-24}{(failed is null ? "" : "  " + failed)}");
        }
        File.WriteAllText(Path.Combine(outDir, "hitches.csv"), csv.ToString());
        return 0;
    }

    private static void Drive(string step, string folder, JsonElement s)
    {
        int x = s.GetProperty("x").GetInt32(), y = s.GetProperty("y").GetInt32(), w = s.GetProperty("width").GetInt32(), h = s.GetProperty("height").GetInt32();
        Thread.Sleep(700);
        bool second = step.StartsWith("second page"), tool = !second && step.Contains(':') || step is "highlighter" or "fill";
        // Moved into place in one go, so that Nib never finds it half written.
        File.WriteAllText(Path.Combine(folder, "tool.tmp"), tool ? step : second ? "two pages" : "pen:Ballpoint");
        File.Move(Path.Combine(folder, "tool.tmp"), Path.Combine(folder, "tool"));
        Thread.Sleep(400);
        if (second) { Thread.Sleep(1200); x += w * 5 / 8; w /= 4; }
        switch (step)
        {
            case "second page: touchpad":
                for (int i = 0; i < 5; i++) { Injection.TouchpadSwipe(x + w / 2, y + h / 2, i % 2 == 0 ? -5000 : 5000, 140); Thread.Sleep(900); }
                break;
            case "second page: flicks":
                for (int i = 0; i < 10; i++) { Injection.TouchpadSwipe(x + w / 2, y + h / 2, i % 10 < 5 ? -3500 : 3500, 14); Thread.Sleep(i % 2 == 0 ? 250 : 1100); }
                break;
            case "second page: fingers":
                for (int i = 0; i < 4; i++) { Injection.TwoFingerPan(x + w / 2, i % 2 == 0 ? y + h * 4 / 5 : y + h / 5, i % 2 == 0 ? -h * 3 / 5 : h * 3 / 5, 150); Thread.Sleep(700); }
                break;
            case "finger drawing":
                for (int i = 0; i < 8; i++)
                    Injection.FingerPath(Enumerable.Range(0, 70).Select(k => (x + w / 5 + k * w * 3 / 5 / 70, y + 90 + i * (h - 200) / 8 + (int)(Math.Sin(k * 0.3) * 16))).ToArray());
                break;
            case "pen after a pause":
                for (int i = 0; i < 3; i++) { Injection.PenStroke(x + w / 8, y + 80 + i * (h - 160) / 6, w * 3 / 4, 120, 0, hoverMs: 80); Thread.Sleep(4000); }
                break;
            case "quick strokes": // short strokes with the pen out of range for a moment between them: not one may get lost
                for (int i = 0; i < 90; i++) Injection.PenStroke(x + w / 8 + i % 3 * w / 4, y + 80 + i / 3 * (h - 160) / 30, w / 5, 30 + i % 7, 0);
                break;
            case "slow scroll":
                for (int i = 0; i < 4; i++) { Injection.TwoFingerPan(x + w / 2, i % 2 == 0 ? y + h * 4 / 5 : y + h / 5, i % 2 == 0 ? -h * 3 / 5 : h * 3 / 5, 150); Thread.Sleep(350); }
                break;
            case "flings":
                for (int i = 0; i < 10; i++) { bool up = i % 10 < 5; Injection.TwoFingerPan(x + w / 2, up ? y + h * 3 / 4 : y + h / 4, up ? -h / 2 : h / 2, 14); Thread.Sleep(650); }
                break;
            case "touchpad scroll":
                for (int i = 0; i < 5; i++) { Injection.TouchpadSwipe(x + w / 2, y + h / 2, i % 2 == 0 ? -5000 : 5000, 140); Thread.Sleep(900); }
                break;
            case "touchpad flicks":
                for (int i = 0; i < 10; i++) { Injection.TouchpadSwipe(x + w / 2, y + h / 2, i % 10 < 5 ? -3500 : 3500, 14); Thread.Sleep(i % 2 == 0 ? 250 : 1100); }
                break;
            case "touchpad pinch":
                for (int i = 0; i < 8; i++) { Injection.TouchpadSwipe(x + w / 2, y + h / 2, 0, 70, i % 2 == 0 ? 2500 : -700); Thread.Sleep(700); }
                break;
            case "mouse wheel":
                for (int i = 0; i < 60; i++) { Keys.Wheel(x + w / 2, y + h / 2, i % 30 < 15 ? -120 : 120); Thread.Sleep(i % 15 == 14 ? 700 : 70); }
                break;
            case "zoom":
                for (int i = 0; i < 8; i++) { Injection.Pinch(x + w / 2, y + h / 2, i % 2 == 0 ? 160 : 560, i % 2 == 0 ? 560 : 160, 70); Thread.Sleep(450); }
                break;
            case "fill":
                void Use(string name) { File.WriteAllText(Path.Combine(folder, "tool.tmp"), name); File.Move(Path.Combine(folder, "tool.tmp"), Path.Combine(folder, "tool")); Thread.Sleep(400); }
                Use("pen:Ballpoint");
                for (int i = 0; i < 4; i++)
                    Injection.PenPath(Enumerable.Range(0, 70).Select(k => (x + w / 5 + i * w / 5 + (int)(Math.Cos(k * 0.0925) * h / 9), y + h / 2 + (int)(Math.Sin(k * 0.0925) * h / 9))).ToArray());
                Use("fill");
                for (int i = 0; i < 4; i++) { Injection.PenPath(new[] { (x + w / 5 + i % 4 * w / 5, y + h / 2) }); Thread.Sleep(150); }
                break;
            case "page switch":
                for (int i = 0; i < 4; i++) { Keys.Chord(Keys.VK_CONTROL, Keys.VK_N); Thread.Sleep(350); }
                for (int i = 0; i < 24; i++) { Keys.Chord(Keys.VK_CONTROL, i % 8 < 4 ? Keys.VK_PRIOR : Keys.VK_NEXT); Thread.Sleep(260); }
                break;
            default:
                for (int i = 0; i < 15; i++) Injection.PenStroke(x + w / 8, y + 80 + i * (h - 160) / 15, w * 3 / 4, 120, i % 2 == 0 ? 0 : 40, hoverMs: i == 0 ? 80 : 10);
                break;
        }
        Thread.Sleep(300);
    }

    private static void Analyse(string step, int round, string folder, StringBuilder csv, List<double> work, List<double> shownAge, List<double> activeFps,
        ref int hitches, ref int missed, ref int refreshes, ref double longest, ref double hitchMs, ref double activeMs)
    {
        var frames = File.ReadLines(Path.Combine(folder, "frames.csv")).Skip(1).Select(l => l.Split(',')).Select(c => new Frame(long.Parse(c[0]), long.Parse(c[1]), long.Parse(c[2]),
            double.Parse(c[3], CultureInfo.InvariantCulture), int.Parse(c[4]), int.Parse(c[5]) + int.Parse(c[6]) + int.Parse(c[7]), uint.Parse(c[8]), uint.Parse(c[9]), uint.Parse(c[10]), long.Parse(c[12]))).ToList();
        var stalls = File.ReadLines(Path.Combine(folder, "stalls.csv")).Skip(1).Select(l => l.Split(',')).Select(c => (Start: long.Parse(c[0]), Ms: double.Parse(c[1], CultureInfo.InvariantCulture))).ToList();
        var sent = Injection.Sent;
        if (sent.Count == 0 && step != "page switch") return;
        long from = sent.Count > 0 ? sent[0].At : frames.Count > 0 ? frames[0].Start : 0;

        // What each frame cost and effective active render rate (ignoring idle gaps > 60 ms).
        var activeIntervals = new List<double>();
        Frame? prevActive = null;
        foreach (var f in frames)
        {
            if (f.Start < from) continue;
            work.Add((f.Drawn - f.Start) * Tick);
            if (prevActive is { } p)
            {
                double gapMs = (f.Presented - p.Presented) * Tick;
                if (gapMs > 0.5 && gapMs < 60.0) activeIntervals.Add(gapMs);
            }
            prevActive = f;
        }
        if (activeIntervals.Count >= 4)
        {
            double medianGapMs = PerfVerdict.Percentile(activeIntervals, 50);
            if (medianGapMs > 0.5) activeFps.Add(1000.0 / medianGapMs);
        }

        // When each frame reached the screen, from what Windows reported afterwards.
        var shown = new SortedDictionary<uint, (uint Refresh, long Sync)>();
        foreach (var f in frames) if (f.ShownId != 0) shown.TryAdd(f.ShownId, (f.Refresh, f.Sync));
        var byId = new Dictionary<uint, Frame>();
        foreach (var f in frames) byId.TryAdd(f.Id, f);
        var order = shown.ToList();
        if (order.Count < 2) return;
        double period = order.Zip(order.Skip(1)).Where(p => p.Second.Value.Refresh == p.First.Value.Refresh + 1).Select(p => (p.Second.Value.Sync - p.First.Value.Sync) * Tick).DefaultIfEmpty(16.667).OrderBy(v => v).ToList() is { } q ? q[q.Count / 2] : 16.667;

        foreach (var (id, at) in order)
            if (byId.TryGetValue(id, out var f) && f.InputAge > 0 && f.Start >= from) shownAge.Add((at.Sync - f.Start) * Tick + f.InputAge);

        for (int i = 1; i < order.Count; i++)
        {
            var (idA, a) = order[i - 1]; var (idB, b) = order[i];
            if (!byId.TryGetValue(idA, out var fa) || !byId.TryGetValue(idB, out var fb) || fa.Start < from) continue;
            // Only while something moves: a finger or pen is down and reporting, or the page is still gliding.
            bool gliding = (fa.Activity & (8 | 16 | 32)) != 0 && (fb.Activity & 0xFF) != 0;
            // A glide that had ended, and new input that started the next one: a pause, not a hitch.
            if (gliding && sent.Any(e => e.At > fa.Start + (long)(100 / Tick) && e.At <= fb.Start)) gliding = false;
            long need = a.Sync; // input after this moment has to show up in a new picture
            int first = sent.FindIndex(e => e.At > need);
            bool moving = gliding || (first > 0 && sent[first].Moving && sent[first - 1].Moving && sent[first].At < need + (long)(period * 1.2 / Tick)
                && sent.Skip(first).TakeWhile(e => e.Moving).Any(e => e.At > need + (long)(period * 2 / Tick))); // not the last reports before lifting
            if (!moving) continue;
            int steps = (int)(b.Refresh - a.Refresh);
            // With Present(0) oversampling, multiple presents can occur in a single refresh; never let id deltas hide skipped refreshes.
            int late = steps <= 1 ? 0 : Math.Max(0, steps - Math.Min(steps - 1, Math.Max(1, (int)(idB - idA))));
            activeMs += steps * period; refreshes += steps;
            if (late <= 0) continue;
            double forMs = steps * period;
            hitches++; missed += late; hitchMs += late * period; longest = Math.Max(longest, forMs);
            double inputGap = 0;
            for (int k = Math.Max(1, sent.FindIndex(e => e.At > a.Sync)); k > 0 && k < sent.Count && sent[k - 1].At < b.Sync; k++) inputGap = Math.Max(inputGap, (sent[k].At - sent[k - 1].At) * Tick);
            double stall = stalls.Where(t => t.Start < b.Sync && t.Start + t.Ms / Tick > a.Sync).Select(t => t.Ms).DefaultIfEmpty(0).Max();
            csv.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{step},{round},{(a.Sync - from) * Tick:0},{forMs:0.0},{late},{(fb.Presented - fb.Start) * Tick:0.0},{(fb.Drawn - fb.Start) * Tick:0.0},{(fb.Presented - fb.Drawn) * Tick:0.0},{fb.Activity & ~64},{((fa.Activity | fb.Activity) & 64) / 64},{fb.Gc - fa.Gc},{stall:0.0},{inputGap:0.0}"));
        }
    }
}
