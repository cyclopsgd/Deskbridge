using System.Net;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Services;

/// <summary>
/// The connection store, with an audit record for every connection that is created, changed or
/// deleted. Putting items in another order is not a change.
/// </summary>
public sealed class AuditedConnectionStore(IConnectionStore inner, AuditTrail audit) : IConnectionStore
{
    public string? LoadProblem => inner.LoadProblem;

    public void Save(ConnectionModel connection)
    {
        var before = inner.GetById(connection.Id);
        var changed = before is null || IsChange(before, connection);
        inner.Save(connection);
        if (before is null) audit.Record(AuditAction.ConnectionCreated, connection.Id);
        else if (changed) audit.Record(AuditAction.ConnectionEdited, connection.Id);
    }

    public void Delete(Guid id)
    {
        var existed = inner.GetById(id) is not null;
        inner.Delete(id);
        if (existed) audit.Record(AuditAction.ConnectionDeleted, id);
    }

    public void DeleteBatch(IEnumerable<Guid> connectionIds, IEnumerable<Guid> groupIds)
    {
        var ids = connectionIds.ToList();
        var existed = ids.Where(id => inner.GetById(id) is not null).ToList();
        inner.DeleteBatch(ids, groupIds);
        foreach (var id in existed) audit.Record(AuditAction.ConnectionDeleted, id);
    }

    public void SaveBatch(IEnumerable<ConnectionModel> connections, IEnumerable<ConnectionGroup> groups)
    {
        // New ones arrive here only from an import, which is logged as one event.
        var list = connections.ToList();
        var changed = list.Where(c => inner.GetById(c.Id) is { } before && IsChange(before, c)).Select(c => c.Id).ToList();
        inner.SaveBatch(list, groups);
        foreach (var id in changed) audit.Record(AuditAction.ConnectionEdited, id);
    }

    /// <summary>Whether anything differs that the person would call a change of the connection.</summary>
    private static bool IsChange(ConnectionModel a, ConnectionModel b) =>
        ReferenceEquals(a, b)  // edited in place, so there is nothing left to compare with
        || (a.Name, a.Hostname, a.Port, a.Username, a.Domain, a.Protocol, a.GroupId)
            != (b.Name, b.Hostname, b.Port, b.Username, b.Domain, b.Protocol, b.GroupId)
        || (a.CredentialMode, a.Notes, a.EnableCredSspSupport, a.AuthenticationLevel)
            != (b.CredentialMode, b.Notes, b.EnableCredSspSupport, b.AuthenticationLevel)
        || (a.DisplaySettings?.Width, a.DisplaySettings?.Height, a.DisplaySettings?.SmartSizing ?? true)
            != (b.DisplaySettings?.Width, b.DisplaySettings?.Height, b.DisplaySettings?.SmartSizing ?? true)
        || !a.Tags.SequenceEqual(b.Tags);

    public IReadOnlyList<ConnectionModel> GetAll() => inner.GetAll();
    public ConnectionModel? GetById(Guid id) => inner.GetById(id);
    public void RecordLastUsed(Guid id, DateTime whenUtc) => inner.RecordLastUsed(id, whenUtc);
    public IReadOnlyList<ConnectionGroup> GetGroups() => inner.GetGroups();
    public ConnectionGroup? GetGroupById(Guid id) => inner.GetGroupById(id);
    public void SaveGroup(ConnectionGroup group) => inner.SaveGroup(group);
    public void DeleteGroup(Guid groupId) => inner.DeleteGroup(groupId);
    public void Load() => inner.Load();
    public Task LoadAsync() => inner.LoadAsync();
}

/// <summary>
/// The credential service, with an audit record for every password that is saved or deleted. For a
/// group's login the record carries the group's id.
/// </summary>
public sealed class AuditedCredentialService(ICredentialService inner, AuditTrail audit) : ICredentialService
{
    public void StoreForConnection(ConnectionModel connection, string username, string? domain, string password)
    {
        inner.StoreForConnection(connection, username, domain, password);
        audit.Record(AuditAction.CredentialStored, connection.Id);
    }

    public void DeleteForConnection(ConnectionModel connection)
    {
        var existed = inner.GetForConnection(connection) is not null;
        inner.DeleteForConnection(connection);
        if (existed) audit.Record(AuditAction.CredentialDeleted, connection.Id);
    }

    public void StoreForGroup(Guid groupId, string username, string? domain, string password)
    {
        inner.StoreForGroup(groupId, username, domain, password);
        audit.Record(AuditAction.CredentialStored, groupId);
    }

    public void DeleteForGroup(Guid groupId)
    {
        var existed = inner.HasGroupCredentials(groupId);
        inner.DeleteForGroup(groupId);
        if (existed) audit.Record(AuditAction.CredentialDeleted, groupId);
    }

    public NetworkCredential? GetForConnection(ConnectionModel connection) => inner.GetForConnection(connection);
    public NetworkCredential? GetForGroup(Guid groupId) => inner.GetForGroup(groupId);
    public bool HasGroupCredentials(Guid groupId) => inner.HasGroupCredentials(groupId);
    public NetworkCredential? ResolveInherited(ConnectionModel connection, IConnectionStore connectionStore) =>
        inner.ResolveInherited(connection, connectionStore);
}

/// <summary>The app password, with an audit record when it is set, changed or removed.</summary>
public sealed class AuditedMasterPasswordService(IMasterPasswordService inner, AuditTrail audit) : IMasterPasswordService
{
    public void SetMasterPassword(string password)
    {
        inner.SetMasterPassword(password);
        audit.Record(AuditAction.MasterPasswordChanged);
    }

    public void SetMasterPassword(string password, string authMode)
    {
        inner.SetMasterPassword(password, authMode);
        audit.Record(AuditAction.MasterPasswordChanged);
    }

    public void DeleteAuthFile()
    {
        var existed = inner.IsMasterPasswordSet();
        inner.DeleteAuthFile();
        if (existed) audit.Record(AuditAction.MasterPasswordChanged, code: "Removed");
    }

    public bool IsMasterPasswordSet() => inner.IsMasterPasswordSet();
    public bool IsPasswordFileDamaged() => inner.IsPasswordFileDamaged();
    public TimeSpan RemainingWait => inner.RemainingWait;
    public string GetAuthMode() => inner.GetAuthMode();
    public bool VerifyMasterPassword(string password) => inner.VerifyMasterPassword(password);
}
