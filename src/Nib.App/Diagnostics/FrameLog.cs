using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Graphics.Canvas;

namespace Nib.App.Diagnostics;

/// <summary>
/// One record per drawn frame, kept only in perf mode (--perf) and written to frames.csv for the runner: when the frame was
/// started and handed over, what it cost, what was going on, and (where Windows tells) which display refresh showed it. Times are raw
/// Stopwatch ticks, which are the same in every process, so the runner can line them up with the input it sent.
/// </summary>
internal static unsafe class FrameLog
{
    private struct Entry
    {
        public long Start, Drawn, Presented, SyncQpc;
        public double InputAgeMs;
        public int Activity, Gc0, Gc1, Gc2;
        public uint PresentId, ShownId, ShownRefresh, SyncRefresh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MediaStatistics
    {
        public uint PresentCount, PresentRefreshCount, SyncRefreshCount;
        public long SyncQpcTime, SyncGpuTime;
        public int CompositionMode;
        public uint ApprovedPresentDuration;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Statistics
    {
        public uint PresentCount, PresentRefreshCount, SyncRefreshCount;
        public long SyncQpcTime, SyncGpuTime;
    }

    private static Entry[]? s_frames;
    private static int s_count;
    private static CanvasSwapChain? s_owner;
    private static IntPtr s_swap, s_media;
    private static string s_note = "";

    public static bool On => s_frames is not null;
    public static void Enable() => s_frames = new Entry[60_000];

    /// <summary>When the drawing part of the current frame ended (set by the renderer just before it presents).</summary>
    public static long Drawn;

    /// <summary>Called on the ink thread right after a frame was presented. <paramref name="activity"/> is a set of <see cref="FrameActivity"/> bits.</summary>
    public static void Frame(CanvasSwapChain? swap, long start, long presented, double inputAgeMs, FrameActivity activity)
    {
        if (s_frames is not { } frames || s_count >= frames.Length) return;
        ref var e = ref frames[s_count++];
        e.Start = start; e.Drawn = Drawn; e.Presented = presented; e.InputAgeMs = inputAgeMs; e.Activity = (int)activity;
        e.Gc0 = GC.CollectionCount(0); e.Gc1 = GC.CollectionCount(1); e.Gc2 = GC.CollectionCount(2);
        if (swap is null) return;
        if (!ReferenceEquals(swap, s_owner)) Open(swap);
        if (s_swap == IntPtr.Zero) return;
        uint id;
        var vtbl = *(IntPtr**)s_swap;
        if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)vtbl[17])(s_swap, &id) >= 0) e.PresentId = id; // GetLastPresentCount
        if (s_media != IntPtr.Zero)
        {
            MediaStatistics m;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, MediaStatistics*, int>)(*(IntPtr**)s_media)[3])(s_media, &m); // GetFrameStatisticsMedia
            if (hr >= 0) { e.ShownId = m.PresentCount; e.ShownRefresh = m.PresentRefreshCount; e.SyncRefresh = m.SyncRefreshCount; e.SyncQpc = m.SyncQpcTime; return; }
            s_note = $"media 0x{hr:X8}";
        }
        Statistics s;
        int hr2 = ((delegate* unmanaged[Stdcall]<IntPtr, Statistics*, int>)vtbl[16])(s_swap, &s); // GetFrameStatistics
        if (hr2 >= 0) { e.ShownId = s.PresentCount; e.ShownRefresh = s.PresentRefreshCount; e.SyncRefresh = s.SyncRefreshCount; e.SyncQpc = s.SyncQpcTime; }
        else s_note += $" plain 0x{hr2:X8}";
        if (s_note.Length > 200) s_note = s_note[..200];
    }

    /// <summary>A moment in which the UI thread answered late (watchdog thread).</summary>
    public static void Stall(long start, double ms)
    {
        if (On) lock (s_stalls) s_stalls.Append(CultureInfo.InvariantCulture, $"{start},{ms:0.0}").AppendLine();
    }

    private static readonly StringBuilder s_stalls = new("start,ms" + Environment.NewLine);

    private static void Open(CanvasSwapChain swap)
    {
        s_owner = swap;
        s_swap = s_media = IntPtr.Zero;
        Guid wrapper = new("5F10688D-EA55-4D55-A3B0-4DDB55C0C20A"), swapId = new("790a45f7-0d42-4876-983a-0a55cfe6f4aa"), mediaId = new("dd95b90b-f05f-4f6a-bd65-25bfb264bd84");
        IntPtr unknown = ((WinRT.IWinRTObject)swap).NativeObject.ThisPtr;
        if (Marshal.QueryInterface(unknown, in wrapper, out IntPtr native) < 0) { s_note = "no native wrapper"; return; }
        IntPtr found;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, float, Guid*, IntPtr*, int>)(*(IntPtr**)native)[3])(native, IntPtr.Zero, 0f, &swapId, &found);
        Marshal.Release(native);
        if (hr < 0) { s_note = $"no swap chain 0x{hr:X8}"; return; }
        s_swap = found;
        if (Marshal.QueryInterface(found, in mediaId, out IntPtr media) >= 0) s_media = media;
    }

    public static void Write(string folder)
    {
        if (s_frames is not { } frames) return;
        var b = new StringBuilder();
        b.Append("start,drawn,presented,inputAgeMs,activity,gc0,gc1,gc2,presentId,shownId,shownRefresh,syncRefresh,syncQpc,").AppendLine(s_note);
        for (int i = 0; i < s_count; i++)
        {
            ref readonly var e = ref frames[i];
            b.Append(CultureInfo.InvariantCulture, $"{e.Start},{e.Drawn},{e.Presented},{e.InputAgeMs:0.00},{e.Activity},{e.Gc0},{e.Gc1},{e.Gc2},{e.PresentId},{e.ShownId},{e.ShownRefresh},{e.SyncRefresh},{e.SyncQpc}").AppendLine();
        }
        File.WriteAllText(Path.Combine(folder, "frames.csv"), b.ToString());
        lock (s_stalls) File.WriteAllText(Path.Combine(folder, "stalls.csv"), s_stalls.ToString());
    }
}

[Flags]
internal enum FrameActivity { None = 0, Ink = 1, Erase = 2, Gesture = 4, Fling = 8, Wheel = 16, ViewAnimation = 32, Tiles = 64, Touchpad = 128 }
