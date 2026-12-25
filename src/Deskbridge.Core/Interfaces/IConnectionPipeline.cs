using Deskbridge.Core.Models;
using Deskbridge.Core.Pipeline;

namespace Deskbridge.Core.Interfaces;

public interface IConnectionPipelineStage
{
    string Name { get; }
    int Order { get; }
    Task<PipelineResult> ExecuteAsync(ConnectionContext context);
}

public interface IConnectionPipeline
{
    void AddStage(IConnectionPipelineStage stage);
    Task<PipelineResult> ConnectAsync(ConnectionModel connection);

    /// <summary>
    /// Runs the same stages for a tab that is already open and lost its session. Failures are
    /// reported as reconnect attempts so the tab stays open.
    /// </summary>
    /// <param name="connection">The connection to restore.</param>
    /// <param name="userRequested">
    /// True when the person pressed Reconnect. Background retries (false) never open a
    /// credential prompt; they return <see cref="PipelineResult.NeedsUser"/> instead.
    /// </param>
    /// <param name="cancellationToken">Cancelled when the tab is closed or the retry is stopped.</param>
    Task<PipelineResult> ReconnectAsync(
        ConnectionModel connection, bool userRequested, CancellationToken cancellationToken);
}
