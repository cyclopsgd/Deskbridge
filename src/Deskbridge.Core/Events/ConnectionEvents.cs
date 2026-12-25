using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Events;

public record ConnectionRequestedEvent(ConnectionModel Connection);

/// <summary>
/// Published by <c>CreateHostStage</c> immediately after the protocol host is
/// constructed but BEFORE <c>ConnectStage</c> runs. Lets the coordinator mount the
/// host's view into the visual tree (WPF visual parent + layout pass) so the
/// AxHost HWND is realized in time for the synchronous <c>Connect()</c> call —
/// fixes the "called before host was added to the visual tree" siting-order bug
/// (see RDP-ACTIVEX-PITFALLS §1).
/// </summary>
public record HostCreatedEvent(ConnectionModel Connection, IProtocolHost Host)
{
    /// <summary>
    /// Set by the coordinator when the connection already has a live host. Later subscribers
    /// (the tab manager) must ignore the event and the pipeline stops: the rejected host is
    /// already disposed, and adopting it would hide the live one with no way to close it.
    /// </summary>
    public bool Rejected { get; set; }
}

public record ConnectionEstablishedEvent(ConnectionModel Connection, IProtocolHost Host);

/// <summary>
/// A connect attempt failed. <paramref name="Host"/> is the host that failed, when one had been
/// created; subscribers compare it by reference so a late failure of a closed tab cannot tear
/// down a newer session for the same connection.
/// </summary>
public record ConnectionFailedEvent(
    ConnectionModel Connection, string Reason, Exception? Exception, IProtocolHost? Host = null)
{
    /// <summary>
    /// True when the attempt was part of a reconnect. The tab and its reconnect overlay stay
    /// open and show the outcome, so there is nothing further to announce.
    /// </summary>
    public bool IsReconnectAttempt { get; init; }
}

/// <summary>
/// A session ended. <paramref name="Host"/> identifies which session, because closing can take
/// seconds and the same connection may have been opened again in the meantime.
/// </summary>
public record ConnectionClosedEvent(
    ConnectionModel Connection, DisconnectReason Reason, IProtocolHost? Host = null);
public record ReconnectingEvent(ConnectionModel Connection, int Attempt, TimeSpan Delay);
public record CredentialRequestedEvent(ConnectionModel Connection);
public record ConnectionImportedEvent(int Count, string Source);

/// <summary>
/// Published after a bulk data mutation (SaveBatch, DeleteBatch) completes.
/// Subscribers should refresh their view of the connection store.
/// </summary>
public record ConnectionDataChangedEvent();
public record SessionHealthUpdateEvent(Guid ConnectionId, int LatencyMs, ConnectionQuality Quality);
