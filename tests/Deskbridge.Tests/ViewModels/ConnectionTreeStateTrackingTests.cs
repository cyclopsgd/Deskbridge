using System.IO;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Core.Settings;
using Deskbridge.Protocols.Rdp;
using Deskbridge.Tests.Fakes;
using Deskbridge.Tests.Logging;
using Deskbridge.ViewModels;
using Wpf.Ui;

namespace Deskbridge.Tests.ViewModels;

/// <summary>What the rows of the list remember: how each connection is doing, and which folders are closed.</summary>
public sealed class ConnectionTreeStateTrackingTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private readonly EventBus _bus = new();
    private readonly ITabHostManager _tabs = Substitute.For<ITabHostManager>();
    private readonly ConnectionGroup _group = new() { Name = "Production" };
    private readonly ConnectionModel _dc;
    private readonly ConnectionModel _sql = new() { Name = "sql", Hostname = "sql.example" };
    private readonly ConnectionTreeViewModel _sut;

    public ConnectionTreeStateTrackingTests()
    {
        _dc = new ConnectionModel { Name = "dc", Hostname = "dc.example", GroupId = _group.Id };
        var store = new JsonConnectionStore(Path.Combine(_folder.Path, "connections.json"));
        store.SaveBatch([_dc, _sql], [_group]);
        _sut = new ConnectionTreeViewModel(
            store, new ConnectionQueryService(store), new InMemoryCredentials(),
            Substitute.For<Deskbridge.Services.IDialogCoordinator>(), Substitute.For<ISnackbarService>(),
            Substitute.For<IServiceProvider>(), _bus, _tabs, new FakeDebouncer(),
            Substitute.For<IWindowStateService>());
        _sut.LoadTree();
    }

    public void Dispose() => _folder.Dispose();

    private GroupTreeItemViewModel Group => _sut.RootItems.OfType<GroupTreeItemViewModel>().Single();
    private TabState? Dc => Group.Children.OfType<ConnectionTreeItemViewModel>().Single().ConnectionState;
    private TabState? Sql => _sut.RootItems.OfType<ConnectionTreeItemViewModel>().Single().ConnectionState;

    // --- The dot on a row ---

    [Fact]
    public void ARow_HasNoState_UntilItIsOpened()
    {
        Dc.Should().BeNull();
        Sql.Should().BeNull();
    }

    [Fact]
    public void ARow_FollowsItsOwnTab_AndNoOther()
    {
        _bus.Publish(new TabStateChangedEvent(_dc.Id, TabState.Connecting));
        Dc.Should().Be(TabState.Connecting);

        _bus.Publish(new TabStateChangedEvent(_dc.Id, TabState.Connected));
        Dc.Should().Be(TabState.Connected);

        Sql.Should().BeNull();
    }

    [Fact]
    public void ARow_LosesItsState_WhenTheTabIsClosed()
    {
        _bus.Publish(new TabStateChangedEvent(_dc.Id, TabState.Connected));
        _bus.Publish(new TabStateChangedEvent(_sql.Id, TabState.Connected));

        _bus.Publish(new TabClosedEvent(_dc.Id));

        Dc.Should().BeNull();
        Sql.Should().Be(TabState.Connected);
    }

    [Fact]
    public void ARow_LosesItsState_WhenTheConnectionEnds_UnlessItsTabIsStillThere()
    {
        _bus.Publish(new TabStateChangedEvent(_dc.Id, TabState.Connected));
        _bus.Publish(new TabStateChangedEvent(_sql.Id, TabState.Reconnecting));
        IProtocolHost? none = null;
        _tabs.TryGetExistingTab(_sql.Id, out none).Returns(true);

        _bus.Publish(new ConnectionClosedEvent(_dc, DisconnectReason.UserInitiated));
        _bus.Publish(new ConnectionClosedEvent(_sql, DisconnectReason.Error));

        Dc.Should().BeNull();
        Sql.Should().Be(TabState.Reconnecting);
    }

    [Fact]
    public void ARow_KeepsItsState_WhenTheListIsBuiltAgain()
    {
        _bus.Publish(new TabStateChangedEvent(_dc.Id, TabState.Reconnecting));

        _sut.RefreshTree();

        Dc.Should().Be(TabState.Reconnecting);
    }

    // --- Closed folders, which are saved with the window ---

    [Fact]
    public void ClosedFolders_AreSaved_AndClosedAgainNextTime()
    {
        _sut.GetPropertiesPanelSettings().CollapsedGroups.Should().BeNull();
        Group.IsExpanded = false;
        var saved = _sut.GetPropertiesPanelSettings();
        saved.CollapsedGroups.Should().Equal(_group.Id);

        Group.IsExpanded = true;
        _sut.ApplyPropertiesPanelSettings(saved);

        Group.IsExpanded.Should().BeFalse();
    }

    [Fact]
    public void FoldersAreOpen_WhenNothingWasSaved()
    {
        Group.IsExpanded = false;

        _sut.ApplyPropertiesPanelSettings(PropertiesPanelRecord.Default);

        Group.IsExpanded.Should().BeTrue();
    }
}
