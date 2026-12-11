using System.Threading;
using System.Windows;
using FanPilot.UI;

namespace FanPilot;

public partial class App : Application
{
    public bool StartHidden { get; init; }
    public EventWaitHandle? ShowEvent { get; init; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        // Without this, "keep running in the tray" would cancel Windows shutdown, signing out, and installers closing FanPilot.
        SessionEnding += (_, _) => window.ExitForSessionEnd();
        if (!StartHidden) window.Show();

        // A second launch signals this event; bring the window forward.
        if (ShowEvent != null)
        {
            var listener = new Thread(() =>
            {
                try
                {
                    while (ShowEvent.WaitOne())
                        Dispatcher.BeginInvoke(window.ShowFromTray);
                }
                catch (System.ObjectDisposedException) { }
            }) { IsBackground = true, Name = "FanPilot show listener" };
            listener.Start();
        }
    }
}
