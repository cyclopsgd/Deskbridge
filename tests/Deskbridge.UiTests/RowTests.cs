namespace Deskbridge.UiTests;

/// <summary>Keys, clicks, buttons and menus on the rows of the list.</summary>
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
        await ui.Menu("back", "Move to…", "(No group)");
        OnDisk(ui, "back").GroupId.Should().BeNull();

        await ui.Menu("jump", "Connect");
        await Ui.Until(() => ui.Visible().SequenceEqual(["jump"]), "the session");
    });

    [Fact]
    public Task TheMenuOfAFolder() => Run(async ui =>
    {
        await ui.Menu("Web", "Connect all");
        await Ui.Until(() => ui.Server.Sessions.Count(s => s.IsConnected) == 2, "both sessions");
        await ui.Settle();
        ui.Visible().Should().ContainSingle();

        await ui.Menu("Web", "Disconnect all");
        await Ui.Until(() => ui.Main.Tabs.Count == 0, "the tabs to close");

        await ui.Menu("Web", "New connection");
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
        await ui.Menu("Web", "New group");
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

    /// <summary>Clicks one of the buttons that a row shows while the mouse is on it.</summary>
    private static async Task ClickOnRow(Ui ui, string row, string button)
    {
        var buttons = Ui.Find<StackPanel>(ui.Row(row)).First(p => p.Name == "RowButtons");
        buttons.Visibility = Visibility.Visible;
        await ui.Settle();
        await ui.Click(button, buttons);
    }

    private static async Task<ConnectionEditorDialog> Edit(Ui ui, string name)
    {
        await ClickOnRow(ui, name, "Edit");
        return await ui.WaitForDialog<ConnectionEditorDialog>();
    }

    private static Task ShowTab(Ui ui, string header)
    {
        Ui.Find<TabItem>(ui.Dialog!).Single(t => (string)t.Header == header).IsSelected = true;
        return ui.Settle();
    }

    [Fact]
    public Task ThePencil_EditsTheConnection() => Run(async ui =>
    {
        var editor = await Edit(ui, "jump");
        await ui.Type(ui.Named<TextBox>("Leave empty to use the hostname", editor), " Jump host ");
        await ui.Type(ui.Named<TextBox>("Required: hostname or IP address", editor), "new.example");
        await ui.Click("Save");
        await ui.WaitForNoDialog();

        ui.Rows().Should().Contain("Jump host");
        var saved = OnDisk(ui, "Jump host");
        (saved.Hostname, saved.Port, saved.Username).Should().Be(("new.example", 3389, "bob"));
        saved.DisplaySettings!.Width.Should().Be(1600);
        ui.Credentials.GetForConnection(saved)!.Password.Should().Be("secret");
    });

    [Fact]
    public Task TheThreeDots_OpenTheMenuOfTheirRow() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));

        await ClickOnRow(ui, "Web", "More");

        var menu = MenuOnScreen();
        menu.Items.OfType<MenuItem>().Select(i => (string)i.Header).Should().Contain("New connection").And.Contain("Connect all");
        ui.Tree.SelectedItems.Should().ContainSingle().Which.Name.Should().Be("Web");
        menu.IsOpen = false;
    });

    private static ContextMenu MenuOnScreen() => PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>()
        .Where(s => s.RootVisual is not null).SelectMany(s => Ui.Find<ContextMenu>(s.RootVisual)).Single(m => m.IsOpen);

    [Fact]
    public Task TheAddButton_HasWhatCanBeAdded() => Run(async ui =>
    {
        await ui.Click("Add");

        var menu = MenuOnScreen();
        menu.Items.OfType<MenuItem>().Select(i => i.Header).Should().Equal("New connection", "New group", "Import connections…");
        menu.Items.OfType<MenuItem>().Should().OnlyContain(i => i.Command != null);
        menu.Items.OfType<MenuItem>().ElementAt(1).Command.Execute(null);
        menu.IsOpen = false;
        await ui.WaitForDialog<GroupEditorDialog>();
        await ui.Click("Cancel");
    });

    [Fact]
    public Task AChangeElsewhere_LeavesTheSelectionAlone() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("jump"));

        ui.Store.Save(new ConnectionModel { Name = "added", Hostname = "added.example" });
        ui.Get<IEventBus>().Publish(new ConnectionDataChangedEvent());
        await Ui.Until(() => ui.Rows().Contains("added"), "the new row");

        ui.Tree.SelectedItems.Should().ContainSingle().Which.Name.Should().Be("jump");
    });

    [Fact]
    public Task F2_RenamesAFolder_WhichNeedsAName() => Run(async ui =>
    {
        await ui.MouseClick(ui.Row("Web"));
        await ui.Press(Key.F2, on: ui.Row("Web"));
        var editor = await ui.WaitForDialog<GroupEditorDialog>();
        var name = ui.Named<TextBox>("Group name", editor);

        await ui.Type(name, "");
        await ui.Click("Save");
        ui.Dialog.Should().BeSameAs(editor);

        await ui.Type(name, "Websites");
        await ui.Click("Save");
        await ui.WaitForNoDialog();
        ui.Rows().Should().Contain("Websites").And.NotContain("Web");
        ui.OnDisk().GetGroups().Should().Contain(g => g.Name == "Websites");
    });

    [Fact]
    public Task RenamingAFolderWhileSearching_Stays() => Run(async ui =>
    {
        ui.Tree.SearchText = "front";
        await Ui.Until(() => ui.Rows().SequenceEqual(["Web", "front"]), "the search");
        await ui.MouseClick(ui.Row("Web"));
        await ui.Press(Key.F2, on: ui.Row("Web"));
        await ui.Type(ui.Named<TextBox>("Group name", await ui.WaitForDialog<GroupEditorDialog>()), "Websites");
        await ui.Click("Save");
        await ui.WaitForNoDialog();

        ui.Tree.SearchText = "";
        await ui.Settle();

        ui.Rows().Should().Contain("Websites").And.NotContain("Web");
    });

    [Fact]
    public Task ANewConnectionInAFolderWithALogin_SaysWhereTheLoginComesFrom() => Run(async ui =>
    {
        ui.Credentials.StoreForGroup(ui.Store.GetGroups().Single(g => g.Name == "Web").Id, "alice", null, "secret");

        await ui.Menu("Web", "New connection");
        var editor = (ConnectionEditorViewModel)(await ui.WaitForDialog<ConnectionEditorDialog>()).DataContext;
        editor.InheritedFromMessage.Should().Contain("from Web");

        editor.GroupId = ui.Store.GetGroups().Single(g => g.Name == "Lab").Id;
        editor.InheritedFromMessage.Should().Contain("No parent group");
        await ui.Click("Cancel");
    });

    [Fact]
    public Task Cancel_KeepsWhatWasSaved() => Run(async ui =>
    {
        var editor = await Edit(ui, "jump");
        await ui.Type(ui.Named<TextBox>("Required: hostname or IP address", editor), "typo");
        await ui.Click("Cancel");
        await ui.WaitForNoDialog();

        OnDisk(ui, "jump").Hostname.Should().Be("jump.example");
        ui.Store.GetAll().Single(c => c.Name == "jump").Hostname.Should().Be("jump.example");
    });

    [Fact]
    public Task AnEditThatCannotBeSaved_SaysSo_AndChangesNothing() => Run(async ui =>
    {
        var editor = await Edit(ui, "jump");
        await ui.Type(ui.Named<TextBox>("Required: hostname or IP address", editor), "other.example");
        Directory.CreateDirectory(ui.ConnectionsFile + ".tmp");  // in the way of the file it writes first

        await ui.Click("Save");

        (Ui.TextIn(ui.Window) + string.Join(' ', ui.Main.ToastStack.Items.Select(t => t.Title + t.Message)))
            .Should().MatchRegex("(?i)not (be )?saved|could not be written");
        ui.Store.GetAll().Single(c => c.Name == "jump").Hostname.Should().Be("jump.example");
        OnDisk(ui, "jump").Hostname.Should().Be("jump.example");
        if (ui.Dialog is not null) await ui.Click("Cancel");
    });

    [Fact]
    public Task ASavedPassword_CanBeChanged_AndRemoved() => Run(async ui =>
    {
        var jump = ui.Connection("jump");
        string? Saved() => ui.Credentials.GetForConnection(jump)?.Password;

        var editor = await Edit(ui, "jump");
        await ShowTab(ui, "Credentials");
        await ui.Click("Change");
        foreach (var field in Ui.Find<Wpf.Ui.Controls.PasswordBox>(editor).Where(f => f.IsVisible)) field.Password = "better";
        await ui.Click("Save");
        await ui.WaitForNoDialog();
        Saved().Should().Be("better");

        await Edit(ui, "jump");
        await ShowTab(ui, "Credentials");
        await ui.Click("Remove");
        await ui.Click("Save");
        await ui.WaitForNoDialog();
        Saved().Should().BeNull();
    });

    [Fact]
    public Task AskingEveryTime_ForgetsTheSavedPassword() => Run(async ui =>
    {
        var editor = await Edit(ui, "jump");
        ((ConnectionEditorViewModel)editor.DataContext).CredentialMode = CredentialMode.Prompt;
        await ui.Click("Save");
        await ui.WaitForNoDialog();

        OnDisk(ui, "jump").CredentialMode.Should().Be(CredentialMode.Prompt);
        ui.Credentials.GetForConnection(ui.Connection("jump")).Should().BeNull();
    });
}
