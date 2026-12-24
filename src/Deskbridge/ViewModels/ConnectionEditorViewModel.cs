using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;

namespace Deskbridge.ViewModels;

public record GroupDisplayItem(Guid? Id, string DisplayName, int Depth);

public record CredentialModeOption(CredentialMode Value, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>What happens to an already saved password when the editor is saved.</summary>
public enum SavedPasswordAction { Keep, Replace, Remove }

public partial class ConnectionEditorViewModel : ObservableObject
{
    /// <summary>What Windows accepts as a remote desktop size.</summary>
    private const int MinDesktopSize = 200, MaxDesktopSize = 8192;

    private readonly IConnectionStore _connectionStore;
    private readonly ICredentialService _credentialService;
    private string _password = string.Empty;
    private string _confirmation = string.Empty;

    public ConnectionEditorViewModel(
        IConnectionStore connectionStore,
        ICredentialService credentialService)
    {
        _connectionStore = connectionStore;
        _credentialService = credentialService;
    }

    // --- General tab ---

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial string Hostname { get; set; } = string.Empty;

    public bool CanSave => !string.IsNullOrWhiteSpace(Hostname);

    // Text, so that something that is no number reaches Validate and gets a message.
    [ObservableProperty]
    public partial string Port { get; set; } = "3389";

    [ObservableProperty]
    public partial Guid? GroupId { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<GroupDisplayItem> AvailableGroups { get; set; } = [];

    // --- Credentials tab ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCredentialFieldsEnabled))]
    [NotifyPropertyChangedFor(nameof(IsCredentialFieldsVisible))]
    [NotifyPropertyChangedFor(nameof(IsInheritInfoBarVisible))]
    [NotifyPropertyChangedFor(nameof(IsPromptInfoBarVisible))]
    [NotifyPropertyChangedFor(nameof(PromptMessage))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordSaved))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordRemoved))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordFields))]
    public partial CredentialMode CredentialMode { get; set; } = CredentialMode.Inherit;

    // Display-friendly options for the CredentialMode ComboBox.
    // (ComboBoxItem with an enum Tag renders as a control template marker ("..." / "-")
    // inside a ContentDialog, so we bind to an ItemsSource of real display objects.)
    public IReadOnlyList<CredentialModeOption> CredentialModes { get; } = new[]
    {
        new CredentialModeOption(CredentialMode.Inherit, "Inherit from parent group"),
        new CredentialModeOption(CredentialMode.Own, "Use own credentials"),
        new CredentialModeOption(CredentialMode.Prompt, "Prompt at connection time"),
    };

    [ObservableProperty]
    public partial string? Username { get; set; }

    [ObservableProperty]
    public partial string? Domain { get; set; }

    [ObservableProperty]
    public partial string InheritedFromMessage { get; set; } = string.Empty;

    // Computed booleans for credential mode UI switching
    public bool IsCredentialFieldsEnabled => CredentialMode == CredentialMode.Own;
    public bool IsCredentialFieldsVisible => CredentialMode != CredentialMode.Prompt;
    public bool IsInheritInfoBarVisible => CredentialMode == CredentialMode.Inherit;
    public bool IsPromptInfoBarVisible => CredentialMode == CredentialMode.Prompt;

    public string PromptMessage => "You will be asked for credentials each time you connect."
        + (HasStoredPassword ? " The saved password is removed when you save." : "");

    // --- Saved password (UX-01) ---
    // With a password saved: a line that says so, with buttons to change or remove it. Neither does
    // anything until Save.

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPasswordSaved))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordRemoved))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordFields))]
    [NotifyPropertyChangedFor(nameof(ShowKeepPassword))]
    public partial SavedPasswordAction PasswordAction { get; private set; } = SavedPasswordAction.Keep;

    public bool ShowPasswordSaved =>
        IsCredentialFieldsEnabled && HasStoredPassword && PasswordAction == SavedPasswordAction.Keep;

    public bool ShowPasswordRemoved =>
        IsCredentialFieldsEnabled && HasStoredPassword && PasswordAction == SavedPasswordAction.Remove;

    public bool ShowPasswordFields =>
        IsCredentialFieldsEnabled && (!HasStoredPassword || PasswordAction == SavedPasswordAction.Replace);

    /// <summary>The way back out of changing a saved password.</summary>
    public bool ShowKeepPassword => HasStoredPassword && PasswordAction == SavedPasswordAction.Replace;

    [RelayCommand]
    private void ChangePassword() => PasswordAction = SavedPasswordAction.Replace;

    [RelayCommand]
    private void RemovePassword() => PasswordAction = SavedPasswordAction.Remove;

    [RelayCommand]
    private void KeepPassword() => PasswordAction = SavedPasswordAction.Keep;

    // --- Display tab ---

    [ObservableProperty]
    public partial string? DisplayWidth { get; set; }

    [ObservableProperty]
    public partial string? DisplayHeight { get; set; }

    [ObservableProperty]
    public partial bool SmartSizing { get; set; } = true;

    // --- Advanced tab ---

    /// <summary>RDP server authentication level 2: ask before connecting to a server that can't prove who it is.</summary>
    [ObservableProperty]
    public partial bool WarnIfNotVerified { get; set; } = true;

    /// <summary>CredSSP. Servers other than Windows, xrdp for example, need it off.</summary>
    [ObservableProperty]
    public partial bool UseNetworkLevelAuthentication { get; set; } = true;

    // --- Notes tab ---

    [ObservableProperty]
    public partial string? Notes { get; set; }

    // --- State ---

    public bool IsNewConnection { get; set; }
    public string DialogTitle => IsNewConnection ? "New Connection" : "Edit Connection";
    public Guid ConnectionId { get; set; }

    /// <summary>Why the last Save was refused. Shown under all tabs.</summary>
    [ObservableProperty]
    public partial string? Error { get; set; }

    /// <summary>True once the connection itself is in the file, even if the password was refused.</summary>
    public bool IsSaved { get; private set; }

    // --- Credential mode change handler ---

    partial void OnCredentialModeChanged(CredentialMode value)
    {
        if (value == CredentialMode.Inherit)
        {
            ComputeInheritedFromMessage();
        }
    }

    // --- Password handling (not stored in ViewModel as observable property per T-03-09) ---

    /// <summary>
    /// True when a password is already stored in Windows Credential Manager for this connection.
    /// The password itself is never loaded into the editor.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PromptMessage))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordSaved))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordRemoved))]
    [NotifyPropertyChangedFor(nameof(ShowPasswordFields))]
    [NotifyPropertyChangedFor(nameof(ShowKeepPassword))]
    public partial bool HasStoredPassword { get; private set; }

    /// <summary>The password as typed, twice. Copied from the password boxes just before saving.</summary>
    public void SetPassword(string password, string confirmation)
    {
        _password = password;
        _confirmation = confirmation;
    }

    // --- Validation ---

    /// <summary>Fills <see cref="Error"/> with the first thing that is wrong. True when nothing is.</summary>
    public bool Validate()
    {
        Error = string.IsNullOrWhiteSpace(Hostname) ? "Enter a hostname or IP address."
            : ParsePort(Port) is null ? "The port must be a number between 1 and 65535."
            : ShowPasswordFields && _password != _confirmation ? "The two passwords are not the same."
            : ParseDesktopSize() is null ? $"Enter both a width and a height between {MinDesktopSize} and {MaxDesktopSize}, or leave both empty."
            : null;
        return Error is null;
    }

    private static int? ParsePort(string? text) =>
        int.TryParse(text?.Trim(), out var port) && port is >= 1 and <= 65535 ? port : null;

    /// <summary>Null when the two size fields make no sense. Both empty is fine.</summary>
    private (int? Width, int? Height)? ParseDesktopSize()
    {
        if (string.IsNullOrWhiteSpace(DisplayWidth) && string.IsNullOrWhiteSpace(DisplayHeight)) return (null, null);
        return int.TryParse(DisplayWidth?.Trim(), out var width) && width is >= MinDesktopSize and <= MaxDesktopSize
            && int.TryParse(DisplayHeight?.Trim(), out var height) && height is >= MinDesktopSize and <= MaxDesktopSize
            ? (width, height)
            : null;
    }

    // --- Initialize ---

    public void Initialize(ConnectionModel? existing = null)
    {
        PopulateAvailableGroups();

        if (existing is not null)
        {
            IsNewConnection = false;
            ConnectionId = existing.Id;
            Name = existing.Name;
            Hostname = existing.Hostname;
            Port = existing.Port.ToString();
            GroupId = existing.GroupId;
            CredentialMode = existing.CredentialMode;
            Notes = existing.Notes;

            if (existing.DisplaySettings is not null)
            {
                DisplayWidth = existing.DisplaySettings.Width?.ToString();
                DisplayHeight = existing.DisplaySettings.Height?.ToString();
                SmartSizing = existing.DisplaySettings.SmartSizing;
            }

            WarnIfNotVerified = existing.AuthenticationLevel != 0;
            UseNetworkLevelAuthentication = existing.EnableCredSspSupport;
            Username = existing.Username;
            Domain = existing.Domain;
            HasStoredPassword = _credentialService.GetForConnection(existing) is { } login
                && !string.IsNullOrEmpty(login.Password);

            // Compute inherited message for Inherit mode
            if (existing.CredentialMode == CredentialMode.Inherit)
            {
                ComputeInheritedFromMessage();
            }
        }
        else
        {
            IsNewConnection = true;
            ConnectionId = Guid.NewGuid();

            // Compute inherited message for default Inherit mode
            ComputeInheritedFromMessage();
        }
    }

    // --- Save ---

    /// <summary>
    /// Writes the connection, then the password. Returns false with <see cref="Error"/> set when
    /// something could not be saved; the dialog then stays open.
    /// </summary>
    public bool Save()
    {
        if (!Validate()) return false;
        var size = ParseDesktopSize()!.Value;

        // A copy: if writing fails, the connection in use must still be the saved one.
        var before = _connectionStore.GetById(ConnectionId);
        var connection = before?.Clone() ?? new ConnectionModel { Id = ConnectionId };

        connection.Hostname = Hostname.Trim();
        connection.Name = string.IsNullOrWhiteSpace(Name) ? connection.Hostname : Name.Trim();
        connection.Port = ParsePort(Port)!.Value;
        if (before is null || before.GroupId != GroupId)
            connection.SortOrder = ConnectionTree.SortOrderForNewItem(_connectionStore, GroupId);
        connection.GroupId = GroupId;
        connection.CredentialMode = CredentialMode;
        (connection.Username, connection.Domain) = StoredLogin.Clean(Username, Domain);
        connection.Notes = Notes;
        connection.EnableCredSspSupport = UseNetworkLevelAuthentication;
        if (WarnIfNotVerified != (connection.AuthenticationLevel != 0))
            connection.AuthenticationLevel = WarnIfNotVerified ? 2u : 0u;
        connection.DisplaySettings = new DisplaySettings
        {
            Width = size.Width,
            Height = size.Height,
            SmartSizing = SmartSizing
        };

        try
        {
            _connectionStore.Save(connection);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Connection {ConnectionId} could not be saved", connection.Id);
            Error = "Not saved: the connections file could not be written.";
            return false;
        }
        IsSaved = true;

        try
        {
            if (ShowPasswordFields && _password.Length > 0)
                _credentialService.StoreForConnection(connection, connection.Username ?? "", connection.Domain, _password);
            else if (ShowPasswordRemoved)
                StoredLogin.Remove(_credentialService, connection);
            else
                StoredLogin.Sync(_credentialService, connection);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to update the login of connection {ConnectionId}", connection.Id);
            Error = "The connection is saved, but Windows Credential Manager did not accept the password change.";
            return false;
        }
        finally
        {
            _password = _confirmation = string.Empty;
        }
        return true;
    }

    // --- Private helpers ---

    private void PopulateAvailableGroups()
    {
        var groups = _connectionStore.GetGroups();
        var items = new ObservableCollection<GroupDisplayItem>
        {
            new(null, "(Root)", 0)
        };

        // Build a parent->children lookup (use string key to avoid nullable Guid constraint)
        var childLookup = new Dictionary<string, List<ConnectionGroup>>();
        foreach (var g in groups)
        {
            var parentKey = g.ParentGroupId?.ToString() ?? string.Empty;
            if (!childLookup.ContainsKey(parentKey))
                childLookup[parentKey] = [];
            childLookup[parentKey].Add(g);
        }

        // Cycle-safe walk: hand-edited JSON can produce A.Parent=A loops that would
        // otherwise stack-overflow. Track visited IDs.
        var visited = new HashSet<Guid>();

        void WalkGroups(Guid? parentId, int depth)
        {
            var key = parentId?.ToString() ?? string.Empty;
            if (!childLookup.TryGetValue(key, out var children))
                return;

            foreach (var child in children.OrderBy(c => c.SortOrder).ThenBy(c => c.Name))
            {
                if (!visited.Add(child.Id))
                {
                    Serilog.Log.Warning("Cycle detected in group parent chain at {GroupId}", child.Id);
                    continue;
                }
                var indent = new string(' ', depth * 3);
                items.Add(new GroupDisplayItem(child.Id, $"{indent}{child.Name}", depth));
                WalkGroups(child.Id, depth + 1);
            }
        }

        WalkGroups(null, 1);

        AvailableGroups = items;
    }

    private void ComputeInheritedFromMessage()
    {
        // Build a temporary model to use with ResolveInherited
        var tempModel = new ConnectionModel
        {
            Id = ConnectionId,
            GroupId = GroupId,
            CredentialMode = CredentialMode.Inherit
        };

        var inherited = _credentialService.ResolveInherited(tempModel, _connectionStore);
        if (inherited is not null && GroupId is not null)
        {
            // Walk the group chain to find which group provides the credentials
            var groupName = FindGroupWithCredentials(GroupId.Value);
            InheritedFromMessage = groupName is not null
                ? $"Credentials inherited from {groupName}"
                : "No parent group has credentials set";
        }
        else
        {
            InheritedFromMessage = "No parent group has credentials set";
        }
    }

    private string? FindGroupWithCredentials(Guid groupId)
    {
        // Cycle-safe parent walk: bad data could produce A.Parent=B, B.Parent=A.
        var visited = new HashSet<Guid>();
        var currentGroupId = (Guid?)groupId;
        while (currentGroupId is not null)
        {
            if (!visited.Add(currentGroupId.Value))
                break;

            if (_credentialService.HasGroupCredentials(currentGroupId.Value))
            {
                var group = _connectionStore.GetGroupById(currentGroupId.Value);
                return group?.Name;
            }

            var g = _connectionStore.GetGroupById(currentGroupId.Value);
            currentGroupId = g?.ParentGroupId;
        }

        return null;
    }
}
