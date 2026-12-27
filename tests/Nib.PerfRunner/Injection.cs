using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nib.PerfRunner;

/// <summary>
/// Synthetic pen and touch via CreateSyntheticPointerDevice / InjectSyntheticPointerInput (Windows 10 1809+).
/// These go through the real Windows pointer stack, so the app sees them exactly like hardware input,
/// including pressure and tilt.
/// </summary>
internal static unsafe class Injection
{
    private const int PT_TOUCH = 2, PT_PEN = 3;
    private const int POINTER_FEEDBACK_DEFAULT = 1;

    private const uint POINTER_FLAG_NEW = 0x1;
    private const uint POINTER_FLAG_INRANGE = 0x2;
    private const uint POINTER_FLAG_INCONTACT = 0x4;
    private const uint POINTER_FLAG_FIRSTBUTTON = 0x10;
    private const uint POINTER_FLAG_PRIMARY = 0x2000;
    private const uint POINTER_FLAG_CONFIDENCE = 0x4000;
    private const uint POINTER_FLAG_DOWN = 0x10000;
    private const uint POINTER_FLAG_UPDATE = 0x20000;
    private const uint POINTER_FLAG_UP = 0x40000;

    private const uint PEN_MASK_PRESSURE = 0x1, PEN_MASK_TILT_X = 0x4, PEN_MASK_TILT_Y = 0x8;
    private const uint TOUCH_MASK_CONTACTAREA = 0x1, TOUCH_MASK_PRESSURE = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public int pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags;
        public uint touchMask;
        public RECT rcContact;
        public RECT rcContactRaw;
        public uint orientation;
        public uint pressure;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct POINTER_TYPE_INFO
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public POINTER_PEN_INFO penInfo;
        [FieldOffset(8)] public POINTER_TOUCH_INFO touchInfo;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreateSyntheticPointerDevice(int pointerType, uint maxCount, int mode);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool InjectSyntheticPointerInput(IntPtr device, POINTER_TYPE_INFO* info, uint count);
    [DllImport("user32.dll")] private static extern void DestroySyntheticPointerDevice(IntPtr device);

    private static IntPtr s_pen, s_touch;
    private static uint s_frame;

    private static IntPtr Pen => s_pen != IntPtr.Zero ? s_pen : s_pen = CreateSyntheticPointerDevice(PT_PEN, 1, POINTER_FEEDBACK_DEFAULT);
    private static IntPtr Touch => s_touch != IntPtr.Zero ? s_touch : s_touch = CreateSyntheticPointerDevice(PT_TOUCH, 3, POINTER_FEEDBACK_DEFAULT);

    /// <summary>The only window input may go to. Someone switching to another app stops the run instead of being drawn on.</summary>
    public static IntPtr Target;

    internal static void CheckTarget()
    {
        if (Target != IntPtr.Zero && Keys.GetForegroundWindow() != Target)
            throw new InvalidOperationException("Another window came to the front: the run stopped so that nothing is sent to it.");
    }

    /// <summary>When each pen or touch report was sent (Stopwatch ticks), and whether the pen or a finger was down and moving.</summary>
    public static readonly System.Collections.Generic.List<(long At, bool Moving)> Sent = new();

    public const uint PEN_FLAG_BARREL = 1, PEN_FLAG_INVERTED = 2, PEN_FLAG_ERASER = 4;

