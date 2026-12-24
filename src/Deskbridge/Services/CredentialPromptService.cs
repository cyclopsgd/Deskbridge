using System.Net;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Dialogs;
using Wpf.Ui.Controls;

namespace Deskbridge.Services;

/// <summary>
/// Asks for a username and password when a connection is set to Prompt or has none saved. What is
/// typed for a Prompt connection is used once and never saved. Prompts wait for each other, so connecting to a whole group asks for one
/// server at a time.
/// </summary>
public sealed class CredentialPromptService(IDialogCoordinator dialogs) : ICredentialPromptService
{
    public async Task<PromptedLogin?> PromptAsync(ConnectionModel connection)
    {
        CredentialPromptDialog? prompt = null;
        var result = await dialogs.ShowWhenFreeAsync(host => prompt = new CredentialPromptDialog(
            host,
            string.IsNullOrWhiteSpace(connection.Name) || connection.Name == connection.Hostname
                ? connection.Hostname
                : $"{connection.Name} ({connection.Hostname})",
            connection.Username,
            connection.Domain,
            canRemember: connection.CredentialMode != CredentialMode.Prompt));

        if (result != ContentDialogResult.Primary || prompt is null) return null;

        var (username, domain) = StoredLogin.Clean(prompt.EnteredUsername, prompt.EnteredDomain);
        return new PromptedLogin(
            new NetworkCredential(username, prompt.EnteredPassword, domain),
            prompt.Remember);
    }
}
