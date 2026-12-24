using System.Net;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Interfaces;

/// <summary>
/// Abstracts the UI credential prompt so <see cref="Pipeline.Stages.ResolveCredentialsStage"/>
/// can await user input without referencing WPF types. The UI implementation shows a
/// <c>ContentDialog</c> with hostname, username, domain, and password fields.
/// Returns <c>null</c> when the user cancels — the pipeline stage treats this as an abort.
/// </summary>
public interface ICredentialPromptService
{
    /// <summary>
    /// Shows a credential prompt dialog for the given connection.
    /// </summary>
    /// <param name="connection">The connection being opened (hostname displayed as header,
    /// username/domain pre-filled if available on the model).</param>
    /// <returns>What was entered, or <c>null</c> if the user cancelled.</returns>
    Task<PromptedLogin?> PromptAsync(ConnectionModel connection);
}

/// <param name="Login">The user name, domain and password that were typed.</param>
/// <param name="Remember">Save it for next time, if it works. Never true for a connection set to
/// Prompt.</param>
public record PromptedLogin(NetworkCredential Login, bool Remember = false);
