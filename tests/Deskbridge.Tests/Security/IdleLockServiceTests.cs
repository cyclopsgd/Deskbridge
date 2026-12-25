using System.Windows.Controls;
using System.Windows.Forms.Integration;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Settings;
using Deskbridge.Services;
using Deskbridge.Tests.Fixtures;

namespace Deskbridge.Tests.Security;

/// <summary>
/// Phase 6 Plan 06-04 (SEC-03, Pattern 8, Pitfall 6) behavioural tests for
/// <see cref="IdleLockService"/>. All tests run on STA threads because
/// <see cref="System.Windows.Threading.DispatcherTimer"/> +
/// <see cref="System.Windows.Input.InputManager"/> + <see cref="WindowsFormsHost"/>
/// all require a pumped WPF dispatcher + STA apartment.
/// </summary>
[Collection("RDP-STA")]
public sealed class IdleLockServiceTests
{
    private readonly StaCollectionFixture _fixture;
    public IdleLockServiceTests(StaCollectionFixture fixture) => _fixture = fixture;

    // --------------------------------------------------------------------
    // Test 1 — Timer ticks → publishes AppLockedEvent(Timeout)
    // --------------------------------------------------------------------
    [Fact]
    public void OnTick_PublishesAppLockedEventWithTimeoutReason()
    {
        _ = _fixture;
        StaRunner.Run(() =>
        {
            var bus = Substitute.For<IEventBus>();
            using var svc = new IdleLockService(bus, SecuritySettingsRecord.Default);

            // Drive the timer to a very short interval + wait for Tick.
            svc.SetIntervalForTesting(TimeSpan.FromMilliseconds(50));

            PumpDispatcherFor(TimeSpan.FromMilliseconds(250));

            bus.Received(1).Publish(Arg.Is<AppLockedEvent>(e => e.Reason == LockReason.Timeout));
        });
    }

    // --------------------------------------------------------------------
    // Test 2 — Input from non-WFH source resets the timer (Stop + Start).
    //          We observe via HandleInputFromSource return value.
    // --------------------------------------------------------------------
    [Fact]
    public void HandleInputFromSource_NonWfh_ReturnsTrue_AndRestartsTimer()
    {
        _ = _fixture;
        StaRunner.Run(() =>
        {
            var bus = Substitute.For<IEventBus>();
            using var svc = new IdleLockService(bus, SecuritySettingsRecord.Default);

            var button = new System.Windows.Controls.Button();  // not inside a WindowsFormsHost

            var reset = svc.HandleInputFromSource(button);

            reset.Should().BeTrue();
            svc.IsTimerRunning.Should().BeTrue("timer restarts on every non-WFH input");
        });
    }

    // --------------------------------------------------------------------
    // Test 3 — Input from WFH-child source does NOT reset the timer.
    //          D-14 + Pitfall 6: typing into the RDP session is NOT
    //          Deskbridge activity.
    // --------------------------------------------------------------------
    [Fact]
    public void HandleInputFromSource_WfhChild_ReturnsFalse_DoesNotReset()
    {
        _ = _fixture;
        StaRunner.Run(() =>
        {
            var bus = Substitute.For<IEventBus>();
            using var svc = new IdleLockService(bus, SecuritySettingsRecord.Default);

            // A WindowsFormsHost with a child element underneath. FindAncestor<T>
            // walks the visual tree; we force the Parent by parenting under a
            // Grid that contains the WFH. The WFH's Child is a WinForms Control;
            // we use the WFH itself as the source — it IS-A WindowsFormsHost so
            // FindAncestor<WindowsFormsHost>(source) returns it.
            var wfh = new WindowsFormsHost();

            var reset = svc.HandleInputFromSource(wfh);

            reset.Should().BeFalse(
                "Pitfall 6: RDP-session input inside a WindowsFormsHost must not reset " +
                "the Deskbridge idle timer (D-14: Deskbridge activity only)");
        });
    }

    // --------------------------------------------------------------------
    // Test 4 — Dispose stops the timer AND returns false from subsequent input.
    // --------------------------------------------------------------------
    [Fact]
    public void Dispose_StopsTimer_AndBlocksSubsequentInput()
    {
        _ = _fixture;
        StaRunner.Run(() =>
        {
            var bus = Substitute.For<IEventBus>();
            var svc = new IdleLockService(bus, SecuritySettingsRecord.Default);
            svc.IsTimerRunning.Should().BeTrue();

            svc.Dispose();

            svc.IsTimerRunning.Should().BeFalse();
            svc.HandleInputFromSource(new System.Windows.Controls.Button()).Should().BeFalse(
                "post-Dispose input must be a no-op");
        });
    }

