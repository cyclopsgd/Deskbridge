using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Settings;

namespace Deskbridge.Core.Events;

public record NotificationEvent(string Title, string Message, NotificationLevel Level);

// TabOpenedEvent / TabClosedEvent / TabSwitchedEvent moved to TabEvents.cs in Phase 5
// (alongside the new TabStateChangedEvent) so every tab-lifecycle event record lives in
// one file and shares docs. The canonical shapes are unchanged.

public record UpdateAvailableEvent(string Version);
public record AppLockedEvent(LockReason Reason);
public record AppUnlockedEvent();

/// <summary>On the screen that asks for a new password, the person chose to go without one.</summary>
public record PasswordDeclinedEvent();

/// <summary>Security settings changed while running. The lock services apply them at once.</summary>
public record SecuritySettingsChangedEvent(SecuritySettingsRecord Security);

/// <summary>The bulk operation settings changed while running.</summary>
public record BulkOperationsSettingsChangedEvent(BulkOperationsRecord BulkOperations);
