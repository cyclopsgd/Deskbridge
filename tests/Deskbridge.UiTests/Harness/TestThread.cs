using System.Runtime.ExceptionServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

// There is one application, so two tests can never run at the same time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Deskbridge.UiTests.Harness;

/// <summary>
/// The one thread that has the WPF application on it. Every UI test runs there, one after the
/// other, each with a window and services of its own.
/// </summary>
internal static class TestThread
{
    private static readonly Lazy<App> App = new(Start);

    private static App Start()
    {
        App? app = null;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            // The same result on every machine, whatever graphics card and driver it has.
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            app = new App(startsItself: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            Deskbridge.App.ApplyTheme();
            app.Dispatcher.BeginInvoke(ready.Set);
            app.Run();
        })
        { IsBackground = true, Name = "UI tests" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!ready.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("The application did not start.");
        return app!;
    }

    public static async Task Run(Func<App, Task> test)
    {
        var app = App.Value;
        ExceptionDispatchInfo? failure = null;
        // A crash in an event handler must fail the test and leave the thread alive for the next.
        DispatcherUnhandledExceptionEventHandler onCrash = (_, e) =>
        {
            failure ??= ExceptionDispatchInfo.Capture(e.Exception);
            e.Handled = true;
        };
        app.DispatcherUnhandledException += onCrash;
        try
        {
            await app.Dispatcher.InvokeAsync(async () =>
            {
                try { await test(app); }
                catch (Exception ex) { failure ??= ExceptionDispatchInfo.Capture(ex); }
            }).Task.Unwrap();
        }
        finally
        {
            app.DispatcherUnhandledException -= onCrash;
        }
        failure?.Throw();
    }
}
