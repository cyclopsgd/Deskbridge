using System.Windows.Threading;
using Deskbridge.Core.Events;
using Deskbridge.Core.Exceptions;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Pipeline;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

namespace Deskbridge.Tests.Coordinator;

/// <summary>What happens to a session that drops, with the real event bus and the real retry loop.</summary>
[Collection("RDP-STA")]
public sealed class ReconnectTests
{
    private const int NetworkLost = 516;
    private const int WrongPassword = 2055;
    private const int SignedOutExtended = 12;

    private sealed class Scene : IDisposable
    {
        private TaskCompletionSource _tick = new();
        public EventBus Bus { get; } = new();
        public IConnectionPipeline Pipeline { get; } = Substitute.For<IConnectionPipeline>();
        public ConnectionCoordinator Coordinator { get; }
        public List<ReconnectOverlayHandle> Overlays { get; } = [];
        public List<string> Log { get; } = [];
        public int Waiting { get; private set; }

        public Scene()
        {
            Coordinator = new ConnectionCoordinator(
                Bus, Pipeline, Substitute.For<IDisconnectPipeline>(), NullLogger<ConnectionCoordinator>.Instance,
                Dispatcher.CurrentDispatcher, new RdpReconnectCoordinator(async (_, ct) =>
                {
                    Waiting++;
                    await _tick.Task.WaitAsync(ct);
                }));
            Coordinator.ReconnectOverlayRequested += (_, r) =>
            {
                Overlays.Add(r.Handle);
                r.Handle.SwitchToManual = () => Log.Add("ask");
                r.Handle.Close = () => Log.Add("overlay closed");
            };
            Coordinator.SessionEnded += (_, _) => Log.Add("session ended");
            Bus.Subscribe<ConnectionClosedEvent>(this, _ => Log.Add("tab closed"));
        }

        public IProtocolHost Open(ConnectionModel model)
        {
            var host = Substitute.For<IProtocolHost>();
            host.ConnectionId.Returns(model.Id);
            Bus.Publish(new HostCreatedEvent(model, host));
            Bus.Publish(new ConnectionEstablishedEvent(model, host));
            return host;
        }

        public void Answers(ConnectionModel model, params PipelineResult[] results) =>
            Pipeline.ReconnectAsync(model, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(results[0], results[1..]);

        public int Attempts(ConnectionModel model) =>
            Pipeline.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "ReconnectAsync" && c.GetArguments()[0] == model);

        /// <summary>Lets the time until the next attempt pass.</summary>
        public void Tick()
        {
            var tick = _tick;
            _tick = new TaskCompletionSource();
            tick.SetResult();
            Settle();
        }

        public void Settle()
        {
            for (var i = 0; i < 5; i++) Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }

        public void Dispose() => Coordinator.Dispose();
    }

    private static ConnectionModel Server(string name = "s") => new() { Name = name, Hostname = name };

