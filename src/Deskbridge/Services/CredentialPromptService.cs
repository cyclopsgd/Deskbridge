using System.Net;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Dialogs;
using Wpf.Ui.Controls;

namespace Deskbridge.Services;

/// <summary>
/// Asks for a username and password when a connection is set to Prompt. What is typed here is used
/// once and never saved. Prompts wait for each other, so connecting to a whole group asks for one
/// server at a time.
/// </summary>
public sealed class CredentialPromptService(IDialogCoordinator dialogs) : ICredentialPromptService
{
    public async Task<NetworkCredential?> PromptAsync(ConnectionModel connection)
    {
        CredentialPromptDialog? prompt = null;
        var result = await dialogs.ShowWhenFreeAsync(host => prompt = new CredentialPromptDialog(
            host,
            connection.Hostname,
            connection.Username,
            connection.Domain));

        if (result != ContentDialogResult.Primary || prompt is null) return null;

        return new NetworkCredential(
            prompt.EnteredUsername,
            prompt.EnteredPassword,
            prompt.EnteredDomain);
    }
}
