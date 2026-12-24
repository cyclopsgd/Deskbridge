using System.IO;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Fakes;
using Deskbridge.Tests.Logging;
using Deskbridge.ViewModels;
using Wpf.Ui;

namespace Deskbridge.Tests.ViewModels;

/// <summary>Searching, moving and deleting in the connection list, on a real file.</summary>
public sealed class ConnectionTreeBehaviorTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private readonly InMemoryCredentials _credentials = new();
    private readonly FakeDebouncer _typing = new();
    private readonly ITabHostManager _tabs = Substitute.For<ITabHostManager>();
    private readonly ISnackbarService _messages = Substitute.For<ISnackbarService>();
    private readonly JsonConnectionStore _store;
    private readonly ConnectionTreeViewModel _tree;
    private readonly ConnectionGroup _production = new() { Id = Guid.NewGuid(), Name = "Production" };
    private readonly ConnectionGroup _web;
    private readonly ConnectionGroup _lab = new() { Id = Guid.NewGuid(), Name = "Lab" };

    public ConnectionTreeBehaviorTests()
    {
        _web = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Web", ParentGroupId = _production.Id };
        _store = new JsonConnectionStore(FilePath);
        _store.SaveBatch(
            [Server("dc", _production), Server("front", _web), Server("back", _web), Server("test-web", _lab), Server("jump", null)],
            [_production, _web, _lab]);
        _tree = new ConnectionTreeViewModel(
            _store, new ConnectionQueryService(_store), _credentials, Substitute.For<Deskbridge.Services.IDialogCoordinator>(),
            _messages, Substitute.For<IServiceProvider>(), new EventBus(), _tabs, _typing, Substitute.For<IWindowStateService>());
        _tree.LoadTree();
    }

    private string FilePath => Path.Combine(_folder.Path, "connections.json");
    public void Dispose() => _folder.Dispose();

    private static ConnectionModel Server(string name, ConnectionGroup? group) => new() { Name = name, Hostname = name + ".example", GroupId = group?.Id };

    private static IEnumerable<TreeItemViewModel> All(IEnumerable<TreeItemViewModel> items) =>
        items.SelectMany(i => i is GroupTreeItemViewModel g ? All(g.Children).Prepend(i) : [i]);

    private TreeItemViewModel Item(string name) => All(_tree.RootItems).Single(i => i.Name == name);
    private IEnumerable<string> Shown => All(_tree.RootItems).Select(i => i.Name);
    private ConnectionModel Saved(string name) => _store.GetAll().Single(c => c.Name == name);

    private void Search(string text)
    {
        _tree.SearchText = text;
        if (_typing.HasPending) _typing.Fire();
    }

    // ------------------------------------------------------------------ search

    [Fact]
    public void Search_ShowsMatchesInTheirFolders_AndAMatchingFolderWhole()
    {
        Search("WEB");
        Shown.Should().BeEquivalentTo("Production", "Web", "front", "back", "Lab", "test-web");

        Search("dc.exam");
        Shown.Should().Equal("Production", "dc");

        Search("nothing like this");
        Shown.Should().BeEmpty();

        Search("");
        Shown.Should().HaveCount(8);
    }

    [Fact]
    public void WhatASearchHides_IsNoLongerSelected()
    {
        _tree.SelectOnly(Item("jump"));

        Search("front");

        _tree.SelectedItems.Should().BeEmpty("Delete would act on something out of sight");
        _tree.PrimarySelectedItem.Should().BeNull();
    }

    [Fact]
    public void WhatASearchStillShows_StaysSelected()
    {
        _tree.SelectOnly(Item("front"));

        Search("front");

        _tree.SelectedItems.Should().ContainSingle().Which.Name.Should().Be("front");
        Item("front").IsSelected.Should().BeTrue();
    }

    [Fact]
    public void SelectionSearchAndClosedFolders_SurviveARefresh()
    {
        ((GroupTreeItemViewModel)Item("Lab")).IsExpanded = false;
        _tree.SelectOnly(Item("dc"));

        _store.Save(Server("new", _production));
        _tree.RefreshTree();

        _tree.PrimarySelectedItem!.Name.Should().Be("dc");
        ((GroupTreeItemViewModel)Item("Lab")).IsExpanded.Should().BeFalse();
        Search("dc");
        _tree.RefreshTree();
        Shown.Should().Equal("Production", "dc");
    }

    // ------------------------------------------------------------------ moving

    [Theory]
    [InlineData("Production")]
    [InlineData("Web")]
    [InlineData("front")]
    public void AGroup_CannotBeDroppedIntoItself(string target)
    {
        var position = target == "front" ? DropPosition.After : DropPosition.Into;
        _tree.ReorderItems([Item("Production")], Item(target), position);

        _store.GetGroupById(_production.Id)!.ParentGroupId.Should().BeNull();
        _store.GetGroupById(_web.Id)!.ParentGroupId.Should().Be(_production.Id);
    }

    [Fact]
    public void Dropping_PutsItNextToTheTarget_AndIsSaved()
    {
        _tree.ReorderItems([Item("jump")], Item("front"), DropPosition.Before);

        var web = (GroupTreeItemViewModel)Item("Web");
        web.Children.Select(c => c.Name).Should().Equal("back", "jump", "front");
        var again = new JsonConnectionStore(FilePath);
        again.Load();
        again.GetAll().Single(c => c.Name == "jump").GroupId.Should().Be(_web.Id);
    }

    [Fact]
    public void MovingAFolderTogetherWithSomethingInIt_KeepsTheFolderWhole()
    {
        _tree.ReorderItems([Item("Web"), Item("front")], Item("Lab"), DropPosition.Into);

        _store.GetGroupById(_web.Id)!.ParentGroupId.Should().Be(_lab.Id);
        Saved("front").GroupId.Should().Be(_web.Id);
    }

    [Fact]
    public void WhenAMoveCannotBeSaved_NothingMoves_AndItSaysSo()
    {
        Directory.CreateDirectory(FilePath + ".tmp");

        _tree.ReorderItems([Item("jump")], Item("Lab"), DropPosition.Into);

        ((GroupTreeItemViewModel)Item("Lab")).Children.Should().ContainSingle();
        _messages.ReceivedCalls().Should().Contain(c => c.GetArguments().Contains("Change not saved"));
    }

    // ------------------------------------------------------------------ deleting

    [Fact]
    public async Task DeletingAGroup_DeletesWhatIsInIt_WithPasswordsAndSessions()
    {
        var (dc, front, jump) = (Saved("dc"), Saved("front"), Saved("jump"));
        foreach (var c in new[] { dc, front, jump }) _credentials.StoreForConnection(c, "u", null, "p");
        _credentials.StoreForGroup(_web.Id, "u", null, "p");
        _tabs.TryGetExistingTab(front.Id, out Arg.Any<IProtocolHost>()!).Returns(true);
        var groups = ConnectionTree.GroupWithSubgroups(_store, _production.Id);

        await _tree.DeleteAsync(ConnectionTree.ConnectionsIn(_store, groups).Select(c => c.Id).ToHashSet(), groups);

        _store.GetAll().Select(c => c.Name).Should().BeEquivalentTo("test-web", "jump");
        _store.GetGroups().Select(g => g.Name).Should().Equal("Lab");
        Shown.Should().BeEquivalentTo("Lab", "test-web", "jump");
        _credentials.GetForConnection(dc).Should().BeNull();
        _credentials.HasGroupCredentials(_web.Id).Should().BeFalse();
        _credentials.GetForConnection(jump).Should().NotBeNull();
        await _tabs.Received(1).CloseTabAsync(front.Id);
        await _tabs.DidNotReceive().CloseTabAsync(dc.Id);
    }

    [Fact]
    public async Task WhenADeleteCannotBeSaved_PasswordsAndSessionsStay()
    {
        var dc = Saved("dc");
        _credentials.StoreForConnection(dc, "u", null, "p");
        _tabs.TryGetExistingTab(dc.Id, out Arg.Any<IProtocolHost>()!).Returns(true);
        Directory.CreateDirectory(FilePath + ".tmp");

        await _tree.DeleteAsync(new HashSet<Guid> { dc.Id }, new HashSet<Guid>());

        Shown.Should().Contain("dc");
        _credentials.GetForConnection(dc).Should().NotBeNull();
        await _tabs.DidNotReceiveWithAnyArgs().CloseTabAsync(default);
    }

    [Fact]
    public void TheDeleteQuestion_SaysHowMuchGoes()
    {
        ConnectionTreeViewModel.DescribeDelete([Item("Production")], groupCount: 2, connectionCount: 3).Content
            .Should().Contain("Production").And.Contain("3 connections and 1 group inside it").And.Contain("passwords");
        ConnectionTreeViewModel.DescribeDelete([Item("dc")], 0, 1).Content.Should().Contain("dc");
        ConnectionTreeViewModel.DescribeDelete([Item("dc"), Item("Lab")], 1, 2).Content.Should().Contain("1 group and 2 connections");
    }

    // ------------------------------------------------------------------ quick properties

    [Fact]
    public void QuickPassword_IsSavedForTheSelectedConnection()
    {
        var jump = Saved("jump");
        jump.CredentialMode = CredentialMode.Own;
        jump.Username = "bob";
        _store.Save(jump);
        _tree.RefreshTree();
        _tree.SelectOnly(Item("jump"));

        _tree.SaveQuickPassword("secret").Should().BeTrue();

        _credentials.GetForConnection(jump)!.Password.Should().Be("secret");
        _credentials.GetForConnection(jump)!.UserName.Should().Be("bob");
    }

    [Fact]
    public void QuickEdit_NewUserName_KeepsThePassword()
    {
        var jump = Saved("jump");
        (jump.CredentialMode, jump.Username) = (CredentialMode.Own, "bob");
        _store.Save(jump);
        _credentials.StoreForConnection(jump, "bob", null, "secret");
        _tree.RefreshTree();
        var row = (ConnectionTreeItemViewModel)Item("jump");
        row.Username = "alice";

        _tree.SaveConnectionFromQuickEdit(row).Should().BeTrue();

        Saved("jump").Username.Should().Be("alice");
        var login = _credentials.GetForConnection(jump)!;
        (login.UserName, login.Password).Should().Be(("alice", "secret"));
    }
}
