using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;

namespace Nib.App.Platform;

/// <summary>
/// "Performance while writing", driven by the pen's hover state. Ink-thread only.
///
/// When the pen comes within hover range (before it touches the glass):
/// <list type="bullet">
/// <item>asks Windows for the panel's high refresh rate (<c>DCompositionBoostCompositorClock</c>), so a
///   Dynamic-refresh-rate display such as the Yoga 7's 2.8K OLED is already at 120 Hz for the first stroke;</item>
/// <item>restricts the ink thread to the CPU's performance cores (Lunar Lake: the four Lion Cove cores)
///   with <c>SetThreadSelectedCpuSets</c>, so pointer events are never handled on a low-power E-core.</item>
/// </list>
/// Both are released 1.5 s after the pen leaves, so a quick lift between words keeps them and the
/// laptop returns to its power-saving state as soon as you stop writing.
///
/// While Windows Energy Saver is on, neither is requested: the user asked for battery life, and forcing the
/// panel to its high refresh rate (or the ink thread off the efficient cores) works against that. Prediction
/// follows the refresh rate, so ink still meets the latency target at 60 Hz.
/// </summary>
internal sealed unsafe class PerformanceMode
{
    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int DCompositionBoostCompositorClock(int enable);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadSelectedCpuSets(IntPtr thread, uint* cpuSetIds, uint cpuSetIdCount);

    private readonly DispatcherQueueTimer _release;
    private readonly DispatcherQueueTimer _motionRelease;
    // Refresh-rate requests are applied on a worker thread. DCompositionBoostCompositorClock waits for DWM, and when it
    // switches a Dynamic-refresh-rate panel between 60 and 120 Hz that took 260–870 ms on the Yoga 7: called on the ink
    // thread at the start of each touchpad flick, it froze scrolling and then replayed the queued scroll in one jump.
    private int _boostWanted, _boostApplied, _boostWorkerBusy;
    // Motion keeps the high refresh rate this long after it stops, so a series of flicks does not switch the panel
    // between 60 and 120 Hz at every flick.
    private const int MotionHoldMs = 3000;
    private bool _releasePending;
    private bool _motionActive;
    private bool _boostAvailable = true;
    private bool _allowBoost = true;
    private uint[] _cores = Array.Empty<uint>();
    private long _lastMotionTicks;
    private long _saverCheckedTicks;
    private bool _saver;

    public bool Enabled { get; private set; }
    public bool Active { get; private set; }
    public bool Boosting { get; private set; }
    public bool Pinned { get; private set; }

    public PerformanceMode(DispatcherQueue inkQueue)
    {
        _release = inkQueue.CreateTimer();
        _release.Interval = TimeSpan.FromMilliseconds(1500);
        _release.IsRepeating = false;
        _release.Tick += (_, _) => { _releasePending = false; Release(); };

        _motionRelease = inkQueue.CreateTimer();
        _motionRelease.Interval = TimeSpan.FromMilliseconds(MotionHoldMs);
        _motionRelease.IsRepeating = false;
        _motionRelease.Tick += (_, _) => OnMotionReleaseTick();
    }

    /// <summary>Called on the ink thread when settings or the CPU probe change.</summary>
    public void Configure(bool enabled, uint[] performanceCores, bool allowCompositorBoost = true)
    {
        bool wasActive = Active;
        if (wasActive) Release();
        Enabled = enabled;
        _cores = performanceCores;
        _allowBoost = allowCompositorBoost;
        if (wasActive && enabled) PenNear();
    }

    /// <summary>Pen entered hover range or moved while hovering. Cheap when already active.</summary>
    public void PenNear()
    {
        if (_releasePending) { _release.Stop(); _releasePending = false; }
        if (!Enabled || Active || EnergySaver()) return;
        Active = true;
        Boost();
        Pin(true);
    }

    /// <summary>Energy Saver state, read at most every 5 s (this runs for every hover report while it is on).</summary>
    private bool EnergySaver()
    {
        long now = Stopwatch.GetTimestamp();
        if (_saverCheckedTicks == 0 || Stopwatch.GetElapsedTime(_saverCheckedTicks, now).TotalSeconds >= 5)
        {
            _saver = DeviceProbe.EnergySaverOn();
            _saverCheckedTicks = now;
        }
        return _saver;
    }

    /// <summary>Pen touched down: ensure high refresh and P-core pinning are active.</summary>
    public void PenDown()
    {
        PenNear();
    }

