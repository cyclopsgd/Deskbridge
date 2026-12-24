namespace Deskbridge.UiTests;

public sealed class StartupTests
{
    private static ConnectionModel Server(string name) => new() { Name = name, Hostname = name + ".example" };

    [Fact]
    public Task AnEmptyApp_SaysHowToBegin() => Ui.Run(ui =>
    {
        Ui.TextIn(ui.Window).Should().Contain("New Connection").And.Contain("Ready");
        ui.Dialog.Should().BeNull();
        ui.IsLocked.Should().BeFalse();
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(null, true)]
    [InlineData("damaged {", false)]
    public Task PasswordsOfAnOldVersion_AreOnlyLookedForOnce_ButNotWithoutTheList(string? file, bool done) => Ui.Run(
        o => o.PrepareFolder = folder =>
        {
            if (file is not null) File.WriteAllText(Path.Combine(folder, "connections.json"), file);
        },
        ui =>
        {
            ui.SettingsOnDisk().LegacyLoginsCopied.Should().Be(done);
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
