using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Core.Settings;
using Deskbridge.Services;
using Deskbridge.ViewModels;

namespace Deskbridge.Tests.Security;

/// <summary>
/// Phase 6 Plan 06-04 (SEC-02 / SEC-04): how the app locks and unlocks. The cover itself is a fake
/// here; <c>LockScreenTests</c> checks that the real one hides sessions and blocks input.
/// </summary>
public sealed class AppLockControllerTests
{
    private readonly AppLockState _state = new();
    private readonly EventBus _bus = new();
    private readonly IAuditLogger _audit = Substitute.For<IAuditLogger>();
    private readonly IMasterPasswordService _password = Substitute.For<IMasterPasswordService>();
    private readonly FakeScreen _screen = new();

    public AppLockControllerTests() => _password.IsMasterPasswordSet().Returns(true);

    private sealed class FakeScreen : ILockScreen
    {
        public LockOverlayViewModel? Shown { get; private set; }
        public int ShowCount { get; private set; }
        public bool IsShowing => Shown is not null;
        public void Show(LockOverlayViewModel viewModel) { Shown = viewModel; ShowCount++; }
        public void Hide() => Shown = null;
    }

    private AppLockController Build(bool requirePassword = true) =>
        new(_state, _bus, _audit, () => new LockOverlayViewModel(_password), _screen, requirePassword);

    private IEnumerable<string> Audited() => _audit.ReceivedCalls()
        .Select(c => (AuditRecord)c.GetArguments()[0]!)
        .Select(r => $"{r.Type} {r.ErrorCode}".Trim());

    [Fact]
    public async Task Lock_CoversTheWindow_MarksTheAppLocked_AndLogsWhy()
    {
        await Build().LockAsync(LockReason.Manual);

        _state.IsLocked.Should().BeTrue();
        _screen.IsShowing.Should().BeTrue();
        Audited().Should().Equal("AppLocked Manual");
    }

    [Fact]
    public void Lock_IsInForceBeforeAnythingIsAwaited()
    {
        // A log that never finishes writing must not leave a gap to click or type through.
        _audit.LogAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(new TaskCompletionSource().Task);

        _ = Build().LockAsync(LockReason.Manual);

        _state.IsLocked.Should().BeTrue();
        _screen.IsShowing.Should().BeTrue();
    }

    [Fact]
    public void AnyLockedEvent_LocksTheApp()
    {
        _ = Build();

        _bus.Publish(new AppLockedEvent(LockReason.Timeout));

        _state.IsLocked.Should().BeTrue();
        _screen.IsShowing.Should().BeTrue();
    }

    [Fact]
    public async Task SecondLock_KeepsTheScreenAndLogsNothingMore()
    {
        var sut = Build();
        await sut.LockAsync(LockReason.Manual);
        var first = _screen.Shown;

        await sut.LockAsync(LockReason.Timeout);

        _screen.Shown.Should().BeSameAs(first, "what was typed so far must survive");
        Audited().Should().Equal("AppLocked Manual");
    }

    [Fact]
    public async Task LockWhileLockedButUncovered_PutsTheCoverBack()
    {
        var sut = Build();
        await sut.LockAsync(LockReason.Manual);
        _screen.Hide();

        await sut.LockAsync(LockReason.SessionSwitch);

        _screen.IsShowing.Should().BeTrue("locked without a cover is the bypass this guards against");
    }

    [Fact]
    public async Task RightPassword_Unlocks_AndTellsTheRestOfTheApp()
    {
        _password.VerifyMasterPassword("correct horse").Returns(true);
        var unlocked = 0;
        _bus.Subscribe<AppUnlockedEvent>(this, _ => unlocked++);
        await Build().LockAsync(LockReason.Manual);

        _screen.Shown!.Password = "correct horse";
        _screen.Shown.UnlockCommand.Execute(null);

        _state.IsLocked.Should().BeFalse();
        _screen.IsShowing.Should().BeFalse();
        unlocked.Should().Be(1);
        Audited().Should().Equal("AppLocked Manual", "AppUnlocked");
    }

    [Fact]
    public async Task WrongPassword_StaysLocked()
    {
        await Build().LockAsync(LockReason.Manual);

        _screen.Shown!.Password = "wrong";
        _screen.Shown.UnlockCommand.Execute(null);

        _state.IsLocked.Should().BeTrue();
        _screen.IsShowing.Should().BeTrue();
    }

    [Fact]
    public async Task Unlock_WhenNotLocked_LogsNothing()
    {
        await Build().UnlockAsync();

        _state.IsLocked.Should().BeFalse();
        Audited().Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutAPassword_NothingLocks()
    {
        var sut = Build(requirePassword: false);

        await sut.LockAsync(LockReason.Manual);
        await sut.EnsureLockedOnStartupAsync();

        _state.IsLocked.Should().BeFalse("nobody could unlock it");
        _screen.IsShowing.Should().BeFalse();
    }

    [Fact]
    public async Task PasswordSwitchedOnInSettings_LocksWithoutARestart()
    {
        var sut = Build(requirePassword: false);

        _bus.Publish(new SecuritySettingsChangedEvent(SecuritySettingsRecord.Default with { RequireMasterPassword = true }));
        await sut.LockAsync(LockReason.Manual);

        _state.IsLocked.Should().BeTrue();
    }

    [Fact]
    public async Task FirstRun_CanContinueWithoutAPassword()
    {
        _password.IsMasterPasswordSet().Returns(false);
        var declined = 0;
        _bus.Subscribe<PasswordDeclinedEvent>(this, _ => declined++);
        var sut = Build();
        await sut.EnsureLockedOnStartupAsync();
        _screen.Shown!.IsFirstRun.Should().BeTrue();

        _screen.Shown.ContinueWithoutPasswordCommand.Execute(null);

        _state.IsLocked.Should().BeFalse();
        _screen.IsShowing.Should().BeFalse();
        sut.RequireMasterPassword.Should().BeFalse();
        declined.Should().Be(1, "Settings has to save the choice");
    }

    [Fact]
    public async Task ContinueWithoutAPassword_IsNoWayPastAnExistingPassword()
    {
        await Build().LockAsync(LockReason.Manual);

        _screen.Shown!.ContinueWithoutPasswordCommand.Execute(null);

        _state.IsLocked.Should().BeTrue();
        _screen.IsShowing.Should().BeTrue();
    }

    [Fact]
    public async Task FullDisk_DoesNotStopLockingOrUnlocking()
    {
        _audit.LogAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(Task.FromException(new System.IO.IOException("disk full")));
        var sut = Build();

        await sut.LockAsync(LockReason.Manual);
        _state.IsLocked.Should().BeTrue();
        await sut.UnlockAsync();
        _state.IsLocked.Should().BeFalse();
    }
}
