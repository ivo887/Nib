using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;

namespace Nib.App.Platform;

/// <summary>
/// Creates a transparent WinUI 3 <see cref="InputCursor"/> for the page's <see cref="InputPointerSource"/> when the user
/// wants no Windows cursor over the page (or Nib draws its own pointer). Because the blank cursor belongs solely to the
/// page's <see cref="InputPointerSource"/>, the toolbar, menus, dialogs and other apps always keep their normal cursor
/// immediately, with no global cursor mutation and no <c>ShowCursor</c> counter issues.
/// Versions up to 0.6.4 swapped the system-wide "cross" cursor for a blank one instead; <see cref="RecoverAfterCrash"/>
/// still undoes a swap that one of them left behind.
/// </summary>
internal static unsafe class CursorHider
{
    private const uint SPI_SETCURSORS = 0x0057;
    private const int SM_CXCURSOR = 13;
    private const int SM_CYCURSOR = 14;
    // IInputCursorStaticsInterop from Microsoft.UI.Input.InputCursor.Interop.h (Windows App SDK)
    private static readonly Guid IID_IInputCursorStaticsInterop = new("ac6f5065-90c4-46ce-beb7-05e138e54117");

    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandleW(IntPtr moduleName);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CreateCursor(IntPtr hInstance, int xHotSpot, int yHotSpot, int width, int height, byte[] andPlane, byte[] xorPlane);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, IntPtr pv, uint winIni);

    private static readonly object s_gate = new();
    private static IntPtr s_blankHcursor;

    /// <summary>Call once at startup: reloads the system cursors if an older Nib crashed while the cross was blank.</summary>
    public static void RecoverAfterCrash(string dataFolder)
    {
        try
        {
            string marker = Path.Combine(dataFolder, "cursor-blanked");
            if (!File.Exists(marker)) return;
            SystemParametersInfoW(SPI_SETCURSORS, 0, IntPtr.Zero, 0); // every system cursor from the user's scheme
            File.Delete(marker);
        }
        catch (Exception) { /* cosmetic only */ }
    }

    /// <summary>
    /// Creates a fully transparent <see cref="InputCursor"/> backed by a blank monochrome Win32 cursor, safe under Native AOT.
    /// Returns null if the platform cannot create it (caller falls back to a system cursor).
    /// </summary>
    public static InputCursor? CreateBlankCursor()
    {
        try
        {
            IntPtr hCursor = EnsureBlankHCursor();
            if (hCursor == IntPtr.Zero)
            {
                Services.CrashLog.Write(new InvalidOperationException($"CreateBlankCursor: CreateCursor failed (err {Marshal.GetLastWin32Error()})."));
                return null;
            }

            using var factory = WinRT.ActivationFactory.Get("Microsoft.UI.Input.InputCursor");
            var iid = IID_IInputCursorStaticsInterop;
            int qi = Marshal.QueryInterface(factory.ThisPtr, in iid, out IntPtr interop);
            if (qi != 0 || interop == IntPtr.Zero)
            {
                Services.CrashLog.Write(new InvalidOperationException($"CreateBlankCursor: QueryInterface(IInputCursorStaticsInterop) failed (0x{qi:X8})."));
                return null;
            }
            try
            {
                // IUnknown (0..2), IInspectable (3..5), IInputCursorStaticsInterop::CreateFromHCursor (slot 6).
                var vtbl = *(IntPtr**)interop;
                var createFromHCursor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)vtbl[6];
                int hr = createFromHCursor(interop, hCursor, out IntPtr cursorAbi);
                if (hr < 0 || cursorAbi == IntPtr.Zero)
                {
                    Services.CrashLog.Write(new InvalidOperationException($"CreateBlankCursor: CreateFromHCursor failed (0x{hr:X8})."));
                    return null;
                }
                try { return InputCursor.FromAbi(cursorAbi); }
                finally { Marshal.Release(cursorAbi); }
            }
            finally
            {
                Marshal.Release(interop);
            }
        }
        catch (Exception e)
        {
            Services.CrashLog.Write(e);
            return null;
        }
    }

    private static IntPtr EnsureBlankHCursor()
    {
        lock (s_gate)
        {
            if (s_blankHcursor != IntPtr.Zero) return s_blankHcursor;
            int w = GetSystemMetrics(SM_CXCURSOR);
            int h = GetSystemMetrics(SM_CYCURSOR);
            if (w <= 0) w = 32;
            if (h <= 0) h = 32;
            int rowBytes = ((w + 15) >> 4) << 1; // WORD-aligned scanline
            var andPlane = new byte[rowBytes * h];
            Array.Fill(andPlane, (byte)0xFF);    // AND = 1, XOR = 0 => 100% transparent
            var xorPlane = new byte[rowBytes * h];
            s_blankHcursor = CreateCursor(GetModuleHandleW(IntPtr.Zero), 0, 0, w, h, andPlane, xorPlane);
            return s_blankHcursor;
        }
    }
}
