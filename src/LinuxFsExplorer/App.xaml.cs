using System;
using System.Linq;
using System.Threading;
using System.Windows;

namespace LinuxFsExplorer;

public partial class App : Application
{
    private Mutex? _single;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var code = await SelfTest.RunAsync(e.Args[1], e.Args.Length >= 3 ? e.Args[2] : null);
            Shutdown(code);
            return;
        }

        if (e.Args.Length >= 2 && e.Args[0] == "--selftest-disk")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var code = await SelfTest.RunDiskAsync(int.Parse(e.Args[1]), e.Args.Contains("--rw"), null);
            Shutdown(code);
            return;
        }

        if (e.Args.Length >= 4 && e.Args[0] == "--selftest-clone-window")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var code = await CloneWindowTest.RunAsync(e.Args[1], e.Args[2], e.Args[3], e.Args.Length >= 5 ? e.Args[4] : "en");
            Shutdown(code);
            return;
        }

        if (e.Args.Length >= 3 && e.Args[0] == "--selftest-clone")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var code = await CloneSelfTest.RunAsync(e.Args[1], e.Args[2], e.Args[3..]);
            Shutdown(code);
            return;
        }

        Core.Loc.SetLanguage(Core.Settings.Load().Language);

        // One instance at a time: mounts and NBD devices are shared state inside WSL.
        _single = new Mutex(true, @"Local\LinuxFsExplorer.SingleInstance", out var created);
        if (!created && !(e.Args.Length > 0 && e.Args[0] == "--elevated-restart"))
        {
            MessageBox.Show(Core.Loc.T("GUI Linux Filesystem Explorer for Windows is already running."), "GUI Linux Filesystem Explorer for Windows",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        if (!created)
        {
            // Restarted elevated: wait for the old instance to release the mutex.
            try { _single.WaitOne(TimeSpan.FromSeconds(30)); } catch (AbandonedMutexException) { }
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "GUI Linux Filesystem Explorer for Windows", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        var w = new MainWindow();
        MainWindow = w;
        w.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _single?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
