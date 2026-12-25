using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Services;
using Deskbridge.Tests.Fixtures;
using Deskbridge.ViewModels;
using Wpf.Ui.Controls;

namespace Deskbridge.Tests.Notifications;

/// <summary>All messages go to the toast stack, and none covers the session it is about.</summary>
[Collection("RDP-STA")]
public sealed class OneMessagePlaceTests
{
    [Fact]
    public void SnackbarMessages_ShowAsToasts() => StaRunner.Run(() =>
    {
        var stack = new ToastStackViewModel();

        new ToastSnackbarService(stack).Show("Not saved", "Disk full.", ControlAppearance.Danger, null, TimeSpan.FromSeconds(8));

        var toast = stack.Items.Should().ContainSingle().Subject;
        (toast.Title, toast.Message, toast.Appearance, toast.Icon, toast.Duration)
            .Should().Be(("Not saved", "Disk full.", ControlAppearance.Danger, SymbolRegular.ErrorCircle24, TimeSpan.FromSeconds(8)));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConnectedAndReconnecting_AreAnnouncedOnlyForTabsOutOfSight(bool onScreen) => StaRunner.Run(() =>
    {
        var bus = new EventBus();
        var stack = new ToastStackViewModel();
        var tabs = Substitute.For<ITabHostManager>();
        var server = new ConnectionModel { Name = "s", Hostname = "s" };
        tabs.ActiveId.Returns(onScreen ? server.Id : Guid.NewGuid());
        _ = new ToastSubscriptionService(bus, stack, tabs);

        bus.Publish(new ConnectionEstablishedEvent(server, Substitute.For<IProtocolHost>()));
        bus.Publish(new ReconnectingEvent(server, 1, TimeSpan.FromSeconds(2)));

        stack.Items.Count.Should().Be(onScreen ? 0 : 2);
        bus.Publish(new ConnectionFailedEvent(server, "Wrong password", null));
        stack.Items.Should().Contain(t => t.Title == "Connection failed", "a failure is always news");
    });
}
