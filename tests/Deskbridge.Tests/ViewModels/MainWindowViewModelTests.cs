using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Core.Settings;
using Deskbridge.Models;
using Deskbridge.Protocols.Rdp;
using Deskbridge.Tests.Fakes;
using Deskbridge.ViewModels;
using NSubstitute;
using Wpf.Ui;

namespace Deskbridge.Tests.ViewModels;

public class MainWindowViewModelTests
{
    private readonly MainWindowViewModel _sut;
    private readonly ITabHostManager _tabHostManager;
    private readonly IEventBus _bus;
    private readonly IConnectionStore _connectionStore;

    public MainWindowViewModelTests()
    {
        _connectionStore = Substitute.For<IConnectionStore>();
        var connectionQuery = Substitute.For<IConnectionQuery>();
        var credentialService = Substitute.For<ICredentialService>();
        var contentDialogService = Substitute.For<Deskbridge.Services.IDialogCoordinator>();
        var snackbarService = Substitute.For<ISnackbarService>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        _bus = new EventBus();   // real bus so Publish/Subscribe deliver end-to-end
        _tabHostManager = Substitute.For<ITabHostManager>();

        var treeVm = new ConnectionTreeViewModel(
            _connectionStore, connectionQuery, credentialService,
            contentDialogService, snackbarService, serviceProvider, _bus, _tabHostManager,
            new FakeDebouncer(),
            Substitute.For<IWindowStateService>());

        _sut = new MainWindowViewModel(treeVm, _tabHostManager, _bus, _connectionStore, new ToastStackViewModel());
    }

    private Guid OpenTab(string name = "S")
    {
        var model = new ConnectionModel { Name = name, Hostname = name + ".example" };
        _connectionStore.GetById(model.Id).Returns(model);
        _bus.Publish(new TabOpenedEvent(model.Id, model));
        _bus.Publish(new TabSwitchedEvent(null, model.Id));
        return model.Id;
    }

    /// <summary>The real one tells everybody when no session is on screen any more.</summary>
    private void ShowNoneSwitchesAway() => _tabHostManager.When(t => t.ShowNone()).Do(_ =>
    {
        if (_sut.ActiveTab is { } active) _bus.Publish(new TabSwitchedEvent(active.ConnectionId, Guid.Empty));
    });

    // --- Side panel ---

    [Fact]
    public void TheList_IsOpenAtFirst_AndTheButtonHidesAndShowsIt()
    {
        _sut.IsPanelShown.Should().BeTrue();
        var changed = new List<string?>();
        _sut.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _sut.TogglePanelCommand.Execute(null);
        _sut.IsPanelShown.Should().BeFalse();
        changed.Should().Contain(nameof(MainWindowViewModel.IsPanelShown));

        _sut.TogglePanelCommand.Execute(null);
        _sut.IsPanelShown.Should().BeTrue();
    }

    [Fact]
    public void TheList_IsHiddenInFullScreen_AndComesBackAsItWas()
    {
        _sut.IsFullscreen = true;
        (_sut.IsPanelShown, _sut.IsPanelVisible).Should().Be((false, true));

        _sut.IsFullscreen = false;
        _sut.IsPanelShown.Should().BeTrue();
    }

    // --- Pages ---

    [Fact]
    public void Home_IsTheFirstPage()
    {
        (_sut.Page, _sut.IsHomeShown, _sut.IsSettingsOpen).Should().Be((AppPage.Home, true, false));
    }

    [Fact]
    public void OpeningASession_LeavesThePage()
    {
        _sut.Home.Text = "dc";

        OpenTab();

        (_sut.Page, _sut.IsSessionShown, _sut.IsHomeShown).Should().Be((AppPage.Session, true, false));
        _sut.Home.Text.Should().BeEmpty("the box is for the next computer");
    }

    [Fact]
    public void TheHomePage_TakesTheSessionOffTheScreen_ButKeepsItsTab()
    {
        ShowNoneSwitchesAway();
        OpenTab();

        _sut.ShowHomeCommand.Execute(null);

        _tabHostManager.Received(1).ShowNone();
        (_sut.Page, _sut.ActiveTab, _sut.Tabs.Count).Should().Be((AppPage.Home, null, 1));
    }

    [Fact]
    public void ClosingTheLastSession_GoesHome()
    {
        var id = OpenTab();

        _bus.Publish(new TabClosedEvent(id));
        _bus.Publish(new TabSwitchedEvent(id, Guid.Empty));

        _sut.Page.Should().Be(AppPage.Home);
    }

    [Fact]
    public void ASessionThatEndsInTheBackground_LeavesSettingsOnTheScreen()
    {
        ShowNoneSwitchesAway();
        var id = OpenTab();
        _sut.ShowSettingsCommand.Execute(null);

        _bus.Publish(new TabClosedEvent(id));

        _sut.Page.Should().Be(AppPage.Settings);
    }

