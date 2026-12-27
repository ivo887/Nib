using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Nib.Core.Diagnostics;
using Nib.Core.Ink;
using Nib.Storage;

namespace Nib.PerfRunner;

/// <summary>
/// <c>--pen</c>: does ink land under the pen, on every stroke, with somebody's own settings (<c>--settings file</c>)? Each stroke's place
/// is looked up on the screen, where the emulated pen was; pictures of the window with the pen's way marked in red are kept next to the results.
/// </summary>
internal static class PenChecks
{
    public static int Run(string app, string outDir, string? settings, string? only, Func<string, string, string, Action<IntPtr, JsonElement>?, PerfMeasurements> runApp)
    {
        SetProcessDpiAwarenessContext(-4); // real pixels: the emulated pen, the page and the pictures all agree
        int failed = 0;
        foreach (var (name, hover, pause, enter) in new (string, int, int, int)[]
        {
            ("strokes one after the other", 120, 150, 0),
            ("each after a pause", 120, 900, 0),
            ("each after a pause, long hover", 900, 900, 0),
            ("each after a pause, coming from the top of the window", 200, 900, 1),
            ("each after a pause, coming from the left of the window", 200, 900, 2),
        })
        {
            if (only is not null && !name.EndsWith(only, StringComparison.OrdinalIgnoreCase)) continue;
            string data = Path.Combine(outDir, "pen-data"), folder = Path.Combine(outDir, "pen-" + name.Replace(' ', '-').Replace(",", ""));
            if (Directory.Exists(data)) Directory.Delete(data, true);
            Directory.CreateDirectory(data);
            if (settings is null) DrawingChecks.WriteSettings(data, Nib.Core.Model.ThemeMode.System, smoothing: 0);
            else File.Copy(settings, Path.Combine(data, "settings.json"));
            var paths = new List<(int X, int Y)[]>();
            string crash = "", place = "";
            int under = 0;
            try
            {
                runApp(app, data, folder, (hwnd, s) =>
                {
                    int x = s.GetProperty("x").GetInt32(), y = s.GetProperty("y").GetInt32(), w = s.GetProperty("width").GetInt32(), h = s.GetProperty("height").GetInt32();
                    place = $"page at {x},{y} size {w}x{h}";
                    Thread.Sleep(2500); // the panes and the toolbar are where they belong by then
                    var before = Picture.Take(hwnd);
                    for (int i = 0; i < 8; i++)
                    {
                        int x0 = x + w / 4 + i % 2 * w / 8, y0 = y + h / 4 + i * h / 14;
                        var path = Enumerable.Range(0, 61).Select(k => (x0 + k * w / 4 / 60, y0 + k * h / 20 / 60)).ToArray();
                        paths.Add(path);
                        if (enter == 1) Injection.PenHover(x0, y - 20, x0, y0, 60);
                        if (enter == 2) Injection.PenHover(20, y0, x0, y0, 60);
                        Injection.PenPath(path, hoverMs: hover);
                        Thread.Sleep(pause);
                    }
                    Thread.Sleep(400);
                    var after = Picture.Take(hwnd);
                    under = paths.Count(p => Picture.InkUnder(before, after, p));
                    Picture.Save(after, Path.Combine(folder, "window.bmp"), paths);
                });
            }
            catch (InvalidOperationException e) when (e.Message.Contains("exited")) { crash = e.Message; }
            var strokes = new List<Stroke>();
            using (var store = new NoteStore(Path.Combine(data, "notebooks.db")))
                foreach (var nb in store.ListNotebooks())
                foreach (var sec in store.ListSections(nb.Id))
                foreach (var p in store.ListPages(sec.Id))
                    if (store.LoadPage(p.Id) is { } page) strokes.AddRange(page.Strokes);
            strokes = strokes.OrderBy(s => s.Z).ToList();
            Console.WriteLine($"{name} ({place})");
            bool ok = crash.Length == 0 && strokes.Count == paths.Count && under == paths.Count;
            if (!ok) failed++;
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {strokes.Count} of {paths.Count} strokes kept, {under} drawn under the pen {crash}");
        }
        return failed == 0 ? 0 : 1;
    }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint context);

    /// <summary>The window as it is on the screen, with the pen's way marked.</summary>
    private static class Picture
    {
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public int Size, Width, Height; public short Planes, Bits; public int Compression, SizeImage, XPels, YPels, Used, Important, Pad; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dc, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFO info, uint usage);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);

        public readonly record struct Shot(byte[] Bits, int Left, int Top, int Width, int Height);

        public static Shot Take(IntPtr hwnd)
        {
            GetWindowRect(hwnd, out var r);
            int w = r.R - r.L, h = r.B - r.T;
            IntPtr screen = GetDC(IntPtr.Zero), dc = CreateCompatibleDC(screen), bmp = CreateCompatibleBitmap(screen, w, h), old = SelectObject(dc, bmp);
            BitBlt(dc, 0, 0, w, h, screen, r.L, r.T, 0x00CC0020);
            SelectObject(dc, old);
            var info = new BITMAPINFO { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
            var bits = new byte[w * h * 4];
            GetDIBits(dc, bmp, 0, (uint)h, bits, ref info, 0);
            DeleteObject(bmp); DeleteDC(dc); ReleaseDC(IntPtr.Zero, screen);
            return new Shot(bits, r.L, r.T, w, h);
        }

        /// <summary>Something new was drawn within 5 pixels of nearly every place the pen went.</summary>
        public static bool InkUnder(Shot before, Shot after, (int X, int Y)[] path)
        {
            if (before.Width != after.Width || before.Height != after.Height || before.Left != after.Left || before.Top != after.Top) return false;
            int hits = path.Count(p =>
            {
                for (int y = p.Y - after.Top - 5; y <= p.Y - after.Top + 5; y++)
                for (int x = p.X - after.Left - 5; x <= p.X - after.Left + 5; x++)
                {
                    if (x < 0 || y < 0 || x >= after.Width || y >= after.Height) continue;
                    int i = (y * after.Width + x) * 4;
                    if (Math.Abs(after.Bits[i] - before.Bits[i]) + Math.Abs(after.Bits[i + 1] - before.Bits[i + 1]) + Math.Abs(after.Bits[i + 2] - before.Bits[i + 2]) > 90) return true;
                }
                return false;
            });
            return hits >= path.Length * 0.9;
        }

        public static void Save(Shot shot, string file, List<(int X, int Y)[]> paths)
        {
            var (bits, left, top, w, h) = shot;
            foreach (var path in paths)
                foreach (var (px, py) in path)
                {
                    int x = px - left, y = py - top + 6; // just below the ink
                    if (x < 0 || y < 0 || x >= w || y >= h) continue;
                    int i = (y * w + x) * 4;
                    bits[i] = 0; bits[i + 1] = 0; bits[i + 2] = 255;
                }
            using var f = new BinaryWriter(File.Create(file));
            f.Write((byte)'B'); f.Write((byte)'M'); f.Write(54 + bits.Length); f.Write(0); f.Write(54);
            f.Write(40); f.Write(w); f.Write(-h); f.Write((short)1); f.Write((short)32); f.Write(0); f.Write(bits.Length); f.Write(0); f.Write(0); f.Write(0); f.Write(0);
            f.Write(bits);
        }
    }
}
