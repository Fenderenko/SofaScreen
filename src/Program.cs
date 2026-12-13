// Entry point: one running copy, command line switches, and recovery after a crash.
using System;
using System.Reflection;
using System.Threading;
using System.Windows;

[assembly: AssemblyTitle("SofaScreen")]
[assembly: AssemblyVersion("1.0.1.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

static class Program
{
    public const string Version = "1.0.1";
    public const string Site = "https://github.com/Fenderenko/SofaScreen";
    const string StopEvent = @"Local\TVCast.Stop", ShowEvent = @"Local\TVCast.Show", ConnectEvent = @"Local\TVCast.Connect", RunMutex = @"Local\TVCast.Session";

    static bool Signal(string name) { EventWaitHandle e; return EventWaitHandle.TryOpenExisting(name, out e) && e.Set(); }

    // No switch opens the window; /connect also starts showing on the last TV; /stop ends it; /tray starts hidden.
    [STAThread]
    static int Main(string[] args)
    {
        Func<string, bool> has = name => Array.IndexOf(args, name) >= 0;
        if (args.Length == 2 && args[0] == "/firewall") return Firewall.Apply(args[1]);
        bool first;
        using (var mutex = new Mutex(true, RunMutex, out first))
        {
            if (!first) { Signal(has("/stop") ? StopEvent : has("/connect") ? ConnectEvent : ShowEvent); return 0; }
            Log.Reset(); Settings.Load();
            // No session is running here, so stored sound changes can only be left over from a crash.
            SoundState.Restore();
            Autostart.Refresh();
            if (has("/stop")) return 0;

            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (s, e) => { Log.Write("window: {0}", e.Exception); e.Handled = true; };
            var window = new MainWindow(); app.MainWindow = window.View;
            app.SessionEnding += (s, e) => window.Shutdown();
            Listen(StopEvent, window, window.Disconnect);
            Listen(ShowEvent, window, window.Reveal);
            Listen(ConnectEvent, window, () => { window.Reveal(); window.ConnectLast(); });
            if (has("/connect") || Settings.Current.AutoConnect) window.View.Dispatcher.BeginInvoke(new Action(window.ConnectLast));
            if (has("/tray")) { window.StayInTray(); app.Run(); } else app.Run(window.View);
        }
        return 0;
    }

    static void Listen(string name, MainWindow window, Action action)
    {
        var e = new EventWaitHandle(false, EventResetMode.AutoReset, name);
        ThreadPool.RegisterWaitForSingleObject(e, (s, t) => { try { window.View.Dispatcher.BeginInvoke(action); } catch { } }, null, -1, false);
    }
}
