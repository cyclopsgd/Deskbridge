using System.Windows.Threading;

namespace Deskbridge.Services;

/// <summary>
/// Gets event handlers onto the thread that owns the window. The event bus runs handlers on
/// whichever thread published, and the update check publishes from the thread pool; WPF refuses
/// changes to a bound collection from there.
/// </summary>
internal sealed class UiThread
{
    /// <summary>The thread this was created on, if it runs a dispatcher. Unit tests may have none.</summary>
    private readonly Dispatcher? _dispatcher = Dispatcher.FromThread(Thread.CurrentThread);

    /// <summary>Runs now when already on the right thread, otherwise as soon as that thread is free.</summary>
    public void Run(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess()) action();
        else _dispatcher.InvokeAsync(action);
    }
}
