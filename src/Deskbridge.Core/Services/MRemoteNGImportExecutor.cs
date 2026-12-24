using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Services;

/// <summary>
/// Phase 22 Plan 22-01 (D-01..D-04, D-06, D-07, D-13..D-15): the prepare-loop
/// service used by the import wizard VM. Pure logic — no DI dependencies, no
/// IConnectionStore (the VM owns the SaveBatch call per D-02).
///
/// A row that cannot be imported is collected as a <see cref="FailedImport"/> and the rest goes on.
/// Progress is reported per row.
/// </summary>
public class MRemoteNGImportExecutor : IImportExecutor
{
    public Task<ImportPrepareResult> PrepareAsync(
        ImportRequest request,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        // D-06: CT is honored at loop entry only.
        ct.ThrowIfCancellationRequested();

        // Two entries for one server on the same port, say one per user, are both kept when they
        // are in the file. A duplicate is one that was in the list before the import. When
        // replacing, each is replaced once; see FindReplaced.
        var existing = request.ExistingConnections
            .Where(c => !string.IsNullOrEmpty(c.Hostname))
            .ToLookup(c => Address(c.Hostname, c.Port), StringComparer.OrdinalIgnoreCase);

        var connectionsToSave = new List<ConnectionModel>();
        var groupsToSave = new List<ConnectionGroup>();
        var failures = new List<FailedImport>();
        var groupMap = new Dictionary<string, Guid>();

        // Walk the checked-node tree, materializing groups eagerly and yielding
        // each leaf paired with its group id. Mirrors VM.FlattenCheckedItems
        // (VM:413-440) with the same parent-keyed group-reuse semantics.
        var flatItems = FlattenAndEnsureGroups(
            request.CheckedNodes,
            parentGroupId: null,
            groupMap,
            request.ExistingGroups,
            groupsToSave);

        var lastInGroup = request.ExistingConnections.Select(c => (Group: c.GroupId, c.SortOrder))
            .Concat(request.ExistingGroups.Select(g => (Group: g.ParentGroupId, g.SortOrder)))
            .GroupBy(i => i.Group ?? Guid.Empty, i => i.SortOrder)
            .Where(g => g.Max() > 0)
            .ToDictionary(g => g.Key, g => g.Max());
        foreach (var group in groupsToSave) group.SortOrder = SortOrderFor(group.ParentGroupId);
        var skippedFrom = new List<Guid?>();
        var replaces = request.Duplicates == DuplicateAction.Overwrite ? FindReplaced(flatItems.Select(i => i.Node), existing) : [];

        int imported = 0, skipped = 0, renamed = 0;
        int processed = 0;

        foreach (var (node, groupId) in flatItems)
        {
            // Non-RDP rows are filtered BEFORE the row is "processed" — the user's
            // mental model is that progress denominator counts only the rows that
            // would land. This matches VM:296 (`IsSupported` continue before any
            // side effect). The progress denominator the VM passes (TotalToImport)
            // is the count of CONNECTION-typed RDP-protocol items only — see Plan
            // 22-02 for the matching CountConnections helper.
            if (node.Protocol != Protocol.Rdp)
                continue;

            string nodeNameForFailure = node.Name ?? string.Empty;
            try
            {
                // Defensive: reject rows whose Name is null. ImportedNode declares
                // Name as non-nullable, but XML-derived input can leak null through
                // null-forgiving casts. Catching it here keeps the rest of the
                // pipeline honest (D-07 continue-and-collect).
                if (node.Name is null)
                    throw new ArgumentException("Imported node has null Name attribute");

                if (string.IsNullOrWhiteSpace(node.Hostname))
                    throw new ArgumentException("It has no hostname");

                var duplicates = existing[Address(node.Hostname, node.Port)].ToList();
                if (duplicates.Count > 0 && request.Duplicates == DuplicateAction.Skip)
                {
                    skipped++;
                    skippedFrom.Add(groupId);
                    continue;
                }

                if (replaces.TryGetValue(node, out var old))
                {
                    connectionsToSave.Add(Replace(old, node, groupId));
                }
                else
                {
                    var added = CreateConnectionModel(node, groupId);
                    added.SortOrder = SortOrderFor(groupId);
                    if (duplicates.Count > 0 && request.Duplicates == DuplicateAction.Rename)
                    {
                        added.Name = $"{added.Name} (imported)";
                        renamed++;
                    }
                    connectionsToSave.Add(added);
                }
                imported++;
            }
            catch (Exception ex)
            {
                // D-07 continue-and-collect: per-row failures appended; loop
                // continues. Fatal exceptions inside FlattenAndEnsureGroups
                // (above) propagate — those are invariant violations the VM
                // surface as ErrorMessage.
                failures.Add(new FailedImport(
                    ConnectionName: nodeNameForFailure,
                    Type: ImportFailureType.Unknown,
                    Detail: ex.Message));
            }
            finally
            {
                // D-03: failures still count toward the progress total.
                processed++;
                progress?.Report(processed);
            }
        }

        // No new folder just because of connections that were skipped.
        var needed = WithParents(connectionsToSave.Select(c => c.GroupId), groupsToSave);
        var unused = WithParents(skippedFrom, groupsToSave);
        groupsToSave.RemoveAll(g => unused.Contains(g.Id) && !needed.Contains(g.Id));

        return Task.FromResult(new ImportPrepareResult(
            ConnectionsToSave: connectionsToSave,
            GroupsToSave: groupsToSave,
            Failures: failures,
            ImportedCount: imported,
            SkippedCount: skipped,
            RenamedCount: renamed));

        // After the items of a group that was arranged by hand; otherwise 0, which sorts by name.
        int SortOrderFor(Guid? groupId)
        {
            var key = groupId ?? Guid.Empty;
            if (!lastInGroup.TryGetValue(key, out var last)) return 0;
            return lastInGroup[key] = last + 10;
        }
    }

