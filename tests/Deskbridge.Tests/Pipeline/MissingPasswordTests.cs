using System.IO;
using System.Net;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Pipeline;
using Deskbridge.Core.Pipeline.Stages;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Fakes;
using Deskbridge.Tests.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Deskbridge.Tests.Pipeline;

/// <summary>A connection without a saved password asks for one, and can remember it once it worked.</summary>
public sealed class MissingPasswordTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private readonly InMemoryCredentials _credentials = new();
    private readonly ICredentialPromptService _prompt = Substitute.For<ICredentialPromptService>();
    private readonly EventBus _bus = new();
    private readonly JsonConnectionStore _store;

    public MissingPasswordTests() => _store = new JsonConnectionStore(Path.Combine(_folder.Path, "connections.json"));
    public void Dispose() => _folder.Dispose();

    private sealed class Outcome(bool success) : IConnectionPipelineStage
    {
        public string Name => "Connect";
        public int Order => 300;
        public Task<PipelineResult> ExecuteAsync(ConnectionContext context)
        {
            context.ResolvedPassword = null;  // as the real session does once it has used it
            return Task.FromResult(new PipelineResult(success));
        }
    }

    private ConnectionModel Saved(CredentialMode mode)
    {
        var connection = new ConnectionModel { Name = "s", Hostname = "s", CredentialMode = mode };
        _store.Save(connection);
        return connection;
    }

    private async Task<PipelineResult> Connect(ConnectionModel connection, bool succeeds = true)
    {
        var pipeline = new ConnectionPipeline();
        pipeline.AddStage(new ResolveCredentialsStage(_credentials, _store, _bus, NullLogger<ResolveCredentialsStage>.Instance, _prompt));
        pipeline.AddStage(new Outcome(succeeds));
        pipeline.AddStage(new RememberLoginStage(_credentials, _store, _bus, NullLogger<RememberLoginStage>.Instance));
        return await pipeline.ConnectAsync(connection);
    }

    private void Typed(bool remember) => _prompt.PromptAsync(Arg.Any<ConnectionModel>())
        .Returns(new PromptedLogin(new NetworkCredential("bob", "secret", "LAB"), remember));

    [Theory]
    [InlineData(CredentialMode.Own)]
    [InlineData(CredentialMode.Inherit)]
    public async Task Remembered_IsSavedAfterTheSignInWorked(CredentialMode mode)
    {
        var connection = Saved(mode);
        Typed(remember: true);

        (await Connect(connection)).Success.Should().BeTrue();

        var login = _credentials.GetForConnection(connection)!;
        (login.UserName, login.Domain, login.Password).Should().Be(("bob", "LAB", "secret"));
        (_store.GetById(connection.Id)!.Username, _store.GetById(connection.Id)!.Domain).Should().Be(("bob", "LAB"));

        _prompt.ClearReceivedCalls();
        (await Connect(_store.GetById(connection.Id)!)).Success.Should().BeTrue();
        await _prompt.DidNotReceiveWithAnyArgs().PromptAsync(default!);
    }

    [Theory]
    [InlineData("alice", "alice")]
    [InlineData(null, "bob")]
    public async Task Inherit_WithNothingToInherit_UsesTheConnectionsOwnLogin(string? user, string expected)
    {
        var connection = Saved(CredentialMode.Inherit);
        connection.Username = user;
        _credentials.StoreForConnection(connection, "bob", "LAB", "secret");
        var ctx = new ConnectionContext { Connection = connection };

        await new ResolveCredentialsStage(_credentials, _store, _bus, NullLogger<ResolveCredentialsStage>.Instance, _prompt).ExecuteAsync(ctx);

        (ctx.Connection.Username, ctx.ResolvedPassword).Should().Be((expected, "secret"));
        await _prompt.DidNotReceiveWithAnyArgs().PromptAsync(default!);
    }

    [Fact]
    public async Task ASignInThatFailed_IsNotRemembered()
    {
        var connection = Saved(CredentialMode.Own);
        Typed(remember: true);

        (await Connect(connection, succeeds: false)).Success.Should().BeFalse();

        _credentials.GetForConnection(connection).Should().BeNull();
    }

    [Theory]
    [InlineData(CredentialMode.Own, false)]
    [InlineData(CredentialMode.Prompt, true)]
    public async Task NotAskedToRemember_OrSetToAlwaysAsk_SavesNothing(CredentialMode mode, bool remember)
    {
        var connection = Saved(mode);
        Typed(remember);

        (await Connect(connection)).Success.Should().BeTrue();

        _credentials.GetForConnection(connection).Should().BeNull();
        _store.GetById(connection.Id)!.Username.Should().BeNull("the connection in the list is not this session's");
    }

    [Fact]
    public async Task Cancelled_OpensNothing()
    {
        var connection = Saved(CredentialMode.Own);
        _prompt.PromptAsync(Arg.Any<ConnectionModel>()).Returns((PromptedLogin?)null);

        var result = await Connect(connection);

        result.Success.Should().BeFalse();
        result.NeedsUser.Should().BeTrue();
    }
}
