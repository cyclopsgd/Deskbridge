using System.Windows.Threading;
using Deskbridge.Core.Events;
using Deskbridge.Core.Exceptions;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Pipeline;
using Microsoft.Extensions.Logging;

namespace Deskbridge.Core.Services;

/// <summary>
/// Owns the life of every session between "the person asked for a connection" and "the tab is
/// gone": runs <see cref="IConnectionPipeline"/> on the STA dispatcher (D-11), hands new hosts to
/// the window, and restores sessions that drop.
///
/// <para>Three rules keep several sessions apart:</para>
/// <list type="bullet">
/// <item>Reconnecting is per connection. Each dropped session has its own
/// <see cref="ReconnectSession"/> with its own cancellation, so one tab's drop or close never
/// touches another tab's retry.</item>
/// <item>Hosts are compared by reference. Closing can take seconds, and by the time an old host
/// reports that it ended, the same connection may already be open again.</item>
/// <item>A tab only closes when the person closes it, the remote session is signed out, or its
/// very first connect fails. A failed retry keeps the tab and its overlay.</item>
/// </list>
///
/// <para>Dispatcher is injectable so xUnit tests can pass their STA runner's dispatcher rather
/// than relying on <see cref="Dispatcher.CurrentDispatcher"/>.</para>
/// </summary>
public sealed class ConnectionCoordinator : IConnectionCoordinator, IDisposable
{
    /// <summary>How long app exit waits, in total, for sessions that are still open.</summary>
    internal static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(3);

    private readonly IEventBus _bus;
    private readonly IConnectionPipeline _connect;
    private readonly Dispatcher _dispatcher;
    private readonly ILogger<ConnectionCoordinator> _logger;
    private readonly RdpReconnectCoordinator _reconnectCoordinator;
    private readonly IConnectionStore? _store;

    // The current host per connection. ITabHostManager remains the source of truth for "which
    // tabs are open"; this is the coordinator's own bookkeeping for clean-up.
    private readonly Dictionary<Guid, (IProtocolHost Host, ConnectionModel Model)> _coordinatorHosts = new();

    // First connects still running, by connection. Rejects the second half of a double click,
    // which arrives before the first has produced a tab. The value identifies the attempt, so an
    // attempt that was abandoned (tab closed) cannot clear the marker of the one that replaced it.
    private readonly Dictionary<Guid, object> _pendingConnects = new();

    private readonly Dictionary<Guid, ReconnectSession> _reconnects = new();

    private Guid? _activeId;
    private bool _disposed;

    /// <summary>One dropped session being restored, from the drop until it is back or the tab closes.</summary>
    private sealed class ReconnectSession(ConnectionModel model)
    {
        public ConnectionModel Model { get; set; } = model;
        public CancellationTokenSource Cancellation { get; } = new();

        /// <summary>The overlay on screen, or null while the session itself is showing.</summary>
        public ReconnectOverlayHandle? Overlay { get; set; }

        /// <summary>Set when another automatic attempt could only fail the same way.</summary>
        public bool StopRetrying { get; set; }

        public string? LastFailure { get; set; }

        /// <summary>How often in a row the session came back only to drop right away. The next
        /// attempts go on from there, or a server that throws everybody out is tried forever.</summary>
        public int QuickDrops { get; set; }
        public long RestoredAt { get; set; }
    }

    // A session that lasted this long after a reconnect was really back.
    private static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(1);
    private readonly Dictionary<Guid, ReconnectSession> _restored = [];

    // The disconnect pipeline is part of the constructor's contract but belongs to the tab
    // manager, which owns user-initiated closing.
    public ConnectionCoordinator(
        IEventBus bus,
        IConnectionPipeline connect,
        IDisconnectPipeline disconnect,
        ILogger<ConnectionCoordinator> logger,
        Dispatcher? dispatcher = null,
        RdpReconnectCoordinator? reconnectCoordinator = null,
        IConnectionStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(disconnect);
        _bus = bus;
        _connect = connect;
        _logger = logger;
        _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;
        _reconnectCoordinator = reconnectCoordinator ?? new RdpReconnectCoordinator();
        _store = store;

        _bus.Subscribe<ConnectionRequestedEvent>(this, OnConnectionRequested);
        _bus.Subscribe<HostCreatedEvent>(this, OnHostCreated);
        _bus.Subscribe<ConnectionEstablishedEvent>(this, OnConnectionEstablished);
        _bus.Subscribe<ConnectionFailedEvent>(this, OnConnectionFailed);
        _bus.Subscribe<ConnectionClosedEvent>(this, OnConnectionClosed);
        _bus.Subscribe<CredentialRequestedEvent>(this, OnCredentialRequested);
    }

