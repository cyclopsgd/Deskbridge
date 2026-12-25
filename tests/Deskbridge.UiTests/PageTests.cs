using System.Runtime.InteropServices;
using System.Windows.Interop;
using Deskbridge.Core.Settings;

namespace Deskbridge.UiTests;

/// <summary>The tabs in the title bar and the pages behind them.</summary>
public sealed class PageTests
{
    private static void Setup(Ui.Options o)
    {
        o.RequirePassword = true;
        o.Password = "right";
        o.Connections.AddRange(
        [
            new ConnectionModel { Name = "one", Hostname = "one.example", CredentialMode = CredentialMode.Own },
            new ConnectionModel { Name = "two", Hostname = "two.example", CredentialMode = CredentialMode.Own },
        ]);
    }

    private static Task Run(Func<Ui, Task> test) => Ui.Run(Setup, async ui =>
    {
        await ui.Unlock("right");
        foreach (var c in ui.Store.GetAll()) ui.Credentials.StoreForConnection(c, "bob", null, "secret");
        await test(ui);
    });

    private static FrameworkElement Tab(Ui ui, string title) =>
        Ui.Find<Border>(ui.Window).First(b => b.Name == "TabBorder" && b.DataContext is TabItemViewModel tab && tab.Title == title);

    private static TextBox Box(Ui ui) => Ui.Find<TextBox>(ui.Window).Single(b => b.Name == "AddressBox");

    // ------------------------------------------------------------------ the title bar

    private enum Hit { Client = 1, Caption = 2, Minimise = 8, Maximise = 9, Close = 20 }

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    /// <summary>What Windows is told about a point of the window: whether it moves it, or is there to click on.</summary>
    private static Hit HitTest(Ui ui, Point screen)
    {
        const int WM_NCHITTEST = 0x0084;
        var position = (nint)(((int)screen.Y << 16) | ((int)screen.X & 0xFFFF));
        return (Hit)SendMessage(new WindowInteropHelper(ui.Window).Handle, WM_NCHITTEST, 0, position);
    }

    private static Point Middle(FrameworkElement e) => e.PointToScreen(new Point(e.ActualWidth / 2, e.ActualHeight / 2));

    [Fact]
    public Task TabsCanBeClicked_AndTheRestOfTheTitleBarMovesTheWindow() => Run(async ui =>
    {
        await ui.Open("one");
        var tab = Tab(ui, "one");

        HitTest(ui, Middle(tab)).Should().Be(Hit.Client);
        HitTest(ui, Middle(ui.Named<System.Windows.Controls.Button>("Home"))).Should().Be(Hit.Client);
        HitTest(ui, Middle(ui.Named<System.Windows.Controls.Button>("Show or hide the list"))).Should().Be(Hit.Client);

        HitTest(ui, tab.PointToScreen(new Point(tab.ActualWidth + 40, tab.ActualHeight / 2))).Should().Be(Hit.Caption);
        var corner = ui.Window.PointToScreen(new Point(ui.Window.ActualWidth, 0));
        HitTest(ui, new Point(corner.X - 25, corner.Y + 18)).Should().Be(Hit.Close);
        HitTest(ui, new Point(corner.X - 150, corner.Y + 18)).Should().Be(Hit.Caption, "there is always some space to drag");
    });

    [Fact]
    public Task InFullScreen_TheHiddenWindowButtonsDoNothing() => Run(async ui =>
    {
        var corner = ui.Window.PointToScreen(new Point(ui.Window.ActualWidth, 0));
        var close = new Point(corner.X - 25, corner.Y + 18);
        HitTest(ui, close).Should().Be(Hit.Close);

        await ui.Press(Key.F11);

        HitTest(ui, close).Should().NotBe(Hit.Close);
        await ui.Press(Key.F11);
        HitTest(ui, close).Should().Be(Hit.Close);
    });

    [Fact]
    public Task WhileLocked_TheTabsAreHidden_AndTheWindowCanBeMoved() => Run(async ui =>
    {
        await ui.Open("one");
        var tab = Middle(Tab(ui, "one"));

        await ui.Lock();

        Tab(ui, "one").IsVisible.Should().BeFalse("server names are not for everybody");
        HitTest(ui, tab).Should().Be(Hit.Caption);

        await ui.Unlock("right");
        Tab(ui, "one").IsVisible.Should().BeTrue();
    });

    // ------------------------------------------------------------------ pages and sessions

    [Fact]
    public Task APage_CoversTheSession_WhichStaysConnected() => Run(async ui =>
    {
        var session = await ui.Open("one");
        Box(ui).IsVisible.Should().BeFalse();

        await ui.Click("Home");
        ui.Visible().Should().BeEmpty("a remote desktop paints over everything in the window");
        Box(ui).IsVisible.Should().BeTrue();
        session.IsConnected.Should().BeTrue();

        await ui.MouseClick(Tab(ui, "one"));
        ui.Visible().Should().Equal("one");

        await ui.Click("Settings");
        ui.Visible().Should().BeEmpty();
        ui.Named<ComboBox>("Text size").IsVisible.Should().BeTrue();

        await ui.Click("Close settings");
        ui.Visible().Should().Equal(["one"], "that is where the settings were opened from");
        Ui.TextIn(ui.Window).Should().NotContain("Text size");
    });

    [Fact]
    public Task ASessionOpenedFromAPage_ComesToTheFront_AtTheRightSize() => Run(async ui =>
    {
        await ui.Click("Settings");

        var session = await ui.Open("one");

        ui.Visible().Should().Equal("one");
        var viewport = (FrameworkElement)ui.Window.FindName("ViewportGrid");
        viewport.ActualHeight.Should().BeGreaterThan(300, "the session opens at the size of this");
        session.IsConnected.Should().BeTrue();
    });

