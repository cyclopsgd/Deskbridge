using System.Net;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;

namespace Deskbridge.Tests.Services;

public sealed class StoredLoginTests
{
    private readonly ICredentialService _credentials = Substitute.For<ICredentialService>();

    private static ConnectionModel Own(string? user, string? domain = null) =>
        new() { Name = "s", Hostname = "s", Username = user, Domain = domain, CredentialMode = CredentialMode.Own };

    [Fact]
    public void Sync_NewUserName_IsWrittenNextToTheSamePassword()
    {
        var connection = Own("new", "LAB");
        _credentials.GetForConnection(connection).Returns(new NetworkCredential("old", "secret", "LAB"));

        StoredLogin.Sync(_credentials, connection);

        _credentials.Received(1).StoreForConnection(connection, "new", "LAB", "secret");
    }

    [Fact]
    public void Sync_NothingDifferent_WritesNothing()
    {
        var connection = Own("bob");
        _credentials.GetForConnection(connection).Returns(new NetworkCredential("bob", "secret"));

        StoredLogin.Sync(_credentials, connection);

        _credentials.DidNotReceiveWithAnyArgs().StoreForConnection(default!, default!, default, default!);
        _credentials.DidNotReceiveWithAnyArgs().DeleteForConnection(default!);
    }

    [Fact]
    public void Sync_SwitchedToPrompt_RemovesThePassword()
    {
        var connection = Own("bob");
        connection.CredentialMode = CredentialMode.Prompt;
        _credentials.GetForConnection(connection).Returns(new NetworkCredential("bob", "secret"), (NetworkCredential?)null);

        StoredLogin.Sync(_credentials, connection);

        _credentials.Received(1).DeleteForConnection(connection);
    }

    [Fact]
    public void FillInUserNames_CopiesNamesTheConnectionsLack()
    {
        var (without, with, unsaved, asks) = (Own(null, "OLD"), Own("alice"), Own(null), Own(null));
        asks.CredentialMode = CredentialMode.Prompt;
        foreach (var c in new[] { without, with, asks })
            _credentials.GetForConnection(c).Returns(new NetworkCredential("bob", "secret", "CORP"));
        var store = Substitute.For<IConnectionStore>();
        store.GetAll().Returns([without, with, unsaved, asks]);
        List<ConnectionModel> saved = [];
        store.SaveBatch(Arg.Do<IEnumerable<ConnectionModel>>(saved.AddRange), Arg.Any<IEnumerable<ConnectionGroup>>());

        StoredLogin.FillInUserNames(_credentials, store);

        saved.Should().ContainSingle();
        (saved[0].Id, saved[0].Username, saved[0].Domain).Should().Be((without.Id, "bob", "CORP"));
        without.Username.Should().BeNull("the connection in use only changes when saving worked");
    }

    [Theory]
    [InlineData("alice", null, true)]
    [InlineData("bob", "OTHER", true)]
    [InlineData(@"OTHER\bob", null, true)]
    [InlineData("BOB", "corp", false)]
    [InlineData("bob", null, false)]
    [InlineData(@"CORP\bob", null, false)]
    [InlineData(@"CORP\bob", "CORP", false)]
    [InlineData(@"corp\bob", "CORP", false)]
    [InlineData(null, null, false)]
    public void RemoveIfForSomebodyElse_OnlyRemovesThePasswordOfAnotherAccount(string? user, string? domain, bool removed)
    {
        var connection = Own(user, domain);
        _credentials.GetForConnection(connection).Returns(new NetworkCredential("bob", "secret", "CORP"));
        _credentials.When(c => c.DeleteForConnection(connection)).Do(_ => _credentials.GetForConnection(connection).Returns((NetworkCredential?)null));

        StoredLogin.RemoveIfForSomebodyElse(_credentials, connection);

        _credentials.Received(removed ? 1 : 0).DeleteForConnection(connection);
    }

    [Fact]
    public void Remove_WhenWindowsKeepsThePassword_Throws()
    {
        var connection = Own("bob");
        _credentials.GetForConnection(connection).Returns(new NetworkCredential("bob", "secret"));

        var act = () => StoredLogin.Remove(_credentials, connection);

        act.Should().Throw<InvalidOperationException>("the person must not be told that it is gone");
    }

    [Theory]
    [InlineData(" bob ", "", "bob", "")]
    [InlineData(@"CORP\bob", "", "bob", "CORP")]
    [InlineData("bob", @"CORP\", "bob", "CORP")]
    [InlineData(@".\bob", null, "bob", ".")]
    [InlineData("bob@corp.example", "", "bob@corp.example", "")]
    [InlineData(@"\bob", "", @"\bob", "")]
    public void Clean_UnderstandsHowPeopleTypeALogin(string username, string? domain, string expectedName, string expectedDomain)
    {
        var (name, cleanDomain) = StoredLogin.Clean(username, domain);

        name.Should().Be(expectedName);
        (cleanDomain ?? "").Should().Be(expectedDomain);
    }
}
