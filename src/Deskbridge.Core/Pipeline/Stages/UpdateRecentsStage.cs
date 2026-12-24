using Deskbridge.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Deskbridge.Core.Pipeline.Stages;

/// <summary>
/// Records when the connection was last used (Order=400, after a successful connect).
///
/// <para>The session is already live when this runs, so nothing here may fail the pipeline: a
/// timestamp that could not be saved is logged and forgotten. Only the timestamp is written, by
/// id, so edits made while the session was open are kept and a deleted connection stays
/// deleted.</para>
/// </summary>
public sealed class UpdateRecentsStage(
    IConnectionStore store,
    ILogger<UpdateRecentsStage>? logger = null) : IConnectionPipelineStage
{
    private readonly ILogger _logger = logger ?? NullLogger<UpdateRecentsStage>.Instance;

    public string Name => "UpdateRecents";
    public int Order => 400;

    public Task<PipelineResult> ExecuteAsync(ConnectionContext ctx)
    {
        try
        {
            store.RecordLastUsed(ctx.Connection.Id, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Could not save the last-used time for {ConnectionId}: {ExceptionType} HResult={HResult:X8}",
                ctx.Connection.Id, ex.GetType().Name, ex.HResult);
        }

        return Task.FromResult(new PipelineResult(true));
    }
}
