using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Nib.Core.Diagnostics;
using Nib.Core.Serialization;
using Nib.PerfRunner;

// Usage:
//   Nib.PerfRunner --app <path\to\Nib.exe> [--targets perf\perf-targets.json] [--out perf-results] [--label "Surface Go 3, battery saver"]
//
// Runs cold start, a pen / touch / page-switch / resize scenario, then warm start, and checks every
// target. Exit code 0 = all targets met, 1 = a target was missed, 2 = the run could not complete.

string? app = null, targets = null, outDir = "perf-results", label = Environment.MachineName;
bool tools = false, drawing = false, pen = false; string? penSettings = null; int closing = 0; string? notes = null; bool frames = false; int rounds = 1; bool maximize = false; string? only = null; int startup = 0; var theme = Nib.Core.Model.ThemeMode.System; var lowLatency = Nib.Core.Model.LowLatencyMode.Off;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--app": app = args[++i]; break;
        case "--targets": targets = args[++i]; break;
        case "--out": outDir = args[++i]; break;
        case "--label": label = args[++i]; break;
        case "--tools": tools = true; break;
        case "--drawing": drawing = true; break;
        case "--pen": pen = true; break;
        case "--settings": penSettings = args[++i]; break;
        case "--frames": frames = true; break;
        case "--maximize": maximize = true; break;
        case "--rounds": rounds = int.Parse(args[++i]); break;
        case "--notes": notes = args[++i]; break;
        case "--closing": closing = int.Parse(args[++i]); break;
        case "--theme": theme = Enum.Parse<Nib.Core.Model.ThemeMode>(args[++i], ignoreCase: true); break;
        case "--low-latency":
            lowLatency = args[++i].ToLowerInvariant() switch
            {
                "75" or "battery" or "batterysaver" or "batterysaver75" => Nib.Core.Model.LowLatencyMode.BatterySaver75,
                "150" or "fps150" => Nib.Core.Model.LowLatencyMode.Fps150,
                "200" or "fps200" => Nib.Core.Model.LowLatencyMode.Fps200,
                _ => Nib.Core.Model.LowLatencyMode.Off,
            };
            break;
        case "--hz": Environment.SetEnvironmentVariable("NIB_TEST_HZ", args[++i]); break; // frame rates as on such a display
        case "--vsync": FrameChecks.VerticalSync = true; break;
        case "--only": only = args[++i]; break;
        case "--startup": startup = int.Parse(args[++i]); break;
    }
}
if (app is null || !File.Exists(app))
{
    Console.Error.WriteLine("Pass --app <path to Nib.exe> (a Release build).");
    return 2;
}

var perfTargets = targets is not null && File.Exists(targets)
    ? JsonSerializer.Deserialize(File.ReadAllText(targets), NibJsonContext.Default.PerfTargets) ?? new PerfTargets()
    : new PerfTargets();

outDir = Path.GetFullPath(outDir);
Directory.CreateDirectory(outDir);
string data = Path.Combine(outDir, "data");
if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
Directory.CreateDirectory(data);

Injection.UseFineTimer();
if (startup > 0) return StartupChecks.Run(app, outDir, notes, startup, lowLatency);
if (frames && notes is not null) return FrameChecks.Run(app, outDir, notes, only, rounds, maximize, lowLatency, RunApp);
if (notes is not null) return OwnNotes(app, outDir, notes);
if (closing > 0) return CloseRepeatedly(app, outDir, closing, theme, lowLatency);
if (pen)
{
    try { return PenChecks.Run(app, outDir, penSettings, only, RunApp); }
    catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; }
    finally { Injection.Dispose(); }
}
if (tools || drawing)
{
    try { return drawing ? DrawingChecks.Run(app, outDir, theme, only, lowLatency, RunApp) : ProfileTools(app, outDir, only, theme, lowLatency); }
    catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; }
    finally { Injection.Dispose(); }
}
DrawingChecks.WriteSettings(data, theme, lowLatency: lowLatency);

