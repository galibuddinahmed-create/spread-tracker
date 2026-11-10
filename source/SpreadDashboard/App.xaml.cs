using System.Threading;
using System.Windows;
using SpreadSentinel.Engine;

namespace SpreadSentinel;

public partial class App : Application
{
    Mutex instance;
    EventWaitHandle showSignal;
    readonly CancellationTokenSource stop = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        // one copy at a time: a second start just brings the window forward
        instance = new Mutex(true, @"Local\SpreadSentinel.Desktop", out bool first);
        showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SpreadSentinel.Desktop.Show");
        if (!first)
        {
            showSignal.Set();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, a) => { Log.Write("error: " + a.Exception); a.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.Write("fatal: " + a.ExceptionObject);

        Config.Load();
        Log.Write($"Spread Sentinel {typeof(App).Assembly.GetName().Version}, data folder {Config.DataDir}");
        Theme.Init();

        var win = new MainWindow();
        MainWindow = win;
        win.Show();

        new Thread(() =>
        {
            while (showSignal.WaitOne())
                Dispatcher.BeginInvoke(win.BringToFront);
        }) { IsBackground = true, Name = "show-signal" }.Start();
        new Thread(() => Summaries.RunIndexer(stop.Token)) { IsBackground = true, Name = "indexer", Priority = ThreadPriority.BelowNormal }.Start();
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        stop.Cancel();
        base.OnExit(e);
    }
}
