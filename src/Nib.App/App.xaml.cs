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
        InitializeComponent();
        UnhandledException += (_, e) => CrashLog.Write(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write(e.ExceptionObject as Exception);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            StartupClock.Mark("OnLaunched");
            var options = LaunchOptions.Parse(Environment.GetCommandLineArgs());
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
