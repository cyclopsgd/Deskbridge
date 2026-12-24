namespace Deskbridge.UiTests;

/// <summary>Keys, clicks and menus on the rows of the list, and the properties below it.</summary>
public sealed class RowTests
{
    private static void Setup(Ui.Options o)
    {
        var web = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Web" };
        var lab = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Lab" };
        o.Groups.AddRange([web, lab]);
        o.Connections.AddRange(
        [
            new ConnectionModel { Name = "front", Hostname = "front.example", GroupId = web.Id, CredentialMode = CredentialMode.Own, Notes = "keep" },
            new ConnectionModel { Name = "back", Hostname = "back.example", GroupId = web.Id, CredentialMode = CredentialMode.Own },
            new ConnectionModel { Name = "jump", Hostname = "jump.example", Username = "bob", CredentialMode = CredentialMode.Own, DisplaySettings = new DisplaySettings { Width = 1600, Height = 900, SmartSizing = false } },
        ]);
    }

    private static Task Run(Func<Ui, Task> test) => Ui.Run(Setup, async ui =>
    {
        foreach (var c in ui.Store.GetAll()) ui.Credentials.StoreForConnection(c, "bob", null, "secret");
        await test(ui);
    });

    private static ConnectionModel OnDisk(Ui ui, string name) => ui.OnDisk().GetAll().Single(c => c.Name == name);

