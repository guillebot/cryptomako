using CryptoMako.App;

namespace CryptoMako.Desktop;

/// <summary>
/// Custom entry point (DISABLE_XAML_GENERATED_MAIN): enforce a single running instance before
/// WinUI, CfAPI or backup services start. A second launch asks the first to show its window and exits 0.
/// </summary>
public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        SingleInstanceGuard? guard = null;
        try
        {
            guard = SingleInstanceGuard.ForCurrentConfig();
            if (!guard.TryAcquire())
            {
                // Let the running instance take the foreground even though we are the one being launched.
                try { AllowSetForegroundWindow(AsfwAny); } catch { /* ignore */ }
                guard.SignalExistingInstance();
                guard.Dispose();
                Environment.ExitCode = 0;
                return;
            }
        }
        catch (Exception ex)
        {
            // Never block startup because the guard itself failed.
            System.Diagnostics.Debug.WriteLine("single-instance guard: " + ex);
        }

        App.SingleInstance = guard;
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Microsoft.UI.Xaml.Application.Start(_ =>
            {
                var context = new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                    Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
        }
        finally
        {
            App.SingleInstance = null;
            try { guard?.Dispose(); } catch { /* ignore */ }
        }
    }

    private const int AsfwAny = -1;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}

