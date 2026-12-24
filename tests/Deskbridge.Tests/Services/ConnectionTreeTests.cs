using System.IO;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Logging;

namespace Deskbridge.Tests.Services;

/// <summary>Moving, ordering and counting, on a real store.</summary>
public sealed class ConnectionTreeTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private readonly JsonConnectionStore _store;

    public ConnectionTreeTests() => _store = new JsonConnectionStore(Path.Combine(_folder.Path, "connections.json"));
    public void Dispose() => _folder.Dispose();

    private ConnectionGroup Group(string name, Guid? parent = null, int order = 0)
    {
        var group = new ConnectionGroup { Id = Guid.NewGuid(), Name = name, ParentGroupId = parent, SortOrder = order };
        _store.SaveGroup(group);
        return group;
    }

    private ConnectionModel Server(string name, Guid? group = null, int order = 0)
    {
        var connection = new ConnectionModel { Name = name, Hostname = name, GroupId = group, SortOrder = order };
        _store.Save(connection);
        return connection;
    }

    /// <summary>The names in a group in the order the tree shows them.</summary>
    private IEnumerable<string> Shown(Guid? group) =>
        _store.GetAll().Where(c => c.GroupId == group).Select(c => (c.Name, c.SortOrder))
            .Concat(_store.GetGroups().Where(g => g.ParentGroupId == group).Select(g => (g.Name, g.SortOrder)))
            .OrderBy(i => i.SortOrder).ThenBy(i => i.Name).Select(i => i.Name);

    private void Move(Guid? group, Guid? target, bool after, params Guid[] ids)
    {
        var (connections, groups) = ConnectionTree.Arrange(_store, ids, group, target, after);
        _store.SaveBatch(connections, groups);
    }

    [Fact]
    public void GroupWithSubgroups_GoesAllTheWayDown_AndNowhereElse()
    {
        var a = Group("a");
        var b = Group("b", a.Id);
        var c = Group("c", b.Id);
        Group("other");
        var deep = Server("deep", c.Id);
        Server("elsewhere");

        var ids = ConnectionTree.GroupWithSubgroups(_store, a.Id);

        ids.Should().BeEquivalentTo([a.Id, b.Id, c.Id]);
        ConnectionTree.ConnectionsIn(_store, ids).Should().ContainSingle().Which.Id.Should().Be(deep.Id);
    }

    [Theory]
    [InlineData("a", false, "c,a,b")]
    [InlineData("a", true, "a,c,b")]
    [InlineData("b", true, "a,b,c")]
    public void Arrange_PutsItWhereItWasDropped(string target, bool after, string expected)
    {
        // Nobody arranged these by hand yet, so all have the same number.
        var ids = new[] { Server("a"), Server("b"), Server("c") }.ToDictionary(c => c.Name, c => c.Id);

        Move(null, ids[target], after, ids["c"]);

        Shown(null).Should().Equal(expected.Split(','));
    }

    [Fact]
    public void Arrange_KeepsTheOrderOfSeveralMovedItems_AndMixesGroupsWithConnections()
    {
        var folder = Group("folder");
        var inside = Server("inside", folder.Id);
        var one = Server("one");
        var two = Server("two");
        var sub = Group("sub");

        Move(folder.Id, inside.Id, after: false, two.Id, sub.Id, one.Id);

        Shown(folder.Id).Should().Equal("two", "sub", "one", "inside");
        Shown(null).Should().Equal("folder");
    }

    [Fact]
    public void Arrange_WithoutATarget_GoesToTheEnd()
    {
        var folder = Group("folder");
        Server("a", folder.Id, 10);
        Server("b", folder.Id, 20);
        var moved = Server("0 first by name");

        Move(folder.Id, null, after: false, moved.Id);

        Shown(folder.Id).Should().Equal("a", "b", "0 first by name");
    }

    [Fact]
    public void Arrange_ReturnsCopies_SoAFailedSaveChangesNothing()
    {
        var a = Server("a");
        var b = Server("b");

        ConnectionTree.Arrange(_store, [b.Id], null, a.Id, after: false);

        _store.GetById(b.Id)!.SortOrder.Should().Be(0);
    }

    [Fact]
    public void SortOrderForNewItem_IsByNameUntilTheGroupIsArranged()
    {
        Server("a");
        ConnectionTree.SortOrderForNewItem(_store, null).Should().Be(0);

        Server("b", order: 30);
        ConnectionTree.SortOrderForNewItem(_store, null).Should().BeGreaterThan(30);
    }
}
