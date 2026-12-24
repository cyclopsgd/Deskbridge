namespace Deskbridge.UiTests;

public sealed class StartupTests
{
    private static ConnectionModel Server(string name) => new() { Name = name, Hostname = name + ".example" };

    [Fact]
    public Task AnEmptyApp_SaysHowToBegin() => Ui.Run(ui =>
    {
        Ui.TextIn(ui.Window).Should().Contain("New connection").And.Contain("Ready");
        ui.Dialog.Should().BeNull();
        ui.IsLocked.Should().BeFalse();
        return Task.CompletedTask;
    });

    [Fact]
    public Task SavedConnections_AreInTheList() => Ui.Run(
        o => o.Connections.AddRange([Server("web-02"), Server("web-01")]),
        ui =>
        {
            ui.Rows().Should().Equal("web-01", "web-02");
            return Task.CompletedTask;
        });
}
