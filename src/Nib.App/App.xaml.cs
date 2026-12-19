using System;
using System.Runtime;
using Microsoft.UI.Xaml;
using Nib.App.Diagnostics;
using Nib.App.Services;
using Nib.Core.Diagnostics;

namespace Nib.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        // Ink and render loops are allocation-light; keep gen2 collections from ever blocking a stroke.
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        // Windows objects made on pool threads (handwriting) belong to the shared apartment of those threads. When the last of
        // them ends, the apartment went with it and releasing such an object later crashed in Windows' inking library.
        Platform.SpellCheck.KeepSharedApartment();
        InitializeComponent();
        UnhandledException += (_, e) => CrashLog.Write(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write(e.ExceptionObject as Exception);
    }

    /// <summary>
    /// Test runs: writes down every exception where it is thrown, caught or not. One that escapes a dispatcher callback ends the
    /// app inside Windows without reaching <see cref="UnhandledException"/>, so nothing else says what it was.
    /// </summary>
    private static void LogEveryException(string folder)
    {
        string path = System.IO.Path.Combine(folder, "exceptions.log");
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (t_logging) return;
            t_logging = true;
            try { System.IO.File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} thread {Environment.CurrentManagedThreadId}: {e.Exception.GetType()}: {e.Exception.Message}\n{Environment.StackTrace}\n\n"); }
            catch (Exception) { }
            finally { t_logging = false; }
        };
    }

    [ThreadStatic] private static bool t_logging;

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            StartupClock.Mark("OnLaunched");
            var options = LaunchOptions.Parse(Environment.GetCommandLineArgs());
            if (options is { PerfMode: true, PerfOut: { } perfOut }) LogEveryException(perfOut);
            // A restart after changing the notebook location: wait for the old process to release its database, then apply the change.
            if (options.WaitForPid > 0) DataLocation.WaitForPredecessor(options.WaitForPid);
            // Nib is already open on these notebooks: bring that window forward instead of opening a second one on the same
            // database. Before anything else touches the data folder (a pending move must only ever run once, in one process).
            if (Platform.SingleInstance.FindRunning(options, options.WaitForPid) is { } running)
            {
                if (await Platform.SingleInstance.RedirectAsync(running, options))
                {
                    Exit();
                    return;
                }
            }
            if (options.DataFolder is null) DataLocation.ApplyPending();
            var window = new MainWindow(options);
            _window = window;
            Platform.SingleInstance.OnRedirected(() => window.DispatcherQueue.TryEnqueue(window.BringToFront));
            window.Activate();
            StartupClock.Mark("WindowActivated");
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            throw;
        }
    }
}
