using Deskbridge.Core.Services;

namespace Deskbridge.Core.Interfaces;

/// <summary>
/// Singleton event-bus bridge: subscribes to <see cref="Events.ConnectionRequestedEvent"/>,
/// marshals to STA per D-11, and runs <see cref="IConnectionPipeline"/>. MainWindow
/// subscribes to <see cref="HostMounted"/>/<see cref="HostUnmounted"/> to add/remove
/// the host's WindowsFormsHost from the viewport.
///
/// <para>Phase 5 (multi-host): <see cref="ITabHostManager"/> is the source of truth for
/// "which connections are open"; <see cref="ActiveHost"/> is retained as a convenience
/// shim returning the currently-focused host (drawn from <see cref="ITabHostManager.GetHost"/>
/// of the manager's <c>ActiveId</c>).</para>
/// </summary>
public interface IConnectionCoordinator
{
    /// <summary>
    /// The currently active host, or <c>null</c> if no connection is live.
    /// Phase 5: backed by the tab host manager; prefer querying <see cref="ITabHostManager"/>
    /// directly where possible.
    /// </summary>
    IProtocolHost? ActiveHost { get; }

    /// <summary>Raised when a host is successfully established; MainWindow mounts the WFH.</summary>
    event EventHandler<IProtocolHost>? HostMounted;

    /// <summary>Raised when the active host is disconnected; MainWindow unmounts the WFH.</summary>
    event EventHandler<IProtocolHost>? HostUnmounted;

    /// <summary>
    /// Raised when a reconnect attempt failed and its host is about to be disposed. MainWindow
    /// removes the view. Unlike <see cref="HostUnmounted"/> the tab stays open.
    /// </summary>
    event EventHandler<IProtocolHost>? HostDiscarded;

    /// <summary>
    /// Raised with the connection id when the person cancelled or closed the reconnect overlay.
    /// There is no live host any more; the tab manager closes the tab.
    /// </summary>
    event EventHandler<Guid>? SessionEnded;

    /// <summary>
    /// Raised when a post-connect disconnect triggers a reconnect episode (Plan 04-03).
    /// MainWindow creates a <c>ReconnectOverlayViewModel</c>, bridges it to the
    /// supplied <see cref="ReconnectOverlayHandle"/>, mounts the overlay, and
    /// [CITED: audit A3] purges the dead host's WFH from the viewport (HostContainer
    /// removal + AirspaceSwapper unregister) — <see cref="HostUnmounted"/> is
    /// deliberately NOT raised on this path.
    ///
    /// <para>ORDERING CONTRACT: this event is raised synchronously on the dispatcher,
    /// in the same frame that queues the deferred <c>host.Dispose()</c> (audit C2), so
    /// synchronous subscribers may still safely access the host's view.</para>
    /// </summary>
    event EventHandler<ReconnectUiRequest>? ReconnectOverlayRequested;

    /// <summary>
    /// Stops the reconnect for this connection only and removes its overlay. Called by
    /// <see cref="ITabHostManager"/>'s close paths BEFORE
    /// <see cref="IDisconnectPipeline.DisconnectAsync"/>, so a retry cannot connect a host that is
    /// about to be disposed. Does nothing when the connection is not reconnecting.
    /// </summary>
    void CancelReconnect(Guid connectionId);

    /// <summary>
    /// The tab is closing and the caller takes over disconnecting and disposing its host. The
    /// connection can be opened again straight away, without waiting for the old session to end.
    /// </summary>
    void ReleaseHost(Guid connectionId);
}
