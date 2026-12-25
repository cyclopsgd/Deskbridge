using System.Net;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Services;

/// <summary>What was typed in Quick Connect: a host name or address, with or without a port.</summary>
public sealed record QuickConnectTarget(string Hostname, int Port)
{
    /// <summary>Understands "server", "server:3390", "10.0.0.5:3390", "::1" and "[::1]:3390".</summary>
    public static QuickConnectTarget? Parse(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0 || text.Any(char.IsWhiteSpace)) return null;

        // Several colons without brackets are an IPv6 address, not a port.
        if (text.Count(c => c == ':') > 1 && !text.StartsWith('['))
            return IPAddress.TryParse(text, out _) ? new QuickConnectTarget(text, 3389) : null;

        var host = text;
        var port = 3389;
        var colon = text.LastIndexOf(':');
        if (colon >= 0 && colon > text.LastIndexOf(']'))
        {
            if (!int.TryParse(text[(colon + 1)..], out port) || port is < 1 or > 65535) return null;
            host = text[..colon];
        }
        if (host.StartsWith('['))
        {
            if (!host.EndsWith(']')) return null;
            host = host[1..^1];
            if (!IPAddress.TryParse(host, out _)) return null;
        }
        return host.Length == 0 ? null : new QuickConnectTarget(host, port);
    }

    /// <summary>A connection that is not in the list. It asks who to sign in as.</summary>
    public ConnectionModel ToConnection() => new()
    {
        Name = Hostname,
        Hostname = Hostname,
        Port = Port,
        CredentialMode = CredentialMode.Prompt,
    };
}