    /// <summary>
    /// Which connection in the list each one from the file replaces. The same name and user counts
    /// most, then the name, then the user; what is left is matched last, so it can't take another one's place.
    /// </summary>
    private static Dictionary<ImportedNode, ConnectionModel> FindReplaced(
        IEnumerable<ImportedNode> nodes, ILookup<string, ConnectionModel> existing)
    {
        var candidates = nodes.Where(n => n.Protocol == Protocol.Rdp && n.Name is not null && !string.IsNullOrWhiteSpace(n.Hostname)).ToList();
        var result = new Dictionary<ImportedNode, ConnectionModel>(ReferenceEqualityComparer.Instance);
        var taken = new HashSet<Guid>();
        Func<ImportedNode, ConnectionModel, bool>[] rounds =
        [
            (node, old) => old.Name == node.Name && SameUser(node, old),
            (node, old) => old.Name == node.Name,
            SameUser,
            (_, _) => true,
        ];
        foreach (var matches in rounds)
        {
            foreach (var node in candidates.Where(n => !result.ContainsKey(n)))
            {
                var old = existing[Address(node.Hostname!, node.Port)].FirstOrDefault(o => !taken.Contains(o.Id) && matches(node, o));
                if (old is null) continue;
                taken.Add(old.Id);
                result[node] = old;
            }
        }
        return result;

        static bool SameUser(ImportedNode node, ConnectionModel old) => StoredLogin.IsSamePerson(
            StoredLogin.Clean(node.Username, node.Domain), StoredLogin.Clean(old.Username, old.Domain));
    }

    private static HashSet<Guid> WithParents(IEnumerable<Guid?> groupIds, List<ConnectionGroup> groups)
    {
        var parents = groups.ToDictionary(g => g.Id, g => g.ParentGroupId);
        var result = new HashSet<Guid>();
        foreach (var groupId in groupIds)
        {
            for (var id = groupId; id is { } g && result.Add(g); id = parents.GetValueOrDefault(g)) { }
        }
        return result;
    }

    private static string Address(string hostname, int port) => $"{hostname}:{port}";

