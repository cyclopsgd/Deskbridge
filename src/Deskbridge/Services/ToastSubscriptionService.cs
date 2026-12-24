using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.ViewModels;
using Wpf.Ui.Controls;

namespace Deskbridge.Services;

/// <summary>
/// Phase 6 Plan 06-02 (NOTF-01 / NOTF-02 / NOTF-03): turns bus events into toasts, with the text
/// and durations from 06-UI-SPEC.md §Toast Copywriting. Resolved in <c>App.OnStartup</c> so it is
/// listening before the first connection is opened. Never shows dialogs (D-08).
///
/// <para>A connection that is reconnecting has at most one toast. Each attempt replaces the one
/// before it, and the outcome replaces the last.</para>
/// </summary>
public sealed class ToastSubscriptionService
{
    private readonly ToastStackViewModel _stack;
    private readonly ITabHostManager _tabs;
    private readonly UiThread _ui = new();
    private readonly Dictionary<Guid, ToastItemViewModel> _reconnecting = new();

    public ToastSubscriptionService(IEventBus bus, ToastStackViewModel stack, ITabHostManager tabs)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(tabs);
        _stack = stack;
        _tabs = tabs;

        bus.Subscribe<ConnectionEstablishedEvent>(this, e => _ui.Run(() => OnConnected(e)));
        bus.Subscribe<ConnectionClosedEvent>(this, e => _ui.Run(() => OnClosed(e)));
        bus.Subscribe<ReconnectingEvent>(this, e => _ui.Run(() => OnReconnecting(e)));
        bus.Subscribe<ConnectionFailedEvent>(this, e => _ui.Run(() => OnFailed(e)));
        bus.Subscribe<TabStateChangedEvent>(this, e => _ui.Run(() => OnTabStateChanged(e)));
        // The tab that is on screen now says it itself.
        bus.Subscribe<TabSwitchedEvent>(this, e => _ui.Run(() => EndReconnecting(e.ActiveId)));
        bus.Subscribe<TabClosedEvent>(this, e => _ui.Run(() => EndReconnecting(e.ConnectionId)));
        bus.Subscribe<UpdateAvailableEvent>(this, e => _ui.Run(() => OnUpdateAvailable(e)));
        bus.Subscribe<ConnectionImportedEvent>(this, e => _ui.Run(() => OnImported(e)));
    }

    private void OnConnected(ConnectionEstablishedEvent e)
    {
        var host = e.Connection.Hostname;
        if (EndReconnecting(e.Connection.Id))
        {
            Info("Reconnected", $"Reconnection to {host} succeeded.", seconds: 3);
        }
        else if (!IsOnScreen(e.Connection))
        {
            Info("Connected", $"Connected to {host}.", seconds: 2);
        }
    }

    private void OnClosed(ConnectionClosedEvent e)
    {
        // D-08: no toast for something the person just did themselves.
        if (e.Reason == DisconnectReason.UserInitiated) return;
        Info("Disconnected", $"Disconnected from {e.Connection.Hostname}.", seconds: 3);
    }

    private void OnReconnecting(ReconnectingEvent e)
    {
        EndReconnecting(e.Connection.Id);
        if (IsOnScreen(e.Connection)) return;
        _reconnecting[e.Connection.Id] = _stack.Push(
            "Reconnecting",
            $"Connection to {e.Connection.Hostname} lost — attempt {e.Attempt}/20.",
            ControlAppearance.Caution,
            SymbolRegular.ArrowClockwise24,
            duration: null);
    }

    private void OnTabStateChanged(TabStateChangedEvent e)
    {
        // Retrying stopped: it ran out of attempts or was cancelled. The overlay says so.
        if (e.State == TabState.Error) EndReconnecting(e.ConnectionId);
    }

    private void OnFailed(ConnectionFailedEvent e)
    {
        // One failed try out of twenty is not news, and the overlay is counting them.
        if (e.IsReconnectAttempt) return;

        EndReconnecting(e.Connection.Id);
        _stack.Push(
            "Connection failed",
            $"Could not connect to {e.Connection.Hostname}. {e.Reason.TrimEnd('.')}.",
            ControlAppearance.Danger,
            SymbolRegular.ErrorCircle24,
            duration: null);
    }

    private void OnUpdateAvailable(UpdateAvailableEvent e) =>
        _stack.Push(
            "Update available",
            $"Deskbridge {e.Version} is ready to install.",
            ControlAppearance.Info,
            SymbolRegular.Info24,
            duration: null);

    private void OnImported(ConnectionImportedEvent e) =>
        Info("Import complete", $"Imported {(e.Count == 1 ? "1 connection" : $"{e.Count} connections")} from {e.Source}.", seconds: 3);

    /// <summary>The open tab shows for itself that it connected or is reconnecting. A toast on top
    /// would only cover it, and the reconnect screen's buttons with it.</summary>
    private bool IsOnScreen(ConnectionModel connection) => _tabs.ActiveId == connection.Id;

    /// <summary>Removes the "Reconnecting" toast. Returns whether there was one.</summary>
    private bool EndReconnecting(Guid connectionId)
    {
        if (!_reconnecting.Remove(connectionId, out var toast)) return false;
        toast.DismissCommand.Execute(null);
        return true;
    }

    private void Info(string title, string message, int seconds) =>
        _stack.Push(title, message, ControlAppearance.Info, SymbolRegular.Info24, TimeSpan.FromSeconds(seconds));
}
