using System.Windows;

namespace IslandOne;

public partial class App : Application
{
    private static Mutex? _singleInstance;

    /// <summary>Shared user settings (loaded once at startup).</summary>
    public static AppSettings Settings { get; } = AppSettings.Load();

    protected override void OnStartup(StartupEventArgs e)
    {
        // Only one Island One at a time. When we were relaunched with administrator permission the
        // old copy is still closing, so wait for it briefly instead of quitting right away.
        bool relaunched = e.Args.Contains("--elevated");
        int attempts = relaunched ? 25 : 1;
        bool created = false;

        for (int i = 0; i < attempts && !created; i++)
        {
            _singleInstance = new Mutex(true, "IslandOne.SingleInstance", out created);
            if (!created)
            {
                _singleInstance.Dispose();
                _singleInstance = null;
                if (i < attempts - 1) Thread.Sleep(200);
            }
        }

        if (!created)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstance?.ReleaseMutex(); } catch { }
        _singleInstance?.Dispose();
        _singleInstance = null;
        base.OnExit(e);
    }
}
