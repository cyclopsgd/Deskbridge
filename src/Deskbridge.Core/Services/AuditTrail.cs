using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Serilog;

namespace Deskbridge.Core.Services;

/// <summary>
/// Writes the events listed in <c>docs/security-model.md</c> to the audit log. What happens to
/// sessions it hears on the event bus; everything else is reported through <see cref="Record"/>,
/// mostly by the wrappers in <c>AuditedServices.cs</c>.
/// </summary>
public sealed class AuditTrail
{
    private readonly IAuditLogger _logger;
    private readonly HashSet<Guid> _reconnecting = [];
    private readonly Lock _gate = new();
    private Task _written = Task.CompletedTask;

    public AuditTrail(IAuditLogger logger, IEventBus bus)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(bus);
        _logger = logger;

        bus.Subscribe<ReconnectingEvent>(this, e =>
        {
            lock (_gate) _reconnecting.Add(e.Connection.Id);
        });
        bus.Subscribe<ConnectionEstablishedEvent>(this, e =>
            Record(EndReconnect(e.Connection.Id) ? AuditAction.Reconnected : AuditAction.Connected, e.Connection.Id));
        bus.Subscribe<ConnectionClosedEvent>(this, e =>
        {
            EndReconnect(e.Connection.Id);
            Record(AuditAction.Disconnected, e.Connection.Id, code: e.Reason.ToString());
        });
        bus.Subscribe<ConnectionFailedEvent>(this, e =>
        {
            // The type only: messages of connection errors can carry session details.
            if (!e.IsReconnectAttempt)
                Record(AuditAction.FailedConnect, e.Connection.Id, success: false, code: e.Exception?.GetType().Name);
        });
    }

    private bool EndReconnect(Guid connectionId)
    {
        lock (_gate) return _reconnecting.Remove(connectionId);
    }

    /// <summary>
    /// Adds a line to the log, in the order of the calls. Never throws and never waits: a full
    /// disk must not stop what is being logged.
    /// </summary>
    public void Record(AuditAction action, Guid? connectionId = null, bool success = true, string? code = null)
    {
        var record = new AuditRecord(
            Ts: DateTime.UtcNow.ToString("O"),
            Type: action.ToString(),
            ConnectionId: connectionId,
            User: Environment.UserName,
            Outcome: success ? "success" : "fail",
            ErrorCode: code);
        lock (_gate) _written = WriteAfter(_written, record);
    }

    private async Task WriteAfter(Task before, AuditRecord record)
    {
        await before.ConfigureAwait(false);
        try
        {
            await _logger.LogAsync(record).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to write the {Action} audit record", record.Type);
        }
    }

    /// <summary>Waits until everything reported so far is written, but not longer than the limit.</summary>
    public Task FlushAsync(TimeSpan limit)
    {
        Task written;
        lock (_gate) written = _written;
        return Task.WhenAny(written, Task.Delay(limit));
    }
}
