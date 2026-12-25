using System.Windows.Threading;
using Deskbridge.Core.Interfaces;
using Deskbridge.Dialogs;
using Deskbridge.Protocols.Rdp;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace Deskbridge.Services;

/// <summary>
/// The only way to show a <see cref="ContentDialog"/>. The window has a single dialog host, and
/// showing a second dialog in it silently throws out the first, so dialogs take turns here. It
/// also keeps live sessions, which always paint above WPF, out of the way of every dialog.
/// </summary>
public interface IDialogCoordinator
{
    /// <summary>True while a dialog is on screen or waiting for its turn.</summary>
    bool IsBusy { get; }

    /// <summary>
    /// Shows a dialog the person asked for. Returns null, without creating it, when another
    /// dialog is open or the app is locked.
    /// </summary>
    Task<ContentDialogResult?> TryShowAsync(Func<ContentDialogHost, ContentDialog> create);

    /// <summary>
    /// Shows a dialog the app needs an answer to, such as a sign-in prompt. Waits for its turn
    /// behind open dialogs and the lock screen.
    /// </summary>
    Task<ContentDialogResult> ShowWhenFreeAsync(Func<ContentDialogHost, ContentDialog> create);
}

/// <inheritdoc cref="IDialogCoordinator"/>
public sealed class DialogCoordinator : IDialogCoordinator
{
    private readonly IContentDialogService _dialogs;
    private readonly AirspaceSwapper _airspace;
    private readonly IAppLockState _lockState;
    private readonly Dispatcher _dispatcher;
    private readonly LinkedList<TaskCompletionSource> _waiting = new();
    private bool _open;

    public DialogCoordinator(
        IContentDialogService dialogs,
        AirspaceSwapper airspace,
        IAppLockState lockState,
        Dispatcher? dispatcher = null)
    {
        _dialogs = dialogs;
        _airspace = airspace;
        _lockState = lockState;
        _dispatcher = dispatcher ?? System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _lockState.LockStateChanged += (_, _) => _dispatcher.InvokeAsync(LetNextIn);
    }

    public bool IsBusy => _open || _waiting.Count > 0;

    public Task<ContentDialogResult?> TryShowAsync(Func<ContentDialogHost, ContentDialog> create) =>
        TryRunAsync(() => ShowAsync(create));

    public Task<ContentDialogResult> ShowWhenFreeAsync(Func<ContentDialogHost, ContentDialog> create) =>
        RunWhenFreeAsync(() => ShowAsync(create));

    /// <summary>Turn-taking for <see cref="TryShowAsync"/>, separate from WPF so it can be tested.</summary>
    internal async Task<ContentDialogResult?> TryRunAsync(Func<Task<ContentDialogResult>> show)
    {
        _dispatcher.VerifyAccess();
        if (IsBusy || _lockState.IsLocked) return null;
        _open = true;
        return await RunAsync(show);
    }

    /// <summary>Turn-taking for <see cref="ShowWhenFreeAsync"/>, separate from WPF so it can be tested.</summary>
    internal async Task<ContentDialogResult> RunWhenFreeAsync(Func<Task<ContentDialogResult>> show)
    {
        if (!_dispatcher.CheckAccess())
        {
            return await _dispatcher.InvokeAsync(() => RunWhenFreeAsync(show)).Task.Unwrap();
        }

        if (IsBusy || _lockState.IsLocked)
        {
            var turn = new TaskCompletionSource();
            _waiting.AddLast(turn);
            await turn.Task;  // LetNextIn has already marked the host as taken for us
        }
        else
        {
            _open = true;
        }
        return await RunAsync(show);
    }

    private async Task<ContentDialogResult> RunAsync(Func<Task<ContentDialogResult>> show)
    {
        try
        {
            _airspace.SnapshotAndHideAll();
            try
            {
                return await show();
            }
            finally
            {
                _airspace.RestoreAll();
            }
        }
        finally
        {
            _open = false;
            // Later rather than now: a closing dialog gives focus back to what had it before, and
            // that must not land after the next dialog has taken it.
            _ = _dispatcher.InvokeAsync(LetNextIn, DispatcherPriority.Background);
        }
    }

    private void LetNextIn()
    {
        if (_open || _lockState.IsLocked || _waiting.First is not { } next) return;
        _waiting.RemoveFirst();
        _open = true;
        next.Value.SetResult();
    }

    private Task<ContentDialogResult> ShowAsync(Func<ContentDialogHost, ContentDialog> create)
    {
        var host = _dialogs.GetDialogHostEx()
            ?? throw new InvalidOperationException("The window has no dialog host yet.");
        var dialog = create(host);
        dialog.Loaded += AlignContent;
        return dialog.ShowAsync();
    }

    /// <summary>
    /// WPF-UI keeps 12 pixels free beside the content for a scroll bar, so fields end short of the
    /// buttons under them. This moves the scroll bar into the dialog's side margin.
    /// </summary>
    private static void AlignContent(object sender, System.Windows.RoutedEventArgs e)
    {
        var dialog = (ContentDialog)sender;
        dialog.Loaded -= AlignContent;
        if (dialog.Template?.FindName("PART_ContentScroll", dialog) is not System.Windows.FrameworkElement scroll) return;
        scroll.Margin = dialog is CommandPaletteDialog ? new(-12, 0, -24, -8) : new(0, 20, -12, 20);
        // Otherwise it can take the keyboard focus, and then has an outline all around the content.
        scroll.Focusable = false;
    }
}
