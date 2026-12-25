using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Pipeline;

public sealed class ConnectionPipeline : IConnectionPipeline
{
    private readonly List<IConnectionPipelineStage> _stages = [];

    public void AddStage(IConnectionPipelineStage stage)
    {
        _stages.Add(stage);
    }

    public Task<PipelineResult> ConnectAsync(ConnectionModel connection) =>
        RunAsync(new ConnectionContext { Connection = connection.Clone() });

    public Task<PipelineResult> ReconnectAsync(
        ConnectionModel connection, bool userRequested, CancellationToken cancellationToken) =>
        RunAsync(new ConnectionContext
        {
            Connection = connection.Clone(),
            IsReconnect = true,
            AllowPrompt = userRequested,
            CancellationToken = cancellationToken,
        });

    // The context gets its own copy of the connection. Stages fill in the user name and domain
    // they resolved (inherited from a folder, or typed into the prompt), and the caller's object
    // is the one the store saves to disk, so writing to it would overwrite the person's settings.
    private async Task<PipelineResult> RunAsync(ConnectionContext context)
    {
        try
        {
            foreach (var stage in _stages.OrderBy(s => s.Order))
            {
                var result = await stage.ExecuteAsync(context);
                if (!result.Success)
                    return result;
            }
            return new PipelineResult(true);
        }
        finally
        {
            context.ResolvedPassword = context.PasswordToRemember = null;
        }
    }
}
