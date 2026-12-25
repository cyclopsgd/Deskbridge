using Deskbridge.Core.Pipeline;

namespace Deskbridge.Core.Interfaces;

public interface IProtocolHost : IDisposable
{
    Guid ConnectionId { get; }
    bool IsConnected { get; }
    Task ConnectAsync(ConnectionContext context);
    Task DisconnectAsync();
    event EventHandler<string>? ErrorOccurred;

    /// <summary>
    /// Raised when a session that was fully established (login complete) subsequently
    /// disconnects — i.e. the "drop" notification Plan 04-03's reconnect coordinator
    /// subscribes to. The payload is the protocol-specific disconnect-reason code
    /// (for RDP, <c>IMsTscAxEvents_OnDisconnectedEvent.discReason</c>) which the
    /// coordinator feeds to <see cref="Services.DisconnectReasonClassifier.Classify"/>.
    ///
    /// <para>Distinct from <see cref="ErrorOccurred"/>: that surfaces sanitized error
    /// strings for logging; this drives the reconnect state machine. Abstraction
    /// chosen so <c>ConnectionCoordinator</c> in Core can subscribe without taking
    /// a reverse dependency on <c>Deskbridge.Protocols.Rdp</c> (Plan 04-03 Task 2.1
    /// deviation under Rule 3 — the plan's sample code assumed the reverse ref).</para>
    /// </summary>
    event EventHandler<int>? DisconnectedAfterConnect;

    /// <summary>
    /// Raised once the server has answered, or once the control is waiting for the person (a
    /// certificate warning, a sign-in screen). From this moment the connect timeout no longer
    /// applies: how long somebody takes to sign in is not a network problem.
    /// </summary>
    event EventHandler? ServerResponded;

    /// <summary>
    /// Protocol-specific detail for the most recent disconnect (for RDP,
    /// <c>ExtendedDisconnectReason</c>), or 0 when unknown. The basic reason only says "the
    /// server ended the session"; this says why, which decides whether reconnecting is wanted.
    /// </summary>
    int LastExtendedDisconnectReason => 0;
}
