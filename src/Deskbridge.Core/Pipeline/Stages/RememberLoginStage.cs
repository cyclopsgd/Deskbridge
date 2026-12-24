using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Deskbridge.Core.Pipeline.Stages;

/// <summary>
/// Saves the login typed into the sign-in prompt when the person asked for that (Order=450). It
/// runs after a successful connect, so a mistyped password is never saved. The session is already
/// live, so nothing here may fail the pipeline.
/// </summary>
public sealed class RememberLoginStage(
    ICredentialService credentials,
    IConnectionStore store,
    IEventBus bus,
    ILogger<RememberLoginStage> logger) : IConnectionPipelineStage
{
    public string Name => "RememberLogin";
    public int Order => 450;

    public Task<PipelineResult> ExecuteAsync(ConnectionContext ctx)
    {
        if (ctx.RememberLogin && !string.IsNullOrEmpty(ctx.ResolvedPassword)
            && store.GetById(ctx.Connection.Id) is { } saved)
        {
            try
            {
                var (username, domain) = (ctx.Connection.Username, ctx.Connection.Domain);
                if (saved.Username != username || saved.Domain != domain)
                {
                    saved = saved.Clone();
                    saved.Username = username;
                    saved.Domain = domain;
                    store.Save(saved);
                    bus.Publish(new ConnectionDataChangedEvent());
                }
                credentials.StoreForConnection(saved, username ?? "", domain, ctx.ResolvedPassword);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    "Could not save the login of {ConnectionId}: {ExceptionType} HResult={HResult:X8}",
                    ctx.Connection.Id, ex.GetType().Name, ex.HResult);
            }
        }
        return Task.FromResult(new PipelineResult(true));
    }
}