    // --------------------------------------------------------------------
    // Test 5 — Null source (unknown origin) counts as Deskbridge activity and
    //          resets the timer. Defense-in-depth: if we can't prove the input
    //          came from the RDP session, treat it as user activity.
    // --------------------------------------------------------------------
    [Fact]
    public void HandleInputFromSource_NullSource_TreatedAsDeskbridgeActivity()
    {
        _ = _fixture;
        StaRunner.Run(() =>
        {
            var bus = Substitute.For<IEventBus>();
            using var svc = new IdleLockService(bus, SecuritySettingsRecord.Default);

            svc.HandleInputFromSource(null).Should().BeTrue();
        });
    }

    [Fact]
    public void HandleInputFromSource_FormattedText_IsActivityToo()
    {
        _ = _fixture;
        StaRunner.Run(() =>
        {
            using var svc = new IdleLockService(Substitute.For<IEventBus>(), SecuritySettingsRecord.Default);
            var text = new System.Windows.Documents.Run("text");
            _ = new TextBlock(text);

            svc.HandleInputFromSource(text).Should().BeTrue();
        });
    }

    // Tests 1 to 5 call the handler themselves. This one uses the mouse, as a person does.
    [Fact]
    public void UsingTheMouse_StartsCountingAgain_UntilTheServiceIsDisposed()
    {
        _ = _fixture;
        StaRunner.Run(() =>
        {
            var bus = Substitute.For<IEventBus>();
            var svc = new IdleLockService(bus, SecuritySettingsRecord.Default);
            RunOut();
            MoveMouse();
            svc.IsTimerRunning.Should().BeTrue();

            RunOut();
            svc.Dispose();
            MoveMouse();
            svc.IsTimerRunning.Should().BeFalse();

            void RunOut()
            {
                svc.SetIntervalForTesting(TimeSpan.FromMilliseconds(20));
                for (var i = 0; i < 100 && svc.IsTimerRunning; i++) PumpDispatcherFor(TimeSpan.FromMilliseconds(20));
                svc.IsTimerRunning.Should().BeFalse("it stops when the time is up");
            }

            static void MoveMouse() => System.Windows.Input.InputManager.Current.ProcessInput(
                new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0)
                {
                    RoutedEvent = System.Windows.Input.Mouse.PreviewMouseMoveEvent, Source = new System.Windows.Controls.Button(),
                });
        });
    }

    [Fact]
    public void NewSettings_CountAtOnce()
    {
        _ = _fixture;
        StaRunner.Run(() =>
        {
            var bus = new Deskbridge.Core.Services.EventBus();
            var security = SecuritySettingsRecord.Default with { RequireMasterPassword = true, AutoLockTimeoutMinutes = 15 };
            using var svc = new IdleLockService(bus, security);
            (svc.IsTimerRunning, svc.Interval).Should().Be((true, TimeSpan.FromMinutes(15)));

            bus.Publish(new SecuritySettingsChangedEvent(security with { AutoLockTimeoutMinutes = 5 }));
            (svc.IsTimerRunning, svc.Interval).Should().Be((true, TimeSpan.FromMinutes(5)));

            bus.Publish(new SecuritySettingsChangedEvent(security with { RequireMasterPassword = false }));
            svc.IsTimerRunning.Should().BeFalse();
            svc.HandleInputFromSource(null).Should().BeFalse("there is nothing to lock with");
            svc.IsTimerRunning.Should().BeFalse();

            bus.Publish(new SecuritySettingsChangedEvent(security));
            (svc.IsTimerRunning, svc.Interval).Should().Be((true, TimeSpan.FromMinutes(15)));
        });
    }

    // ---------- helpers ----------

    private static void PumpDispatcherFor(TimeSpan duration)
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var frame = new System.Windows.Threading.DispatcherFrame();
        var stopTimer = new System.Windows.Threading.DispatcherTimer(
            duration,
            System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => frame.Continue = false,
            dispatcher);
        stopTimer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        stopTimer.Stop();
    }
}
