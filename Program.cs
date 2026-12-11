using System;
using System.Linq;
using System.ServiceProcess;
using System.Threading;
using FanPilot.Service;

namespace FanPilot;

public static class Program
{
    public const string ShowEventName = @"Local\FanPilot.ShowWindow";

    [STAThread]
    public static int Main(string[] args)
    {
        string verb = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        switch (verb)
        {
            case "--service":
                ServiceBase.Run(new FanService());
                return 0;
            // Used by FanPilot Setup (and the window's Repair button); not meant to be run by hand.
            case "--install":
                return Installer.Install();
            case "--uninstall":
                return Installer.Uninstall();
        }

        // One window at a time: a second launch just brings the first one forward.
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out bool createdNew);
        if (!createdNew)
        {
            showEvent.Set();
            return 0;
        }

        var app = new App { StartHidden = args.Contains("--tray", StringComparer.OrdinalIgnoreCase), ShowEvent = showEvent };
        app.InitializeComponent();
        return app.Run();
    }
}
