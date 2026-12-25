using System.Net;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;

namespace Deskbridge.Tests.Fakes;

/// <summary>Windows Credential Manager, in memory. Also used by Deskbridge.UiTests.</summary>
public sealed class InMemoryCredentials : ICredentialService
{
    private readonly Dictionary<Guid, NetworkCredential> _saved = [];

    public NetworkCredential? GetForConnection(ConnectionModel connection) => _saved.GetValueOrDefault(connection.Id);
    public void StoreForConnection(ConnectionModel connection, string username, string? domain, string password) =>
        _saved[connection.Id] = new NetworkCredential(username, password, domain);
    public void DeleteForConnection(ConnectionModel connection) => _saved.Remove(connection.Id);
    public NetworkCredential? GetForGroup(Guid groupId) => _saved.GetValueOrDefault(groupId);
    public void StoreForGroup(Guid groupId, string username, string? domain, string password) =>
        _saved[groupId] = new NetworkCredential(username, password, domain);
    public void DeleteForGroup(Guid groupId) => _saved.Remove(groupId);
    public bool HasGroupCredentials(Guid groupId) => _saved.ContainsKey(groupId);
    public NetworkCredential? ResolveInherited(ConnectionModel connection, IConnectionStore connectionStore) =>
        WindowsCredentialService.NearestGroupLogin(connection, connectionStore, GetForGroup);
}
