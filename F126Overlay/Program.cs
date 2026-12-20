using System.Diagnostics;
using System.Windows;
using F126Telemetry;

namespace F126Overlay;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        int snap = Array.IndexOf(args, "--snapshot");
        if (snap >= 0)
        {
            Snapshot.Run(snap + 1 < args.Length ? args[snap + 1] : "snapshots");
            return;
        }

        // Only one copy at a time: two copies would fight over the UDP port and keep
        // restarting each other's PresentMon session.
        using var single = new Mutex(true, @"Local\F126OverlayStudio", out bool first);
        if (!first)
        {
            MessageBox.Show("F1 26 Overlay Studio is already running.", "F1 26 Overlay Studio");
            return;
        }

        // The game always gets the CPU first; the overlays only need a sliver of it.
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* not allowed */ }

        // A previous run that was force-closed may have left PresentMon or its tracing session behind.
        FpsMonitor.CleanUpLeftovers();

        var settings = Settings.Load();
        var logger = settings.LogLaps ? new LapLogger(Settings.LapLogDir) : null;
        var hub = new TelemetryHub(logger);
        using var cts = new CancellationTokenSource();
        using var listener = new UdpListener(hub);

        string? error = listener.Start(settings.Port);

        if (args.Contains("--demo") && error == null)
            Task.Run(() => DemoSender.Run(settings.Port, cts.Token));

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        try
        {
            app.Run(new ControlWindow(hub, settings, listener, error, cts.Token));
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            settings.Save();
            // Belt and braces: if the window didn't get to clean up (e.g. a crash), end the tracing session now.
            FpsMonitor.CleanUpLeftovers();
        }
    }
}
