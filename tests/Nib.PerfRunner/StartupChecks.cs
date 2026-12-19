using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Nib.PerfRunner;

/// <summary>
/// Opens Nib again and again on a copy of a data folder and reports the median time of every startup milestone, up to the
/// first frame with the page on it. Sends no input.
/// </summary>
internal static class StartupChecks
{
    public static int Run(string app, string outDir, string? notes, int times, Nib.Core.Model.LowLatencyMode lowLatency = Nib.Core.Model.LowLatencyMode.Off)
    {
        var all = new List<Dictionary<string, double>>();
        var names = new List<string>();
        for (int n = 0; n <= times; n++)
        {
            string data = Path.Combine(outDir, "startdata"), folder = Path.Combine(outDir, "start");
            foreach (string d in new[] { data, folder })
            {
                if (Directory.Exists(d)) Directory.Delete(d, true);
                Directory.CreateDirectory(d);
            }
            if (notes is not null) foreach (string f in Directory.GetFiles(notes)) File.Copy(f, Path.Combine(data, Path.GetFileName(f)));
            string sf = Path.Combine(data, "settings.json");
            if (lowLatency != Nib.Core.Model.LowLatencyMode.Off)
            {
                var node = File.Exists(sf)
                    ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(sf))!.AsObject()
                    : new System.Text.Json.Nodes.JsonObject();
                string llKey = node.FirstOrDefault(p => p.Key.Equals("lowLatencyMode", StringComparison.OrdinalIgnoreCase)).Key ?? "LowLatencyMode";
                node[llKey] = lowLatency.ToString();
                File.WriteAllText(sf, node.ToJsonString());
            }
            using var proc = Process.Start(new ProcessStartInfo(app, $"--perf --perf-out \"{folder}\" --data \"{data}\"") { UseShellExecute = false })!;
            var clock = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(folder, "ready.json")))
            {
                if (proc.HasExited || clock.ElapsedMilliseconds > 30_000) { Console.Error.WriteLine("Nib did not start."); return 2; }
                Thread.Sleep(10);
            }
            Thread.Sleep(700);
            var marks = new Dictionary<string, double>();
            foreach (string line in File.ReadAllLines(Path.Combine(folder, "startup.txt")))
            {
                var p = line.Split('\t');
                if (!names.Contains(p[0])) names.Add(p[0]);
                marks[p[0]] = double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture);
            }
            proc.Refresh();
            marks["Private memory MB"] = proc.PrivateMemorySize64 / 1048576.0;
            File.WriteAllText(Path.Combine(folder, "done"), "");
            if (!proc.WaitForExit(20_000)) { proc.Kill(); Console.Error.WriteLine("Nib did not close."); return 2; }
            if (n > 0) all.Add(marks); // the first one only fills the file cache
        }
        names.Add("Private memory MB");
        Console.WriteLine($"{"Milestone",-22} {"median",8} {"min",8} {"max",8}   ({all.Count} starts)");
        foreach (string name in names)
        {
            var v = all.Where(m => m.ContainsKey(name)).Select(m => m[name]).Order().ToArray();
            if (v.Length > 0) Console.WriteLine($"{name,-22} {v[v.Length / 2],8:0} {v[0],8:0} {v[^1],8:0}");
        }
        return 0;
    }
}