    [Fact]
    public Task Enter_Connects_AndOpensAndClosesAFolder() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("Web"));
        await ui.Press(Key.Enter, on: ui.Row("Web"));
        ui.Rows().Should().NotContain("front");
        await ui.Press(Key.Enter, on: ui.Row("Web"));
        ui.Rows().Should().Contain("front");

        await ui.MouseClick(ui.Row("jump"));
        await ui.Press(Key.Enter, on: ui.Row("jump"));
        await Ui.Until(() => ui.Visible().SequenceEqual(["jump"]), "the session");
    });

    [Fact]
    public Task ADoubleClick_Connects_AndOpensAndClosesAFolder() => Run(async ui =>
    {
        await ui.DoubleClick(ui.Row("Web"));
        ui.Rows().Should().NotContain("front");
        await ui.DoubleClick(ui.Row("Web"));
        ui.Rows().Should().Contain("front");

        await ui.DoubleClick(ui.Row("front"));
        await Ui.Until(() => ui.Visible().SequenceEqual(["front"]), "the session");
        ui.Server.Sessions.Should().ContainSingle("a double click is one request");
    });

    [Fact]
    public Task Delete_AsksFirst_AndEscapeSelectsNothing() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));
        await ui.Press(Key.Delete, on: ui.Row("jump"));
        await ui.WaitForDialog<Wpf.Ui.Controls.ContentDialog>();
        await ui.Click("Delete");
        await ui.WaitForNoDialog();
        ui.OnDisk().GetAll().Select(c => c.Name).Should().BeEquivalentTo("front", "back");

        await ui.MouseClick(ui.Row("back"));
        await ui.Press(Key.Escape, on: ui.Row("back"));
        ui.Tree.SelectedItems.Should().BeEmpty();
        Ui.TextIn(ui.Window).Should().Contain("Select a connection");
    });

    [Fact]
    public Task CtrlC_CopiesTheHostname() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));
        await ui.Press(Key.C, ModifierKeys.Control, ui.Row("jump"));
        System.Windows.Clipboard.GetText().Should().Be("jump.example");
    });

    [Fact]
    public Task TheMenuOfAConnection() => Run(async ui =>
    {
        (await ui.Menu("front", "Duplicate")).Should().Contain(["Connect", "Edit", "Move to…", "Delete"]);
        var copy = OnDisk(ui, "front (Copy)");
        copy.Id.Should().NotBe(OnDisk(ui, "front").Id);
        (copy.Hostname, copy.GroupId, copy.Notes).Should().Be(("front.example", OnDisk(ui, "front").GroupId, "keep"));
        ui.Tree.PrimarySelectedItem!.Name.Should().Be("front (Copy)");

        await ui.Menu("back", "Move to…", "Lab");
        OnDisk(ui, "back").GroupId.Should().Be(ui.Store.GetGroups().Single(g => g.Name == "Lab").Id);
        await ui.Menu("back", "Move to…", "(Root)");
        OnDisk(ui, "back").GroupId.Should().BeNull();

        await ui.Menu("jump", "Connect");
        await Ui.Until(() => ui.Visible().SequenceEqual(["jump"]), "the session");
    });

    [Fact]
    public Task TheMenuOfAFolder() => Run(async ui =>
    {
        await ui.Menu("Web", "Connect All");
        await Ui.Until(() => ui.Server.Sessions.Count(s => s.IsConnected) == 2, "both sessions");
        await ui.Settle();
        ui.Visible().Should().ContainSingle();

        await ui.Menu("Web", "Disconnect All");
        await Ui.Until(() => ui.Main.Tabs.Count == 0, "the tabs to close");

        await ui.Menu("Web", "New Connection");
        var dialog = await ui.WaitForDialog<ConnectionEditorDialog>();
        await ui.Type(ui.Named<TextBox>("Required: hostname or IP address", dialog), "third.example");
        await ui.Click("Save");
        await ui.WaitForNoDialog();
        OnDisk(ui, "third.example").GroupId.Should().Be(ui.Store.GetGroups().Single(g => g.Name == "Web").Id);
    });

    [Fact]
    public Task TheMenuOfSeveralRows_EditsThemTogether() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("front"));
        var second = (TreeItemViewModel)ui.Row("back").DataContext;
        second.IsSelected = true;
        ui.Tree.SelectedItems.Add(second);
        await ui.Settle();

        (await ui.Menu("back", "Edit…")).Should().Contain("2 items selected");
        var dialog = await ui.WaitForDialog<BulkEditDialog>();
        var fields = (BulkEditViewModel)dialog.DataContext;
        fields.PortField.IsEnabled = true;
        fields.PortField.Value = "3390";
        await ui.Settle();
        await ui.Click("Apply");
        await ui.WaitForNoDialog();

        ui.OnDisk().GetAll().Select(c => (c.Name, c.Port)).Should().BeEquivalentTo([("front", 3390), ("back", 3390), ("jump", 3389)]);
    });

    [Fact]
    public Task Editing_ShowsWhatIsThere_AndKeepsTheRest() => Run(async ui =>
    {
        await ui.Menu("jump", "Edit");
        var dialog = await ui.WaitForDialog<ConnectionEditorDialog>();
        var editor = (ConnectionEditorViewModel)dialog.DataContext;
        (editor.Hostname, editor.Username, editor.DisplayWidth, editor.DisplayHeight, editor.SmartSizing)
            .Should().Be(("jump.example", "bob", "1600", "900", false));

        await ui.Type(ui.Named<TextBox>("Leave empty to use the hostname", dialog), "renamed");
        // Enter saves too, and what was just typed has to be in it.
        Ui.Find<TabItem>(dialog).Single(t => (string)t.Header == "Credentials").IsSelected = true;
        await ui.Settle();
        var user = ui.Named<TextBox>("username", dialog);
        await ui.Type(user, "carol");
        await ui.Press(Key.Enter, on: user);
        await ui.WaitForNoDialog();

        var saved = OnDisk(ui, "renamed");
        ui.Credentials.GetForConnection(saved)!.UserName.Should().Be("carol");
        (saved.Hostname, saved.DisplaySettings!.Width, saved.DisplaySettings.Height).Should().Be(("jump.example", 1600, 900));
        ui.Credentials.GetForConnection(saved)!.Password.Should().Be("secret");
        ui.Rows().Should().Contain("renamed");
    });

    [Fact]
    public Task ANewFolder_WithALogin_IsUsedByWhatIsInIt() => Run(async ui =>
    {
        await ui.Menu("Web", "New Group");
        var dialog = await ui.WaitForDialog<GroupEditorDialog>();
        await ui.Type(ui.Named<TextBox>("Group name", dialog), "Inner");
        await ui.Type(ui.Named<TextBox>("username", dialog), "alice");
        await ui.Click("Save");
        ui.Dialog.Should().BeSameAs(dialog, "a login needs a password too");

        Ui.Find<Wpf.Ui.Controls.PasswordBox>(dialog).Single().Password = "group secret";
        await ui.Click("Save");
        await ui.WaitForNoDialog();

        var inner = ui.OnDisk().GetGroups().Single(g => g.Name == "Inner");
        inner.ParentGroupId.Should().Be(ui.Store.GetGroups().Single(g => g.Name == "Web").Id);
        ui.Credentials.GetForGroup(inner.Id)!.UserName.Should().Be("alice");
        ui.Rows().Should().Contain("Inner");
    });

    [Fact]
    public Task EditingAFolder_FromItsMenu() => Run(async ui =>
    {
        await ui.Menu("Web", "Edit");
        var dialog = await ui.WaitForDialog<GroupEditorDialog>();
        await ui.Type(ui.Named<TextBox>("Group name", dialog), "Websites");
        await ui.Click("Save");
        await ui.WaitForNoDialog();

        ui.Rows().Should().Contain("Websites").And.NotContain("Web").And.Contain("front");
        ui.OnDisk().GetGroups().Should().HaveCount(2);
    });

    [Fact]
    public Task EveryFieldBelowTheList_IsSaved_AndShownAsSaved() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));
        await Change("ConnectionNameTextBox", " Jump host ");
        await Change("HostnameTextBox", "new.example");
        await Change("PortTextBox", "3390");
        await Change("UsernameTextBox", @"CORP\alice");

        ui.Rows().Should().Contain("Jump host");
        Text("UsernameTextBox").Should().Be("alice");
        Text("DomainTextBox").Should().Be("CORP");
        await Change("DomainTextBox", "LAB");

        var saved = OnDisk(ui, "Jump host");
        (saved.Hostname, saved.Port, saved.Username, saved.Domain).Should().Be(("new.example", 3390, "alice", "LAB"));
        saved.DisplaySettings!.Width.Should().Be(1600, "what is not shown here stays");
        var login = ui.Credentials.GetForConnection(saved)!;
        (login.UserName, login.Domain, login.Password).Should().Be(("alice", "LAB", "secret"));

        // Another row and back: the fields are filled from what was saved.
        await ui.MouseClick(ui.Row("front"));
        Text("HostnameTextBox").Should().Be("front.example");
        await ui.MouseClick(ui.Row("Jump host"));
        string.Join(' ', Text("HostnameTextBox"), Text("PortTextBox"), Text("UsernameTextBox"), Text("DomainTextBox"))
            .Should().Be("new.example 3390 alice LAB");

        await Change("ConnectionNameTextBox", "");
        Text("ConnectionNameTextBox").Should().Be("new.example", "a connection without a name is called after its host");

        string Text(string field) => ui.Field<TextBox>(field).Text;
        async Task Change(string field, string text)
        {
            await ui.Type(ui.Field<TextBox>(field), text);
            await ui.Press(Key.Enter, on: ui.Field<TextBox>(field));
        }
    });

    [Fact]
    public Task AChangeElsewhere_LeavesTheSelectionAlone() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));

        ui.Store.Save(new ConnectionModel { Name = "added", Hostname = "added.example" });
        ui.Get<IEventBus>().Publish(new ConnectionDataChangedEvent());
        await Ui.Until(() => ui.Rows().Contains("added"), "the new row");

        ui.Tree.SelectedItems.Should().ContainSingle().Which.Name.Should().Be("jump");
        ui.Field<TextBox>("HostnameTextBox").Text.Should().Be("jump.example");
    });

    [Fact]
    public Task APortThatIsNoNumber_IsTakenBack_AndExplained() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));
        var port = ui.Field<TextBox>("PortTextBox");

        await ui.Type(port, "abc");
        await ui.Press(Key.Enter, on: port);

        port.Text.Should().Be("3389");
        ui.Main.ToastStack.Items.Should().ContainSingle(t => t.Message.Contains("must be a number"));
        OnDisk(ui, "jump").Port.Should().Be(3389);
    });

    [Fact]
    public Task RenamingAFolderBelowTheList_NeedsAName() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("Web"));
        var name = ui.Field<TextBox>("GroupNameTextBox");

        await ui.Type(name, "Websites");
        await ui.Press(Key.Enter, on: name);
        ui.Rows().Should().Contain("Websites");
        ui.OnDisk().GetGroups().Should().Contain(g => g.Name == "Websites");

        await ui.Type(name, "");
        await ui.Press(Key.Enter, on: name);
        name.Text.Should().Be("Websites");
        ui.OnDisk().GetGroups().Should().Contain(g => g.Name == "Websites");
    });

    [Fact]
    public Task RenamingAFolderWhileSearching_Stays() => Run(async ui =>
    {
        ui.Tree.SearchText = "front";
        await Ui.Until(() => ui.Rows().SequenceEqual(["Web", "front"]), "the search");
        await ui.MouseClick(ui.Row("Web"));
        var name = ui.Field<TextBox>("GroupNameTextBox");
        await ui.Type(name, "Websites");
        await ui.Press(Key.Enter, on: name);

        ui.Tree.SearchText = "";
        await ui.Settle();

        ui.Rows().Should().Contain("Websites").And.NotContain("Web");
    });

    [Fact]
    public Task ANewConnectionInAFolderWithALogin_SaysWhereTheLoginComesFrom() => Run(async ui =>
    {
        ui.Credentials.StoreForGroup(ui.Store.GetGroups().Single(g => g.Name == "Web").Id, "alice", null, "secret");

        await ui.Menu("Web", "New Connection");
        var editor = (ConnectionEditorViewModel)(await ui.WaitForDialog<ConnectionEditorDialog>()).DataContext;
        editor.InheritedFromMessage.Should().Contain("from Web");

        editor.GroupId = ui.Store.GetGroups().Single(g => g.Name == "Lab").Id;
        editor.InheritedFromMessage.Should().Contain("No parent group");
        await ui.Click("Cancel");
    });

    [Fact]
    public Task EscapeInAQuickEdit_PutsTheOldTextBack() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));
        var host = ui.Field<TextBox>("HostnameTextBox");
        await ui.Type(host, "typo");
        await ui.Press(Key.Escape, on: host);
        await ui.Leave(host, ui.Field<TextBox>("PortTextBox"));

        host.Text.Should().Be("jump.example");
        OnDisk(ui, "jump").Hostname.Should().Be("jump.example");
    });

    [Fact]
    public Task AQuickEditThatCannotBeSaved_IsTakenBack_AndSaysSo() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));
        var host = ui.Field<TextBox>("HostnameTextBox");
        Directory.CreateDirectory(ui.ConnectionsFile + ".tmp");  // in the way of the file it writes first

        await ui.Type(host, "other.example");
        await ui.Press(Key.Enter, on: host);

        host.Text.Should().Be("jump.example");
        ui.Store.GetAll().Single(c => c.Name == "jump").Hostname.Should().Be("jump.example");
        ui.Main.ToastStack.Items.Should().ContainSingle(t => t.Title == "Change not saved");
    });

    [Fact]
    public Task APasswordBelowTheList_CanBeChanged_Cancelled_AndRemoved() => Run(async ui =>
    {
        var jump = ui.Connection("jump");
        await ui.MouseClick(ui.Row("jump"));
        string? Saved() => ui.Credentials.GetForConnection(jump)?.Password;

        await Change("wrong", Key.Escape);
        Saved().Should().Be("secret");
        await Change("better", Key.Enter);
        Saved().Should().Be("better");

        await ui.Click("Remove the saved password");
        Saved().Should().BeNull();
        ui.Named<System.Windows.Controls.Button>("No password").IsVisible.Should().BeTrue();

        async Task Change(string password, Key end)
        {
            ui.Tree.StartQuickPasswordChange();
            await ui.Settle();
            var box = ui.Field<Wpf.Ui.Controls.PasswordBox>("QuickPasswordBox");
            Keyboard.Focus(box);
            box.Password = password;
            await ui.Press(end, on: box);
            box.IsVisible.Should().BeFalse();
        }
    });

    [Fact]
    public Task ChoosingWhereTheLoginComesFrom_IsSaved_AndPromptForgetsThePassword() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));

        ui.Field<ComboBox>("CredentialModeCombo").SelectedValue = CredentialMode.Prompt;
        await ui.Settle();

        OnDisk(ui, "jump").CredentialMode.Should().Be(CredentialMode.Prompt);
        ui.Credentials.GetForConnection(ui.Connection("jump")).Should().BeNull();
    });
}
