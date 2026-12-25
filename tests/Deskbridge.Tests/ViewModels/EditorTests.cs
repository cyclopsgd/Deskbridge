using System.IO;
using System.Net;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Fakes;
using Deskbridge.Tests.Logging;
using Deskbridge.ViewModels;

namespace Deskbridge.Tests.ViewModels;

/// <summary>What pressing Save in the connection and group dialogs does to the file and the passwords.</summary>
public sealed class EditorTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private readonly InMemoryCredentials _credentials = new();
    private readonly JsonConnectionStore _store;

    public EditorTests() => _store = new JsonConnectionStore(Path.Combine(_folder.Path, "connections.json"));
    public void Dispose() => _folder.Dispose();

    private ConnectionModel Saved(string? password = null, CredentialMode mode = CredentialMode.Own)
    {
        var connection = new ConnectionModel
        {
            Name = "Server", Hostname = "server", Username = "bob", Domain = "LAB", CredentialMode = mode, AuthenticationLevel = 1,
        };
        _store.Save(connection);
        if (password is not null) _credentials.StoreForConnection(connection, "bob", "LAB", password);
        return connection;
    }

    private ConnectionEditorViewModel Edit(ConnectionModel? connection)
    {
        var editor = new ConnectionEditorViewModel(_store, _credentials);
        editor.Initialize(connection);
        return editor;
    }

    private NetworkCredential? Login(ConnectionModel connection) => _credentials.GetForConnection(connection);

    [Fact]
    public void New_IsSavedWithItsPassword()
    {
        var editor = Edit(null);
        editor.Hostname = " server.lab ";
        editor.Port = "3390";
        editor.CredentialMode = CredentialMode.Own;
        editor.Username = @"LAB\bob";
        editor.SetPassword("secret", "secret");

        editor.Save().Should().BeTrue(editor.Error);

        var saved = _store.GetAll().Should().ContainSingle().Subject;
        (saved.Name, saved.Hostname, saved.Port).Should().Be(("server.lab", "server.lab", 3390));
        (saved.Username, saved.Domain).Should().Be(("bob", "LAB"));
        saved.AuthenticationLevel.Should().Be(2, "a new connection asks before connecting to an unverified server");
        Login(saved)!.Password.Should().Be("secret");
    }

    [Fact]
    public void OpeningAndSaving_ChangesNothing()
    {
        var group = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Lab" };
        _store.SaveGroup(group);
        var connection = new ConnectionModel
        {
            Name = "Server", Hostname = "server", Port = 3390, Username = "bob", Domain = "LAB", GroupId = group.Id,
            SortOrder = 30, Notes = "in rack 4", Tags = ["blue"], CredentialMode = CredentialMode.Own,
            DisplaySettings = new DisplaySettings { Width = 1600, Height = 900, SmartSizing = false },
            LastUsedAt = DateTime.UtcNow, EnableCredSspSupport = false, AuthenticationLevel = 0,
        };
        _store.Save(connection);
        _credentials.StoreForConnection(connection, "bob", "LAB", "secret");
        var before = Text();

        var editor = Edit(connection);
        editor.IsNewConnection.Should().BeFalse();
        editor.Save().Should().BeTrue(editor.Error);

        Text().Should().Be(before);
        Login(connection)!.Password.Should().Be("secret");

        string Text()
        {
            var saved = _store.GetById(connection.Id)!.Clone();
            saved.UpdatedAt = default;
            return System.Text.Json.JsonSerializer.Serialize(saved);
        }
    }

    [Fact]
    public void Group_OpeningAndSaving_ChangesNothing()
    {
        var parent = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Parent" };
        var group = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Lab", ParentGroupId = parent.Id, SortOrder = 20 };
        _store.SaveBatch([], [parent, group]);
        _store.Save(new ConnectionModel { Name = "s", Hostname = "s", GroupId = group.Id });
        _credentials.StoreForGroup(group.Id, "bob", "LAB", "secret");

        var editor = EditGroup(group);
        (editor.IsNewGroup, editor.LoginHint).Should().Be((false, "1 connection uses this login."));
        editor.Save().Should().BeTrue(editor.Error);

        editor.IsSaved.Should().BeTrue();
        var saved = _store.GetGroups().Single(g => g.Id == group.Id);
        (saved.Name, saved.ParentGroupId, saved.SortOrder).Should().Be(("Lab", parent.Id, 20));
        var login = _credentials.GetForGroup(group.Id)!;
        (login.UserName, login.Domain, login.Password).Should().Be(("bob", "LAB", "secret"));
    }

    [Fact]
    public void Group_New_IsAddedToTheFile()
    {
        var other = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Other" };
        _store.SaveGroup(other);
        var editor = EditGroup(null);
        editor.IsNewGroup.Should().BeTrue();
        (editor.Name, editor.ParentGroupId) = ("New", other.Id);

        editor.Save().Should().BeTrue(editor.Error);

        _store.GetGroups().Should().HaveCount(2).And.ContainSingle(g => g.Name == "New" && g.ParentGroupId == other.Id);
    }

    [Fact]
    public void OnlyTheUserNameChanged_KeepsThePassword()
    {
        var connection = Saved("secret");
        var editor = Edit(connection);
        editor.Username = "alice";

        editor.Save().Should().BeTrue(editor.Error);

        (Login(connection)!.UserName, Login(connection)!.Password).Should().Be(("alice", "secret"));
    }

    [Fact]
    public void RemovePassword_RemovesItOnSave_NotBefore()
    {
        var connection = Saved("secret");
        var editor = Edit(connection);

        editor.RemovePasswordCommand.Execute(null);
        Login(connection).Should().NotBeNull("nothing happens until Save");
        editor.Save().Should().BeTrue(editor.Error);

        Login(connection).Should().BeNull();
    }

    [Fact]
    public void ChangePassword_ReplacesIt_AndLeavingItEmptyKeepsIt()
    {
        var connection = Saved("secret");
        var editor = Edit(connection);
        editor.ChangePasswordCommand.Execute(null);
        editor.Save().Should().BeTrue(editor.Error);
        Login(connection)!.Password.Should().Be("secret");

        editor = Edit(connection);
        editor.ChangePasswordCommand.Execute(null);
        editor.SetPassword("new", "new");
        editor.Save().Should().BeTrue(editor.Error);
        Login(connection)!.Password.Should().Be("new");
    }

    [Theory]
    [InlineData(CredentialMode.Prompt, false)]
    [InlineData(CredentialMode.Inherit, true)]
    public void SwitchingTheLoginMode_RemovesThePasswordOnlyForPrompt(CredentialMode mode, bool kept)
    {
        var connection = Saved("secret");
        var editor = Edit(connection);
        editor.CredentialMode = mode;

        editor.Save().Should().BeTrue(editor.Error);

        (Login(connection) is not null).Should().Be(kept);
    }

    [Theory]
    [InlineData(null, 1u)]
    [InlineData(false, 0u)]
    public void TheVerificationSwitch_KeepsAStricterSettingUnlessTurnedOff(bool? switched, uint expected)
    {
        var connection = Saved();
        var editor = Edit(connection);
        if (switched is { } value) editor.WarnIfNotVerified = value;

        editor.Save().Should().BeTrue(editor.Error);

        _store.GetById(connection.Id)!.AuthenticationLevel.Should().Be(expected);
    }

    [Theory]
    [InlineData("", "3389", "", "", "*hostname*")]
    [InlineData("s", "0", "", "", "*port*")]
    [InlineData("s", "70000", "", "", "*port*")]
    [InlineData("s", "3389", "1920", "", "*width and a height*")]
    [InlineData("s", "3389", "1920", "abc", "*width and a height*")]
    public void Nonsense_IsExplained_AndNotSaved(string host, string port, string width, string height, string error)
    {
        var editor = Edit(null);
        (editor.Hostname, editor.Port, editor.DisplayWidth, editor.DisplayHeight) = (host, port, width, height);

        editor.Save().Should().BeFalse();

        editor.Error.Should().Match(error);
        _store.GetAll().Should().BeEmpty();
    }

    [Fact]
    public void PasswordsThatDiffer_AreNotSaved()
    {
        var connection = Saved();
        var editor = Edit(connection);
        editor.SetPassword("one", "two");

        editor.Save().Should().BeFalse();

        editor.Error.Should().Contain("not the same");
        Login(connection).Should().BeNull();
    }

    [Fact]
    public void WhenTheFileCannotBeWritten_TheOpenConnectionStaysAsItWas()
    {
        var connection = Saved("secret");
        Directory.CreateDirectory(Path.Combine(_folder.Path, "connections.json.tmp"));
        var editor = Edit(connection);
        editor.Hostname = "changed";
        editor.RemovePasswordCommand.Execute(null);

        editor.Save().Should().BeFalse();

        editor.Error.Should().StartWith("Not saved");
        connection.Hostname.Should().Be("server");
        Login(connection).Should().NotBeNull();
    }

    // ------------------------------------------------------------------ groups

    private GroupEditorViewModel EditGroup(ConnectionGroup? group)
    {
        var editor = new GroupEditorViewModel(_store, _credentials);
        editor.Initialize(group);
        return editor;
    }

    [Fact]
    public void Group_NewUserNameOrDomain_KeepsThePassword()
    {
        var group = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Lab", SortOrder = 20 };
        _store.SaveGroup(group);
        _credentials.StoreForGroup(group.Id, "old", "LAB", "secret");
        var editor = EditGroup(group);
        editor.CredentialUsername = "new";
        editor.CredentialDomain = "OTHER";

        editor.Save().Should().BeTrue(editor.Error);

        var login = _credentials.GetForGroup(group.Id)!;
        (login.UserName, login.Domain, login.Password).Should().Be(("new", "OTHER", "secret"));
        _store.GetGroupById(group.Id)!.SortOrder.Should().Be(20, "saving does not move the group");
    }

    [Fact]
    public void Group_EmptyUserName_RemovesTheLogin()
    {
        var group = new ConnectionGroup { Id = Guid.NewGuid(), Name = "Lab" };
        _store.SaveGroup(group);
        _credentials.StoreForGroup(group.Id, "old", "LAB", "secret");
        var editor = EditGroup(group);
        editor.CredentialUsername = "";

        editor.Save().Should().BeTrue(editor.Error);

        _credentials.HasGroupCredentials(group.Id).Should().BeFalse();
    }

    [Theory]
    [InlineData("", "", "", "*name*")]
    [InlineData("Lab", "", "secret", "*username*")]
    [InlineData("Lab", "bob", "", "*password*")]
    public void Group_HalfALogin_IsExplained(string name, string user, string password, string error)
    {
        var editor = EditGroup(null);
        (editor.Name, editor.CredentialUsername) = (name, user);
        editor.SetPassword(password);

        editor.Save().Should().BeFalse();

        editor.Error.Should().Match(error);
        _store.GetGroups().Should().BeEmpty();
    }

    [Fact]
    public void Group_CannotBePutIntoItselfOrItsOwnSubgroup()
    {
        var a = new ConnectionGroup { Id = Guid.NewGuid(), Name = "a" };
        var b = new ConnectionGroup { Id = Guid.NewGuid(), Name = "b", ParentGroupId = a.Id };
        var deeper = new ConnectionGroup { Id = Guid.NewGuid(), Name = "deeper", ParentGroupId = b.Id };
        var c = new ConnectionGroup { Id = Guid.NewGuid(), Name = "c" };
        var inC = new ConnectionGroup { Id = Guid.NewGuid(), Name = "in c", ParentGroupId = c.Id };
        _store.SaveBatch([], [a, b, deeper, c, inC]);

        EditGroup(a).AvailableParentGroups.Select(g => g.Id).Should().Equal(null, c.Id, inC.Id);
    }
}
