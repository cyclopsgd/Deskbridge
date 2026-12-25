namespace Deskbridge.UiTests;

/// <summary>While the app is locked nothing of it can be seen or used, and nothing is lost.</summary>
public sealed class LockScreenTests
{
    private static void Setup(Ui.Options o)
    {
        o.RequirePassword = true;
        o.Password = "right";
        o.Connections.AddRange([Server("one"), Server("two")]);
    }

    private static ConnectionModel Server(string name) => new() { Name = name, Hostname = name + ".example", CredentialMode = CredentialMode.Own };

    private static void SaveLogins(Ui ui)
    {
        foreach (var c in ui.Store.GetAll()) ui.Credentials.StoreForConnection(c, "bob", null, "secret");
    }

    private static UIElement Shell(Ui ui) => (UIElement)ui.Window.FindName("ShellRoot");

    [Fact]
    public Task AtStart_OnlyTheRightPasswordOpensTheApp() => Ui.Run(Setup, async ui =>
    {
        ui.IsLocked.Should().BeTrue();
        Shell(ui).IsEnabled.Should().BeFalse();

        await ui.Unlock("wrong");
        ui.IsLocked.Should().BeTrue();
        Shell(ui).IsEnabled.Should().BeFalse();
        Ui.TextIn(Ui.Find<LockScreenView>(ui.Window).Single()).Should().Contain("Incorrect password");

        await ui.Unlock("right");
        ui.IsLocked.Should().BeFalse();
        Shell(ui).IsEnabled.Should().BeTrue();
        Ui.Find<LockScreenView>(ui.Window).Should().OnlyContain(v => !v.IsVisible);
    });

    [Fact]
    public Task Locking_HidesTheSession_AndUnlockingBringsItBack() => Ui.Run(Setup, async ui =>
    {
        await ui.Unlock("right");
        SaveLogins(ui);
        var session = await ui.Open("one");
        ui.Visible().Should().Equal("one");

        await ui.Press(Key.L, ModifierKeys.Control);
        ui.IsLocked.Should().BeTrue();
        ui.Visible().Should().BeEmpty("a remote desktop paints over everything in the window");
        session.IsConnected.Should().BeTrue();

        await ui.Unlock("right");
        ui.Visible().Should().Equal("one");
    });

    [Fact]
    public Task WhileLocked_NoShortcutDoesAnything() => Ui.Run(Setup, async ui =>
    {
        await ui.Unlock("right");
        SaveLogins(ui);
        await ui.Open("one");
        await ui.Open("two");
        await ui.Lock();

        foreach (var (key, modifiers) in new[]
                 {
                     (Key.N, ModifierKeys.Control), (Key.T, ModifierKeys.Control), (Key.W, ModifierKeys.Control),
                     (Key.F4, ModifierKeys.Control), (Key.Tab, ModifierKeys.Control), (Key.D1, ModifierKeys.Control),
                     (Key.P, ModifierKeys.Control | ModifierKeys.Shift), (Key.F11, ModifierKeys.None), (Key.Escape, ModifierKeys.None),
                 })
        {
            await ui.Press(key, modifiers);
        }

        ui.IsLocked.Should().BeTrue();
        ui.Dialog.Should().BeNull();
        ui.Main.Tabs.Should().HaveCount(2);
        ui.Main.ActiveTab!.Title.Should().Be("two");
        ui.Main.IsFullscreen.Should().BeFalse();
        ui.Visible().Should().BeEmpty();
    });

    [Fact]
    public Task ADialogThatWasOpen_IsStillThereWithEverythingTyped() => Ui.Run(Setup, async ui =>
    {
        await ui.Unlock("right");
        await ui.Press(Key.N, ModifierKeys.Control);
        var dialog = await ui.WaitForDialog<ConnectionEditorDialog>();
        await ui.Type(ui.Named<TextBox>("Required: hostname or IP address", dialog), "half typed");

        await ui.Lock();
        ui.IsLocked.Should().BeTrue();
        dialog.IsEnabled.Should().BeFalse("Tab and Enter must not reach it");

        await ui.Unlock("right");
        ui.Dialog.Should().BeSameAs(dialog);
        ui.Named<TextBox>("Required: hostname or IP address", dialog).Text.Should().Be("half typed");
        await ui.Click("Cancel");
        await ui.WaitForNoDialog();
    });

    [Fact]
    public Task ASignInPrompt_WaitsUntilTheAppIsUnlocked() => Ui.Run(Setup, async ui =>
    {
        await ui.Unlock("right");
        await ui.Lock();

        ui.Bus.Publish(new ConnectionRequestedEvent(ui.Connection("one")));
        await ui.Settle();
        ui.Dialog.Should().BeNull();
        ui.IsLocked.Should().BeTrue("a dialog must not replace the lock screen");

        await ui.Unlock("right");
        await ui.WaitForDialog<CredentialPromptDialog>();
        await ui.Click("Cancel");
        await ui.WaitForNoDialog();
    });

    [Fact]
    public Task ASessionThatComesBackWhileLocked_StaysHidden() => Ui.Run(Setup, async ui =>
    {
        await ui.Unlock("right");
        SaveLogins(ui);
        await ui.Lock();

        ui.Bus.Publish(new ConnectionRequestedEvent(ui.Connection("one")));
        await Ui.Until(() => ui.Server.Sessions is [{ IsConnected: true }], "the session");
        await ui.Settle();
        ui.Visible().Should().BeEmpty();

        await ui.Unlock("right");
        ui.Visible().Should().Equal("one");
    });

    [Fact]
    public Task FirstStart_CanGoWithoutAPassword() => Ui.Run(o => o.RequirePassword = true, async ui =>
    {
        ui.IsLocked.Should().BeTrue();

        await ui.Click("Continue without a password", Ui.Find<LockScreenView>(ui.Window).Single());

        ui.IsLocked.Should().BeFalse();
        ui.Main.RequireMasterPassword.Should().BeFalse();
        await ui.Press(Key.L, ModifierKeys.Control);
        ui.IsLocked.Should().BeFalse("nothing could unlock it");
        await Ui.Until(() => !ui.SettingsOnDisk().Security.RequireMasterPassword, "the setting to be saved");
    });

    [Theory]
    [InlineData("wrong", true)]
    [InlineData("right", false)]
    public Task TurningThePasswordOff_NeedsThePassword(string typed, bool stillOn) => Ui.Run(Setup, async ui =>
    {
        await ui.Unlock("right");

        ui.Main.RequireMasterPassword = false;
        var prompt = await ui.WaitForDialog<CredentialPromptDialog>();
        Ui.Find<Wpf.Ui.Controls.PasswordBox>(prompt).Single(f => f.IsVisible).Password = typed;
        await ui.Click("Turn off");
        await ui.WaitForNoDialog();

        ui.Main.RequireMasterPassword.Should().Be(stillOn);
        ui.Password.Value.Should().Be(stillOn ? "right" : null);
        await ui.Lock();
        ui.IsLocked.Should().Be(stillOn);
    });
}
