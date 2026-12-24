using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;

namespace Deskbridge.ViewModels;

public partial class GroupEditorViewModel : ObservableObject
{
    private readonly IConnectionStore _connectionStore;
    private readonly ICredentialService _credentialService;
    private string _password = string.Empty;

    public GroupEditorViewModel(
        IConnectionStore connectionStore,
        ICredentialService credentialService)
    {
        _connectionStore = connectionStore;
        _credentialService = credentialService;
    }

    // --- Properties ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial string Name { get; set; } = string.Empty;

    public bool CanSave => !string.IsNullOrWhiteSpace(Name);

    [ObservableProperty]
    public partial Guid? ParentGroupId { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<GroupDisplayItem> AvailableParentGroups { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoginHint))]
    public partial string? CredentialUsername { get; set; }

    [ObservableProperty]
    public partial string? CredentialDomain { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoginHint))]
    public partial int InheritanceCount { get; set; }

    /// <summary>True when a password for this group is saved in Windows. It is never loaded here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordPlaceholder))]
    [NotifyPropertyChangedFor(nameof(LoginHint))]
    public partial bool HasStoredLogin { get; private set; }

    public string PasswordPlaceholder => HasStoredLogin ? "Leave empty to keep the saved password" : "";

    /// <summary>What saving does to the group's login, in words.</summary>
    public string LoginHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(CredentialUsername))
                return HasStoredLogin ? "The saved login is removed when you save." : "";
            return InheritanceCount switch
            {
                0 => "",
                1 => "1 connection uses this login.",
                var n => $"{n} connections use this login.",
            };
        }
    }

    /// <summary>Why the last Save was refused.</summary>
    [ObservableProperty]
    public partial string? Error { get; set; }

    /// <summary>True once the group itself is in the file, even if its login was refused.</summary>
    public bool IsSaved { get; private set; }

    // --- State ---

    public bool IsNewGroup { get; set; }
    public string DialogTitle => IsNewGroup ? "New Group" : "Edit Group";
    public Guid GroupId { get; set; }

    // --- Password handling (not stored in ViewModel per T-03-09) ---

    public void SetPassword(string password)
    {
        _password = password;
    }

    // --- Validation ---

    /// <summary>Fills <see cref="Error"/> with what is wrong. True when nothing is.</summary>
    public bool Validate()
    {
        Error = !CanSave ? "Enter a name."
            : string.IsNullOrWhiteSpace(CredentialUsername) && _password.Length > 0 ? "Enter the username that goes with the password."
            : !string.IsNullOrWhiteSpace(CredentialUsername) && _password.Length == 0 && !HasStoredLogin ? "Enter the password too, or leave the username empty."
            : null;
        return Error is null;
    }

    // --- Initialize ---

    public void Initialize(ConnectionGroup? existing = null)
    {
        if (existing is not null)
        {
            IsNewGroup = false;
            GroupId = existing.Id;
            Name = existing.Name;
            ParentGroupId = existing.ParentGroupId;

            // Load existing credential username/domain from credential store
            var cred = _credentialService.GetForGroup(existing.Id);
            if (cred is not null)
            {
                CredentialUsername = cred.UserName;
                CredentialDomain = cred.Domain;
                HasStoredLogin = true;
            }

            // Compute inheritance count
            InheritanceCount = ComputeInheritanceCount(existing.Id);
        }
        else
        {
            IsNewGroup = true;
            GroupId = Guid.NewGuid();
        }

        PopulateAvailableParentGroups();
    }

    // --- Save ---

    /// <summary>
    /// Writes the group, then its login. Returns false with <see cref="Error"/> set when something
    /// could not be saved; the dialog then stays open.
    /// </summary>
    public bool Save()
    {
        if (!Validate()) return false;

        var before = _connectionStore.GetGroupById(GroupId);
        var group = new ConnectionGroup
        {
            Id = GroupId,
            Name = Name.Trim(),
            ParentGroupId = ParentGroupId,
            SortOrder = before is not null && before.ParentGroupId == ParentGroupId
                ? before.SortOrder
                : ConnectionTree.SortOrderForNewItem(_connectionStore, ParentGroupId),
        };

        try
        {
            _connectionStore.SaveGroup(group);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Group {GroupId} could not be saved", GroupId);
            Error = "Not saved: the connections file could not be written.";
            return false;
        }
        IsSaved = true;

        try
        {
            SaveLogin();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to update the login of group {GroupId}", GroupId);
            Error = "The group is saved, but Windows Credential Manager did not accept the login.";
            return false;
        }
        finally
        {
            _password = string.Empty;
        }
        return true;
    }

    private void SaveLogin()
    {
        var saved = _credentialService.GetForGroup(GroupId);
        if (string.IsNullOrWhiteSpace(CredentialUsername))
        {
            if (saved is null) return;
            _credentialService.DeleteForGroup(GroupId);
            if (_credentialService.HasGroupCredentials(GroupId))
                throw new InvalidOperationException("Windows Credential Manager did not delete the login.");
            return;
        }

        var (username, domain) = StoredLogin.Clean(CredentialUsername, CredentialDomain);
        // The password box starts empty, so empty means "keep the one that is saved".
        var password = _password.Length > 0 ? _password : saved?.Password ?? "";
        if (saved is not null && saved.UserName == username && saved.Domain == (domain ?? "") && saved.Password == password) return;
        _credentialService.StoreForGroup(GroupId, username!, domain, password);
    }

    // --- Private helpers ---

    private void PopulateAvailableParentGroups()
    {
        var groups = _connectionStore.GetGroups();
        var items = new ObservableCollection<GroupDisplayItem>
        {
            new(null, "(Root)", 0)
        };

        // Collect this group's descendants to exclude (prevent self-parenting and circular chains)
        var excludeIds = new HashSet<Guid>();
        if (!IsNewGroup)
        {
            excludeIds.Add(GroupId);
            CollectDescendantIds(GroupId, groups, excludeIds);
        }

        // Build a parent->children lookup (use string key to avoid nullable Guid constraint)
        var childLookup = new Dictionary<string, List<ConnectionGroup>>();
        foreach (var g in groups)
        {
            if (excludeIds.Contains(g.Id))
                continue;

            var parentKey = g.ParentGroupId?.ToString() ?? string.Empty;
            if (!childLookup.ContainsKey(parentKey))
                childLookup[parentKey] = [];
            childLookup[parentKey].Add(g);
        }

        // Cycle-safe walk. CollectDescendantIds already excludes this group's
        // descendants, but a sibling branch could still contain A.Parent=A loops
        // from hand-edited JSON and stack-overflow WalkGroups otherwise.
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

        AvailableParentGroups = items;
    }

    private static void CollectDescendantIds(Guid parentId, IReadOnlyList<ConnectionGroup> allGroups, HashSet<Guid> result)
    {
        foreach (var g in allGroups)
        {
            if (g.ParentGroupId == parentId && !result.Contains(g.Id))
            {
                result.Add(g.Id);
                CollectDescendantIds(g.Id, allGroups, result);
            }
        }
    }

    private int ComputeInheritanceCount(Guid groupId)
    {
        // Count all connections that would inherit from this group
        // Walk all connections and check if their group chain includes this group
        var connections = _connectionStore.GetAll();
        var groups = _connectionStore.GetGroups();
        var groupLookup = groups.ToDictionary(g => g.Id);

        int count = 0;
        foreach (var conn in connections)
        {
            if (conn.CredentialMode != CredentialMode.Inherit)
                continue;

            // Walk up the group chain (cycle-safe) to see if this group is in the chain
            var visited = new HashSet<Guid>();
            var currentGroupId = conn.GroupId;
            while (currentGroupId is not null)
            {
                if (!visited.Add(currentGroupId.Value))
                    break;

                if (currentGroupId.Value == groupId)
                {
                    count++;
                    break;
                }

                if (groupLookup.TryGetValue(currentGroupId.Value, out var g))
                    currentGroupId = g.ParentGroupId;
                else
                    break;
            }
        }

        return count;
    }
}
