using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Deskbridge;

/// <summary>
/// Keeps a second Deskbridge of the same Windows user from starting. Two of them would overwrite
/// each other's connections file. The second one brings the first to the front instead.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    /// <summary>Started by the crash dialog, while the old process is still closing.</summary>
    internal const string RestartArgument = "--restarted";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle show)
    {
        _mutex = mutex;
        _show = show;
    }

    /// <summary>One name per user, for all of their Windows sessions.</summary>
    internal static string NameForCurrentUser() => $"Deskbridge.{WindowsIdentity.GetCurrent().User?.Value}";

    /// <summary>Returns null when another Deskbridge has been running for longer than the wait.</summary>
    internal static SingleInstance? TryStart(string name, TimeSpan wait)
    {
        var mutex = new Mutex(false, $@"Global\{name}");
        bool mine;
        try
        {
            mine = mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            mine = true;  // the other one crashed or was ended
        }
        if (!mine)
        {
            mutex.Dispose();
            return null;
        }
        return new SingleInstance(mutex, new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.show"));
    }

    /// <summary>Whether another Deskbridge of this user is open. Takes nothing and waits for nothing.</summary>
    internal static bool IsRunning(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting($@"Global\{name}", out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return true;  // it exists, even if this process may not open it
        }
    }

    /// <summary>
    /// Asks the running Deskbridge to come to the front. False when it runs in another Windows
    /// session of this user, where it can't be reached.
    /// </summary>
    internal static bool ShowRunning(string name)
    {
        if (!EventWaitHandle.TryOpenExisting($@"Local\{name}.show", out var show)) return false;
        using (show)
        {
            // Windows only lets the program the person is using put a window in front.
            AllowSetForegroundWindow(AnyProcess);
            return show.Set();
        }
    }

    /// <summary>Calls back, on a thread pool thread, each time a second Deskbridge is started.</summary>
    internal void OnShowRequested(Action callback) =>
        _wait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => callback(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show.Dispose();
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }

    private const int AnyProcess = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