try
{
    // 1. Cold start + full scenario.
    Console.WriteLine("Cold start + scenario…");
    var scenario = RunApp(app, data, Path.Combine(outDir, "cold"), drive: Drive);
    // 2. Warm start (same data, files now in the OS cache).
    Console.WriteLine("Warm start…");
    var warm = RunApp(app, data, Path.Combine(outDir, "warm"), drive: null);
    scenario.WarmStartMs = warm.ColdStartMs;
    scenario.Scenario = label;

    var report = PerfVerdict.Evaluate(scenario, perfTargets);
    report.Device = label;
    File.WriteAllText(Path.Combine(outDir, "report.json"), JsonSerializer.Serialize(report, NibJsonContext.Default.PerfReport));
    Console.WriteLine();
    Console.WriteLine($"{"Metric",-38} {"Value",10} {"Target",10}  Result");
    foreach (var m in report.Metrics)
        Console.WriteLine($"{m.Name,-38} {m.Value,10:0.0} {m.Target,10:0.0}  {(m.Pass ? "PASS" : "FAIL")} {m.Unit} {m.Note}");
    Console.WriteLine();
    Console.WriteLine(report.Pass ? "All targets met." : "TARGETS MISSED.");
    return report.Pass ? 0 : 1;
}
catch (Exception e)
{
    Console.Error.WriteLine(e);
    return 2;
}
finally
{
    Injection.Dispose();
}

