using Deskbridge.Core.Settings;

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
    public Task SettingsFromLastTime_AreShown_AndClosingKeepsThem()
    {
        AppSettings before = null!;
        return Ui.Run(
            o => o.Settings = s => before = s with
            {
                Window = s.Window with { Width = 900, Height = 600, SidebarWidth = 345 },
                Security = new SecuritySettingsRecord(25, LockOnMinimise: true, RequireMasterPassword: false, CountSessionActivity: true),
                Appearance = new AppearanceRecord(TextScale.Large),
                BulkOperations = new BulkOperationsRecord(ConfirmBeforeBulkOperations: false, GdiWarningThreshold: 20),
                Uninstall = new UninstallRecord(CleanUpOnUninstall: true),
                PropertiesPanel = new PropertiesPanelRecord(IsConnectionCardExpanded: false),
                Update = new UpdateSettingsRecord(UseBetaChannel: true),
            },
            async ui =>
            {
                var main = ui.Main;
                (main.AutoLockTimeoutMinutes, main.LockOnMinimise, main.RequireMasterPassword, main.CountSessionActivity)
                    .Should().Be((25, true, false, true));
                (main.TextScale, main.ConfirmBeforeBulkOperations, main.GdiWarningThreshold, main.CleanUpOnUninstall)
                    .Should().Be((TextScale.Large, false, 20, true));
                (main.SidebarWidth, ui.Tree.IsConnectionCardExpanded, ui.Tree.IsCredentialsCardExpanded).Should().Be((345, false, true));

                await ui.Window.Dispatcher.InvokeAsync(ui.Window.Close);
                await Ui.Until(() => PresentationSource.FromVisual(ui.Window) is null, "the window to close");

                ui.SettingsOnDisk().Should().BeEquivalentTo(before, o => o.Excluding(s => s.LegacyLoginsCopied));
            });
    }

    [Fact]
    public Task SavedConnections_AreInTheList() => Ui.Run(
        o => o.Connections.AddRange([Server("web-02"), Server("web-01")]),
        ui =>
        {
            ui.Rows().Should().Equal("web-01", "web-02");
            return Task.CompletedTask;
        });
}
