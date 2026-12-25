using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Services;

/// <summary>
/// Windows Credential Manager keeps the user name together with the password, and the connection has
/// a user name as well. Everything that edits the one has to call this for the other.
/// </summary>
public static class StoredLogin
{
    /// <summary>
    /// Brings the saved login in line with the connection. With "own credentials" the user name and
    /// domain next to the password are updated. With "prompt" the password is removed: the person
    /// asked to be asked. With "inherit" nothing changes.
    /// </summary>
    public static void Sync(ICredentialService credentials, ConnectionModel connection)
    {
        if (connection.CredentialMode == CredentialMode.Inherit) return;
        var saved = credentials.GetForConnection(connection);
        if (saved is null) return;
        if (connection.CredentialMode == CredentialMode.Prompt)
        {
            Remove(credentials, connection);
            return;
        }
        if (string.IsNullOrEmpty(saved.Password)) return;
        if (Same(saved.UserName, connection.Username) && Same(saved.Domain, connection.Domain)) return;
        credentials.StoreForConnection(connection, connection.Username ?? "", connection.Domain, saved.Password);

        static bool Same(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.Ordinal);
    }

    /// <summary>
    /// Some older connections have their user name only next to the password. Everything now shows
    /// and edits the connection's own, so this copies it there, once per installation.
    /// </summary>
    public static void FillInUserNames(ICredentialService credentials, IConnectionStore store)
    {
        List<ConnectionModel> filled = [];
        foreach (var connection in store.GetAll())
        {
            if (connection.CredentialMode == CredentialMode.Prompt || !string.IsNullOrWhiteSpace(connection.Username)) continue;
            if (credentials.GetForConnection(connection) is not { UserName.Length: > 0 } login) continue;
            var copy = connection.Clone();
            copy.Username = login.UserName;
            if (!string.IsNullOrEmpty(login.Domain)) copy.Domain = login.Domain;
            filled.Add(copy);
        }
        if (filled.Count > 0) store.SaveBatch(filled, []);
    }

    /// <summary>
    /// Removes the saved password when the connection now signs in as somebody else, which an
    /// import can do. The old password would only be refused, and that can lock the account.
    /// </summary>
    public static void RemoveIfForSomebodyElse(ICredentialService credentials, ConnectionModel connection)
    {
        if (connection.CredentialMode == CredentialMode.Prompt || string.IsNullOrWhiteSpace(connection.Username)) return;
        if (credentials.GetForConnection(connection) is not { UserName.Length: > 0 } saved) return;
        var (username, domain) = Clean(connection.Username, connection.Domain);
        if (IsSamePerson((saved.UserName, saved.Domain), (username, domain))) return;
        Remove(credentials, connection);
    }

    /// <summary>The same user name, and no two different domains. Expects cleaned names.</summary>
    internal static bool IsSamePerson((string? Username, string? Domain) a, (string? Username, string? Domain) b)
    {
        return Same(a.Username, b.Username)
            && (string.IsNullOrEmpty(a.Domain) || string.IsNullOrEmpty(b.Domain) || Same(a.Domain, b.Domain));

        static bool Same(string? x, string? y) => string.Equals(x ?? "", y ?? "", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Removes the saved password. Throws when it is still there afterwards.</summary>
    public static void Remove(ICredentialService credentials, ConnectionModel connection)
    {
        credentials.DeleteForConnection(connection);
        if (credentials.GetForConnection(connection) is not null)
            throw new InvalidOperationException("Windows Credential Manager did not delete the password.");
    }

    /// <summary>
    /// Tidies a typed user name and domain. "CORP\bob" in the user name field and "CORP\" in the
    /// domain field are both common.
    /// </summary>
    public static (string? Username, string? Domain) Clean(string? username, string? domain)
    {
        username = username?.Trim();
        domain = domain?.Trim().TrimEnd('\\');
        if (username?.IndexOf('\\') is > 0 and var i
            && (string.IsNullOrEmpty(domain) || string.Equals(domain, username[..i], StringComparison.OrdinalIgnoreCase)))
        {
            domain = username[..i];
            username = username[(i + 1)..];
        }
        return (username, domain);
    }
}
