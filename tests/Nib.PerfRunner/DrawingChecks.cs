using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Nib.Core.Diagnostics;
using Nib.Core.Ink;
using Nib.Core.Model;
using Nib.Core.Serialization;
using Nib.Storage;

namespace Nib.PerfRunner;

/// <summary>
/// <c>--drawing</c>: draws with an emulated pen and emulated fingers in the real app, closes it, and compares what Nib
/// saved with what was drawn: shape and size of the strokes, every nib, both erasers, the fill bucket, two- and three-finger
/// taps, and drawing after a pan and a zoom.
/// </summary>
internal static class DrawingChecks
{
    /// <param name="smoothing">Line smoothing for every pen, or null for Nib's own (which rounds off quick wiggles on purpose).</param>
    public static void WriteSettings(string data, ThemeMode theme, float? smoothing = null, bool fingerDraws = false, LowLatencyMode lowLatency = LowLatencyMode.Off)
    {
        var s = new AppSettings { Theme = theme, TouchDraws = fingerDraws, LowLatencyMode = lowLatency };
        if (smoothing is { } v)
        {
            for (int i = 0; i < s.Pens.Count; i++) s.Pens[i] = s.Pens[i] with { Stabilizer = v };
            s.Highlighter = s.Highlighter with { Stabilizer = v };
        }
        File.WriteAllText(Path.Combine(data, "settings.json"), NibJson.Serialize(s));
    }

    private static int s_failed;
    private static void Check(string what, bool ok, string detail)
    {
        if (detail.EndsWith("not run")) return;
        if (!ok) s_failed++;
        Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {what}: {detail}");
    }

