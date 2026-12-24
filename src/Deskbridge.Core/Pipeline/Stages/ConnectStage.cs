using System.Runtime.InteropServices;
using Deskbridge.Core.Events;
using Deskbridge.Core.Exceptions;
using Deskbridge.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Deskbridge.Core.Pipeline.Stages;

/// <summary>
/// Awaits <see cref="IProtocolHost.ConnectAsync"/>. The timeout (default 30s) covers the wait for
/// the server to answer; it stops applying once <see cref="IProtocolHost.ServerResponded"/> fires.
/// Publishes <see cref="ConnectionEstablishedEvent"/> on success or
/// <see cref="ConnectionFailedEvent"/> on <see cref="RdpConnectFailedException"/> /
/// <see cref="TimeoutException"/> / <see cref="COMException"/>.
///
/// <para>Logging discipline: COM exceptions log <c>ex.GetType().Name</c> + <c>ex.HResult:X8</c>
/// only — never <c>ex.Message</c> or <c>ex.ToString()</c> (T-04-EXC).</para>
/// </summary>
public sealed class ConnectStage : IConnectionPipelineStage
{
    private readonly IEventBus _bus;
    private readonly ILogger<ConnectStage> _logger;
    private readonly TimeSpan _timeout;

    public ConnectStage(IEventBus bus, ILogger<ConnectStage> logger, TimeSpan? connectTimeout = null)
    {
        _bus = bus;
        _logger = logger;
        _timeout = connectTimeout ?? TimeSpan.FromSeconds(30);
    }

    public string Name => "Connect";
    public int Order => 300;

    public async Task<PipelineResult> ExecuteAsync(ConnectionContext ctx)
    {
        if (ctx.Host is null)
        {
            return new PipelineResult(false, "Host not created — CreateHostStage must run first.");
        }

        var host = ctx.Host;

        // Two separate ways to stop waiting: the caller cancelled (tab closed, retry stopped),
        // or the server never answered. The second one is switched off as soon as the server
        // responds, because from then on the time belongs to whoever is signing in.
        using var timeout = new CancellationTokenSource(_timeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken, timeout.Token);
        EventHandler onServerResponded = (_, _) => timeout.CancelAfter(Timeout.InfiniteTimeSpan);
        host.ServerResponded += onServerResponded;

        try
        {
            // Plain await — continuations stay on STA per D-11 (WPF DispatcherSynchronizationContext).
            var connectTask = host.ConnectAsync(ctx);
            var finished = await Task.WhenAny(connectTask, Task.Delay(Timeout.Infinite, stop.Token));
            if (finished != connectTask)
            {
                // [CITED: audit C1 follow-up] Observe the abandoned connect task. The
                // disconnect-before-dispose cleanup faults this task AFTER we abandon it here;
                // without a continuation that fault surfaces as an UnobservedTaskException and a
                // misleading CrashHandler log on every connect-timeout cleanup.
                // Type name only (T-04-EXC).
                _ = connectTask.ContinueWith(
                    t => _logger.LogDebug(
                        "Abandoned connect task faulted: {ExceptionType}",
                        t.Exception?.GetBaseException().GetType().Name),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);

                if (ctx.CancellationToken.IsCancellationRequested)
                {
                    return Cancelled(ctx);
                }

                _logger.LogWarning(
                    "Connect to {Hostname} timed out after {Seconds}s", ctx.Connection.Hostname, _timeout.TotalSeconds);
                var reason = $"No answer from the server after {_timeout.TotalSeconds:0} seconds";
                return Fail(ctx, host, reason, new TimeoutException($"RDP connect exceeded {_timeout.TotalSeconds}s timeout."));
            }

            if (connectTask.IsCanceled)
            {
                // The host was closed while it was still connecting. Whoever closed it owns the
                // clean-up, and closing a tab is not a failure worth announcing.
                return Cancelled(ctx);
            }

            await connectTask;  // Propagate exception if any

            _bus.Publish(new ConnectionEstablishedEvent(ctx.Connection, host));
            return new PipelineResult(true);
        }
        catch (RdpConnectFailedException ex)
        {
            // HumanReason is sanitized classifier output (see DisconnectReasonClassifier) —
            // safe to log alongside the raw discReason. No credential material leaks.
            _logger.LogWarning(
                "Connect failed for {Hostname}: RdpConnectFailedException discReason={DiscReason} reason={Reason}",
                ctx.Connection.Hostname, ex.DiscReason, ex.HumanReason);
            return Fail(ctx, host, ex.HumanReason, ex);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidCastException)
        {
            _logger.LogWarning(
                "Connect failed for {Hostname}: {ExceptionType} HResult={HResult:X8}",
                ctx.Connection.Hostname, ex.GetType().Name, ex.HResult);
            // InvalidOperationException covers AxHost.InvalidActiveXStateException and
            // ObjectDisposedException. Handled here rather than in the coordinator's fallback
            // because only this stage knows WHICH host failed.
            return Fail(ctx, host, $"{ex.GetType().Name} (HResult 0x{ex.HResult:X8})", ex);
        }
        finally
        {
            host.ServerResponded -= onServerResponded;
        }
    }

    private PipelineResult Cancelled(ConnectionContext ctx)
    {
        _logger.LogInformation("Connect to {Hostname} was cancelled", ctx.Connection.Hostname);
        return new PipelineResult(false, "Cancelled");
    }

    private PipelineResult Fail(ConnectionContext ctx, IProtocolHost host, string reason, Exception ex)
    {
        _bus.Publish(new ConnectionFailedEvent(ctx.Connection, reason, ex, host)
        {
            IsReconnectAttempt = ctx.IsReconnect,
        });
        return new PipelineResult(false, reason);
    }
}
