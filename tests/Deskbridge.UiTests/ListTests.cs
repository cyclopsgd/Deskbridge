using Deskbridge.Core.Pipeline;

namespace Deskbridge.UiTests;

/// <summary>Working with the connection list by keyboard and mouse, checked against the file.</summary>
public sealed class ListTests
{
    private static void Setup(Ui.Options o)
    {
        var web = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Web" };
        o.Groups.Add(web);
        o.Connections.AddRange(
        [
            new ConnectionModel { Name = "front", Hostname = "front.example", GroupId = web.Id, CredentialMode = CredentialMode.Own },
            new ConnectionModel { Name = "back", Hostname = "back.example", GroupId = web.Id, CredentialMode = CredentialMode.Own },
            new ConnectionModel { Name = "jump", Hostname = "jump.example", CredentialMode = CredentialMode.Own },
        ]);
    }

    private static TreeItemViewModel Item(Ui ui, string name) => (TreeItemViewModel)ui.Row(name).DataContext;

    [Fact]
    public Task ANewConnection_IsCheckedAndSaved() => Ui.Run(async ui =>
    {
        await ui.Press(Key.N, ModifierKeys.Control);
        var dialog = await ui.WaitForDialog<ConnectionEditorDialog>();

        await ui.Click("Save");
        ui.Dialog.Should().BeSameAs(dialog);
        Ui.TextIn(dialog).Should().Contain("Enter a hostname or IP address.");

        var host = ui.Named<TextBox>("Required: hostname or IP address", dialog);
        await ui.Type(host, "new.example");
        await ui.Press(Key.Enter, on: host);
        await ui.WaitForNoDialog();

        ui.Rows().Should().Equal("new.example");
        ui.OnDisk().GetAll().Should().ContainSingle().Which.Hostname.Should().Be("new.example");
    });

    [Fact]
    public Task DeletingAGroup_AsksWithTheRealNumbers() => Ui.Run(Setup, async ui =>
    {
        ui.Tree.SelectOnly(Item(ui, "Web"));
        _ = ui.Tree.DeleteSelectedCommand.ExecuteAsync(null);
        var question = await ui.WaitForDialog<Wpf.Ui.Controls.ContentDialog>();
        Ui.TextIn(question).Should().Contain("the 2 connections inside it");

        await ui.Click("Cancel");
        await ui.WaitForNoDialog();
        ui.OnDisk().GetAll().Should().HaveCount(3);

        _ = ui.Tree.DeleteSelectedCommand.ExecuteAsync(null);
        await ui.WaitForDialog<Wpf.Ui.Controls.ContentDialog>();
        await ui.Click("Delete");
        await ui.WaitForNoDialog();
        ui.Rows().Should().Equal("jump");
        ui.OnDisk().GetAll().Should().ContainSingle();
    });

    [Fact]
    public Task Search_ShowsMatchesInTheirFolder() => Ui.Run(Setup, async ui =>
    {
        await ui.Type(ui.Named<TextBox>("Search"), "fron");
        await Ui.Until(() => ui.Rows().SequenceEqual(["Web", "front"]), "the search");

        await ui.Type(ui.Named<TextBox>("Search"), "nothing");
        await Ui.Until(() => ui.Rows().Count == 0, "the search");
        Ui.TextIn(ui.Window).Should().Contain("No matches");
    });

    [Fact]
    public Task ThePalette_OpensWhatWasTyped() => Ui.Run(Setup, async ui =>
    {
        ui.Credentials.StoreForConnection(ui.Connection("jump"), "bob", null, "secret");
        await ui.Press(Key.P, ModifierKeys.Control | ModifierKeys.Shift);
        var palette = await ui.WaitForDialog<CommandPaletteDialog>();
        var box = ui.Named<TextBox>("Search connections and commands", palette);

        await ui.Type(box, "jump");
        await ui.Press(Key.Enter, on: box);

        await ui.WaitForNoDialog();
        await Ui.Until(() => ui.Visible().SequenceEqual(["jump"]), "the session");
    });

    [Fact]
    public Task AnAddressOnTheHomePage_AsksForALogin_AndStaysOutOfTheList() => Ui.Run(Setup, async ui =>
    {
        await ui.Press(Key.T, ModifierKeys.Control);
        var box = ui.Named<TextBox>("Type a name or address");
        box.IsKeyboardFocused.Should().BeTrue();
        await ui.Type(box, "two words");
        await ui.Press(Key.Enter);
        Ui.TextIn(ui.Window).Should().Contain("Nothing in your list matches");
        ui.Dialog.Should().BeNull();

        await ui.Type(box, "10.0.0.5:3390");
        await ui.Click("Connect");
        var prompt = await ui.WaitForDialog<CredentialPromptDialog>();
        Ui.Find<CheckBox>(prompt).Should().OnlyContain(b => !b.IsVisible, "there is nothing to remember it for");
        await ui.Type(ui.Named<TextBox>("Username", prompt), "bob");
        Ui.Find<Wpf.Ui.Controls.PasswordBox>(prompt).Single(f => f.IsVisible).Password = "secret";
        await ui.Click("Connect", prompt);

        await Ui.Until(() => ui.Server.Sessions is [{ IsConnected: true }], "the session");
        await ui.Settle();
        var used = ui.Server.Sessions[0].Context!.Connection;
        (used.Hostname, used.Port).Should().Be(("10.0.0.5", 3390));
        ui.OnDisk().GetAll().Should().HaveCount(3);
    });

    [Fact]
    public Task ImportedConnections_AppearInTheList() => Ui.Run(async ui =>
    {
        var file = Path.Combine(ui.Folder, "confCons.xml");
        await File.WriteAllTextAsync(file, """
            <Connections FullFileEncryption="false" ConfVersion="2.6">
              <Node Name="Lab" Type="Container"><Node Name="dc" Type="Connection" Protocol="RDP" Hostname="dc.example" Port="3389" /></Node>
            </Connections>
            """);
        var import = ui.Get<DataTransferActions>().ImportAsync();
        var wizard = await ui.WaitForDialog<ImportWizardDialog>();
        var steps = (ImportWizardViewModel)wizard.DataContext;

        await ui.Click("Next");
        await ui.Click("Next");
        Ui.TextIn(wizard).Should().Contain("Choose a file first.");
        steps.FilePath = file;
        await ui.Click("Next");
        await Ui.Until(() => steps.CurrentStep == 3, "the preview");
        await ui.Settle();
        Ui.TextIn(wizard).Should().Contain("dc.example");
        await ui.Click("Import");
        await Ui.Until(() => steps.CurrentStep == 4, "the import");
        await ui.Settle();
        await ui.Click("Done");
        await import;

        ui.Rows().Should().Equal("Lab", "dc");
        ui.OnDisk().GetAll().Should().ContainSingle();
    });
}