    [Fact]
    public void Settings_KeepTheirTab_WhileSomethingElseIsOnTheScreen()
    {
        _sut.ShowSettingsCommand.Execute(null);
        (_sut.Page, _sut.IsSettingsOpen, _sut.IsSettingsShown).Should().Be((AppPage.Settings, true, true));

        OpenTab();
        (_sut.Page, _sut.IsSettingsOpen, _sut.IsSettingsShown).Should().Be((AppPage.Session, true, false));

        _sut.CloseSettingsCommand.Execute(null);
        (_sut.Page, _sut.IsSettingsOpen).Should().Be((AppPage.Session, false));
        _tabHostManager.DidNotReceive().SwitchTo(Arg.Any<Guid>());
    }

    [Fact]
    public void ClosingSettings_GoesBackToTheSessionTheyWereOpenedFrom()
    {
        ShowNoneSwitchesAway();
        OpenTab("other");
        var id = OpenTab();
        _sut.ShowSettingsCommand.Execute(null);
        _sut.ShowSettingsCommand.Execute(null);

        _sut.CloseSettingsCommand.Execute(null);

        _tabHostManager.Received(1).SwitchTo(id);
    }

    [Fact]
    public void ClosingSettings_GoesHome_WhenThatSessionIsGone()
    {
        ShowNoneSwitchesAway();
        var id = OpenTab();
        _sut.ShowSettingsCommand.Execute(null);
        _bus.Publish(new TabClosedEvent(id));

        _sut.CloseSettingsCommand.Execute(null);

        _tabHostManager.DidNotReceive().SwitchTo(Arg.Any<Guid>());
        _sut.Page.Should().Be(AppPage.Home);
    }

    [Fact]
    public void QuickConnect_ShowsTheHomePage_AndAsksForTheKeyboard()
    {
        var asked = 0;
        _sut.HomeBoxRequested += (_, _) => asked++;
        OpenTab();

        _sut.QuickConnectCommand.Execute(null);

        (_sut.Page, asked).Should().Be((AppPage.Home, 1));
    }

    // --- Settings that offer a list of choices ---

    [Fact]
    public void AnIdleTimeThatIsNotAUsualOne_IsOfferedAsWell()
    {
        _sut.ApplySecuritySettings(new SecuritySettingsRecord(AutoLockTimeoutMinutes: 90, LockOnMinimise: false));

        _sut.AutoLockTimeoutMinutes.Should().Be(90);
        _sut.IdleTimeOptions.Select(o => o.DisplayName).Should().Equal(
            "1 minute", "5 minutes", "10 minutes", "15 minutes", "30 minutes", "1 hour", "90 minutes", "2 hours", "4 hours");
    }

    [Fact]
    public void ASessionLimitThatIsNotAUsualOne_IsOfferedAsWell()
    {
        _sut.ApplyBulkOperationsSettings(new BulkOperationsRecord(GdiWarningThreshold: 12));

        _sut.GdiWarningThreshold.Should().Be(12);
        _sut.SessionLimitOptions.Select(o => o.DisplayName).Should().Equal(
            "Off", "12 sessions", "15 sessions", "20 sessions", "25 sessions", "30 sessions");
    }

    // --- Tab management (Phase 5 delegations) ---

    [Fact]
    public void Tabs_DefaultsToEmptyCollection()
    {
        _sut.Tabs.Should().BeEmpty();
    }

    [Fact]
    public void ActiveTab_DefaultsToNull()
    {
        _sut.ActiveTab.Should().BeNull();
    }

    [Fact]
    public void HasNoTabs_TrueWhenCollectionIsEmpty()
    {
        _sut.HasNoTabs.Should().BeTrue();
    }

    [Fact]
    public void CloseTab_DelegatesToTabHostManager_CloseTabAsync()
    {
        _tabHostManager.CloseTabAsync(Arg.Any<Guid>()).Returns(Task.CompletedTask);
        var tab = new TabItemViewModel { Title = "Test", ConnectionId = Guid.NewGuid() };

        _sut.CloseTabCommand.Execute(tab);

        _tabHostManager.Received(1).CloseTabAsync(tab.ConnectionId);
    }

    [Fact]
    public void CloseTab_NullTab_DoesNotCallService()
    {
        _sut.CloseTabCommand.Execute(null);

        _tabHostManager.DidNotReceive().CloseTabAsync(Arg.Any<Guid>());
    }

    [Fact]
    public void SwitchTab_DelegatesToTabHostManager_SwitchTo()
    {
        var tab = new TabItemViewModel { Title = "Test", ConnectionId = Guid.NewGuid() };

        _sut.SwitchTabCommand.Execute(tab);

        _tabHostManager.Received(1).SwitchTo(tab.ConnectionId);
    }

