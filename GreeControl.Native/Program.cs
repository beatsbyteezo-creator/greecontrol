using System.Threading;

namespace GreeControl.Native;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var reopen = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\GreeControl.Reopen", out var firstInstance);
        if (!firstInstance)
        {
            reopen.Set();
            return;
        }

        var app = new System.Windows.Application();
        var panel = new Form1();
        var registration = ThreadPool.RegisterWaitForSingleObject(reopen, (_, _) =>
        {
            app.Dispatcher.BeginInvoke(panel.RestoreFromTray);
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        try
        {
            app.Run(panel);
        }
        finally
        {
            registration.Unregister(null);
        }
    }
}