    /// <summary>The connection in the list with the details from the file. A copy, because the
    /// original belongs to the store and saving can still fail. How it signs in, tags and display
    /// settings are Deskbridge's own and stay.</summary>
    private static ConnectionModel Replace(ConnectionModel old, ImportedNode node, Guid? groupId)
    {
        var result = old.Clone();
        result.Name = node.Name;
        result.Username = node.Username ?? old.Username;
        result.Domain = node.Domain ?? old.Domain;
        result.Notes = node.Description ?? old.Notes;
        result.AuthenticationLevel = node.AuthenticationLevel;
        result.EnableCredSspSupport = node.EnableCredSspSupport;
        result.GroupId = groupId;
        result.UpdatedAt = DateTime.UtcNow;
        return result;
    }

    /// <summary>
    /// Builds a <see cref="ConnectionModel"/> from an <see cref="ImportedNode"/>.
    /// Mirrors VM.CreateConnectionModel (VM:394-411) — passwords NEVER imported
    /// (MIG-03), CredentialMode defaults to <see cref="CredentialMode.Own"/>.
    /// </summary>
    private static ConnectionModel CreateConnectionModel(ImportedNode node, Guid? groupId)
    {
        var now = DateTime.UtcNow;
        return new ConnectionModel
        {
            Id = Guid.NewGuid(),
            Name = node.Name,
            Hostname = node.Hostname ?? string.Empty,
            Port = node.Port,
            Username = node.Username,
            Domain = node.Domain,
            Protocol = node.Protocol,
            Notes = node.Description,
            AuthenticationLevel = node.AuthenticationLevel,
            EnableCredSspSupport = node.EnableCredSspSupport,
            GroupId = groupId,
            // MIG-03: passwords never imported. With Own and nothing saved, the first
            // connect asks for the password and offers to remember it.
            CredentialMode = CredentialMode.Own,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>
    /// Walks the imported tree and yields each Connection-typed leaf paired with
    /// its group id, materializing groups along the way. Mirrors
    /// VM.FlattenCheckedItems (VM:413-440).
    /// </summary>
    private static List<(ImportedNode Node, Guid? GroupId)> FlattenAndEnsureGroups(
        IReadOnlyList<ImportedNode> nodes,
        Guid? parentGroupId,
        Dictionary<string, Guid> groupMap,
        IReadOnlyList<ConnectionGroup> existingGroups,
        List<ConnectionGroup> groupsToSave)
    {
        var result = new List<(ImportedNode, Guid?)>();

        foreach (var node in nodes)
        {
            if (node.Type == ImportNodeType.Container)
            {
                // Create or reuse group, then recurse into children with the new
                // group id.
                var groupId = EnsureGroup(
                    node.Name,
                    parentGroupId,
                    groupMap,
                    existingGroups,
                    groupsToSave);

                result.AddRange(FlattenAndEnsureGroups(
                    node.Children,
                    groupId,
                    groupMap,
                    existingGroups,
                    groupsToSave));
            }
            else
            {
                result.Add((node, parentGroupId));
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the existing group's id when one already exists under the same
    /// parent with the same name; otherwise creates a new <see cref="ConnectionGroup"/>,
    /// appends it to <paramref name="groupsToSave"/>, and caches the id.
    /// Mirrors VM.EnsureGroup (VM:442-471).
    /// </summary>
    private static Guid EnsureGroup(
        string name,
        Guid? parentGroupId,
        Dictionary<string, Guid> groupMap,
        IReadOnlyList<ConnectionGroup> existingGroups,
        List<ConnectionGroup> groupsToSave)
    {
        var key = $"{parentGroupId}|{name}";
        if (groupMap.TryGetValue(key, out var existingId))
            return existingId;

        // Check if a group with this name already exists under the same parent.
        var existing = existingGroups.FirstOrDefault(g =>
            g.Name == name && g.ParentGroupId == parentGroupId);
        if (existing is not null)
        {
            groupMap[key] = existing.Id;
            return existing.Id;
        }

        var group = new ConnectionGroup
        {
            Id = Guid.NewGuid(),
            Name = name,
            ParentGroupId = parentGroupId,
        };
        groupsToSave.Add(group);
        groupMap[key] = group.Id;
        return group.Id;
    }
}
