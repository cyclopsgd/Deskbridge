using Deskbridge.Core.Pipeline;

namespace Deskbridge.UiTests;

/// <summary>How the parts are put together.</summary>
public sealed class AppTests
{
    [Fact]
    public Task Connecting_AndClosing_GoThroughEveryStep() => Ui.Run(ui =>
    {
        ui.Get<IEnumerable<IConnectionPipelineStage>>().OrderBy(s => s.Order).Select(s => s.Name)
            .Should().Equal("ResolveCredentials", "CreateHost", "Connect", "UpdateRecents", "RememberLogin");
        ui.Get<IEnumerable<IDisconnectPipelineStage>>().OrderBy(s => s.Order).Select(s => s.Name)
            .Should().Equal("Disconnect", "Dispose", "PublishClosed");
        return Task.CompletedTask;
    });

    [Fact]
    public Task AnUpdateFoundInTheBackground_ShowsUp() => Ui.Run(async ui =>
    {
        await Task.Run(() => ui.Bus.Publish(new UpdateAvailableEvent("9.9.9")));
        await ui.Settle();

        var button = ui.Named<Button>("Update");
        var tip = button.ToolTip.Should().BeOfType<ToolTip>().Subject;
        tip.PlacementTarget = button;  // what the mouse does
        tip.IsOpen = true;
        await ui.Settle();
        Ui.TextIn(tip).Should().Contain("Version 9.9.9 is ready to download");
        tip.IsOpen = false;
    });

    [Fact]
    public Task SecuritySettings_AreSavedWhenTheyChange() => Ui.Run(
        o => { o.RequirePassword = true; o.Password = "right"; },
        async ui =>
        {
            await ui.Unlock("right");
            ui.Main.LockOnMinimise = true;
            await Ui.Until(() => ui.SettingsOnDisk().Security.LockOnMinimise, "the setting to be saved");
            ui.SettingsOnDisk().Security.RequireMasterPassword.Should().BeTrue("the others stay as they were");

            ui.Main.AutoLockTimeoutMinutes = 40;
            await ui.Settle();
            ui.Get<IdleLockService>().Interval.Should().Be(TimeSpan.FromMinutes(40), "it counts at once, not after a restart");
        });

    [Fact]
    public void ASecondDeskbridge_BringsTheFirstToTheFront_AndDoesNotStart()
    {
        var name = $"Deskbridge.Test.{Guid.NewGuid():N}";
        using var shown = new AutoResetEvent(false);
        // A mutex belongs to a thread, so "the second program" needs one of its own.
        T Second<T>(Func<T> run) => Task.Factory.StartNew(run, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();

        SingleInstance.IsRunning(name).Should().BeFalse();
        using (var first = SingleInstance.TryStart(name, TimeSpan.Zero))
        {
            first.Should().NotBeNull();
            first!.OnShowRequested(() => shown.Set());

            Second(() => SingleInstance.TryStart(name, TimeSpan.Zero)).Should().BeNull();
            // While this is so, a start must not install a downloaded update: that ends the first one.
            Second(() => SingleInstance.IsRunning(name)).Should().BeTrue();
            Second(() => SingleInstance.ShowRunning(name)).Should().BeTrue();
            shown.WaitOne(TimeSpan.FromSeconds(5)).Should().BeTrue();
        }

        using var next = SingleInstance.TryStart(name, TimeSpan.Zero);
        next.Should().NotBeNull("the first one has ended");
    }
}
