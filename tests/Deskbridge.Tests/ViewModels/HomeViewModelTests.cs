using System.Globalization;
using System.IO;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Logging;
using Deskbridge.ViewModels;

namespace Deskbridge.Tests.ViewModels;

public sealed class HomeViewModelTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private readonly EventBus _bus = new();
    private readonly ITabHostManager _tabs = Substitute.For<ITabHostManager>();
    private readonly JsonConnectionStore _store;
    private readonly List<ConnectionModel> _requested = [];
    private readonly HomeViewModel _sut;

    public HomeViewModelTests()
    {
        _store = new JsonConnectionStore(Path.Combine(_folder.Path, "connections.json"));
        _sut = new HomeViewModel(_store, _tabs, _bus);
        _bus.Subscribe<ConnectionRequestedEvent>(this, e => _requested.Add(e.Connection));
    }

    public void Dispose() => _folder.Dispose();

    private ConnectionModel Save(string name, string hostname, int? usedHoursAgo = null, int port = 3389)
    {
        var connection = new ConnectionModel
        {
            Name = name,
            Hostname = hostname,
            Port = port,
            LastUsedAt = usedHoursAgo is { } hours ? DateTime.UtcNow.AddHours(-hours) : null,
        };
        _store.Save(connection);
        return connection;
    }

    private IEnumerable<string> Matches => _sut.Matches.Select(m => m.Name);

    // ------------------------------------------------------------------ recent

    [Fact]
    public void Recent_HasWhatWasUsed_LastFirst()
    {
        Save("old", "old.example", usedHoursAgo: 50);
        Save("never", "never.example");
        Save("new", "new.example", usedHoursAgo: 1);

        _sut.Refresh();

        _sut.Recent.Select(r => r.Name).Should().Equal("new", "old");
        (_sut.HasNoConnections, _sut.ShowNothingUsedYet).Should().Be((false, false));
    }

    [Fact]
    public void Recent_IsEmptyAtFirst_AndThePageSaysWhy()
    {
        _sut.Refresh();
        _sut.HasNoConnections.Should().BeTrue();

        Save("never", "never.example");
        _sut.Refresh();
        (_sut.HasNoConnections, _sut.ShowNothingUsedYet).Should().Be((false, true));
    }

    [Fact]
    public void AnOpenConnection_SaysSo_AndGoesToItsTab()
    {
        var open = Save("dc", "dc.example", usedHoursAgo: 1);
        _tabs.TryGetExistingTab(open.Id, out Arg.Any<IProtocolHost?>()!).Returns(true);
        _sut.Refresh();
        _sut.Recent.Single().When.Should().Be("Open now");

        _sut.OpenCommand.Execute(_sut.Recent.Single());

        _tabs.Received(1).SwitchTo(open.Id);
        _requested.Should().BeEmpty();
    }

    [Fact]
    public void AConnectionDeletedSinceThePageWasFilled_IsNotOpened()
    {
        var gone = Save("dc", "dc.example", usedHoursAgo: 1);
        _sut.Refresh();
        var card = _sut.Recent.Single();
        _store.Delete(gone.Id);

        _sut.OpenCommand.Execute(card);

        _requested.Should().BeEmpty();
        _sut.Recent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("2026-12-24 09:15", "Today, 09:15")]
    [InlineData("2026-12-23 16:20", "Yesterday, 16:20")]
    [InlineData("2026-12-20 16:20", "Sunday")]
    [InlineData("2026-12-17 16:20", "17 December")]
    [InlineData("2025-05-03 16:20", "3 May 2025")]
    public void When_IsWrittenTheWayPeopleSayIt(string used, string expected)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-GB");
        try
        {
            HomeItem.Describe(DateTime.Parse(used, CultureInfo.InvariantCulture), new DateTime(2026, 12, 24, 18, 0, 0))
                .Should().Be(expected);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    // ------------------------------------------------------------------ the box

    [Fact]
    public void AName_FindsTheConnection_AndEnterOpensIt()
    {
        var dc = Save("DC-01", "dc01.example");
        Save("SQL", "sql.example");

        _sut.Text = "dc";
        _sut.ConnectCommand.Execute(null);

        Matches.Should().Equal("DC-01", "Connect to dc");
        _requested.Should().ContainSingle().Which.Id.Should().Be(dc.Id);
    }

    [Fact]
    public void TheExactName_ComesFirst()
    {
        Save("web-01", "a.example");
        Save("web-012", "b.example");
        Save("web", "c.example");

        _sut.Text = "WEB";

        Matches.First().Should().Be("web");
        Matches.Should().NotContain("Connect to WEB", "it is in the list");
    }

    [Fact]
    public void AWholeAddress_NeverOpensAnotherComputer()
    {
        Save("other", "10.0.0.50");

        _sut.Text = "10.0.0.5";
        _sut.ConnectCommand.Execute(null);

        Matches.First().Should().Be("Connect to 10.0.0.5");
        _requested.Should().ContainSingle().Which.Hostname.Should().Be("10.0.0.5");
    }

    [Fact]
    public void AnAddressThatIsInTheList_OpensThatConnection()
    {
        var saved = Save("printer", "10.0.0.5");
        Save("other port", "10.0.0.5", port: 3390);

        _sut.Text = "10.0.0.5";

        Matches.First().Should().Be("printer");
        _sut.ConnectCommand.Execute(null);
        _requested.Single().Id.Should().Be(saved.Id);
    }

    [Fact]
    public void ANewAddress_AsksForTheLogin_AndIsNotSaved()
    {
        _sut.Text = "server.example:3390";
        _sut.ConnectCommand.Execute(null);

        var connection = _requested.Should().ContainSingle().Subject;
        (connection.Hostname, connection.Port, connection.CredentialMode).Should().Be(("server.example", 3390, CredentialMode.Prompt));
        _store.GetAll().Should().BeEmpty();
    }

    [Fact]
    public void TextThatIsNothing_SaysSo_AndEnterDoesNothing()
    {
        Save("dc", "dc.example");

        _sut.Text = "two words";
        _sut.ConnectCommand.Execute(null);

        (_sut.HasNoMatches, _sut.Selected).Should().Be((true, null));
        _requested.Should().BeEmpty();

        _sut.Text = "";
        (_sut.HasNoMatches, _sut.IsSearching).Should().Be((false, false));
    }

    [Fact]
    public void TheArrowKeys_StopAtBothEnds()
    {
        Save("web-01", "a.example");
        Save("web-02", "b.example");
        _sut.Text = "web";
        _sut.Matches.Should().HaveCount(3);

        _sut.MoveSelection(-1);
        _sut.Selected.Should().Be(_sut.Matches[0]);
        for (var i = 0; i < 5; i++) _sut.MoveSelection(1);
        _sut.Selected.Should().Be(_sut.Matches[2]);
    }
}
