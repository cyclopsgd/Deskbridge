using System.Net;
using AdysTech.CredentialManager;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Serilog;
using CredentialType = AdysTech.CredentialManager.CredentialType;

namespace Deskbridge.Core.Services;

public sealed class WindowsCredentialService : ICredentialService
{
    // Connection credentials use DESKBRIDGE/CONN/{connectionId} as the Windows
    // Credential Manager target. This avoids the TERMSRV/* prefix which Windows
    // auto-discovers for RDP CredSSP delegation -- on machines with Credential
    // Guard enabled, TERMSRV/* entries trigger "Windows Defender Credential Guard
    // does not allow using saved credentials" even though Deskbridge injects the
    // password directly via IMsTscNonScriptable.ClearTextPassword. The DESKBRIDGE/*
    // namespace is invisible to CredSSP negotiation, eliminating the conflict.
    //
    // CredentialType.Generic is used for all DESKBRIDGE/* targets (both connection
    // and group). This is consistent and avoids the Windows-reserved
    // CRED_TYPE_DOMAIN_PASSWORD (CredentialType.Windows) that TERMSRV/* required.

    public NetworkCredential? GetForConnection(ConnectionModel connection)
    {
        var target = BuildConnectionTarget(connection.Id);
        try
        {
            return Read(target, CredentialType.Generic);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to retrieve credentials for target {Target}", target);
            return null;
        }
    }

    public void StoreForConnection(ConnectionModel connection, string username, string? domain, string password)
    {
        var target = BuildConnectionTarget(connection.Id);
        try
        {
            domain = NormalizeDomain(domain);
            username = StripDomainPrefix(username, domain);
            var cred = new NetworkCredential(username, password, domain ?? string.Empty);
            CredentialManager.SaveCredentials(target, cred, CredentialType.Generic);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to store credentials for target {Target}", target);
            throw;
        }
    }

    public void DeleteForConnection(ConnectionModel connection)
    {
        var target = BuildConnectionTarget(connection.Id);
        try
        {
            CredentialManager.RemoveCredentials(target, CredentialType.Generic);
        }
        catch
        {
            // Credential may not exist -- swallow
        }
    }

    public NetworkCredential? GetForGroup(Guid groupId)
    {
        var target = $"DESKBRIDGE/GROUP/{groupId}";
        try
        {
            return Read(target, CredentialType.Generic);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to retrieve group credentials for target {Target}", target);
            return null;
        }
    }

    public void StoreForGroup(Guid groupId, string username, string? domain, string password)
    {
        var target = $"DESKBRIDGE/GROUP/{groupId}";
        try
        {
            domain = NormalizeDomain(domain);
            username = StripDomainPrefix(username, domain);
            var cred = new NetworkCredential(username, password, domain ?? string.Empty);
            CredentialManager.SaveCredentials(target, cred, CredentialType.Generic);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to store group credentials for target {Target}", target);
            throw;
        }
    }

    public void DeleteForGroup(Guid groupId)
    {
        var target = $"DESKBRIDGE/GROUP/{groupId}";
        try
        {
            CredentialManager.RemoveCredentials(target, CredentialType.Generic);
        }
        catch
        {
            // Credential may not exist -- swallow
        }
    }

    public NetworkCredential? ResolveInherited(ConnectionModel connection, IConnectionStore connectionStore) =>
        NearestGroupLogin(connection, connectionStore, GetForGroup);

    /// <summary>The login of the connection's group, or else of the nearest group above that has one.</summary>
    internal static NetworkCredential? NearestGroupLogin(
        ConnectionModel connection, IConnectionStore connectionStore, Func<Guid, NetworkCredential?> loginOf)
    {
        // Walk the group parent chain, guarding against cycles (bad data can produce
        // infinite loops otherwise: group A.Parent=B, B.Parent=A).
        var visited = new HashSet<Guid>();
        var groupId = connection.GroupId;
        while (groupId.HasValue)
        {
            if (!visited.Add(groupId.Value))
            {
                Log.Warning("Cycle detected in group parent chain starting at {GroupId}", groupId.Value);
                break;
            }

            var cred = loginOf(groupId.Value);
            if (cred is not null)
                return cred;

            var group = connectionStore.GetGroupById(groupId.Value);
            groupId = group?.ParentGroupId;
        }
        return null;
    }

    public bool HasGroupCredentials(Guid groupId) => GetForGroup(groupId) is not null;

