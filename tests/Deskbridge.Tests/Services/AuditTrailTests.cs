using System.IO;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Fakes;
using Deskbridge.Tests.Logging;

namespace Deskbridge.Tests.Services;

/// <summary>Every event that docs/security-model.md promises ends up in the audit log.</summary>
public sealed class AuditTrailTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private readonly EventBus _bus = new();
    private readonly List<AuditRecord> _log = [];
    private readonly IAuditLogger _logger = Substitute.For<IAuditLogger>();
    private readonly AuditTrail _trail;
    private readonly ConnectionModel _server = new() { Name = "s", Hostname = "s", CredentialMode = CredentialMode.Own };

    public AuditTrailTests()
    {
        _logger.When(l => l.LogAsync(Arg.Any<AuditRecord>(), Arg.Any<CancellationToken>())).Do(c => _log.Add(c.Arg<AuditRecord>()));
        _trail = new AuditTrail(_logger, _bus);
    }

    public void Dispose() => _folder.Dispose();

    private async Task<IEnumerable<string>> Logged()
    {
        await _trail.FlushAsync(TimeSpan.FromSeconds(5));
        return _log.Select(r => r.Type);
    }

    private AuditedConnectionStore Store() =>
        new(new JsonConnectionStore(Path.Combine(_folder.Path, "connections.json")), _trail);

    [Fact]
    public async Task Sessions_AreLogged_AndAReconnectIsNotASecondConnect()
    {
        var host = Substitute.For<IProtocolHost>();
        _bus.Publish(new ConnectionEstablishedEvent(_server, host));
        _bus.Publish(new ReconnectingEvent(_server, 1, TimeSpan.Zero));
        _bus.Publish(new ConnectionFailedEvent(_server, "attempt 1", null) { IsReconnectAttempt = true });
        _bus.Publish(new ConnectionEstablishedEvent(_server, host));
        _bus.Publish(new ConnectionClosedEvent(_server, DisconnectReason.UserInitiated));
        _bus.Publish(new ConnectionFailedEvent(_server, "wrong password", new InvalidOperationException("secret detail")));

        (await Logged()).Should().Equal("Connected", "Reconnected", "Disconnected", "FailedConnect");
        _log.Should().OnlyContain(r => r.ConnectionId == _server.Id);
        _log[^1].Outcome.Should().Be("fail");
        _log[^1].ErrorCode.Should().Be("InvalidOperationException", "the message can hold details of the session");
    }

    [Fact]
    public async Task AReconnectThatWasGivenUp_DoesNotMakeTheNextConnectOne()
    {
        _bus.Publish(new ReconnectingEvent(_server, 1, TimeSpan.Zero));
        _bus.Publish(new ConnectionClosedEvent(_server, DisconnectReason.UserInitiated));
        _bus.Publish(new ConnectionEstablishedEvent(_server, Substitute.For<IProtocolHost>()));

        (await Logged()).Should().Equal("Disconnected", "Connected");
    }

    [Fact]
    public async Task Connections_CreateEditDelete()
    {
        var store = Store();
        store.Save(_server);
        var edited = _server.Clone();
        edited.Port = 3390;
        store.Save(edited);
        store.Delete(_server.Id);
        store.Delete(_server.Id);

        (await Logged()).Should().Equal("ConnectionCreated", "ConnectionEdited", "ConnectionDeleted");
    }

    [Fact]
    public async Task ReorderingAndOpening_AreNoEdits()
    {
        var store = Store();
        store.Save(_server);
        _log.Clear();
        var moved = _server.Clone();
        moved.SortOrder = 20;
        store.SaveBatch([moved], []);
        store.RecordLastUsed(_server.Id, DateTime.UtcNow);

        (await Logged()).Should().BeEmpty();
    }

    [Fact]
    public async Task DeletingAGroup_LogsEveryConnectionInIt()
    {
        var store = Store();
        var other = new ConnectionModel { Name = "o", Hostname = "o" };
        store.SaveBatch([_server, other], []);
        store.DeleteBatch([_server.Id, other.Id, Guid.NewGuid()], []);

        (await Logged()).Should().Equal("ConnectionDeleted", "ConnectionDeleted");
    }

    [Fact]
    public async Task AFailedSave_IsNotLoggedAsAnEdit()
    {
        var inner = Substitute.For<IConnectionStore>();
        inner.When(s => s.Save(Arg.Any<ConnectionModel>())).Do(_ => throw new IOException("disk full"));
        var store = new AuditedConnectionStore(inner, _trail);

        var act = () => store.Save(_server);

        act.Should().Throw<IOException>();
        (await Logged()).Should().BeEmpty();
    }

    [Fact]
    public async Task Passwords_AreLoggedWithoutThePassword()
    {
        var group = Guid.NewGuid();
        var inner = new InMemoryCredentials();
        var credentials = new AuditedCredentialService(inner, _trail);
        credentials.StoreForConnection(_server, "bob", "LAB", "hunter2");
        credentials.StoreForGroup(group, "svc", "LAB", "hunter2");
        credentials.DeleteForConnection(_server);
        credentials.DeleteForConnection(_server);
        credentials.DeleteForGroup(group);
        inner.GetForConnection(_server).Should().BeNull();
        inner.GetForGroup(group).Should().BeNull();

        (await Logged()).Should().Equal("CredentialStored", "CredentialStored", "CredentialDeleted", "CredentialDeleted");
        _log.Select(r => r.ConnectionId).Should().Equal(_server.Id, group, _server.Id, group);
        string.Join("", _log).Should().NotContain("hunter2");
    }

    [Fact]
    public async Task TheAppPassword_SetChangedAndRemoved()
    {
        var inner = Substitute.For<IMasterPasswordService>();
        inner.IsMasterPasswordSet().Returns(true);
        var service = new AuditedMasterPasswordService(inner, _trail);
        service.SetMasterPassword("one", "password");
        service.DeleteAuthFile();

        (await Logged()).Should().Equal("MasterPasswordChanged", "MasterPasswordChanged");
        _log[1].ErrorCode.Should().Be("Removed");
        inner.Received(1).SetMasterPassword("one", "password");
        inner.Received(1).DeleteAuthFile();
    }

    [Fact]
    public async Task ALogThatCannotBeWritten_StopsNothing()
    {
        _logger.LogAsync(Arg.Any<AuditRecord>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(new IOException("disk full")));
        var act = async () =>
        {
            _trail.Record(AuditAction.AppLocked);
            await _trail.FlushAsync(TimeSpan.FromSeconds(5));
        };
        await act.Should().NotThrowAsync();
    }
}