    private static void Run(Action<Scene> test) => StaRunner.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var scene = new Scene();
        test(scene);
    });

    [Fact]
    public void ALostNetwork_IsRetriedUntilItWorks_AndTheOverlayGoes() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        s.Answers(server, new PipelineResult(false, "no route"), new PipelineResult(true));

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        s.Attempts(server).Should().Be(0, "the first attempt waits a moment");
        s.Tick();
        s.Attempts(server).Should().Be(1);
        s.Log.Should().BeEmpty();
        s.Tick();

        s.Attempts(server).Should().Be(2);
        s.Overlays.Should().ContainSingle();
        s.Log.Should().Equal("overlay closed");
        s.Tick();
        s.Attempts(server).Should().Be(2);
    });

    [Fact]
    public void ClosingTheTab_StopsTheRetries() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        s.Answers(server, new PipelineResult(false));
        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();

        s.Coordinator.CancelReconnect(server.Id);
        s.Log.Should().Equal("overlay closed");
        s.Tick();
        s.Tick();

        s.Attempts(server).Should().Be(0);
        s.Waiting.Should().Be(1);
    });

    [Fact]
    public void ClosingOneTab_LeavesTheOtherReconnecting() => Run(s =>
    {
        var (one, two) = (Server("one"), Server("two"));
        var (hostOne, hostTwo) = (s.Open(one), s.Open(two));
        s.Answers(one, new PipelineResult(false));
        s.Answers(two, new PipelineResult(true));
        s.Coordinator.OnDisconnectedAfterConnect(hostOne, NetworkLost);
        s.Coordinator.OnDisconnectedAfterConnect(hostTwo, NetworkLost);
        s.Settle();

        s.Coordinator.CancelReconnect(one.Id);
        s.Tick();

        s.Attempts(one).Should().Be(0);
        s.Attempts(two).Should().Be(1);
    });

    [Fact]
    public void AWrongPassword_IsNeverRetriedAutomatically() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);

        s.Coordinator.OnDisconnectedAfterConnect(host, WrongPassword);
        s.Settle();
        s.Tick();

        s.Attempts(server).Should().Be(0, "every try counts towards locking the account");
        s.Log.Should().Equal("ask");
    });

    [Fact]
    public void ARetryThatIsRefused_StopsTheOthers() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        s.Pipeline.ReconnectAsync(server, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            s.Bus.Publish(new ConnectionFailedEvent(server, "Wrong password", new RdpConnectFailedException(WrongPassword, "refused"))
            {
                IsReconnectAttempt = true,
            });
            return new PipelineResult(false, "Wrong password");
        });

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        s.Tick();
        s.Tick();

        s.Attempts(server).Should().Be(1);
        s.Log.Should().Equal("ask");
        s.Overlays[0].ManualReason.Should().Be("Wrong password");
    });

    [Fact]
    public void ARetryRefusedForAReasonOnlyTheExtendedCodeTells_StopsTheOthers() => Run(s =>
    {
        const int replacedByOther = 5;
        var server = Server();
        var host = s.Open(server);
        s.Pipeline.ReconnectAsync(server, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            s.Bus.Publish(new ConnectionFailedEvent(server, "replaced", new RdpConnectFailedException(3, "replaced", replacedByOther))
            {
                IsReconnectAttempt = true,
            });
            return new PipelineResult(false, "replaced");
        });

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        s.Tick();
        s.Tick();

        s.Attempts(server).Should().Be(1);
    });

    [Fact]
    public void ASessionThatComesBackAndDropsAtOnce_IsNotTriedForever() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        s.Pipeline.ReconnectAsync(server, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            host = s.Open(server);
            return new PipelineResult(true);
        });

        for (var i = 0; i < 30; i++)
        {
            s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
            s.Settle();
            s.Tick();
        }

        s.Attempts(server).Should().Be(RdpReconnectCoordinator.MaxAttempts);
        s.Log[^1].Should().Be("ask");
    });

    [Fact]
    public void ASessionThatDropsWhileTheRetryIsStillFinishing_IsNotTriedForeverEither() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        s.Pipeline.ReconnectAsync(server, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            s.Coordinator.OnDisconnectedAfterConnect(s.Open(server), NetworkLost);
            return new PipelineResult(true);
        });

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        for (var i = 0; i < 30; i++) s.Tick();

        s.Attempts(server).Should().Be(RdpReconnectCoordinator.MaxAttempts);
        s.Overlays[^1].ManualReason.Should().Contain("keeps dropping");
    });

    [Fact]
    public void AfterALongOutage_ASecondDropGetsNearlyAllAttemptsAgain() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        var attempts = 0;
        s.Pipeline.ReconnectAsync(server, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (++attempts != 18) return new PipelineResult(false, "no route");
            host = s.Open(server);
            return new PipelineResult(true);
        });

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        for (var i = 0; i < 18; i++) s.Tick();
        attempts.Should().Be(18);

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        for (var i = 0; i < 30; i++) s.Tick();

        attempts.Should().Be(18 + RdpReconnectCoordinator.MaxAttempts - 1);
    });

    [Fact]
    public void AfterAFailedRetry_TheNextOneIsNotTakenForADuplicate() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        List<IProtocolHost> hosts = [];
        List<HostCreatedEvent> created = [];
        s.Pipeline.ReconnectAsync(server, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var next = Substitute.For<IProtocolHost>();
            next.ConnectionId.Returns(server.Id);
            hosts.Add(next);
            created.Add(new HostCreatedEvent(server, next));
            s.Bus.Publish(created[^1]);
            if (hosts.Count == 1)
                s.Bus.Publish(new ConnectionFailedEvent(server, "no route", null) { IsReconnectAttempt = true, Host = next });
            return new PipelineResult(hosts.Count > 1);
        });

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        s.Tick();
        hosts[0].Received().Dispose();
        s.Tick();

        created.Should().HaveCount(2).And.OnlyContain(e => !e.Rejected);
        s.Coordinator.ActiveHost.Should().BeSameAs(hosts[1]);
        hosts[1].DidNotReceive().Dispose();
    });

    [Fact]
    public void TheReasonOfAFailedAttempt_IsShownWhenThePersonHasToDecide() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        s.Answers(server, new PipelineResult(false, "Sign-in needed") { NeedsUser = true });

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        s.Tick();

        s.Overlays[0].ManualReason.Should().Be("Sign-in needed");
    });

    [Fact]
    public void TwoTabsOnOneServerThatThrowEachOtherOut_AreNotRetried() => Run(s =>
    {
        const int endedByServer = 3;
        var (one, two) = (Server("srv"), Server("SRV"));
        var host = s.Open(one);
        s.Open(two);

        s.Coordinator.OnDisconnectedAfterConnect(host, endedByServer);
        s.Settle();
        s.Tick();

        s.Attempts(one).Should().Be(0);
        s.Overlays[0].ManualReason.Should().Contain("same server");
    });

    [Fact]
    public void WhenEveryAttemptFails_TheLastReasonIsShown_AndNoTabIsClosed() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        List<IProtocolHost> hosts = [];
        s.Pipeline.ReconnectAsync(server, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var next = Substitute.For<IProtocolHost>();
            next.ConnectionId.Returns(server.Id);
            hosts.Add(next);
            s.Bus.Publish(new HostCreatedEvent(server, next));
            s.Bus.Publish(new ConnectionFailedEvent(server, "no route", null) { IsReconnectAttempt = true, Host = next });
            return new PipelineResult(false, "failed");
        });

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        for (var i = 0; i < 25; i++) s.Tick();

        hosts.Should().HaveCount(RdpReconnectCoordinator.MaxAttempts);
        foreach (var each in hosts) each.Received().Dispose();
        s.Overlays[0].ManualReason.Should().Contain("no route");
        s.Log.Should().NotContain("tab closed");
    });

    [Fact]
    public void ASecondSessionForOneConnection_IsRejected() => Run(s =>
    {
        var server = Server();
        var first = s.Open(server);
        var second = new HostCreatedEvent(server, Substitute.For<IProtocolHost>());

        s.Bus.Publish(second);

        second.Rejected.Should().BeTrue("the tab must not adopt a session that is being thrown away");
        second.Host.Received(1).Dispose();
        s.Coordinator.ActiveHost.Should().BeSameAs(first);
    });

    [Fact]
    public void ClosingTheApp_LetsTheSessionsSignOffBeforeTheyGo() => Run(s =>
    {
        var host = s.Open(Server());
        var connected = true;
        host.IsConnected.Returns(_ => connected);
        host.DisconnectAsync().Returns(_ =>
        {
            Dispatcher.CurrentDispatcher.BeginInvoke(() => connected = false);
            return Task.CompletedTask;
        });
        var signedOffFirst = false;
        host.When(h => h.Dispose()).Do(_ => signedOffFirst = !connected);

        s.Coordinator.Dispose();

        signedOffFirst.Should().BeTrue();
    });

    [Fact]
    public void ARetryThatNeedsAPassword_WaitsForThePerson() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        s.Answers(server, new PipelineResult(false, "Sign-in needed") { NeedsUser = true }, new PipelineResult(true));

        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();
        s.Tick();
        s.Tick();
        s.Attempts(server).Should().Be(1);
        s.Log.Should().Equal("ask");

        s.Overlays[0].RaiseManualReconnect();
        s.Settle();

        s.Pipeline.Received(1).ReconnectAsync(server, true, Arg.Any<CancellationToken>());
        s.Log.Should().Equal("ask", "overlay closed");
    });

    [Fact]
    public void SigningOutInsideTheSession_ClosesTheTab() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);

        host.LastExtendedDisconnectReason.Returns(SignedOutExtended);
        s.Coordinator.OnDisconnectedAfterConnect(host, 0);
        s.Settle();

        s.Overlays.Should().BeEmpty();
        s.Log.Should().Equal("tab closed");
        host.Received(1).Dispose();
    });

    [Fact]
    public void CancelOnTheOverlay_ClosesTheTab_AndTryingAgainLaterWorks() => Run(s =>
    {
        var server = Server();
        var host = s.Open(server);
        s.Coordinator.OnDisconnectedAfterConnect(host, NetworkLost);
        s.Settle();

        s.Overlays[0].RaiseCancel();
        s.Settle();
        s.Log.Should().Equal("overlay closed", "session ended", "tab closed");

        s.Bus.Publish(new ConnectionRequestedEvent(server));
        s.Pipeline.Received(1).ConnectAsync(server);
    });

    [Fact]
    public void AnOldSessionReportingLate_DoesNotDisturbTheNewOne() => Run(s =>
    {
        var server = Server();
        var old = s.Open(server);
        s.Coordinator.ReleaseHost(server.Id);
        var current = s.Open(server);

        s.Coordinator.OnDisconnectedAfterConnect(old, NetworkLost);
        s.Bus.Publish(new ConnectionClosedEvent(server, DisconnectReason.UserInitiated, old));
        s.Settle();

        s.Overlays.Should().BeEmpty();
        s.Coordinator.ActiveHost.Should().BeSameAs(current);
    });

    [Fact]
    public void ADoubleClick_ConnectsOnce() => Run(s =>
    {
        var server = Server();
        s.Pipeline.ConnectAsync(server).Returns(new TaskCompletionSource<PipelineResult>().Task);

        s.Bus.Publish(new ConnectionRequestedEvent(server));
        s.Bus.Publish(new ConnectionRequestedEvent(server));

        s.Pipeline.Received(1).ConnectAsync(server);
    });
}
