using System;
using System.Threading;
using System.Windows;
using LegionPad.Core;

namespace LegionPad;

public partial class App : Application
{
    private Mutex? _single;
    private Engine? _engine;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _single = new Mutex(true, @"Global\LegionPad.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("LegionPad is already running. Look for it in the system tray.", "LegionPad");
            Shutdown();
            return;
        }

        AppSettings settings = AppSettings.Load();

        _engine = new Engine(settings);
        _engine.Start();

        var window = new MainWindow(_engine);
        if (settings.StartMinimized)
            window.StartInTray();
        else
            window.Show();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Windows shutting down / signing out: OnExit may not run, so unhide now
        _engine?.Dispose();
        _engine = null;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // unhide the physical pad and remove the virtual DS4 before leaving
        _engine?.Dispose();
        _engine?.Settings.Save();
        try { _single?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
