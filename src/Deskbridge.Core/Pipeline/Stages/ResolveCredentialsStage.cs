using System.Net;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deskbridge.Core.Pipeline.Stages;

/// <summary>
/// Resolves credentials per <see cref="ConnectionModel.CredentialMode"/>: Own walks
/// <c>ICredentialService.GetForConnection</c>; Inherit walks the group chain via
/// <c>ICredentialService.ResolveInherited</c>; Prompt awaits
/// <see cref="ICredentialPromptService.PromptAsync"/> for user-entered one-time
/// credentials. On resolution, username + domain flow into
/// <see cref="ConnectionContext.Connection"/> and password into
/// <see cref="ConnectionContext.ResolvedPassword"/> — never logged.
/// </summary>
public sealed class ResolveCredentialsStage(
    ICredentialService creds,
    IConnectionStore store,
    IEventBus bus,
    ILogger<ResolveCredentialsStage> log,
    ICredentialPromptService? promptService = null) : IConnectionPipelineStage
{
    public string Name => "ResolveCredentials";
    public int Order => 100;

    public async Task<PipelineResult> ExecuteAsync(ConnectionContext ctx)
    {
        var c = ctx.Connection;
        switch (c.CredentialMode)
        {
            case CredentialMode.Own:
            {
                var cred = creds.GetForConnection(c);
                if (cred is null && ctx.IsReconnect)
                {
                    // The tab is still open and shows why it could not reconnect.
                    log.LogInformation("No own credential for {Hostname} on reconnect", c.Hostname);
                    return new PipelineResult(false, "No saved password for this connection") { NeedsUser = true };
                }
                if (cred is null)
                {
                    log.LogInformation("No own credential for {Hostname} — prompting", c.Hostname);
                    bus.Publish(new CredentialRequestedEvent(c));
                    return new PipelineResult(false, "Credentials not found (own)");
                }
                ApplyOwnCredential(ctx, cred);
                log.LogInformation("Credentials resolved for {Hostname}", c.Hostname);
                return new PipelineResult(true);
            }
            case CredentialMode.Inherit:
            {
                var cred = creds.ResolveInherited(c, store);
                if (cred is not null)
                {
                    ApplyCredential(ctx, cred);
                    log.LogInformation("Inherited credentials resolved for {Hostname}", c.Hostname);
                    return new PipelineResult(true);
                }

                // RELY-03: inheritance chain exhausted -- fall back to connection's own
                // stored credential before prompting. This covers the common case where
                // a connection sits at the root level (no parent group) or all ancestor
                // groups lack credentials, but the user has stored credentials directly
                // on the connection itself.
                var ownCred = creds.GetForConnection(c);
                if (ownCred is not null)
                {
                    ApplyOwnCredential(ctx, ownCred);
                    log.LogInformation(
                        "Inherited credential not found for {Hostname} -- fell back to own credential",
                        c.Hostname);
                    return new PipelineResult(true);
                }

                log.LogInformation("No inherited or own credential for {Hostname} -- prompting", c.Hostname);
                return await PromptForCredentialsAsync(ctx);
            }
            case CredentialMode.Prompt:
            default:
                return await PromptForCredentialsAsync(ctx);
        }
    }

    private async Task<PipelineResult> PromptForCredentialsAsync(ConnectionContext ctx)
    {
        if (!ctx.AllowPrompt)
        {
            // A background retry. Opening a prompt here would interrupt whatever the person is
            // doing now, once per attempt.
            log.LogInformation("Reconnect of {Hostname} needs credentials; waiting for the user", ctx.Connection.Hostname);
            return new PipelineResult(false, "Sign-in needed") { NeedsUser = true };
        }

        if (promptService is null)
        {
            log.LogWarning(
                "CredentialMode.Prompt for {Hostname} but no ICredentialPromptService registered",
                ctx.Connection.Hostname);
            bus.Publish(new CredentialRequestedEvent(ctx.Connection));
            return new PipelineResult(false, "Credential prompt service not available");
        }

        log.LogInformation("Prompting user for credentials for {Hostname}", ctx.Connection.Hostname);
        var cred = await promptService.PromptAsync(ctx.Connection);

        if (cred is null)
        {
            log.LogInformation("User cancelled credential prompt for {Hostname}", ctx.Connection.Hostname);
            return new PipelineResult(false, "User cancelled credential prompt") { NeedsUser = true };
        }

        ApplyCredential(ctx, cred);
        log.LogInformation("Credentials provided via prompt for {Hostname}", ctx.Connection.Hostname);
        return new PipelineResult(true);
    }

    /// <summary>
    /// For a connection's own login the connection says who, and Credential Manager only has the
    /// password. Its copy of the name fills in for older connections that have none.
    /// </summary>
    private static void ApplyOwnCredential(ConnectionContext ctx, NetworkCredential cred)
    {
        var c = ctx.Connection;
        if (string.IsNullOrWhiteSpace(c.Username))
        {
            ApplyCredential(ctx, cred);
            return;
        }
        if (string.IsNullOrWhiteSpace(c.Domain)
            && string.Equals(c.Username, cred.UserName, StringComparison.OrdinalIgnoreCase))
        {
            c.Domain = cred.Domain;
        }
        ctx.ResolvedPassword = cred.Password;  // Do NOT log
    }

    private static void ApplyCredential(ConnectionContext ctx, NetworkCredential cred)
    {
        ctx.Connection.Username = cred.UserName;
        ctx.Connection.Domain = cred.Domain;
        ctx.ResolvedPassword = cred.Password;  // Do NOT log
    }
}
