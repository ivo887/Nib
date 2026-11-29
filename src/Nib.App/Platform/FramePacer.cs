using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nib.App.Platform;

/// <summary>
/// Paces animation frames (a fling's inertia) to the display. Present does not block on the page's composition swap
/// chain, so an animation that re-queued itself after every frame drew as fast as the ink thread could go: hundreds of
/// frames a second that the display never showed, with a CPU core and the GPU at full power for the whole fling.
/// Instead a background thread waits for the next compositor frame (<c>DCompositionWaitForCompositorClock</c>, Windows
/// 11) or, failing that, one refresh period on a high-resolution timer, and then asks for one frame. It sleeps on an
/// event while nothing animates. Input never goes through here: ink, erasing and gestures still draw the moment input
/// arrives.
/// </summary>
internal sealed class FramePacer : IDisposable
{
    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern uint DCompositionWaitForCompositorClock(uint count, IntPtr handles, uint timeoutInMs);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private const uint WAIT_OBJECT_0 = 0, WAIT_FAILED = 0xFFFFFFFF;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    private enum Source { CompositorClock, Timer, Sleep }

    private readonly Action _onFrame;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _startGate = new();
    private Thread? _thread;
    private IntPtr _timer;
    private Source _source = Source.CompositorClock;
    private volatile bool _wanted, _disposed;
    private double _refreshHz = 60;
    private long _lastTick;
    private int _fastReturns;

    /// <param name="onFrame">Called on the pacer thread once per display frame while frames are requested; it should post to the render thread.</param>
    public FramePacer(Action onFrame) => _onFrame = onFrame;

    /// <summary>Asks for one call of the frame callback at the next display frame. Call again from each paced frame to keep animating.</summary>
    public void Request(double refreshHz)
    {
        if (_disposed) return;
        if (refreshHz > 0) Volatile.Write(ref _refreshHz, refreshHz);
        _wanted = true;
        if (_thread is null)
        {
            lock (_startGate)
            {
                if (_disposed) return;
                if (_thread is null)
                {
                    _thread = new Thread(Loop) { IsBackground = true, Name = "Nib frame pacer", Priority = ThreadPriority.AboveNormal };
                    _thread.Start();
                }
            }
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    private void Loop()
    {
        while (!_disposed)
        {
            _wake.WaitOne();
            while (_wanted && !_disposed)
            {
                _wanted = false;
                WaitForFrame();
                if (_disposed) break;
                try { _onFrame(); }
                catch (Exception) { /* the render thread is shutting down */ }
            }
        }
        if (_timer != IntPtr.Zero) { CloseHandle(_timer); _timer = IntPtr.Zero; }
    }

    private void WaitForFrame()
    {
        double period = 1000.0 / Math.Clamp(Volatile.Read(ref _refreshHz), 24, 500);
        if (_source == Source.CompositorClock)
        {
            try
            {
                // Times out just past one period when the compositor is idle so paced input never stalls across two VBlanks.
                if (DCompositionWaitForCompositorClock(0, IntPtr.Zero, (uint)Math.Max(2, Math.Ceiling(period * 1.15))) == WAIT_FAILED)
                    _source = Source.Timer;
            }
            catch (EntryPointNotFoundException) { _source = Source.Timer; } // Windows 10: no compositor clock API
            catch (DllNotFoundException) { _source = Source.Timer; }
        }
        if (_source == Source.Timer && !WaitTimer(period)) _source = Source.Sleep;
        if (_source == Source.Sleep) Thread.Sleep(Math.Max(1, (int)Math.Round(period)));

        // A display frame is never shorter than a millisecond. A wait that keeps returning sooner is not pacing
        // anything: use the next way of waiting instead of spinning.
        long now = Stopwatch.GetTimestamp();
        bool fast = _lastTick != 0 && (now - _lastTick) * 1000.0 / Stopwatch.Frequency < 1.0;
        _lastTick = now;
        _fastReturns = fast ? _fastReturns + 1 : 0;
        if (_fastReturns >= 4 && _source != Source.Sleep)
        {
            _source++;
            _fastReturns = 0;
        }
    }

    /// <summary>Waits one refresh period on a high-resolution waitable timer. False if such a timer is not available.</summary>
    private bool WaitTimer(double periodMs)
    {
        try
        {
            if (_timer == IntPtr.Zero) _timer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (_timer == IntPtr.Zero) return false;
            long due = -(long)(periodMs * 10_000); // relative, in 100 ns units
            if (!SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) return false;
            return WaitForSingleObject(_timer, (uint)Math.Ceiling(periodMs * 4)) == WAIT_OBJECT_0;
        }
        catch (Exception) { return false; }
    }

    public void Dispose()
    {
        Thread? t;
        lock (_startGate)
        {
            if (_disposed) return;
            _disposed = true;
            t = _thread;
        }
        try { _wake.Set(); } catch (ObjectDisposedException) { }
        t?.Join(500);
        _wake.Dispose();
    }
}
