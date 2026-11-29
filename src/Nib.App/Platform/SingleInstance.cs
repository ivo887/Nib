using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Windows.AppLifecycle;
using Nib.App.Services;

namespace Nib.App.Platform;

/// <summary>
/// One Nib per set of notebooks. A second Nib on the same database kept its own copy of each page in memory and saved over
/// the first one's edits (strokes erased in one window came back from the other). A second launch now hands itself to the
/// running Nib, which brings its window forward, and exits. If a previous process is stuck headless (window closed or hung
/// across an MSI upgrade), it is terminated and replaced cleanly so Nib never fails to launch.
/// </summary>
internal static class SingleInstance
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>Puts the window in front (allowed: the redirecting launch granted this process the foreground).</summary>
    public static void Foreground(IntPtr hwnd)
    {
        try { SetForegroundWindow(hwnd); }
        catch (Exception) { }
    }

    /// <summary>
    /// Registers this process as the Nib for its notebooks. Returns the instance that already has them open, or null when this
    /// process is now the owner (also when the previous owner is a headless/unresponsive zombie or anything fails: never refuse to start).
    /// </summary>
    /// <param name="predecessorPid">A Nib that is closing for a restart (--wait-for): never redirect to it.</param>
    public static AppInstance? FindRunning(LaunchOptions options, int predecessorPid)
    {
        try
        {
            string key = Key(options);
            var main = AppInstance.FindOrRegisterForKey(key);
            if (main.IsCurrent) return null;
            if (predecessorPid > 0 && main.ProcessId == (uint)predecessorPid) return null;
            if (!EnsureHealthyOwner(main.ProcessId))
            {
                // The stale owner was terminated: claim the registration for this process.
                try { main = AppInstance.FindOrRegisterForKey(key); } catch { }
                return null;
            }
            return main;
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            return null;
        }
    }

    /// <summary>
    /// Verifies that <paramref name="pid"/> is a live, responsive Nib process with a visible window.
    /// If it is a headless or hung zombie (e.g. left behind after an interrupted close or MSI upgrade),
    /// terminates it and returns false so the new launch takes over instead of silently exiting.
    /// </summary>
    private static bool EnsureHealthyOwner(uint pid)
    {
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;
        Process? proc = null;
        try
        {
            proc = Process.GetProcessById((int)pid);
            if (proc.HasExited) return false;
            bool healthy = proc.Responding && HasVisibleWindow(pid);
            if (healthy) return true;

            // Give a brand-new instance (< 4 s old) a brief grace window to activate its main window so rapid double-clicks
            // never kill a healthy starting process.
            bool starting = false;
            try { starting = (DateTime.UtcNow - proc.StartTime.ToUniversalTime()) < TimeSpan.FromSeconds(4); } catch { }
            if (starting)
            {
                for (int i = 0; i < 15 && !proc.HasExited; i++)
                {
                    System.Threading.Thread.Sleep(100);
                    if (proc.Responding && HasVisibleWindow(pid)) return true;
                }
                if (proc.HasExited) return false;
            }

            try { proc.Kill(); proc.WaitForExit(1500); }
            catch (Exception) { }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static bool HasVisibleWindow(uint pid)
    {
        bool found = false;
        try
        {
            EnumWindows((hWnd, _) =>
            {
                GetWindowThreadProcessId(hWnd, out uint windowPid);
                if (windowPid == pid && IsWindowVisible(hWnd))
                {
                    found = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception) { }
        return found;
    }

    /// <summary>
    /// The scope is the default data folder (every launch without --data shares its location pointer and pending moves, wherever
    /// the notebooks themselves live) or the --data folder. Hashed: a stable key of fixed length.
    /// </summary>
    private static string Key(LaunchOptions options)
    {
        string scope = Path.GetFullPath(options.DataFolder ?? DataLocation.DefaultFolder).TrimEnd('\\', '/').ToUpperInvariant();
        return "Nib-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)), 0, 12);
    }

    /// <summary>Hands this launch to the running Nib and lets it take the foreground. Returns false if redirection failed or timed out.</summary>
    public static async Task<bool> RedirectAsync(AppInstance running, LaunchOptions options)
    {
        try { AllowSetForegroundWindow(running.ProcessId); }
        catch (Exception) { }
        try
        {
            var redirectTask = running.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs()).AsTask();
            var completed = await Task.WhenAny(redirectTask, Task.Delay(2000));
            if (completed == redirectTask)
            {
                await redirectTask;
                return true;
            }
        }
        catch (Exception e) { CrashLog.Write(e); }

        // Redirection timed out or failed: terminate the stuck instance and claim single-instance registration for this process.
        try
        {
            using var stuck = Process.GetProcessById((int)running.ProcessId);
            if (!stuck.HasExited) { stuck.Kill(); stuck.WaitForExit(1000); }
        }
        catch (Exception) { }
        try { _ = AppInstance.FindOrRegisterForKey(Key(options)); }
        catch (Exception) { }
        return false;
    }

    /// <summary>Calls <paramref name="onRedirected"/> (on a background thread) whenever another launch is handed to this Nib.</summary>
    public static void OnRedirected(Action onRedirected)
    {
        try { AppInstance.GetCurrent().Activated += (_, _) => onRedirected(); }
        catch (Exception e) { CrashLog.Write(e); }
    }
}