    /// <summary>
    /// Touchpad scrolling, pinch-zooming, touch flinging, or shell drawer transitions: requests high compositor
    /// refresh rate on Dynamic-Refresh-Rate (60↔120 Hz) panels without pinning CPU cores, releasing automatically
    /// 700 ms after motion settles.
    /// </summary>
    public void MotionActive()
    {
        _lastMotionTicks = Stopwatch.GetTimestamp();
        if (!Enabled || !_allowBoost || EnergySaver()) return;
        Boost();
        if (!_motionActive)
        {
            _motionActive = true;
            _motionRelease.Start();
        }
    }

    /// <summary>
    /// A touchpad tracker gesture (ink thread): keeps the ink thread on the performance cores for the gesture and
    /// <see cref="MotionHoldMs"/> after it. No compositor boost: Windows runs the gesture itself, and on this fixed 60 Hz panel
    /// the boost changes nothing.
    /// </summary>
    public void TouchpadMotion()
    {
        _lastMotionTicks = Stopwatch.GetTimestamp();
        if (!Enabled || EnergySaver()) return;
        if (!Pinned) Pin(true);
        if (!_motionActive)
        {
            _motionActive = true;
            _motionRelease.Start();
        }
    }

    private void OnMotionReleaseTick()
    {
        double idleMs = Stopwatch.GetElapsedTime(_lastMotionTicks).TotalMilliseconds;
        if (idleMs < MotionHoldMs - 50)
        {
            _motionRelease.Interval = TimeSpan.FromMilliseconds(Math.Max(60, MotionHoldMs - idleMs));
            _motionRelease.Start();
            return;
        }
        _motionActive = false;
        _motionRelease.Interval = TimeSpan.FromMilliseconds(MotionHoldMs);
        if (!Active)
        {
            Unboost();
            if (Pinned) Pin(false); // pinned by a touchpad gesture only
        }
    }

    public void PenAway()
    {
        if (!Active || _releasePending) return;
        _releasePending = true;
        _release.Start();
    }

    private void Release()
    {
        _motionRelease.Stop();
        _motionActive = false;
        if (!Active && !Boosting && !Pinned) return;
        Active = false;
        Unboost();
        if (Pinned) Pin(false);
    }

    private void Boost()
    {
        if (Boosting || !_boostAvailable || !_allowBoost) return;
        Boosting = true;
        RequestBoost(true);
    }

    private void Unboost()
    {
        if (!Boosting) return;
        Boosting = false;
        RequestBoost(false);
    }

    /// <summary>Records the wanted refresh state and makes sure a worker applies it; never blocks the caller.</summary>
    private void RequestBoost(bool on)
    {
        Volatile.Write(ref _boostWanted, on ? 1 : 0);
        if (Interlocked.Exchange(ref _boostWorkerBusy, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static s => ((PerformanceMode)s!).ApplyBoost(), this);
    }

    private void ApplyBoost()
    {
        while (true)
        {
            int want = Volatile.Read(ref _boostWanted);
            if (want != _boostApplied && _boostAvailable)
            {
                try { DCompositionBoostCompositorClock(want); _boostApplied = want; }
                catch (EntryPointNotFoundException) { _boostAvailable = false; } // Windows 10: no boost API
                catch (DllNotFoundException) { _boostAvailable = false; }
                catch (Exception) { _boostApplied = want; }
            }
            Volatile.Write(ref _boostWorkerBusy, 0);
            // A request that arrived while the call was running is applied before the worker leaves.
            if (Volatile.Read(ref _boostWanted) == _boostApplied || !_boostAvailable) return;
            if (Interlocked.Exchange(ref _boostWorkerBusy, 1) != 0) return;
        }
    }

    private void Pin(bool on)
    {
        try
        {
            if (on && _cores.Length > 0)
            {
                fixed (uint* ids = _cores) Pinned = SetThreadSelectedCpuSets(GetCurrentThread(), ids, (uint)_cores.Length);
            }
            else if (Pinned)
            {
                SetThreadSelectedCpuSets(GetCurrentThread(), null, 0); // back to "any core"
                Pinned = false;
            }
        }
        catch (Exception) { Pinned = false; }
    }

    public string Describe() =>
        !Enabled ? "performance mode off" :
        !Active ? (_saver ? "performance mode paused (energy saver)" : Pinned ? $"touchpad motion: ink thread on {_cores.Length} P-cores" : "performance mode idle") :
        $"performance mode on{(Boosting ? ", high refresh requested" : "")}{(Pinned ? $", ink thread on {_cores.Length} P-cores" : "")}";
}