    /// <summary>
    /// Early versions of Deskbridge kept passwords under TERMSRV/{hostname}. This copies them for
    /// the connections that say they have a password of their own and don't. Windows' own Remote
    /// Desktop app uses the same names, so an entry may be that app's: the originals stay, and the
    /// caller runs this only once per installation.
    /// </summary>
    /// <returns>How many logins were copied.</returns>
    public int CopyLegacyLogins(IConnectionStore connectionStore)
    {
        var copied = 0;
        foreach (var connection in connectionStore.GetAll())
        {
            if (connection.CredentialMode != CredentialMode.Own) continue;
            try
            {
                var target = BuildConnectionTarget(connection.Id);
                if (Read(target, CredentialType.Generic) is not null)
                    continue;

                // Try DomainPassword first (canonical for TERMSRV/*), then Generic (legacy).
                var legacyTarget = BuildLegacyTarget(connection.Hostname);
                var legacy = Read(legacyTarget, CredentialType.Windows)
                          ?? Read(legacyTarget, CredentialType.Generic);
                if (legacy is null || string.IsNullOrEmpty(legacy.Password)) continue;

                CredentialManager.SaveCredentials(target, legacy, CredentialType.Generic);
                copied++;
                Log.Information("Copied the login of {ConnectionId} from {LegacyTarget}", connection.Id, legacyTarget);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to copy the legacy login of connection {ConnectionId}", connection.Id);
            }
        }
        return copied;
    }

    /// <summary>
    /// Reads a login with its user name as it was saved. <c>CredentialManager.GetCredentials</c>
    /// takes "bob@corp.example" apart into bob and corp.example, which is not the same account when
    /// the part after the @ is not the name of a Windows domain.
    /// </summary>
    private static NetworkCredential? Read(string target, CredentialType type) =>
        CredentialManager.GetICredential(target, type) is { } saved
            ? NormalizeCredential(new NetworkCredential(saved.UserName, saved.CredentialBlob))
            : null;

    /// <summary>
    /// Normalizes a <see cref="NetworkCredential"/> returned by Windows Credential Manager.
    /// CredMan internally stores domain\username as a single <c>UserName</c> field; on
    /// read-back, <c>Domain</c> is empty and <c>UserName</c> contains "DOMAIN\user".
    /// This method splits on the first backslash to restore separate fields.
    /// </summary>
    internal static NetworkCredential? NormalizeCredential(NetworkCredential? cred)
    {
        if (cred is null)
            return null;

        // If Domain is already populated, CredMan (or caller) split correctly -- leave as-is.
        if (!string.IsNullOrEmpty(cred.Domain))
            return cred;

        var username = cred.UserName;
        if (string.IsNullOrEmpty(username))
            return cred;

        var backslashIndex = username.IndexOf('\\');
        if (backslashIndex < 0)
            return cred;

        // Split on the FIRST backslash only: "DOMAIN\sub\user" -> domain="DOMAIN", user="sub\user"
        cred.Domain = username[..backslashIndex];
        cred.UserName = username[(backslashIndex + 1)..];
        return cred;
    }

    /// <summary>
    /// Strips trailing backslash from domain values. Users commonly type ".\\" meaning
    /// local machine, but the backslash is a separator convention, not part of the domain.
    /// Storing ".\\" as the domain causes CredentialManager to produce ".\\\\username"
    /// which NormalizeCredential then mis-splits.
    /// </summary>
    internal static string? NormalizeDomain(string? domain)
    {
        if (string.IsNullOrEmpty(domain))
            return domain;

        return domain.TrimEnd('\\');
    }

    /// <summary>
    /// Defensive guard for Store operations: if the username already contains the
    /// domain prefix (from a previously corrupted read), strip it to prevent
    /// double-concatenation when CredMan re-merges domain\username internally.
    /// </summary>
    internal static string StripDomainPrefix(string username, string? domain)
    {
        if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(username))
            return username;

        var prefix = domain + "\\";
        if (username.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return username[prefix.Length..];

        return username;
    }

    /// <summary>
    /// Builds the Windows Credential Manager target for a connection.
    /// Format: DESKBRIDGE/CONN/{connectionId}
    /// </summary>
    internal static string BuildConnectionTarget(Guid connectionId) =>
        $"DESKBRIDGE/CONN/{connectionId}";

    /// <summary>
    /// Builds the legacy TERMSRV target used before the Credential Guard fix.
    /// Format: TERMSRV/{hostname}
    /// Used only by <see cref="CopyLegacyLogins"/> to locate old entries.
    /// </summary>
    internal static string BuildLegacyTarget(string hostname) =>
        $"TERMSRV/{hostname}";
}