    // Phase 5 (D-01): returns the most recently mounted host. ITabHostManager is the canonical
    // source of truth for multi-host queries; new code should prefer that interface.
    public IProtocolHost? ActiveHost =>
        _activeId is { } id && _coordinatorHosts.TryGetValue(id, out var entry) ? entry.Host : null;

    public event EventHandler<IProtocolHost>? HostMounted;
    public event EventHandler<IProtocolHost>? HostUnmounted;
    public event EventHandler<IProtocolHost>? HostDiscarded;
    public event EventHandler<ReconnectUiRequest>? ReconnectOverlayRequested;
    public event EventHandler<Guid>? SessionEnded;

    // ------------------------------------------------------------------ closing from the tab side

    /// <inheritdoc />
    public void CancelReconnect(Guid connectionId)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.Invoke(() => CancelReconnect(connectionId));
            return;
        }

        if (!_reconnects.Remove(connectionId, out var session)) return;

        _logger.LogInformation("Reconnect cancelled for connection id {ConnectionId}", connectionId);
        CancelSafely(session);
        CloseOverlay(session);
    }

    /// <inheritdoc />
    public void ReleaseHost(Guid connectionId)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.Invoke(() => ReleaseHost(connectionId));
            return;
        }

        _pendingConnects.Remove(connectionId);
        if (_coordinatorHosts.TryGetValue(connectionId, out var entry))
        {
            Forget(connectionId, entry.Host);
        }
    }

    // ------------------------------------------------------------------ first connect

    private void OnConnectionRequested(ConnectionRequestedEvent evt)
    {
        if (_disposed) return;

        // Marshal to STA (D-11) — bus may deliver on any thread.
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() => OnConnectionRequested(evt));
            return;
        }

        // Switch-to-existing is handled by the publishers (D-02), but that check is racy on the
        // first connect: a rapid second click arrives before the first one has a tab.
        var id = evt.Connection.Id;
        if (_pendingConnects.ContainsKey(id) || _coordinatorHosts.ContainsKey(id) || _reconnects.ContainsKey(id))
        {
            _logger.LogInformation(
                "Ignoring duplicate connect request for {Hostname} — already open or on its way",
                evt.Connection.Hostname);
            return;
        }

        var attempt = new object();
        _restored.Remove(id);
        _pendingConnects[id] = attempt;
        _logger.LogInformation("Connecting to {Hostname}", evt.Connection.Hostname);
        _ = RunConnectSafely(evt.Connection, attempt);
    }

    // The pipeline is fire-and-forget from the event handler, so every throw has to be observed
    // here: logged (type + HResult only, per T-04-EXC) and surfaced on the bus.
    private async Task RunConnectSafely(ConnectionModel model, object attempt)
    {
        try
        {
            await _connect.ConnectAsync(model);
        }
        catch (Exception ex)
        {
            // WR-05: never ex.Message. COM-family and socket exceptions can carry session state
            // or network detail.
            _logger.LogError(
                "Connection pipeline threw for {Hostname}: {ExceptionType} HResult={HResult:X8}",
                model.Hostname, ex.GetType().Name, ex.HResult);

            // Only while this attempt is still the current one: after a close-and-reopen the
            // failure belongs to a tab that no longer exists.
            if (_pendingConnects.TryGetValue(model.Id, out var current) && ReferenceEquals(current, attempt))
            {
                _bus.Publish(new ConnectionFailedEvent(
                    model,
                    $"{ex.GetType().Name} (HResult 0x{ex.HResult:X8})",
                    ex));
            }
        }
        finally
        {
            RunOnDispatcher(() =>
            {
                if (_pendingConnects.TryGetValue(model.Id, out var current) && ReferenceEquals(current, attempt))
                    _pendingConnects.Remove(model.Id);
            });
        }
    }

    /// <summary>
    /// Fires between <c>CreateHostStage</c> (Order=200) and <c>ConnectStage</c> (Order=300).
    /// Records the host, then raises <see cref="HostMounted"/> so MainWindow can parent the
    /// <c>WindowsFormsHost</c> and force a layout pass; the AxHost's HWND must exist before
    /// <c>ConnectStage</c> calls Connect (RDP-ACTIVEX-PITFALLS §1).
    /// </summary>
    private void OnHostCreated(HostCreatedEvent evt)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            // Invoke, not InvokeAsync: siting must complete BEFORE we return to the pipeline.
            _dispatcher.Invoke(() => OnHostCreated(evt));
            return;
        }

        var id = evt.Connection.Id;
        if (_coordinatorHosts.ContainsKey(id))
        {
            // Two hosts for one connection would stack two live RDP surfaces in the viewport.
            // Tell the pipeline and the tab manager so neither adopts the one being thrown away.
            _logger.LogWarning(
                "Host already mounted for {ConnectionId} ({Hostname}) — disposing the duplicate",
                id, evt.Connection.Hostname);
            evt.Rejected = true;
            DisposeNow(evt.Host);
            return;
        }

        _coordinatorHosts[id] = (evt.Host, evt.Connection);
        _activeId = id;

        evt.Host.DisconnectedAfterConnect += OnDisconnectedAfterConnect;
        evt.Host.ServerResponded += OnServerResponded;

        HostMounted?.Invoke(this, evt.Host);
    }

    private void OnConnectionEstablished(ConnectionEstablishedEvent evt)
    {
        if (_disposed) return;
        _logger.LogInformation("Connection established for {Hostname}", evt.Connection.Hostname);
    }

    /// <summary>
    /// Cleans up after a failed attempt. For a first connect the tab goes away; for a reconnect
    /// attempt only the failed host does, and the retry loop decides what happens next.
    /// </summary>
    private void OnConnectionFailed(ConnectionFailedEvent evt)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() => OnConnectionFailed(evt));
            return;
        }

        // Reason is already sanitized by DisconnectReasonClassifier (or "<Type> (HResult 0x...)"
        // from RunConnectSafely/ConnectStage) — safe to log.
        _logger.LogWarning(
            "Connection to {Hostname} failed: {Reason}",
            evt.Connection.Hostname, evt.Reason);

        var id = evt.Connection.Id;

        if (evt.IsReconnectAttempt)
        {
            if (_reconnects.TryGetValue(id, out var session))
            {
                session.LastFailure = evt.Reason;
                // Wrong password, locked account, licensing: retrying repeats the same failure,
                // and for a wrong password it can lock the account.
                if (evt.Exception is RdpConnectFailedException failed &&
                    !DisconnectReasonClassifier.ShouldAutoRetry(DisconnectReasonClassifier.Classify(failed.DiscReason, failed.ExtendedReason)))
                {
                    session.StopRetrying = true;
                }
            }
            DiscardHost(id, evt.Host);
            return;
        }

        if (!_coordinatorHosts.TryGetValue(id, out var entry)) return;
        if (evt.Host is not null && !ReferenceEquals(evt.Host, entry.Host)) return;

        // Unsubscribe BEFORE dispose so a late OnDisconnected cannot start a reconnect with a
        // half-disposed host.
        Forget(id, entry.Host);
        // Unmount FIRST (MainWindow reads the host's view), THEN dispose.
        HostUnmounted?.Invoke(this, entry.Host);
        _ = DisposeHostSafelyAsync(entry.Host);
    }

    /// <summary>
    /// A stored credential is missing for an Own-mode connection. Surface it as a failure so the
    /// person sees why nothing opened.
    /// </summary>
    private void OnCredentialRequested(CredentialRequestedEvent evt)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() => OnCredentialRequested(evt));
            return;
        }

        _logger.LogWarning("No stored credential found for {Hostname}", evt.Connection.Hostname);
        _bus.Publish(new ConnectionFailedEvent(
            evt.Connection,
            "No saved password. Edit the connection to add one, or set its login to Prompt",
            null));
    }

    private void OnConnectionClosed(ConnectionClosedEvent evt)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() => OnConnectionClosed(evt));
            return;
        }

        if (!_coordinatorHosts.TryGetValue(evt.Connection.Id, out var entry)) return;
        // A slow close reporting in after the connection was opened again must not take the new
        // session down with it.
        if (evt.Host is not null && !ReferenceEquals(evt.Host, entry.Host)) return;

        Forget(evt.Connection.Id, entry.Host);
        HostUnmounted?.Invoke(this, entry.Host);
    }

    // ------------------------------------------------------------------ dropped sessions

    /// <summary>
    /// An established session ended without the person closing it. Signed out from inside: close
    /// the tab. Ended on purpose by the server: ask. Anything else: retry with backoff.
    /// </summary>
    internal void OnDisconnectedAfterConnect(object? sender, int discReason)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() => OnDisconnectedAfterConnect(sender, discReason));
            return;
        }

        if (sender is not IProtocolHost host) return;
        if (!_coordinatorHosts.TryGetValue(host.ConnectionId, out var entry) ||
            !ReferenceEquals(entry.Host, host)) return;

        var id = host.ConnectionId;
        var model = entry.Model;
        var extended = host.LastExtendedDisconnectReason;
        var category = DisconnectReasonClassifier.Classify(discReason, extended);
        _logger.LogInformation(
            "Post-connect disconnect for {Hostname}: discReason={DiscReason} extended={Extended} category={Category}",
            model.Hostname, discReason, extended, category);

        Forget(id, host);

        // RELY-02: logoff from within the session -> close the tab, no overlay.
        if (category == DisconnectCategory.Logoff)
        {
            HostUnmounted?.Invoke(this, host);
            DisposeAfterEventFrame(host);
            _bus.Publish(new ConnectionClosedEvent(model, DisconnectReason.RemoteDisconnect, host));
            return;
        }

        // Deliberately no HostUnmounted: that closes the tab. MainWindow's overlay handler removes
        // the dead view itself, synchronously, before the deferred dispose below can run.
        DisposeAfterEventFrame(host);

        var session = new ReconnectSession(model);
        if (_restored.Remove(id, out var last) && Environment.TickCount64 - last.RestoredAt < StableAfter.TotalMilliseconds)
            session.QuickDrops = last.QuickDrops + 1;

        if (_reconnects.Remove(id, out var previous))
        {
            // The session came back and dropped again before its old loop had wound down.
            session.QuickDrops = previous.QuickDrops + 1;
            CancelSafely(previous);
            CloseOverlay(previous);
        }
        _reconnects[id] = session;
        ShowOverlay(session);

        // Two sessions with the same user on one server throw each other out, and automatic
        // retries on both sides never stop.
        var competing = category == DisconnectCategory.ServerInitiated &&
            _coordinatorHosts.Values.Any(e =>
                string.Equals(e.Model.Hostname, model.Hostname, StringComparison.OrdinalIgnoreCase));

        if (competing)
        {
            _logger.LogWarning(
                "Not reconnecting {Hostname} automatically — another tab is connected to the same server",
                model.Hostname);
            AskUser(session, "Another tab is connected to the same server.");
        }
        else if (!DisconnectReasonClassifier.ShouldAutoRetry(category))
        {
            AskUser(session, DisconnectReasonClassifier.ExplainToUser(category));
        }
        else if (session.QuickDrops >= RdpReconnectCoordinator.MaxAttempts)
        {
            AskUser(session, "The connection keeps dropping as soon as it is back.");
        }
        else
        {
            _ = RunAutoReconnectAsync(session);
        }
    }

    private async Task RunAutoReconnectAsync(ReconnectSession session)
    {
        using var loop = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token);
        var model = session.Model;
        try
        {
            var restored = await _reconnectCoordinator.RunAsync(
                model,
                reconnect: async _ =>
                {
                    var ok = await RunAttemptAsync(session, userRequested: false);
                    if (!ok && session.StopRetrying) loop.Cancel();
                    return ok;
                },
                notifyAttempt: (attempt, delay) =>
                {
                    if (!IsCurrent(session)) return Task.CompletedTask;
                    ShowOverlay(session);
                    session.Overlay?.UpdateAttempt?.Invoke(attempt, delay);
                    _bus.Publish(new ReconnectingEvent(session.Model, attempt, delay));
                    return Task.CompletedTask;
                },
                loop.Token,
                firstAttempt: session.QuickDrops + 1);

            Settle(session, restored);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                "Reconnect loop for {Hostname} threw: {ExceptionType} HResult={HResult:X8}",
                model.Hostname, ex.GetType().Name, ex.HResult);
            Settle(session, restored: false);
        }
    }

    private async Task RunManualReconnectAsync(ReconnectSession session)
    {
        session.Overlay?.SwitchToConnecting?.Invoke();
        session.QuickDrops = 0;
        PublishState(session, TabState.Reconnecting);
        Settle(session, await RunAttemptAsync(session, userRequested: true));
    }

    /// <summary>One attempt. Never throws. On failure nothing of the attempt is left behind.</summary>
    private async Task<bool> RunAttemptAsync(ReconnectSession session, bool userRequested)
    {
        session.StopRetrying = false;
        session.LastFailure = null;

        // Read the connection again: it may have been edited since the session was opened.
        session.Model = _store?.GetById(session.Model.Id) ?? session.Model;

        try
        {
            var result = await _connect.ReconnectAsync(
                session.Model, userRequested, session.Cancellation.Token);
            if (result.Success) return true;
            session.LastFailure ??= result.FailureReason;
            if (result.NeedsUser) session.StopRetrying = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Reconnect attempt for {Hostname} threw: {ExceptionType} HResult={HResult:X8}",
                session.Model.Hostname, ex.GetType().Name, ex.HResult);
            session.LastFailure ??= $"{ex.GetType().Name} (HResult 0x{ex.HResult:X8})";
        }

        // Normally the failure event has already done this. It has not when the attempt was
        // cancelled or stopped in a stage that does not report failures.
        if (IsCurrent(session)) DiscardHost(session.Model.Id, host: null);
        return false;
    }

    private void Settle(ReconnectSession session, bool restored)
    {
        // The tab was closed (or dropped again) while the attempt was running.
        if (_disposed || !IsCurrent(session)) return;

        if (restored)
        {
            _reconnects.Remove(session.Model.Id);
            session.RestoredAt = Environment.TickCount64;
            _restored[session.Model.Id] = session;
            CloseOverlay(session);
            session.Cancellation.Dispose();
        }
        else
        {
            AskUser(session, session.LastFailure);
        }
    }

    /// <summary>Stops retrying and leaves the decision to the person: Reconnect or Close.</summary>
    private void AskUser(ReconnectSession session, string? reason)
    {
        ShowOverlay(session);
        if (session.Overlay is { } overlay)
        {
            overlay.ManualReason = reason;
            overlay.SwitchToManual?.Invoke();
        }
        PublishState(session, TabState.Error);
    }

    /// <summary>The person gave up on this session from the overlay. Closes its tab.</summary>
    private void EndSession(ReconnectSession session)
    {
        if (!IsCurrent(session)) return;
        var id = session.Model.Id;
        _reconnects.Remove(id);
        CancelSafely(session);
        CloseOverlay(session);
        DiscardHost(id, host: null);
        SessionEnded?.Invoke(this, id);
        _bus.Publish(new ConnectionClosedEvent(session.Model, DisconnectReason.UserInitiated));
    }

    /// <summary>
    /// The server answered (or a prompt is waiting) during a reconnect. The person may have to
    /// act inside the session, so the overlay has to get out of the way now rather than when the
    /// sign-in is complete.
    /// </summary>
    private void OnServerResponded(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() => OnServerResponded(sender, e));
            return;
        }

        if (sender is not IProtocolHost host) return;
        if (!_coordinatorHosts.TryGetValue(host.ConnectionId, out var entry) ||
            !ReferenceEquals(entry.Host, host)) return;
        if (_reconnects.TryGetValue(host.ConnectionId, out var session)) CloseOverlay(session);
    }

    // ------------------------------------------------------------------ overlay

    /// <summary>Puts the overlay on screen, unless this session's overlay is already there.</summary>
    private void ShowOverlay(ReconnectSession session)
    {
        if (session.Overlay is not null) return;

        var overlay = new ReconnectOverlayHandle();
        overlay.CancelRequested += (_, _) => EndSession(session);
        overlay.ManualCloseRequested += (_, _) => EndSession(session);
        overlay.ManualReconnectRequested += (_, _) =>
        {
            if (IsCurrent(session)) _ = RunManualReconnectAsync(session);
        };
        session.Overlay = overlay;
        ReconnectOverlayRequested?.Invoke(this, new ReconnectUiRequest(session.Model, overlay));
    }

    private static void CloseOverlay(ReconnectSession session)
    {
        var overlay = session.Overlay;
        session.Overlay = null;
        overlay?.Close?.Invoke();
    }

    private bool IsCurrent(ReconnectSession session) =>
        !_disposed &&
        _reconnects.TryGetValue(session.Model.Id, out var current) &&
        ReferenceEquals(current, session);

    private void PublishState(ReconnectSession session, TabState state) =>
        _bus.Publish(new TabStateChangedEvent(session.Model.Id, state));

    private static void CancelSafely(ReconnectSession session)
    {
        // Not disposed here: the loop may still be reading the token. It holds no unmanaged state.
        try { session.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { /* the loop finished first */ }
    }

    // ------------------------------------------------------------------ hosts

    private void Forget(Guid id, IProtocolHost host)
    {
        _coordinatorHosts.Remove(id);
        if (_activeId == id) _activeId = null;
        try
        {
            host.DisconnectedAfterConnect -= OnDisconnectedAfterConnect;
            host.ServerResponded -= OnServerResponded;
        }
        catch { /* a disposed host may throw */ }
    }

    /// <summary>Throws away the host of a failed reconnect attempt. The tab stays open.</summary>
    private void DiscardHost(Guid id, IProtocolHost? host)
    {
        if (!_coordinatorHosts.TryGetValue(id, out var entry)) return;
        if (host is not null && !ReferenceEquals(host, entry.Host)) return;

        Forget(id, entry.Host);
        HostDiscarded?.Invoke(this, entry.Host);
        _ = DisposeHostSafelyAsync(entry.Host);
    }

    /// <summary>
    /// [CITED: audit C1] Disconnect-before-dispose for hosts that may still be connected
    /// (e.g. a connect timeout mid-handshake). Both steps are best-effort; COM-family errors are
    /// logged as type + HResult only (T-04-EXC). Stays on the STA (D-11).
    /// </summary>
    private async Task DisposeHostSafelyAsync(IProtocolHost host)
    {
        try
        {
            await host.DisconnectAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(
                "Disconnect before dispose threw: {ExceptionType} HResult={HResult:X8}",
                ex.GetType().Name, ex.HResult);
        }
        DisposeNow(host);
    }

    /// <summary>
    /// [CITED: audit C2 + RDP-ACTIVEX-PITFALLS §3] The drop handler runs inside the control's own
    /// OnDisconnected dispatch. Disposing there destroys the OCX while its event frame is still on
    /// the native stack, so only the dispose is deferred.
    /// </summary>
    private void DisposeAfterEventFrame(IProtocolHost host) =>
        _dispatcher.BeginInvoke(new Action(() => DisposeNow(host)));

    private void DisposeNow(IProtocolHost host)
    {
        try { host.Dispose(); }
        catch (Exception ex)
        {
            _logger.LogError(
                "Host dispose threw: {ExceptionType} HResult={HResult:X8}",
                ex.GetType().Name, ex.HResult);
        }
    }

    private void RunOnDispatcher(Action action)
    {
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.Invoke(action);
    }

    // ------------------------------------------------------------------ shutdown

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var session in _reconnects.Values) CancelSafely(session);
        _reconnects.Clear();
        _pendingConnects.Clear();

        _bus.Unsubscribe<ConnectionRequestedEvent>(this);
        _bus.Unsubscribe<HostCreatedEvent>(this);
        _bus.Unsubscribe<ConnectionEstablishedEvent>(this);
        _bus.Unsubscribe<ConnectionFailedEvent>(this);
        _bus.Unsubscribe<ConnectionClosedEvent>(this);
        _bus.Unsubscribe<CredentialRequestedEvent>(this);

        // Normally empty: closing the window closes every tab first. Sessions are still here when
        // the app exits another way (Windows sign-out, restart after a crash).
        var hosts = _coordinatorHosts.Values.Select(e => e.Host).ToList();
        foreach (var id in _coordinatorHosts.Keys.ToList()) Forget(id, _coordinatorHosts[id].Host);
        _activeId = null;
        if (hosts.Count == 0) return;

        // Ask every session to disconnect, then give them all together a few seconds. Waiting has
        // to pump messages: the disconnect is reported through this same thread, and blocking it
        // would make the app hang on exit forever.
        foreach (var host in hosts)
        {
            try { _ = host.DisconnectAsync(); }
            catch (Exception ex)
            {
                _logger.LogDebug(
                    "Disconnect at exit threw: {ExceptionType} HResult={HResult:X8}",
                    ex.GetType().Name, ex.HResult);
            }
        }

        PumpUntil(() => hosts.All(h => !h.IsConnected), ShutdownGrace);

        // A session that will not let go is left to process exit; disposing it would block again.
        foreach (var host in hosts.Where(h => !h.IsConnected)) DisposeNow(host);
    }

    private void PumpUntil(Func<bool> done, TimeSpan limit)
    {
        if (done() || _dispatcher.HasShutdownStarted || !_dispatcher.CheckAccess()) return;

        var deadline = DateTime.UtcNow + limit;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(50),
            DispatcherPriority.Normal,
            (_, _) => { if (done() || DateTime.UtcNow >= deadline) frame.Continue = false; },
            _dispatcher);
        try { Dispatcher.PushFrame(frame); }
        catch (InvalidOperationException) { /* the dispatcher began shutting down */ }
        finally { timer.Stop(); }
    }
}
