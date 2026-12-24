using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Services;

/// <summary>
/// Questions about the folder structure, answered from the store. The tree on screen can be
/// filtered by a search, so it is not a safe thing to answer them from.
/// </summary>
public static class ConnectionTree
{
    /// <summary>The distance between neighbours, as the importers and older versions left it.</summary>
    private const int Gap = 10;

    /// <summary>The group itself and every group below it.</summary>
    public static HashSet<Guid> GroupWithSubgroups(IConnectionStore store, Guid groupId)
    {
        var result = new HashSet<Guid> { groupId };
        var children = store.GetGroups().Where(g => g.ParentGroupId is not null).ToLookup(g => g.ParentGroupId!.Value);
        var open = new Queue<Guid>(result);
        while (open.TryDequeue(out var id))
        {
            foreach (var child in children[id])
            {
                if (result.Add(child.Id)) open.Enqueue(child.Id);
            }
        }
        return result;
    }

    /// <summary>Every connection in any of the given groups.</summary>
    public static List<ConnectionModel> ConnectionsIn(IConnectionStore store, IReadOnlySet<Guid> groupIds) =>
        store.GetAll().Where(c => c.GroupId is { } id && groupIds.Contains(id)).ToList();

    /// <summary>
    /// The sort order for an item added to a group. While nobody has arranged the group by hand all
    /// its items have 0 and show by name, so a new one gets 0 too. Afterwards it goes last.
    /// </summary>
    public static int SortOrderForNewItem(IConnectionStore store, Guid? groupId)
    {
        var last = Siblings(store, groupId).Select(s => s.SortOrder).DefaultIfEmpty(0).Max();
        return last == 0 ? 0 : last + Gap;
    }

    /// <summary>
    /// Moves items into a group, before or after one of its items, or to the end when
    /// <paramref name="target"/> is null. Returns changed copies, ready for
    /// <see cref="IConnectionStore.SaveBatch"/>. The whole group is numbered afresh, so the result
    /// does not depend on what the numbers were.
    /// </summary>
    public static (List<ConnectionModel> Connections, List<ConnectionGroup> Groups) Arrange(
        IConnectionStore store, IReadOnlyList<Guid> moved, Guid? groupId, Guid? target, bool after)
    {
        var movedSet = moved.ToHashSet();
        var order = Siblings(store, groupId)
            .OrderBy(s => s.SortOrder)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => s.Id)
            .ToList();

        // Where to insert, counted among the items that stay.
        var at = target is { } t ? order.IndexOf(t) : -1;
        if (at < 0) at = order.Count;
        else if (after) at++;
        var insertAt = order.Take(at).Count(id => !movedSet.Contains(id));

        order.RemoveAll(movedSet.Contains);
        order.InsertRange(insertAt, moved.Distinct());

        var connections = new List<ConnectionModel>();
        var groups = new List<ConnectionGroup>();
        for (var i = 0; i < order.Count; i++)
        {
            var sortOrder = (i + 1) * Gap;
            if (store.GetById(order[i]) is { } connection)
            {
                if (connection.SortOrder == sortOrder && connection.GroupId == groupId) continue;
                var copy = connection.Clone();
                copy.SortOrder = sortOrder;
                copy.GroupId = groupId;
                connections.Add(copy);
            }
            else if (store.GetGroupById(order[i]) is { } group)
            {
                if (group.SortOrder == sortOrder && group.ParentGroupId == groupId) continue;
                groups.Add(new ConnectionGroup
                {
                    Id = group.Id,
                    Name = group.Name,
                    ParentGroupId = groupId,
                    SortOrder = sortOrder,
                });
            }
        }
        return (connections, groups);
    }

    private static IEnumerable<(Guid Id, string Name, int SortOrder)> Siblings(IConnectionStore store, Guid? groupId) =>
        store.GetGroups().Where(g => g.ParentGroupId == groupId).Select(g => (g.Id, g.Name, g.SortOrder))
            .Concat(store.GetAll().Where(c => c.GroupId == groupId).Select(c => (c.Id, c.Name, c.SortOrder)));
}