    private static void PenEvent(int x, int y, uint flags, float pressure, int tiltX, int tiltY, uint penFlags = 0)
    {
        if ((flags & POINTER_FLAG_DOWN) != 0) CheckTarget();
        var info = new POINTER_TYPE_INFO { type = PT_PEN };
        info.penInfo.pointerInfo.pointerType = PT_PEN;
        info.penInfo.pointerInfo.pointerId = 0;
        info.penInfo.pointerInfo.frameId = ++s_frame;
        info.penInfo.pointerInfo.pointerFlags = flags;
        info.penInfo.pointerInfo.ptPixelLocation = new POINT { X = x, Y = y };
        info.penInfo.penFlags = penFlags;
        info.penInfo.penMask = PEN_MASK_PRESSURE | PEN_MASK_TILT_X | PEN_MASK_TILT_Y;
        info.penInfo.pressure = (uint)Math.Clamp(pressure * 1024, 0, 1024);
        info.penInfo.tiltX = tiltX;
        info.penInfo.tiltY = tiltY;
        Sent.Add((System.Diagnostics.Stopwatch.GetTimestamp(), (flags & (POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE)) == (POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE)));
        if (!InjectSyntheticPointerInput(Pen, &info, 1))
            throw new InvalidOperationException($"Pen injection failed (error {Marshal.GetLastWin32Error()}). Is the window visible and is the desktop unlocked?");
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    /// <summary>Thread.Sleep(4) otherwise lasts ~15.6 ms, which would make the fake pen report at 60 Hz instead of ~240 Hz.</summary>
    public static void UseFineTimer() => timeBeginPeriod(1);

    /// <summary>Draws one handwriting-like stroke at the device report rate (~240 Hz).</summary>
    public static void PenStroke(int x0, int y0, int length, int samples, int tilt, int hoverMs = 10)
    {
        for (int left = Math.Max(1, hoverMs / 10); left > 0; left--)
        {
            PenEvent(x0 - (left - 1), y0 - (left - 1) * 2, POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE, 0, tilt, 0);
            Thread.Sleep(10);
        }
        for (int i = 0; i <= samples; i++)
        {
            double t = i / (double)samples;
            int x = x0 + (int)(t * length);
            int y = y0 + (int)(Math.Sin(t * Math.PI * 6) * 18);
            float p = (float)(0.25 + 0.65 * Math.Sin(t * Math.PI));
            uint flags = i == 0
                ? POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN | POINTER_FLAG_FIRSTBUTTON
                : POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE | POINTER_FLAG_FIRSTBUTTON;
            PenEvent(x, y, flags, p, tilt, tilt / 3);
            Thread.Sleep(4);
        }
        PenEvent(x0 + length, y0, POINTER_FLAG_INRANGE | POINTER_FLAG_UP, 0, tilt, 0);
        Thread.Sleep(4);
        PenEvent(x0 + length, y0, POINTER_FLAG_UPDATE, 0, 0, 0); // leave range
    }

    private static void TouchFrame((int X, int Y, uint Flags)[] contacts)
    {
        if ((contacts[0].Flags & POINTER_FLAG_DOWN) != 0) CheckTarget();
        var infos = stackalloc POINTER_TYPE_INFO[contacts.Length];
        uint frame = ++s_frame;
        for (int i = 0; i < contacts.Length; i++)
        {
            infos[i] = new POINTER_TYPE_INFO { type = PT_TOUCH };
            ref var ti = ref infos[i].touchInfo;
            ti.pointerInfo.pointerType = PT_TOUCH;
            ti.pointerInfo.pointerId = (uint)i;
            ti.pointerInfo.frameId = frame;
            ti.pointerInfo.pointerFlags = contacts[i].Flags | (i == 0 ? POINTER_FLAG_PRIMARY : 0);
            ti.pointerInfo.ptPixelLocation = new POINT { X = contacts[i].X, Y = contacts[i].Y };
            ti.touchMask = TOUCH_MASK_CONTACTAREA | TOUCH_MASK_PRESSURE;
            ti.rcContact = new RECT { Left = contacts[i].X - 4, Top = contacts[i].Y - 4, Right = contacts[i].X + 4, Bottom = contacts[i].Y + 4 };
            ti.pressure = 512;
        }
        Sent.Add((System.Diagnostics.Stopwatch.GetTimestamp(), (contacts[0].Flags & (POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE)) == (POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE)));
        if (!InjectSyntheticPointerInput(Touch, infos, (uint)contacts.Length))
            throw new InvalidOperationException($"Touch injection failed (error {Marshal.GetLastWin32Error()}).");
    }

    /// <summary>The pen along given screen points at ~240 Hz, with even pressure, after hovering in for <paramref name="hoverMs"/> like a hand does.</summary>
    /// <summary>The pen moves in range without touching, from one place to another.</summary>
    public static void PenHover(int x0, int y0, int x1, int y1, int steps)
    {
        CheckTarget();
        for (int i = 0; i <= steps; i++)
        {
            PenEvent(x0 + (x1 - x0) * i / steps, y0 + (y1 - y0) * i / steps, POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE, 0, 0, 0);
            Thread.Sleep(4);
        }
    }

    public static void PenPath((int X, int Y)[] pts, float pressure = 0.5f, int hoverMs = 120, bool tail = false, bool barrel = false)
    {
        uint hover = tail ? PEN_FLAG_INVERTED : barrel ? PEN_FLAG_BARREL : 0, contact = tail ? PEN_FLAG_ERASER : hover;
        for (int left = Math.Max(1, hoverMs / 4); left > 0; left--)
        {
            PenEvent(pts[0].X - left % 3, pts[0].Y - left / 2, POINTER_FLAG_INRANGE | POINTER_FLAG_UPDATE, 0, 0, 0, hover);
            Thread.Sleep(4);
        }
        for (int i = 0; i < pts.Length; i++)
        {
            PenEvent(pts[i].X, pts[i].Y, POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_FIRSTBUTTON | (i == 0 ? POINTER_FLAG_DOWN : POINTER_FLAG_UPDATE), pressure, 0, 0, contact);
            Thread.Sleep(4);
        }
        PenEvent(pts[^1].X, pts[^1].Y, POINTER_FLAG_INRANGE | POINTER_FLAG_UP, 0, 0, 0);
        Thread.Sleep(4);
        PenEvent(pts[^1].X, pts[^1].Y, POINTER_FLAG_UPDATE, 0, 0, 0);
        Thread.Sleep(120);
    }

    /// <summary>One finger along given screen points at ~120 Hz; <paramref name="stepMs"/> sets the speed.</summary>
    public static void FingerPath((int X, int Y)[] pts, int stepMs = 8)
    {
        for (int i = 0; i < pts.Length; i++)
        {
            TouchFrame(new[] { (pts[i].X, pts[i].Y, POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | (i == 0 ? POINTER_FLAG_DOWN : POINTER_FLAG_UPDATE)) });
            Thread.Sleep(stepMs);
        }
        TouchFrame(new[] { (pts[^1].X, pts[^1].Y, (uint)POINTER_FLAG_UP) });
        Thread.Sleep(600);
    }

    /// <summary>Fingers put down and lifted together without moving.</summary>
    public static void Tap(int cx, int cy, int fingers)
    {
        const uint down = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN;
        var c = new (int X, int Y, uint Flags)[fingers];
        for (int i = 0; i < fingers; i++) c[i] = (cx + (i - fingers / 2) * 110, cy, down);
        TouchFrame(c);
        Thread.Sleep(60);
        for (int i = 0; i < fingers; i++) c[i].Flags = POINTER_FLAG_UP;
        TouchFrame(c);
        Thread.Sleep(700);
    }

    /// <summary>Two-finger drag (pan) followed by a flick, at 120 Hz.</summary>
    public static void TwoFingerPan(int cx, int cy, int dy, int frames)
    {
        const uint down = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN;
        const uint move = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE;
        TouchFrame(new[] { (cx - 60, cy, down), (cx + 60, cy, down) });
        Thread.Sleep(8);
        for (int i = 1; i <= frames; i++)
        {
            int y = cy + dy * i / frames;
            TouchFrame(new[] { (cx - 60, y, move), (cx + 60, y, move) });
            Thread.Sleep(8);
        }
        int end = cy + dy;
        TouchFrame(new[] { (cx - 60, end, POINTER_FLAG_UP), (cx + 60, end, POINTER_FLAG_UP) });
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceParams { public int Type; public uint MaxCount; public int Feedback; public IntPtr Monitor; public uint Width, Height; public int Options; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreateSyntheticPointerDevice2(DeviceParams* p);
    private static IntPtr s_touchpad;

    /// <summary>
    /// A two-finger swipe on an emulated touchpad (12 x 7.5 cm, ~130 reports a second; Windows 11 24H2), over a point of the screen.
    /// Distances are hundredths of a millimetre of finger travel. With <paramref name="spread"/> the fingers move apart instead (pinch).
    /// </summary>
    public static void TouchpadSwipe(int screenX, int screenY, int dy, int reports, int spread = 0)
    {
        const int PT_TOUCHPAD = 5;
        const uint down = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN, move = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE;
        CheckTarget();
        if (s_touchpad == IntPtr.Zero)
        {
            // Physical size, gestures only: one finger can't move the mouse or click.
            var p = new DeviceParams { Type = PT_TOUCHPAD, MaxCount = 2, Feedback = 3, Width = 12000, Height = 7500, Options = 1 | 2 };
            s_touchpad = CreateSyntheticPointerDevice2(&p);
            if (s_touchpad == IntPtr.Zero) throw new InvalidOperationException($"No emulated touchpad (error {Marshal.GetLastWin32Error()}).");
        }
        Keys.SetCursor(screenX, screenY);
        Thread.Sleep(30);
        var infos = stackalloc POINTER_TYPE_INFO[2];
        for (int i = 0; i <= reports + 1; i++)
        {
            int k = Math.Min(i, reports);
            uint flags = i == 0 ? down : i <= reports ? move : POINTER_FLAG_UP, frame = ++s_frame;
            for (int n = 0; n < 2; n++)
            {
                infos[n] = new POINTER_TYPE_INFO { type = PT_TOUCHPAD };
                ref var info = ref infos[n].touchInfo.pointerInfo;
                info.pointerType = PT_TOUCHPAD; info.pointerId = (uint)n; info.frameId = frame; info.pointerFlags = flags | (n == 0 ? POINTER_FLAG_PRIMARY : 0)
                    | (i <= reports ? POINTER_FLAG_CONFIDENCE : 0); // without it Windows takes the fingers for a palm
                info.ptHimetricLocation = new POINT { X = 6000 + (n == 0 ? -1 : 1) * (1000 + spread * k / reports), Y = 3750 - dy / 2 + dy * k / reports };
            }
            Sent.Add((System.Diagnostics.Stopwatch.GetTimestamp(), i > 0 && i <= reports));
            if (!InjectSyntheticPointerInput(s_touchpad, infos, 2)) throw new InvalidOperationException($"Touchpad injection failed (error {Marshal.GetLastWin32Error()}).");
            Thread.Sleep(7);
        }
    }

    /// <summary>Pinch zoom around a point.</summary>
    public static void Pinch(int cx, int cy, int startGap, int endGap, int frames)
    {
        const uint down = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_DOWN;
        const uint move = POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT | POINTER_FLAG_UPDATE;
        TouchFrame(new[] { (cx - startGap / 2, cy, down), (cx + startGap / 2, cy, down) });
        Thread.Sleep(8);
        int gap = startGap;
        for (int i = 1; i <= frames; i++)
        {
            gap = startGap + (endGap - startGap) * i / frames;
            TouchFrame(new[] { (cx - gap / 2, cy, move), (cx + gap / 2, cy, move) });
            Thread.Sleep(8);
        }
        TouchFrame(new[] { (cx - gap / 2, cy, POINTER_FLAG_UP), (cx + gap / 2, cy, POINTER_FLAG_UP) });
    }

    public static void Dispose()
    {
        if (s_pen != IntPtr.Zero) DestroySyntheticPointerDevice(s_pen);
        if (s_touch != IntPtr.Zero) DestroySyntheticPointerDevice(s_touch);
        if (s_touchpad != IntPtr.Zero) DestroySyntheticPointerDevice(s_touchpad);
        s_pen = s_touch = s_touchpad = IntPtr.Zero;
    }
}

/// <summary>Keyboard shortcuts and window resizing for the scenario.</summary>
internal static unsafe class Keys
{
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [DllImport("user32.dll")] private static extern uint SendInput(uint count, INPUT* inputs, int size);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);

    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hwnd, bool fAltTab);

    /// <summary>Brings the window to the front even when another process holds the foreground lock; true when it got there.</summary>
    public static bool Front(IntPtr hwnd)
    {
        ShowWindow(hwnd, 9);
        IntPtr curFg = GetForegroundWindow();
        if (curFg != IntPtr.Zero)
        {
            uint fgThread = GetWindowThreadProcessId(curFg, out _), me = GetCurrentThreadId();
            AttachThreadInput(me, fgThread, true);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            AttachThreadInput(me, fgThread, false);
        }
        else
        {
            var alt = new INPUT[2];
            alt[0] = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = VK_MENU } };
            alt[1] = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = VK_MENU, dwFlags = KEYEVENTF_KEYUP } };
            fixed (INPUT* p = alt) SendInput(2, p, sizeof(INPUT));
            SwitchToThisWindow(hwnd, true);
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        System.Threading.Thread.Sleep(300);
        return GetForegroundWindow() == hwnd;
    }
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy, mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct MOUSE
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
    }

    [DllImport("user32.dll")] private static extern uint SendInput(uint count, MOUSE* inputs, int size);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    public static void SetCursor(int x, int y) => SetCursorPos(x, y);

    /// <summary>One turn of the mouse wheel over a point (120 = one notch).</summary>
    public static void Wheel(int x, int y, int amount)
    {
        Injection.CheckTarget();
        SetCursorPos(x, y);
        var m = new MOUSE { type = 0, mi = new MOUSEINPUT { mouseData = amount, dwFlags = 0x0800 } };
        SendInput(1, &m, sizeof(MOUSE));
        Injection.Sent.Add((System.Diagnostics.Stopwatch.GetTimestamp(), false));
    }

    private const uint KEYEVENTF_KEYUP = 0x2;
    public const ushort VK_CONTROL = 0x11, VK_MENU = 0x12, VK_NEXT = 0x22, VK_PRIOR = 0x21, VK_N = 0x4E, VK_Z = 0x5A;

    public static void Chord(params ushort[] keys)
    {
        Injection.CheckTarget();
        var inputs = stackalloc INPUT[keys.Length * 2];
        for (int i = 0; i < keys.Length; i++) inputs[i] = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = keys[i] } };
        for (int i = 0; i < keys.Length; i++) inputs[keys.Length + i] = new INPUT { type = 1, ki = new KEYBDINPUT { wVk = keys[keys.Length - 1 - i], dwFlags = KEYEVENTF_KEYUP } };
        SendInput((uint)(keys.Length * 2), inputs, sizeof(INPUT));
    }

    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref Point p);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }

    /// <summary>Maximizes the window and returns where the page is now, in the shape of ready.json.</summary>
    public static System.Text.Json.JsonElement Maximize(IntPtr hwnd, System.Text.Json.JsonElement s)
    {
        Point o = default, p = default;
        GetClientRect(hwnd, out var a); ClientToScreen(hwnd, ref o);
        ShowWindow(hwnd, 3);
        System.Threading.Thread.Sleep(800);
        GetClientRect(hwnd, out var b); ClientToScreen(hwnd, ref p);
        int V(string n) => s.GetProperty(n).GetInt32();
        return System.Text.Json.JsonDocument.Parse($"{{\"x\":{V("x") - o.X + p.X},\"y\":{V("y") - o.Y + p.Y},\"width\":{V("width") + b.Right - a.Right},\"height\":{V("height") + b.Bottom - a.Bottom}}}").RootElement;
    }

    public static void Resize(IntPtr hwnd, int width, int height)
    {
        GetWindowRect(hwnd, out var r);
        SetWindowPos(hwnd, IntPtr.Zero, r.Left, r.Top, width, height, 0x0004 /*SWP_NOZORDER*/ | 0x0010 /*SWP_NOACTIVATE*/);
    }
}
