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
    private Source _timerSource = Source.Timer;
    private volatile bool _wanted, _disposed, _useTimer;
    private double _refreshHz = 60;
    private long _anchorTicks;
    private long _nextDeadlineTicks;
    private long _lastTick;
    private int _fastReturns;
    private int _fastTimerReturns;

    /// <param name="onFrame">Called on the pacer thread once per frame while frames are requested; it should post to the render thread.</param>
    public FramePacer(Action onFrame) => _onFrame = onFrame;

    /// <summary>Asks for one call of the frame callback at the next display frame. Call again from each paced frame to keep animating.</summary>
    public void Request(double refreshHz) => Request(refreshHz, useTimer: false, anchorTicks: 0);

    /// <summary>
    /// Asks for one call of the frame callback at the next frame slot. When <paramref name="useTimer"/> is true,
    /// bypasses the 1× compositor clock and phase-locks a high-resolution waitable timer to <paramref name="targetHz"/>
    /// (e.g. 75% battery saver, or 150%/200% low latency). Sleeps on an event when idle (0% CPU).
    /// </summary>
    public void Request(double targetHz, bool useTimer, long anchorTicks = 0)
    {
        if (_disposed) return;
        if (targetHz > 0) Volatile.Write(ref _refreshHz, targetHz);
        _useTimer = useTimer;
        if (anchorTicks > 0) Volatile.Write(ref _anchorTicks, anchorTicks);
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
            _nextDeadlineTicks = 0; // fresh phase when waking from idle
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
        double targetHz = Math.Clamp(Volatile.Read(ref _refreshHz), 24, 1000);
        double period = 1000.0 / targetHz;
        if (_useTimer)
        {
            WaitTimerPaced(period);
            return;
        }
        _nextDeadlineTicks = 0;
        if (_source == Source.CompositorClock)
        {
            try
            {
                // Times out just past one period when the compositor is idle so paced input never stalls across two VBlanks.
                uint waitResult = DCompositionWaitForCompositorClock(0, IntPtr.Zero, (uint)Math.Max(2, Math.Ceiling(period * 1.15)));
                if (waitResult == WAIT_FAILED)
                    _source = Source.Timer;
                else if (waitResult == WAIT_OBJECT_0 && period >= 4.0)
                    WaitTimer(period * 0.35); // submit mid-refresh instead of on DWM's latch edge (avoids N -> N+2, N+2 beat frequency with Present(0))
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

    private void WaitTimerPaced(double periodMs)
    {
        long freq = Stopwatch.Frequency;
        long periodTicks = Math.Max(1, (long)Math.Round(periodMs * freq / 1000.0));
        long now = Stopwatch.GetTimestamp();
        long anchor = Interlocked.Exchange(ref _anchorTicks, 0);

        if (_nextDeadlineTicks == 0 || (anchor > 0 && anchor > _nextDeadlineTicks - periodTicks))
        {
            _nextDeadlineTicks = (anchor > 0 ? anchor : now) + periodTicks;
        }
        else
        {
            _nextDeadlineTicks += periodTicks;
        }
        if (_nextDeadlineTicks < now)
        {
            // Fell behind: resync to a fresh slot instead of firing back-to-back catch-up ticks.
            _nextDeadlineTicks = now + periodTicks;
        }

        double remainingMs = (_nextDeadlineTicks - now) * 1000.0 / freq;
        if (remainingMs >= 0.4)
        {
            if (_timerSource == Source.Timer && !WaitTimer(remainingMs)) _timerSource = Source.Sleep;
            if (_timerSource == Source.Sleep) Thread.Sleep(Math.Max(1, (int)Math.Round(remainingMs)));
        }

        long after = Stopwatch.GetTimestamp();
        bool fast = remainingMs >= 1.0 && (after - now) * 1000.0 / freq < 0.35;
        _fastTimerReturns = fast ? _fastTimerReturns + 1 : 0;
        if (_fastTimerReturns >= 6 && _timerSource == Source.Timer)
        {
            _timerSource = Source.Sleep;
            _fastTimerReturns = 0;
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
