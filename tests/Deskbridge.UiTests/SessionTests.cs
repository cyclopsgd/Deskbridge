namespace Deskbridge.UiTests;

/// <summary>Several sessions in one window: which one can be seen, and what happens when one drops.</summary>
public sealed class SessionTests
{
    private const int NetworkLost = 516;
    private const int WrongPassword = 2055;

    private static void Setup(Ui.Options o)
    {
        foreach (var name in new[] { "one", "two", "three" })
            o.Connections.Add(new ConnectionModel { Name = name, Hostname = name + ".example", CredentialMode = CredentialMode.Own });
    }

    private static Task Run(Func<Ui, Task> test) => Ui.Run(Setup, ui =>
    {
        foreach (var c in ui.Store.GetAll()) ui.Credentials.StoreForConnection(c, "bob", "LAB", "secret");
        return test(ui);
    });

    private static IEnumerable<string> Tabs(Ui ui) => ui.Main.Tabs.Select(t => t.Title);

    [Fact]
    public Task OnlyTheActiveTabsSession_CanBeSeen() => Run(async ui =>
    {
        await ui.Open("one");
        await ui.Open("two");
        ui.Visible().Should().Equal("two");

        await ui.Press(Key.Tab, ModifierKeys.Control);
        ui.Visible().Should().Equal("one");

        await ui.Press(Key.W, ModifierKeys.Control);
        await Ui.Until(() => ui.Main.Tabs.Count == 1, "the tab to close");
        await ui.Settle();
        Tabs(ui).Should().Equal("two");
        ui.Visible().Should().Equal("two");
    });

    [Fact]
    public Task ADialog_HidesTheSession_AndClosingItBringsItBack() => Run(async ui =>
    {
        await ui.Open("one");
        await ui.Press(Key.N, ModifierKeys.Control);
        await ui.WaitForDialog<ConnectionEditorDialog>();
        ui.Visible().Should().BeEmpty("the dialog would be behind it");

        await ui.Click("Cancel");
        await ui.WaitForNoDialog();
        ui.Visible().Should().Equal("one");
    });

    [Fact]
    public Task ATabInTheBackgroundThatDrops_LeavesTheActiveOneAlone() => Run(async ui =>
    {
        var one = await ui.Open("one");
        await ui.Open("two");

        one.Drop(WrongPassword);
        await ui.Settle();
        ui.Visible().Should().Equal("two");
        Ui.Find<ReconnectOverlay>(ui.Window).Should().OnlyContain(o => !o.IsVisible);
        ui.Main.Tabs[0].State.Should().Be(TabState.Error);

        ui.Tabs.SwitchTo(one.ConnectionId);
        await ui.Settle();
        ui.Visible().Should().BeEmpty();
        var overlay = Ui.Find<ReconnectOverlay>(ui.Window).Single(o => o.IsVisible);
        Ui.TextIn(overlay).Should().Contain("one").And.Contain("sign-in details");

        await ui.Click("Reconnect", overlay);
        await Ui.Until(() => ui.Visible().SequenceEqual(["one"]), "the session to come back");
        Ui.Find<ReconnectOverlay>(ui.Window).Should().BeEmpty();
        one.IsDisposed.Should().BeTrue();
        Tabs(ui).Should().Equal("one", "two");
    });

    [Fact]
    public Task ANetworkDrop_ReconnectsByItself() => Run(async ui =>
    {
        var one = await ui.Open("one");

        one.Drop(NetworkLost);
        await ui.Settle();
        ui.Visible().Should().BeEmpty();
        Ui.TextIn(Ui.Find<ReconnectOverlay>(ui.Window).Single()).Should().Contain("one");

        await Ui.Until(() => ui.Visible().Any(), "the session to come back");  // the first wait is 2 seconds
        ui.Server.Sessions.Should().HaveCount(2);
        ui.Main.Tabs[0].State.Should().Be(TabState.Connected);
    });

    [Fact]
    public Task CancelWhileReconnecting_ClosesTheTab_AndItCanBeOpenedAgain() => Run(async ui =>
    {
        var one = await ui.Open("one");
        one.Drop(NetworkLost);
        await ui.Settle();

        await ui.Click("Cancel", Ui.Find<ReconnectOverlay>(ui.Window).Single());
        await Ui.Until(() => ui.Main.Tabs.Count == 0, "the tab to close");
        await ui.Settle();
        Ui.TextIn(ui.Window).Should().Contain("New Connection");
        (ui.Main.StatusText, ui.Main.StatusSecondary).Should().Be(("Ready", ""));

        await ui.Open("one");
        ui.Visible().Should().Equal("one");
    });