    [Fact]
    public void CloseOtherTabs_DelegatesToTabHostManager_CloseOthersAsync()
    {
        _tabHostManager.CloseOthersAsync(Arg.Any<Guid>()).Returns(Task.CompletedTask);
        var tab = new TabItemViewModel { Title = "Keep", ConnectionId = Guid.NewGuid() };

        _sut.CloseOtherTabsCommand.Execute(tab);

        _tabHostManager.Received(1).CloseOthersAsync(tab.ConnectionId);
    }

    [Fact]
    public void CloseAllTabs_DelegatesToTabHostManager_CloseAllAsync()
    {
        _tabHostManager.CloseAllAsync().Returns(Task.CompletedTask);

        _sut.CloseAllTabsCommand.Execute(null);

        _tabHostManager.Received(1).CloseAllAsync();
    }

    [Fact]
    public void ReopenLastClosed_EmptyLru_IsSilentNoOp()
    {
        _tabHostManager.PopLastClosed().Returns((Guid?)null);

        // Use an NSubstitute-mocked bus here — the real bus won't help us prove a negative.
        var bus = Substitute.For<IEventBus>();
        var vm = new MainWindowViewModel(_sut.ConnectionTree, _tabHostManager, bus, _connectionStore, new ToastStackViewModel());

        vm.ReopenLastClosedCommand.Execute(null);

        bus.DidNotReceive().Publish(Arg.Any<ConnectionRequestedEvent>());
    }

    [Fact]
    public void ReopenLastClosed_ConnectionDeleted_IsSilentNoOp()
    {
        var id = Guid.NewGuid();
        _tabHostManager.PopLastClosed().Returns((Guid?)id);
        _connectionStore.GetById(id).Returns((ConnectionModel?)null);

        var bus = Substitute.For<IEventBus>();
        var vm = new MainWindowViewModel(_sut.ConnectionTree, _tabHostManager, bus, _connectionStore, new ToastStackViewModel());

        vm.ReopenLastClosedCommand.Execute(null);

        bus.DidNotReceive().Publish(Arg.Any<ConnectionRequestedEvent>());
    }

    [Fact]
    public void ReopenLastClosed_ValidConnection_PublishesConnectionRequestedEvent()
    {
        var id = Guid.NewGuid();
        var model = new ConnectionModel { Id = id, Name = "x", Hostname = "h" };
        _tabHostManager.PopLastClosed().Returns((Guid?)id);
        _connectionStore.GetById(id).Returns(model);

        var bus = Substitute.For<IEventBus>();
        var vm = new MainWindowViewModel(_sut.ConnectionTree, _tabHostManager, bus, _connectionStore, new ToastStackViewModel());

        vm.ReopenLastClosedCommand.Execute(null);

        bus.Received(1).Publish(Arg.Is<ConnectionRequestedEvent>(e => e.Connection.Id == id));
    }

    // --- TabOpenedEvent / TabClosedEvent subscribers ---

    [Fact]
    public void OnTabOpened_AddsTabToCollection_WithConnectionName()
    {
        var id = Guid.NewGuid();
        var model = new ConnectionModel { Id = id, Name = "MyServer", Hostname = "srv01" };
        _connectionStore.GetById(id).Returns(model);

        _bus.Publish(new TabOpenedEvent(id, model));

        _sut.Tabs.Should().ContainSingle(t => t.ConnectionId == id && t.Title == "MyServer");
    }

    [Fact]
    public void OnTabClosed_RemovesTabFromCollection()
    {
        var id = Guid.NewGuid();
        var model = new ConnectionModel { Id = id, Name = "x", Hostname = "h" };
        _connectionStore.GetById(id).Returns(model);
        _bus.Publish(new TabOpenedEvent(id, model));

        _bus.Publish(new TabClosedEvent(id));

        _sut.Tabs.Should().BeEmpty();
    }

    // --- The active tab ---

    [Fact]
    public void OnTabSwitched_TheTabKnowsItsResolution()
    {
        var id = Guid.NewGuid();
        var model = new ConnectionModel
        {
            Id = id,
            Name = "S",
            Hostname = "myserver",
            DisplaySettings = new DisplaySettings { Width = 1920, Height = 1080 },
        };
        _connectionStore.GetById(id).Returns(model);
        _bus.Publish(new TabOpenedEvent(id, model));

        _bus.Publish(new TabStateChangedEvent(id, TabState.Connected));
        _bus.Publish(new TabSwitchedEvent(null, id));

        (_sut.ActiveTab!.IsActive, _sut.ActiveTab.State, _sut.ActiveTab.Resolution).Should().Be((true, TabState.Connected, (1920, 1080)));
        _sut.ActiveTab.TooltipText.Should().Contain("myserver").And.Contain("1920").And.Contain("1080");
    }

    [Fact]
    public void OnTabSwitched_ActiveIdEmpty_LeavesNoTabActive()
    {
        OpenTab();
        var tab = _sut.ActiveTab!;

        _bus.Publish(new TabSwitchedEvent(tab.ConnectionId, Guid.Empty));

        (_sut.ActiveTab, tab.IsActive).Should().Be((null, false));
    }
}