static PerfMeasurements RunApp(string app, string data, string folder, Action<IntPtr, JsonElement>? drive)
{
    if (Directory.Exists(folder)) Directory.Delete(folder, true);
    Directory.CreateDirectory(folder);
    var psi = new ProcessStartInfo(app, $"--perf --perf-out \"{folder}\" --data \"{data}\"") { UseShellExecute = false };
    using var proc = Process.Start(psi)!;
    string ready = Path.Combine(folder, "ready.json");
    var sw = Stopwatch.StartNew();
    while (!File.Exists(ready))
    {
        if (proc.HasExited) throw new InvalidOperationException("Nib exited before becoming ready.");
        if (sw.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("Nib did not become ready within 30 s.");
        Thread.Sleep(10);
    }
    Thread.Sleep(50);
    var info = JsonDocument.Parse(File.ReadAllText(ready)).RootElement;
    var hwnd = new IntPtr(info.GetProperty("hwnd").GetInt64());
    bool front = Keys.Front(hwnd);
    Injection.Target = hwnd;
    if (!front && drive is not null)
    {
        File.WriteAllText(Path.Combine(folder, "done"), "");
        throw new InvalidOperationException("Nib could not take the foreground, so no input was sent.");
    }
    Thread.Sleep(300);
    try { drive?.Invoke(hwnd, info); }
    catch
    {
        if (proc.HasExited) throw new InvalidOperationException($"Nib exited during the run (code 0x{proc.ExitCode:X8}).");
        File.WriteAllText(Path.Combine(folder, "done"), ""); // close it properly, then report
        proc.WaitForExit(20_000);
        throw;
    }
    if (proc.HasExited) throw new InvalidOperationException($"Nib exited during the run (code 0x{proc.ExitCode:X8}).");
    File.WriteAllText(Path.Combine(folder, "done"), "");
    if (!proc.WaitForExit(20_000)) { proc.Kill(); throw new TimeoutException("Nib did not write its measurements."); }
    if (proc.ExitCode != 0) throw new InvalidOperationException($"Nib exited with an error while closing (code 0x{proc.ExitCode:X8}).");
    string results = Path.Combine(folder, "measurements.json");
    return JsonSerializer.Deserialize(File.ReadAllText(results), NibJsonContext.Default.PerfMeasurements)!;
}

static void Drive(IntPtr hwnd, JsonElement s)
{
    int x = s.GetProperty("x").GetInt32(), y = s.GetProperty("y").GetInt32();
    int w = s.GetProperty("width").GetInt32(), h = s.GetProperty("height").GetInt32();

    // Pen latency: 40 strokes with pressure and tilt, written down the page.
    Console.WriteLine("  pen strokes"); Mark("pen strokes");
    for (int i = 0; i < 40; i++)
        Injection.PenStroke(x + w / 8, y + 80 + (i % 20) * (h - 160) / 20, w * 3 / 4, 120, i % 2 == 0 ? 0 : 40);

    // Pan and zoom smoothness: two-finger drags and pinches.
    Console.WriteLine("  touch pan / zoom"); Mark("touch pan / zoom");
    for (int i = 0; i < 4; i++)
    {
        Injection.TwoFingerPan(x + w / 2, y + h * 3 / 4, -h / 2, 60);
        Thread.Sleep(600); // let the fling decay (also measured)
        Injection.TwoFingerPan(x + w / 2, y + h / 4, h / 2, 60);
        Thread.Sleep(600);
    }
    Injection.Pinch(x + w / 2, y + h / 2, 200, 500, 50);
    Thread.Sleep(300);
    Injection.Pinch(x + w / 2, y + h / 2, 500, 200, 50);
    Thread.Sleep(300);

    // Page switching: create pages, then flip through them (preloaded neighbours).
    Console.WriteLine("  page switching"); Mark("page switching");
    for (int i = 0; i < 5; i++) { Keys.Chord(Keys.VK_CONTROL, Keys.VK_N); Thread.Sleep(250); }
    for (int round = 0; round < 3; round++)
    {
        for (int i = 0; i < 5; i++) { Keys.Chord(Keys.VK_CONTROL, Keys.VK_PRIOR); Thread.Sleep(150); }
        for (int i = 0; i < 5; i++) { Keys.Chord(Keys.VK_CONTROL, Keys.VK_NEXT); Thread.Sleep(150); }
    }

    // Resize / reflow: portrait-ish, wide, back.
    Console.WriteLine("  resize"); Mark("resize");
    foreach (var (rw, rh) in new[] { (900, 1200), (1600, 800), (1200, 900), (1400, 1000) })
    {
        Keys.Resize(hwnd, rw, rh);
        Thread.Sleep(400);
    }
}

static void Mark(string what)
{
    if (Environment.GetEnvironmentVariable("NIB_RASTER_LOG") is { } lp)
        try { File.AppendAllText(lp, $"{DateTime.UtcNow:HH:mm:ss.fff} PHASE {what}" + Environment.NewLine); } catch { }
}

// Per-tool profile: every nib, brush and eraser mode gets its own run of 40 injected pen strokes (the eraser first
// gets a page full of ink to cut), and the frame cost of each is reported on its own.
static int ProfileTools(string app, string outDir, string? only, Nib.Core.Model.ThemeMode theme, Nib.Core.Model.LowLatencyMode lowLatency)
{
    string[] tools = { "pen:Ballpoint", "pen:Fountain", "pen:Pencil", "pen:Brush", "pen:Calligraphy", "pen:Marker", "pen:Watercolor", "highlighter", "eraser:stroke", "eraser:pixel" };
    Console.WriteLine($"{"Tool",-16} {"in>present p50/p95/max",-24} {"render p50/p95/p99/max",-30} {"frame gap p95/p99/max",-26}");
    foreach (var tool in tools)
    {
        if (only is not null && !tool.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
        string data = Path.Combine(outDir, "tooldata");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        Directory.CreateDirectory(data);
        DrawingChecks.WriteSettings(data, theme, lowLatency: lowLatency);
        string folder = Path.Combine(outDir, "tool-" + tool.Replace(':', '-'));
        PerfMeasurements m;
        try { m = RunApp(app, data, folder, (hwnd, s) => ToolDrive(tool, folder, s)); }
        catch (InvalidOperationException e) { Console.WriteLine($"{tool,-16} FAILED: {e.Message}"); if (Keys.GetForegroundWindow() != Injection.Target && !e.Message.Contains("exited")) throw; continue; }
        string P(System.Collections.Generic.List<double> l, params int[] ps) =>
            l.Count == 0 ? "-" : string.Join("/", ps.Select(p => l[Math.Min(p, l.Count) - 1].ToString("0.0")));
        Console.WriteLine($"{tool,-16} {P(m.InputToPresentMs, 50, 95, 100),-24} {P(m.RenderMs, 50, 95, 99, 100),-30} {P(m.FrameIntervalMs, 95, 99, 100),-26}");
    }
    return 0;
}

// Scrolls, zooms, writes, erases and fills on a copy of a real data folder (notebooks.db, settings.json), on the page it opens at.
static int OwnNotes(string app, string outDir, string notes)
{
    Console.WriteLine($"{"Step",-16} {"in>present p50/p95/max",-24} {"render p50/p95/p99/max",-30} {"frame gap p95/p99/max",-26} {"pan gap p95/p99/max",-26} UI stall p99/max");
    foreach (var step in new[] { "pan", "zoom", "pen:Ballpoint", "highlighter", "eraser:pixel", "fill" })
    {
        string data = Path.Combine(outDir, "notesdata");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        Directory.CreateDirectory(data);
        foreach (var file in Directory.GetFiles(notes)) File.Copy(file, Path.Combine(data, Path.GetFileName(file)));
        string folder = Path.Combine(outDir, "notes-" + step.Replace(':', '-'));
        PerfMeasurements m;
        try
        {
            m = RunApp(app, data, folder, (_, s) =>
            {
                int x = s.GetProperty("x").GetInt32(), y = s.GetProperty("y").GetInt32(), w = s.GetProperty("width").GetInt32(), h = s.GetProperty("height").GetInt32();
                Thread.Sleep(1200);
                File.WriteAllText(Path.Combine(folder, "tool"), step.Contains(':') || step is "highlighter" or "fill" ? step : "pen:Ballpoint");
                Thread.Sleep(600);
                for (int i = 0; i < (step is "pan" or "zoom" ? 8 : 24); i++)
                {
                    if (step == "pan") { Injection.TwoFingerPan(x + w / 2, i % 2 == 0 ? y + h * 3 / 4 : y + h / 4, i % 2 == 0 ? -h / 2 : h / 2, 40); Thread.Sleep(500); }
                    else if (step == "zoom") { Injection.Pinch(x + w / 2, y + h / 2, i % 2 == 0 ? 200 : 500, i % 2 == 0 ? 500 : 200, 50); Thread.Sleep(400); }
                    else if (step == "fill") { Injection.PenPath(new[] { (x + w / 4 + i % 6 * w / 12, y + h / 4 + i / 6 * h / 8) }); Thread.Sleep(150); }
                    else Injection.PenStroke(x + w / 8, y + 80 + i * (h - 160) / 24, w * 3 / 4, 100, 0);
                }
                Thread.Sleep(300);
            });
        }
        catch (InvalidOperationException e) { Console.WriteLine($"{step,-16} FAILED: {e.Message}"); if (!e.Message.Contains("exited")) return 2; continue; }
        string P(System.Collections.Generic.List<double> l, params int[] ps) => l.Count == 0 ? "-" : string.Join("/", ps.Select(p => l[Math.Min(p, l.Count) - 1].ToString("0.0")));
        Console.WriteLine($"{step,-16} {P(m.InputToPresentMs, 50, 95, 100),-24} {P(m.RenderMs, 50, 95, 99, 100),-30} {P(m.FrameIntervalMs, 95, 99, 100),-26} {P(m.PanFrameIntervalsMs, 95, 99, 100),-26} {P(m.UiStallsMs, 99, 100)}");
    }
    return 0;
}

// Opens Nib, writes and scrolls for a moment, and closes it, again and again: closing has to end without an error every time.
static int CloseRepeatedly(string app, string outDir, int times, Nib.Core.Model.ThemeMode theme, Nib.Core.Model.LowLatencyMode lowLatency)
{
    int failed = 0;
    var took = new System.Collections.Generic.List<double>();
    for (int n = 0; n < times; n++)
    {
        string data = Path.Combine(outDir, "closedata");
        if (Directory.Exists(data)) Directory.Delete(data, true);
        Directory.CreateDirectory(data);
        DrawingChecks.WriteSettings(data, theme, fingerDraws: n % 2 == 0, lowLatency: lowLatency);
        var clock = new Stopwatch();
        try
        {
            RunApp(app, data, Path.Combine(outDir, "close"), (_, s) =>
            {
                int x = s.GetProperty("x").GetInt32(), y = s.GetProperty("y").GetInt32(), w = s.GetProperty("width").GetInt32(), h = s.GetProperty("height").GetInt32();
                if (n % 3 != 0) Injection.PenStroke(x + w / 4, y + h / 3, w / 2, 30, 0);
                if (n % 3 != 1) { if (n % 3 == 2) Thread.Sleep(600); Injection.TwoFingerPan(x + w / 2, y + h * 2 / 3, -h / 3, 12); }
                Thread.Sleep(n % 4 * 200);
                clock.Start();
            });
            took.Add(clock.Elapsed.TotalMilliseconds);
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"  {n}: {e.Message}");
            if (!e.Message.Contains("exited")) throw;
            failed++;
            string log = Path.Combine(outDir, "close", "exceptions.log");
            if (File.Exists(log)) File.Copy(log, Path.Combine(outDir, $"close-failed-{n}.log"), true);
        }
    }
    took.Sort();
    Console.WriteLine($"{failed} of {times} closes ended with an error; closing took {(took.Count > 0 ? took[took.Count / 2] : 0):0} ms (middle), {(took.Count > 0 ? took[^1] : 0):0} ms (longest)");
    return failed == 0 ? 0 : 1;
}

static void ToolDrive(string tool, string folder, JsonElement s)
{
    int x = s.GetProperty("x").GetInt32(), y = s.GetProperty("y").GetInt32();
    int w = s.GetProperty("width").GetInt32(), h = s.GetProperty("height").GetInt32();
    bool erase = tool.StartsWith("eraser", StringComparison.Ordinal);
    if (erase)
    {
        for (int i = 0; i < 24; i++) Injection.PenStroke(x + w / 8, y + 80 + i * (h - 160) / 24, w * 3 / 4, 120, 0);
        Thread.Sleep(500);
    }
    File.WriteAllText(Path.Combine(folder, "tool"), tool);
    Thread.Sleep(800); // applied on the UI thread's next poll, which also clears the counters
    for (int i = 0; i < 40; i++)
        Injection.PenStroke(x + w / 8, y + 80 + (i % 20) * (h - 160) / 20 + (erase ? 18 : 0), w * 3 / 4, 120, i % 2 == 0 ? 0 : 40);
}