    [Fact]
    public Task AServerThatRefuses_LeavesNoTabBehind_AndSaysWhy() => Run(async ui =>
    {
        ui.Server.Answer = _ => throw new Deskbridge.Core.Exceptions.RdpConnectFailedException(WrongPassword, "The sign-in was refused");

        ui.Bus.Publish(new ConnectionRequestedEvent(ui.Connection("one")));
        await Ui.Until(() => ui.Main.ToastStack.Items.Count > 0, "a message");
        await ui.Settle();

        ui.Main.Tabs.Should().BeEmpty();
        ui.Server.Sessions.Should().ContainSingle().Which.IsDisposed.Should().BeTrue();
        ui.Main.ToastStack.Items.Should().ContainSingle(t => t.Title == "Connection failed" && t.Message.Contains("one.example"));
    });

    [Fact]
    public Task TheTabMenu_ClosesTheOthers() => Run(async ui =>
    {
        foreach (var name in new[] { "one", "two", "three" }) await ui.Open(name);
        var tab = Ui.Find<Border>(ui.Window).First(b => b.ContextMenu is not null && b.DataContext is TabItemViewModel { Title: "two" });

        tab.ContextMenu!.PlacementTarget = tab;
        tab.ContextMenu.IsOpen = true;
        await ui.Settle();
        var item = tab.ContextMenu.Items.OfType<MenuItem>().Single(i => (string)i.Header == "Close Others");
        item.Command.Should().NotBeNull("a menu is outside the window, where a plain binding finds nothing");
        item.Command.Execute(item.CommandParameter);
        tab.ContextMenu.IsOpen = false;

        await Ui.Until(() => ui.Main.Tabs.Count == 1, "the others to close");
        Tabs(ui).Should().Equal("two");
        await ui.Settle();
        ui.Visible().Should().Equal("two");
    });

    [Fact]
    public Task WithMoreTabsThanFit_TheActiveOneIsOnScreen() => Ui.Run(
        o =>
        {
            for (var i = 0; i < 14; i++)
                o.Connections.Add(new ConnectionModel { Name = $"server {i:00}", Hostname = $"s{i}", CredentialMode = CredentialMode.Own });
        },
        async ui =>
        {
            foreach (var c in ui.Store.GetAll().ToList())
            {
                ui.Credentials.StoreForConnection(c, "bob", null, "secret");
                await ui.Open(c.Name);
            }
            ShouldBeOnScreen("server 13");

            await ui.Press(Key.D1, ModifierKeys.Control);
            ShouldBeOnScreen("server 00");

            void ShouldBeOnScreen(string title)
            {
                ui.Main.ActiveTab!.Title.Should().Be(title);
                var tab = Ui.Find<Border>(ui.Window).First(b => b.ContextMenu is not null && b.DataContext == ui.Main.ActiveTab);
                var bar = (ScrollViewer)ui.Window.FindName("TabScroller");
                var at = tab.TransformToAncestor(bar).TransformBounds(new Rect(tab.RenderSize));
                at.Left.Should().BeGreaterThanOrEqualTo(-1);
                at.Right.Should().BeLessThanOrEqualTo(bar.ActualWidth + 1);
            }
        });

    [Fact]
    public Task TwoSessionsThatNeedAPassword_AskOneAfterTheOther() => Ui.Run(Setup, async ui =>
    {
        ui.Bus.Publish(new ConnectionRequestedEvent(ui.Connection("one")));
        ui.Bus.Publish(new ConnectionRequestedEvent(ui.Connection("two")));

        var first = await ui.WaitForDialog<CredentialPromptDialog>();
        Ui.TextIn(first).Should().Contain("one.example");
        await SignIn(ui, first, "alice", remember: false);

        await Ui.Until(() => ui.Dialog is CredentialPromptDialog d && d != first && d.IsLoaded, "the second question");
        await ui.Settle();
        var second = (CredentialPromptDialog)ui.Dialog!;
        Ui.TextIn(second).Should().Contain("two.example");
        await SignIn(ui, second, @"LAB\bob", remember: true);

        await Ui.Until(() => ui.Server.Sessions.Count(s => s.IsConnected) == 2, "both sessions");
        await ui.Settle();
        ui.Server.Sessions.Select(s => (s.Context!.Connection.Username, s.Password))
            .Should().Equal(("alice", "secret"), ("bob", "secret"));
        ui.Credentials.GetForConnection(ui.Connection("one")).Should().BeNull();
        ui.Credentials.GetForConnection(ui.Connection("two"))!.Password.Should().Be("secret");
        ui.OnDisk().GetAll().Single(c => c.Name == "two").Username.Should().Be("bob");
        File.ReadAllText(ui.ConnectionsFile).Should().NotContain("secret");
    });

    private static async Task SignIn(Ui ui, CredentialPromptDialog prompt, string user, bool remember)
    {
        await ui.Type(ui.Named<TextBox>("Username", prompt), user);
        Ui.Find<Wpf.Ui.Controls.PasswordBox>(prompt).Single(f => f.IsVisible).Password = "secret";
        if (remember) await ui.Click("Remember this password", prompt);
        await ui.Click("Connect", prompt);
    }
}
