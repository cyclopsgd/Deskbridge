using System.Text.Json.Serialization;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Pipeline;

public class ConnectionContext
{
    public required ConnectionModel Connection { get; set; }

    /// <summary>
    /// Resolved credential password. Do not log or serialize this value.
    /// <see cref="JsonIgnoreAttribute"/> guards against accidental <c>System.Text.Json</c>
    /// serialization (T-04-JSN regression test <c>PasswordLeakTests.NotInJson</c>).
    /// </summary>
    [JsonIgnore]
    public string? ResolvedPassword { get; set; }

    [JsonIgnore]
    public IProtocolHost? Host { get; set; }

    public Dictionary<string, object> Properties { get; } = new();

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }

    /// <summary>True when this run restores an open tab rather than opening a new one.</summary>
    public bool IsReconnect { get; init; }

    /// <summary>False for background retries, which must not interrupt the person with a prompt.</summary>
    public bool AllowPrompt { get; init; } = true;

    /// <summary>
    /// The password typed into the prompt, when the person asked to remember it. Saved once the
    /// sign-in has worked. Separate from <see cref="ResolvedPassword"/>, which the session clears
    /// as soon as it has used it. Do not log.
    /// </summary>
    [JsonIgnore]
    public string? PasswordToRemember { get; set; }
}