    [Fact]
    public Task ARecentComputer_OpensWithOneClick_AndGoesToItsTabAfterThat() => Run(async ui =>
    {
        await ui.Open("one");
        await ui.Open("two");
        await ui.Press(Key.F4, ModifierKeys.Control);
        await Ui.Until(() => ui.Main.Tabs.Count == 1, "the tab to close");
        await ui.Click("Home");

        var page = (DependencyObject)ui.Window.FindName("HomePage");
        Ui.TextIn(page).Should().Contain("one.example").And.Contain("Open now").And.Contain("two.example").And.Contain("Today");
        await ui.Click("one", page);
        ui.Visible().Should().Equal("one");

        await ui.Click("Home");
        await ui.Click("two", page);
        await Ui.Until(() => ui.Visible().SequenceEqual(["two"]), "the session");
        ui.Main.Tabs.Should().HaveCount(2);
    });

    [Fact]
    public Task TheBox_FindsAConnection_AndEnterOpensIt() => Run(async ui =>
    {
        Box(ui).IsKeyboardFocused.Should().BeTrue("the app is ready to type in");
        await ui.Type(Box(ui), "o");
        await ui.Press(Key.Down);
        await ui.Press(Key.Down);
        await ui.Press(Key.Up);
        ui.Main.Home.Selected!.Name.Should().Be(ui.Main.Home.Matches[1].Name);

        await ui.Type(Box(ui), "two");
        await ui.Press(Key.Enter);

        await Ui.Until(() => ui.Visible().SequenceEqual(["two"]), "the session");
        ui.Main.Home.Text.Should().BeEmpty();
    });

    [Fact]
    public Task AfterTheLastSession_TheBoxHasTheKeyboard_UnlessThePersonIsInTheList() => Run(async ui =>
    {
        var one = await ui.Open("one");
        await ui.Tabs.CloseTabAsync(one.ConnectionId);
        await ui.Settle();
        Box(ui).IsKeyboardFocused.Should().BeTrue();

        one = await ui.Open("one");
        await ui.MouseClick(ui.Row("two"));
        await ui.Tabs.CloseTabAsync(one.ConnectionId);
        await ui.Settle();
        ui.Row("two").IsKeyboardFocusWithin.Should().BeTrue();
    });

    [Fact]
    public Task AnEmptyList_OffersToFillIt() => Ui.Run(async ui =>
    {
        var page = (DependencyObject)ui.Window.FindName("HomePage");
        Ui.TextIn(page).Should().Contain("Your list is empty");
        ui.Named<Button>("Import a list", page).Command.Should().NotBeNull();

        await ui.Click("New connection", page);
        await ui.WaitForDialog<ConnectionEditorDialog>();
        await ui.Click("Cancel");
    });

    // ------------------------------------------------------------------ settings

    [Fact]
    public Task AnIdleTimeFromAnOlderVersion_IsShown_AndAnotherOneIsSaved() => Ui.Run(
        o =>
        {
            Setup(o);
            o.Settings = s => s with { Security = s.Security with { AutoLockTimeoutMinutes = 25 } };
        },
        async ui =>
        {
            await ui.Unlock("right");
            await ui.Click("Settings");
            var idle = ui.Named<ComboBox>("Lock when idle");
            Ui.Find<TextBlock>(idle).Should().Contain(t => t.Text == "25 minutes");

            idle.SelectedItem = idle.Items.Cast<NumberOption>().Single(o => o.DisplayName == "1 hour");

            await Ui.Until(() => ui.SettingsOnDisk().Security.AutoLockTimeoutMinutes == 60, "the setting to be saved");
        });

    [Fact]
    public Task ASwitch_IsSavedAtOnce_AndSaysOnOrOff() => Run(async ui =>
    {
        await ui.Click("Settings");
        var row = Ui.Find<Deskbridge.Controls.SettingSwitch>(ui.Window).Single(s => s.Title == "Lock when minimised");
        Ui.Find<TextBlock>(row).Should().Contain(t => t.Text == "Off");

        await ui.Click("Lock when minimised");

        Ui.Find<TextBlock>(row).Should().Contain(t => t.Text == "On").And.NotContain(t => t.Text == "Off");
        await Ui.Until(() => ui.SettingsOnDisk().Security.LockOnMinimise, "the setting to be saved");
    });

    [Fact]
    public Task TheWheel_ScrollsTheSettings_AndDoesNotChangeThem() => Run(async ui =>
    {
        await ui.Click("Settings");
        var size = ui.Named<ComboBox>("Text size");
        size.Focus();

        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        size.RaiseEvent(wheel);

        wheel.Handled.Should().BeTrue();
        ui.Main.TextScale.Should().Be(TextScale.Default);
    });

    // ------------------------------------------------------------------ small windows

    [Fact]
    public Task AWideList_LeavesRoomForThePage_InASmallWindow() => Ui.Run(o => o.Window = new Size(640, 480), async ui =>
    {
        ui.Main.SidebarWidth = 480;
        await ui.Settle();
        var page = (FrameworkElement)ui.Window.FindName("HomePage");

        page.ActualWidth.Should().BeGreaterThan(300);
        Box(ui).ActualWidth.Should().BeGreaterThan(250);

        ui.Window.Width = 1000;
        await ui.Settle();
        ((FrameworkElement)ui.Window.FindName("SidePanel")).ActualWidth.Should().Be(480, "the chosen width is not forgotten");
    });
}
