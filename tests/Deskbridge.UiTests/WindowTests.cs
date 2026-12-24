using Deskbridge.Core.Settings;
using Deskbridge.Models;

namespace Deskbridge.UiTests;

/// <summary>The window itself: full screen, minimising, settings, updates and unexpected errors.</summary>
public sealed class WindowTests
{
    private static void WithPassword(Ui.Options o)
    {
        o.RequirePassword = true;
        o.Password = "right";
    }

    [Fact]
    public Task F11_IsFullScreen_AndEscapeGoesBack() => Ui.Run(async ui =>
    {
        var (style, state) = (ui.Window.WindowStyle, ui.Window.WindowState);
        await ui.Press(Key.F11);
        (ui.Window.WindowStyle, ui.Window.WindowState).Should().Be((WindowStyle.None, WindowState.Maximized));
        Ui.TextIn(ui.Window).Should().NotContain("CONNECTIONS");

        await ui.Press(Key.Escape);
        (ui.Window.WindowStyle, ui.Window.WindowState).Should().Be((style, state));
        Ui.TextIn(ui.Window).Should().Contain("CONNECTIONS");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Minimising_LocksOnlyIfAskedTo(bool asked) => Ui.Run(WithPassword, async ui =>
    {
        await ui.Unlock("right");
        ui.Main.LockOnMinimise = asked;

        ui.Window.WindowState = WindowState.Minimized;
        await ui.Settle();
        ui.IsLocked.Should().Be(asked);

        ui.Window.WindowState = WindowState.Normal;
        await ui.Settle();
        ui.IsLocked.Should().Be(asked);
    });

    [Fact]
    public Task TheWindow_OpensWhereItWasClosed() => Ui.Run(async ui =>
    {
        ui.Window.Width = 900; // narrower than any screen: Windows does not allow a wider window
        ui.Main.SidebarWidth = 333;
        ui.Window.WindowState = WindowState.Minimized;
        await ui.Settle();

        await ui.Window.Dispatcher.InvokeAsync(ui.Window.Close);
        await Ui.Until(() => PresentationSource.FromVisual(ui.Window) is null, "the window to close");

        var saved = ui.SettingsOnDisk().Window;
        (saved.Width, saved.SidebarWidth, saved.IsMaximized).Should().Be((900, 333, false));
    });

    [Fact]
    public Task AFolderThatWasClosed_StaysClosed()
    {
        var (open, closed) = (new ConnectionGroup { Id = Guid.NewGuid(), Name = "open" }, new ConnectionGroup { Id = Guid.NewGuid(), Name = "closed" });
        return Ui.Run(
            o =>
            {
                o.Groups.AddRange([open, closed]);
                o.Connections.Add(new ConnectionModel { Name = "one", Hostname = "one", GroupId = open.Id });
                o.Connections.Add(new ConnectionModel { Name = "two", Hostname = "two", GroupId = closed.Id });
                o.Settings = s => s with { PropertiesPanel = new PropertiesPanelRecord(CollapsedGroups: [closed.Id]) };
            },
            async ui =>
            {
                ui.Rows().Should().BeEquivalentTo("open", "one", "closed");
                await ui.DoubleClick(ui.Row("open"));

                await ui.Window.Dispatcher.InvokeAsync(ui.Window.Close);
                await Ui.Until(() => PresentationSource.FromVisual(ui.Window) is null, "the window to close");

                ui.SettingsOnDisk().PropertiesPanel!.CollapsedGroups.Should().BeEquivalentTo([open.Id, closed.Id]);
            });
    }

    [Fact]
    public Task ClosingTheWindow_SavesTheFieldBeingTypedIn() => Ui.Run(
        o => o.Connections.Add(new ConnectionModel { Name = "one", Hostname = "one.example" }),
        async ui =>
        {
            await ui.MouseClick(ui.Row("one"));
            await ui.Type(ui.Field<TextBox>("HostnameTextBox"), "new.example");
            await ui.Window.Dispatcher.InvokeAsync(ui.Window.Close);
            await Ui.Until(() => PresentationSource.FromVisual(ui.Window) is null, "the window to close");

            ui.OnDisk().GetAll().Single().Hostname.Should().Be("new.example");
        });

    [Fact]
    public Task ClosingTheWindow_DoesNotSaveAHalfTypedPassword() => Ui.Run(
        o => o.Connections.Add(new ConnectionModel { Name = "one", Hostname = "one.example", CredentialMode = CredentialMode.Own }),
        async ui =>
        {
            var one = ui.Connection("one");
            ui.Credentials.StoreForConnection(one, "bob", null, "secret");
            await ui.MouseClick(ui.Row("one"));
            ui.Tree.StartQuickPasswordChange();
            await ui.Settle();
            var box = ui.Field<Wpf.Ui.Controls.PasswordBox>("QuickPasswordBox");
            Keyboard.Focus(box);
            box.Password = "ne";

            await ui.Window.Dispatcher.InvokeAsync(ui.Window.Close);
            await Ui.Until(() => PresentationSource.FromVisual(ui.Window) is null, "the window to close");

            ui.Credentials.GetForConnection(one)!.Password.Should().Be("secret");
        });

    [Fact]
    public Task ClosingTheWindow_SavesTheSettingBeingTypedIn() => Ui.Run(WithPassword, async ui =>
    {
        await ui.Unlock("right");
        ui.Main.ActivePanelMode = PanelMode.Settings;
        await ui.Settle();
        await ui.Type(ui.Named<TextBox>("Idle minutes before locking"), "25");
        await ui.Window.Dispatcher.InvokeAsync(ui.Window.Close);
        await Ui.Until(() => PresentationSource.FromVisual(ui.Window) is null, "the window to close");

        ui.SettingsOnDisk().Security.AutoLockTimeoutMinutes.Should().Be(25);
    });

    [Fact]
    public Task AnExportChosenBeforeTheLock_IsNotWritten() => Ui.Run(WithPassword, async ui =>
    {
        var file = Path.Combine(ui.Folder, "export.csv");
        Task Export() => ui.Get<DataTransferActions>().WriteAsync(file, System.Text.Encoding.UTF8, ConnectionExporter.ExportCsv);

        await Export();
        File.Exists(file).Should().BeFalse();

        await ui.Unlock("right");
        await Export();
        File.Exists(file).Should().BeTrue();
    });

    [Fact]
    public Task TextSize_ChangesTheText_AndIsSaved() => Ui.Run(async ui =>
    {
        double Size() => (double)Application.Current.Resources["DeskbridgeBodyFontSize"];
        var normal = Size();

        ui.Main.TextScale = TextScale.Large;
        Size().Should().BeGreaterThan(normal);
        await Ui.Until(() => ui.SettingsOnDisk().Appearance?.TextScale == TextScale.Large, "the setting to be saved");

        ui.Main.TextScale = TextScale.Default;
        Size().Should().Be(normal);
    });

    [Fact]
    public Task AnUpdate_IsDownloaded_AndInstalledAfterClosingTheSessions() => Ui.Run(
        o => o.Connections.Add(new ConnectionModel { Name = "one", Hostname = "one.example", CredentialMode = CredentialMode.Own }),
        async ui =>
        {
            ui.Credentials.StoreForConnection(ui.Connection("one"), "bob", null, "secret");
            var session = await ui.Open("one");
            var updates = ui.Get<IUpdateService>();
            var ended = false;
            updates.When(u => u.ApplyUpdatesAndRestart()).Do(_ => ended = session.IsDisposed);
            ui.Bus.Publish(new UpdateAvailableEvent("9.9.9"));
            await ui.Settle();

            await ui.Click("v9.9.9");
            await ui.WaitForDialog<UpdateConfirmDialog>();
            await ui.Click("Later");
            await ui.WaitForNoDialog();
            updates.DidNotReceive().ApplyUpdatesAndRestart();
            session.IsConnected.Should().BeTrue();

            await ui.Click("v9.9.9");
            await ui.WaitForDialog<UpdateConfirmDialog>();
            await ui.Click("Restart Now");
            await Ui.Until(() => updates.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IUpdateService.ApplyUpdatesAndRestart)), "the restart");
            ended.Should().BeTrue("restarting ends the process at once");
        });