    public static int Run(string app, string outDir, ThemeMode theme, string? only, LowLatencyMode lowLatency, Func<string, string, string, Action<IntPtr, JsonElement>?, PerfMeasurements> runApp)
    {
        (List<Stroke> Strokes, string Crash) Session(string name, Action<Action<string>, int, int, int, int> draw, float? smoothing = null, bool fingerDraws = false)
        {
            if (only is not null && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) return (new List<Stroke>(), "not run");
            string data = Path.Combine(outDir, "drawing-" + name);
            if (Directory.Exists(data)) Directory.Delete(data, true);
            Directory.CreateDirectory(data);
            WriteSettings(data, theme, smoothing, fingerDraws, lowLatency);
            string folder = Path.Combine(outDir, "drawing-run-" + name), failure = "";
            void Tool(string t) { File.WriteAllText(Path.Combine(folder, "tool.tmp"), t); File.Move(Path.Combine(folder, "tool.tmp"), Path.Combine(folder, "tool"), true); Thread.Sleep(600); }
            try
            {
                runApp(app, data, folder, (_, s) => draw(Tool, s.GetProperty("x").GetInt32(), s.GetProperty("y").GetInt32(), s.GetProperty("width").GetInt32(), s.GetProperty("height").GetInt32()));
            }
            catch (InvalidOperationException e) when (e.Message.Contains("exited")) { failure = e.Message; }
            var strokes = new List<Stroke>();
            using (var store = new NoteStore(Path.Combine(data, "notebooks.db")))
                foreach (var nb in store.ListNotebooks())
                foreach (var sec in store.ListSections(nb.Id))
                foreach (var p in store.ListPages(sec.Id))
                    if (store.LoadPage(p.Id) is { } page) strokes.AddRange(page.Strokes);
            return (strokes.OrderBy(s => s.Z).ToList(), failure);
        }

        static (int, int)[] Line(int x0, int y0, int x1, int y1, int n) =>
            Enumerable.Range(0, n + 1).Select(i => (x0 + (x1 - x0) * i / n, y0 + (y1 - y0) * i / n)).ToArray();
        static (int, int)[] Circle(int cx, int cy, int r, int n) =>
            Enumerable.Range(0, n + 1).Select(i => ((int)Math.Round(cx + r * Math.Cos(i * 2 * Math.PI / n)), (int)Math.Round(cy + r * Math.Sin(i * 2 * Math.PI / n)))).ToArray();

        (int X, int Y)[] Row(int x, int y, int w, int h, int i) => Line(x + w / 4, y + h / 4 + i * h / 10, x + w * 3 / 4, y + h / 4 + i * h / 10, 60);

        Console.WriteLine($"Every nib ({theme})");
        string[] nibs = { "pen:Ballpoint", "pen:Fountain", "pen:Pencil", "pen:Brush", "pen:Calligraphy", "pen:Marker", "pen:Watercolor", "highlighter" };
        var paths = new List<(int X, int Y)[]>();
        var (drawn, crash) = Session("nibs", (tool, x, y, w, h) =>
        {
            for (int i = 0; i < nibs.Length; i++)
            {
                tool(nibs[i]);
                int cy = y + h / 4 + i * h / 14;
                var path = Enumerable.Range(0, 101).Select(k => (x + w / 4 + k * w / 2 / 100, cy + (int)(Math.Sin(k * 0.19) * 20))).ToArray();
                paths.Add(path);
                Injection.PenPath(path);
            }
        }, smoothing: 0);
        Check("Nib stays open", crash.Length == 0, crash.Length == 0 ? "yes" : crash);
        Check("strokes saved", only is not null && drawn.Count == 0 && crash.Length > 0 || drawn.Count == nibs.Length, $"{drawn.Count} of {nibs.Length}");
        // Even with smoothing at 0 Nib filters pen jitter a little, which trails a wiggle this fast by about 3 px.
        // One scale and offset for all strokes: what is left over is where the ink went somewhere the pen did not.
        if (drawn.Count == paths.Count && drawn.Count > 1)
        {
            float scale = drawn.Average(s => (s.Points[^1].X - s.Points[0].X)) / (paths[0][^1].X - paths[0][0].X);
            float ox = drawn[0].Points[0].X - paths[0][0].X * scale, oy = drawn[0].Points[0].Y - paths[0][0].Y * scale;
            for (int i = 0; i < drawn.Count; i++)
            {
                double worst = 0;
                foreach (var p in paths[i])
                {
                    double px = p.X * scale + ox, py = p.Y * scale + oy;
                    worst = Math.Max(worst, DistanceTo(drawn[i], px, py) / scale);
                }
                var kind = drawn[i].Kind;
                string want = nibs[i] == "highlighter" ? "Highlighter" : nibs[i][4..];
                Check(want, kind.ToString() == want && worst <= 5, $"{kind}, ink within {worst:0.0} px of the pen, {drawn[i].Points.Length} points");
            }
        }

        Console.WriteLine("Pen put down after a pause (the touchpad has the page by then), by how long it hovers first");
        foreach (int hover in new[] { 4, 12, 24, 48, 120 })
        {
            const int strokes = 8;
            var (s, c) = Session("hover", (tool, x, y, w, h) =>
            {
                for (int i = 0; i < strokes; i++)
                {
                    Injection.PenPath(Line(x + w / 4, y + h / 5 + i * h / 14, x + w * 3 / 4, y + h / 5 + i * h / 14, 60), hoverMs: hover);
                    Thread.Sleep(600);
                }
            });
            Check($"{hover} ms", s.Count == strokes && s.All(k => k.Points.Length > 20) && c.Length == 0, $"{s.Count} of {strokes} strokes kept {c}");
        }

        Console.WriteLine("Erasers, undo and redo by finger taps");
        foreach (var (name, steps, expect) in new (string, Action<Action<string>, int, int, int, int>, Func<List<Stroke>, bool>)[]
        {
            ("a finger tap still works after a quickly placed pen", (t, x, y, w, h) =>
            {
                Injection.PenPath(Row(x, y, w, h, 4), hoverMs: 4);
                Thread.Sleep(900);
                Injection.Tap(x + w / 2, y + h * 9 / 10, 2);
                Injection.Tap(x + w / 2, y + h * 9 / 10, 2);
            }, s => s.Count == 3),
            ("two-finger tap undoes one stroke", (t, x, y, w, h) => Injection.Tap(x + w / 2, y + h * 4 / 5, 2), s => s.Count == 3),
            ("three-finger tap brings it back", (t, x, y, w, h) => { Injection.Tap(x + w / 2, y + h * 4 / 5, 2); Injection.Tap(x + w / 2, y + h * 4 / 5, 3); }, s => s.Count == 4),
            ("stroke eraser removes the stroke it crosses", (t, x, y, w, h) => { t("eraser:stroke"); Injection.PenPath(Line(x + w / 2, y + h / 4 - 25, x + w / 2, y + h / 4 + 25, 20)); }, s => s.Count == 3),
            ("pixel eraser cuts a stroke in two", (t, x, y, w, h) => { t("eraser:pixel"); Injection.PenPath(Line(x + w / 2, y + h / 4 - 25, x + w / 2, y + h / 4 + 25, 20)); }, s => s.Count == 5),
        })
        {
            var (s, c) = Session("edit", (tool, x, y, w, h) =>
            {
                tool("pen:Ballpoint");
                for (int i = 0; i < 4; i++) Injection.PenPath(Row(x, y, w, h, i));
                Thread.Sleep(700); // past the palm rejection that follows the pen
                steps(tool, x, y, w, h);
            });
            if (name.StartsWith("three") && c.Length == 0 && s.Count == 3 && WindowsTakesThreeFingers()) Console.WriteLine($"  skip {name}: Windows keeps three-finger touches for itself here");
            else Check(name, c.Length == 0 && expect(s), $"{s.Count} strokes{(c.Length > 0 ? ", " + c : "")}");
        }

        Console.WriteLine("Eraser with the pen and with a finger");
        foreach (bool finger in new[] { false, true })
        {
            double scale = 1, halfWidth = 1;
            string who = finger ? "finger" : "pen";
            void Sweep((int, int)[] path) { if (finger) Injection.FingerPath(path); else Injection.PenPath(path); }
            (List<Stroke>, string) Erase(Action<Action<string>, int, int, int, int> erase) => Session("eraser", (tool, x, y, w, h) =>
            {
                tool("pen:Ballpoint");
                for (int i = 0; i < 4; i++) Injection.PenPath(Row(x, y, w, h, i));
                Thread.Sleep(900);
                scale = Keys.GetDpiForWindow(Injection.Target) / 96.0;
                halfWidth = w / 2;
                erase(tool, x, y, w, h);
            }, smoothing: 0, fingerDraws: finger);

            var (s, c) = Erase((t, x, y, w, h) => { t("eraser:stroke"); Sweep(Line(x + w / 2, y + h / 4 - 30, x + w / 2, y + h / 4 + h / 10 + 20, 30)); });
            Check($"{who}, whole strokes: crossing two lines removes both", s.Count == 2 && c.Length == 0, $"{s.Count} strokes {c}");

            (s, c) = Erase((t, x, y, w, h) => { t("eraser:pixel"); Sweep(Line(x + w / 2, y + h / 4 - 30, x + w / 2, y + h / 4 + 30, 30)); });
            var halves = s.OrderBy(k => k.Bounds.Top).Take(2).OrderBy(k => k.Bounds.Left).ToArray();
            if (s.Count != 5) Check($"{who}, partial: cuts one line in two", false, $"{s.Count} strokes {c}");
            else
            {
                // The eraser is 14 DIPs on the screen; the line is half the page panel wide there.
                double size = 14 * scale / halfWidth * (halves[1].Points.ToArray().Max(p => p.X) - halves[0].Points.ToArray().Min(p => p.X));
                double left = halves[0].Points.ToArray().Max(p => p.X), right = halves[1].Points.ToArray().Min(p => p.X), mid = (halves[0].Points.ToArray().Min(p => p.X) + halves[1].Points.ToArray().Max(p => p.X)) / 2;
                Check($"{who}, partial: the cut is where the eraser was", Math.Abs((left + right) / 2 - mid) < 2 && Math.Abs(right - left - size) < 1, $"gap {right - left:0.0} wide for an eraser of {size:0.0}, {Math.Abs((left + right) / 2 - mid):0.0} off centre");
            }

            (s, c) = Erase((t, x, y, w, h) => { t("eraser:stroke"); Sweep(Line(x + w / 2, y + h / 4 - 30, x + w / 2, y + h / 4 + h / 10 + 20, 30)); Thread.Sleep(900); Injection.Tap(x + w / 2, y + h * 4 / 5, 2); });
            Check($"{who}: one undo brings back everything one sweep erased", s.Count == 4 && c.Length == 0, $"{s.Count} strokes {c}");

            // A quick round scrub over 12 short marks on a ring, with one mark inside the ring that it must not reach.
            (s, c) = Session("eraser", (tool, x, y, w, h) =>
            {
                tool("pen:Ballpoint");
                int cx = x + w / 2, cy = y + h / 2, r = Math.Min(w, h) / 5;
                for (int i = 0; i < 12; i++)
                {
                    double a = i * Math.PI / 6 + 0.2;
                    int px = cx + (int)(r * Math.Cos(a)), py = cy + (int)(r * Math.Sin(a));
                    Injection.PenPath(Line(px - 3, py, px + 3, py, 8), hoverMs: 40);
                }
                Injection.PenPath(Line(cx - 5, cy, cx + 5, cy, 8));
                tool("eraser:stroke");
                Thread.Sleep(500);
                var ring = Circle(cx, cy, r, 30);
                if (finger) Injection.FingerPath(ring, 4); else Injection.PenPath(ring);
            }, fingerDraws: finger);
            Check($"{who}: a quick round sweep erases all it passes over", s.Count == 1 && c.Length == 0, $"{s.Count - 1} of 12 marks missed {c}");
        }
        {
            var (s, c) = Session("eraser", (tool, x, y, w, h) =>
            {
                tool("pen:Ballpoint");
                for (int i = 0; i < 4; i++) Injection.PenPath(Row(x, y, w, h, i));
                Injection.PenPath(Line(x + w / 2, y + h / 4 - 30, x + w / 2, y + h / 4 + 30, 30), tail: true);
                Injection.PenPath(Line(x + w / 2, y + h / 4 + h / 10 - 30, x + w / 2, y + h / 4 + h / 10 + 30, 30), barrel: true);
                Injection.PenPath(Row(x, y, w, h, 4)); // and the pen writes again afterwards
            });
            Check("the pen's eraser end and side button erase, then it writes again", s.Count == 3 && c.Length == 0, $"{s.Count} strokes {c}");

            (s, c) = Session("eraser", (tool, x, y, w, h) =>
            {
                tool("pen:Ballpoint");
                for (int i = 0; i < 4; i++) Injection.PenPath(Row(x, y, w, h, i));
                tool("eraser:stroke");
                Thread.Sleep(500);
                Injection.TwoFingerPan(x + w / 2, y + h * 7 / 10, -h / 2, 40);
                Thread.Sleep(900);
            }, fingerDraws: true);
            Check("two fingers scroll without erasing while a finger can erase", s.Count == 4 && c.Length == 0, $"{s.Count} of 4 strokes left {c}");
        }

        Console.WriteLine("Fill bucket");
        {
            int r0 = 0;
            var (s, c) = Session("fill", (tool, x, y, w, h) =>
            {
                tool("pen:Ballpoint");
                int r = r0 = Math.Min(w, h) / 5;
                Injection.PenPath(Circle(x + w / 2, y + h / 2, r, 140));
                tool("fill");
                Injection.PenPath(new[] { (x + w / 2, y + h / 2), (x + w / 2, y + h / 2), (x + w / 2, y + h / 2) });
                Thread.Sleep(600);
            });
            var fill = s.FirstOrDefault(k => k.Flags.HasFlag(StrokeFlags.Fill));
            var ring = s.FirstOrDefault(k => !k.Flags.HasFlag(StrokeFlags.Fill));
            bool ok = fill is not null && ring is not null && Math.Abs(fill.Bounds.Width / ring.Bounds.Width - 1) < 0.06 && Math.Abs(fill.Bounds.Height / ring.Bounds.Height - 1) < 0.06;
            Check("a circle fills to its line", ok && c.Length == 0, fill is null ? $"no fill among {s.Count} strokes {c}" : $"fill {fill.Bounds.Width:0}x{fill.Bounds.Height:0}, circle {ring!.Bounds.Width:0}x{ring.Bounds.Height:0}");
        }

        Console.WriteLine("Touch");
        {
            var (s, c) = Session("touch", (tool, x, y, w, h) =>
            {
                tool("pen:Ballpoint");
                var at = Circle(x + w / 2, y + h / 3, 60, 80);
                Injection.PenPath(at);
                Thread.Sleep(700);
                Injection.TwoFingerPan(x + w / 2, y + h * 3 / 4, -h / 4, 40);
                Thread.Sleep(1500);
                Injection.PenPath(at); // the same place on the glass, further down the page
                Thread.Sleep(700);
                Injection.Pinch(x + w / 2, y + h / 2, 200, 400, 50);
                Thread.Sleep(1200);
                Injection.PenPath(at); // zoomed in: the same size on the glass is smaller on the page
            });
            Check("fingers leave no ink", s.Count == 3 && c.Length == 0, $"{s.Count} strokes from 3 drawn {c}");
            if (s.Count == 3)
            {
                Check("after a pan the ink lands further down", s[1].Bounds.Top - s[0].Bounds.Top > 20 && Math.Abs(s[1].Bounds.Width - s[0].Bounds.Width) < 1.5, $"{s[1].Bounds.Top - s[0].Bounds.Top:0} units lower, size {s[0].Bounds.Width:0.0} and {s[1].Bounds.Width:0.0}");
                double zoom = s[1].Bounds.Width / s[2].Bounds.Width;
                Check("after a pinch the ink follows the zoom", zoom is > 1.5 and < 2.4, $"zoomed {zoom:0.00}x by fingers moved 2x apart");
            }
        }
        Console.WriteLine(s_failed == 0 ? "All drawing checks passed." : $"{s_failed} drawing checks FAILED.");
        return s_failed == 0 ? 0 : 1;
    }

    /// <summary>Windows 11's "Three- and four-finger touch gestures" (on unless turned off): then apps never see a third finger.</summary>
    private static bool WindowsTakesThreeFingers()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
        return key?.GetValue("TouchGestureSetting") is not int v || v != 0;
    }

    private static double DistanceTo(Stroke s, double x, double y)
    {
        double best = double.MaxValue;
        var p = s.Points;
        for (int i = 0; i + 1 < p.Length; i++)
        {
            double ax = p[i].X, ay = p[i].Y, dx = p[i + 1].X - ax, dy = p[i + 1].Y - ay, len = dx * dx + dy * dy;
            double t = len > 0 ? Math.Clamp(((x - ax) * dx + (y - ay) * dy) / len, 0, 1) : 0;
            double ex = ax + t * dx - x, ey = ay + t * dy - y;
            best = Math.Min(best, ex * ex + ey * ey);
        }
        return Math.Sqrt(best);
    }
}
