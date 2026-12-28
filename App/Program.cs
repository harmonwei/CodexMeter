using System;
using System.Threading;
using System.Windows;

namespace CodexMeter;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexMeter.Show", out bool first);
        if (!first)
        {
            wake.Set();
            return 0;
        }

        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var window = new MeterWindow();
            var listener = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) =>
                app.Dispatcher.InvokeAsync(window.Reveal), null, Timeout.Infinite, false);
            try { return app.Run(window); }
            finally { listener.Unregister(null); }
        }
        catch (Exception error)
        {
            MessageBox.Show($"CodexMeter 无法继续运行。\n{error.GetBaseException().Message}",
                "CodexMeter", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