    [Fact]
    public Task AnUpdateThatFailsToDownload_CanBeTriedAgain() => Ui.Run(async ui =>
    {
        ui.Get<IUpdateService>().DownloadUpdatesAsync(Arg.Any<IProgress<int>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("offline")));
        ui.Bus.Publish(new UpdateAvailableEvent("9.9.9"));
        await ui.Settle();

        await ui.Click("v9.9.9");

        ui.Dialog.Should().BeNull();
        ui.Main.ToastStack.Items.Should().ContainSingle(t => t.Title == "Update not downloaded");
        ui.Main.IsDownloading.Should().BeFalse();
    });

    [Fact]
    public Task AnUnexpectedError_ShowsADialog_OverTheSession() => Ui.Run(
        o => o.Connections.Add(new ConnectionModel { Name = "one", Hostname = "one.example", CredentialMode = CredentialMode.Own }),
        async ui =>
        {
            ui.Credentials.StoreForConnection(ui.Connection("one"), "bob", null, "secret");
            await ui.Open("one");

            CrashHandler.TryShowCrashDialog(new InvalidOperationException("first")).Should().BeTrue();
            CrashHandler.TryShowCrashDialog(new InvalidOperationException("second")).Should().BeTrue();
            await ui.WaitForDialog<CrashDialog>();
            ui.Visible().Should().BeEmpty();

            await ui.Click("Keep Working");
            await ui.WaitForNoDialog();
            ui.Visible().Should().Equal("one");
        });

    [Fact]
    public Task ChangingThePassword_NeedsTheOldOne() => Ui.Run(WithPassword, async ui =>
    {
        await ui.Unlock("right");
        ui.Main.ActivePanelMode = PanelMode.Settings;
        await ui.Settle();

        await ui.Click("Change password");
        var dialog = await ui.WaitForDialog<ChangePasswordDialog>();
        ui.Password.LockedOutUntil = DateTime.UtcNow.AddMinutes(5);
        await Fill("right", "a new password", "a new password");
        Ui.TextIn(dialog).Should().Contain("Try again in", "the password was not wrong");
        ui.Password.LockedOutUntil = default;

        await Fill("wrong", "a new password", "a new password");
        ui.Password.Value.Should().Be("right");
        ui.Dialog.Should().BeSameAs(dialog);

        await Fill("right", "a new password", "a typo");
        ui.Password.Value.Should().Be("right");

        await Fill("right", "a new password", "a new password");
        await ui.WaitForNoDialog();
        ui.Password.Value.Should().Be("a new password");

        async Task Fill(params string[] values)
        {
            var fields = Ui.Find<Wpf.Ui.Controls.PasswordBox>(dialog).Where(f => f.IsVisible).ToList();
            foreach (var (field, value) in fields.Zip(values)) field.Password = value;
            await ui.Click("Change", dialog);
        }
    });

    [Fact]
    public Task TurningProtectionOff_NeedsThePassword() => Ui.Run(WithPassword, async ui =>
    {
        await ui.Unlock("right");

        await TurnOff("wrong");
        ui.Main.RequireMasterPassword.Should().BeTrue();
        ui.Password.Value.Should().Be("right");

        await TurnOff("right");
        ui.Main.RequireMasterPassword.Should().BeFalse();
        ui.Password.Value.Should().BeNull();
        await Ui.Until(() => !ui.SettingsOnDisk().Security.RequireMasterPassword, "the setting to be saved");

        async Task TurnOff(string password)
        {
            ui.Main.RequireMasterPassword = false;
            var prompt = await ui.WaitForDialog<CredentialPromptDialog>();
            Ui.Find<Wpf.Ui.Controls.PasswordBox>(prompt).Single(f => f.IsVisible).Password = password;
            await ui.Click("Turn off");
            await ui.WaitForNoDialog();
            await ui.Settle();
        }
    });

    [Fact]
    public Task TheSessionLimitWarning_CanBeSwitchedOff() => Ui.Run(async ui =>
    {
        ui.Main.GdiWarningThreshold = 0;
        ui.Main.ConfirmBeforeBulkOperations = false;

        await Ui.Until(() => ui.SettingsOnDisk().BulkOperations is { GdiWarningThreshold: 0, ConfirmBeforeBulkOperations: false }, "the settings to be saved");
    });

    [Fact]
    public Task APin_IsChosenRepeated_AndUnlocksWithTheLastDigit() => Ui.Run(o => o.RequirePassword = true, async ui =>
    {
        var screen = Ui.Find<LockScreenView>(ui.Window).Single();
        ((LockOverlayViewModel)screen.DataContext).IsPinMode = true;
        await ui.Settle();

        await Enter("PinField", "123456");
        await Enter("ConfirmPinField", "123457");
        await ui.Press(Key.Enter, on: screen);
        ui.IsLocked.Should().BeTrue();
        Ui.TextIn(screen).Should().Contain("do not match");

        await Enter("PinField", "123456");
        await Enter("ConfirmPinField", "123456");
        await ui.Press(Key.Enter, on: screen);
        ui.IsLocked.Should().BeFalse();
        (ui.Password.Value, ui.Password.Mode).Should().Be(("123456", "pin"));

        await ui.Lock();
        await Enter("PinField", "111111");
        ui.IsLocked.Should().BeTrue();
        await Enter("PinField", "123456");
        ui.IsLocked.Should().BeFalse();

        async Task Enter(string field, string digits)
        {
            var boxes = Ui.Find<TextBox>((DependencyObject)screen.FindName(field)).ToList();
            boxes.Should().HaveCount(6);
            foreach (var (box, digit) in boxes.Zip(digits))
            {
                box.RaiseEvent(new TextCompositionEventArgs(
                    Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, box, digit.ToString()))
                {
                    RoutedEvent = UIElement.PreviewTextInputEvent,
                });
            }
            await ui.Settle();
        }
    });

    [Fact]
    public Task WrongPasswords_HaveToWait() => Ui.Run(WithPassword, async ui =>
    {
        ui.Password.LockedOutUntil = DateTime.UtcNow.AddSeconds(2);
        await ui.Unlock("wrong");
        Input(ui).IsEnabled.Should().BeFalse();
        Ui.TextIn(ui.Window).Should().Contain("Too many wrong tries");

        await Ui.Until(() => Input(ui).IsEnabled, "the wait to end");
        await ui.Unlock("right");
        ui.IsLocked.Should().BeFalse();
    });

    [Fact]
    public Task SettingAPassword_OnTheFirstStart() => Ui.Run(o => o.RequirePassword = true, async ui =>
    {
        var screen = Ui.Find<LockScreenView>(ui.Window).Single();
        var fields = Ui.Find<Wpf.Ui.Controls.PasswordBox>(screen).Where(f => f.IsVisible).ToList();
        fields.Should().HaveCount(2);

        (fields[0].Password, fields[1].Password) = ("long enough", "something else");
        await ui.Click("Set Password", screen);
        ui.Password.Value.Should().BeNull();
        ui.IsLocked.Should().BeTrue();

        (fields[0].Password, fields[1].Password) = ("long enough", "long enough");
        await ui.Click("Set Password", screen);
        ui.Password.Value.Should().Be("long enough");
        ui.IsLocked.Should().BeFalse();

        await ui.Lock();
        await ui.Unlock("long enough");
        ui.IsLocked.Should().BeFalse();
    });

    private static UIElement Input(Ui ui) =>
        (UIElement)Ui.Find<LockScreenView>(ui.Window).Single().FindName("InputPanel");
}
