using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Core.Settings;
using Deskbridge.Dialogs;
using Deskbridge.Services;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace Deskbridge.ViewModels;

public enum DropPosition
{
    Before,
    Into,
    After
}

public partial class ConnectionTreeViewModel : ObservableObject
{
    private readonly IConnectionStore _connectionStore;
    private readonly IConnectionQuery _connectionQuery;
    private readonly ICredentialService _credentialService;
    private readonly IDialogCoordinator _dialogs;
    private readonly ISnackbarService _snackbarService;
    private readonly IServiceProvider _serviceProvider;
    private readonly IEventBus _eventBus;
    private readonly ITabHostManager _tabHostManager;
    private readonly IWindowStateService _windowState;

    /// <summary>
    /// Phase 21 (PERF-02): debouncer for SearchText filtering. Production uses
    /// DispatcherTimerDebouncer (250ms); tests inject a FakeDebouncer.
    /// </summary>
    private readonly IDebouncer _searchDebouncer;

    // Cached full tree for restoring after search filter clears
    private ObservableCollection<TreeItemViewModel> _fullTree = [];

    private readonly UiThread _ui = new();

    /// <summary>Folders that are closed. Survives rebuilding the tree and restarting the app.</summary>
    private HashSet<Guid> _collapsedGroups = [];

    public ConnectionTreeViewModel(
        IConnectionStore connectionStore,
        IConnectionQuery connectionQuery,
        ICredentialService credentialService,
        IDialogCoordinator dialogs,
        ISnackbarService snackbarService,
        IServiceProvider serviceProvider,
        IEventBus eventBus,
        ITabHostManager tabHostManager,
        IDebouncer debouncer,
        IWindowStateService windowState)
    {
        _connectionStore = connectionStore;
        _connectionQuery = connectionQuery;
        _credentialService = credentialService;
        _dialogs = dialogs;
        _snackbarService = snackbarService;
        _serviceProvider = serviceProvider;
        _eventBus = eventBus;
        _tabHostManager = tabHostManager;
        _searchDebouncer = debouncer;
        _windowState = windowState;

        // Phase 9 (PROP-02): subscribe to connection state events for status dot
        _eventBus.Subscribe<TabStateChangedEvent>(this, OnTabStateChanged);
        _eventBus.Subscribe<TabClosedEvent>(this, OnTabClosed);
        _eventBus.Subscribe<ConnectionClosedEvent>(this, OnConnectionClosed);

        // Phase 19 (IMP-04): refresh tree after bulk data mutations (SaveBatch, DeleteBatch)
        _eventBus.Subscribe<ConnectionDataChangedEvent>(this, OnDataChanged);

        // W3 (audit): the multi-select "Edit…" command's CanExecute depends on the selection.
        // The multi-select behavior mutates SelectedItems in place (Add/Remove/Clear), so re-evaluate
        // CanExecute whenever the collection changes (and whenever the collection itself is swapped).
        SelectedItems.CollectionChanged += OnSelectedItemsCollectionChanged;
    }

    private void OnSelectedItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        EditSelectedCommand.NotifyCanExecuteChanged();

    partial void OnSelectedItemsChanged(
        ObservableCollection<TreeItemViewModel> oldValue,
        ObservableCollection<TreeItemViewModel> newValue)
    {
        oldValue.CollectionChanged -= OnSelectedItemsCollectionChanged;
        newValue.CollectionChanged += OnSelectedItemsCollectionChanged;
        EditSelectedCommand.NotifyCanExecuteChanged();
    }

    // Data
    [ObservableProperty]
    public partial ObservableCollection<TreeItemViewModel> RootItems { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<TreeItemViewModel> SelectedItems { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnectionSelected))]
    [NotifyPropertyChangedFor(nameof(IsGroupSelected))]
    [NotifyPropertyChangedFor(nameof(SelectedItemCredentialMode))]
    [NotifyPropertyChangedFor(nameof(IsQuickCredentialFieldsVisible))]
    [NotifyPropertyChangedFor(nameof(IsQuickCredentialFieldsEnabled))]
    [NotifyPropertyChangedFor(nameof(IsQuickPasswordVisible))]
    [NotifyPropertyChangedFor(nameof(HasStoredCredential))]
    [NotifyPropertyChangedFor(nameof(ShowQuickPasswordButton))]
    [NotifyPropertyChangedFor(nameof(ShowQuickPasswordField))]
    [NotifyPropertyChangedFor(nameof(ShowQuickPasswordCancel))]
    [NotifyPropertyChangedFor(nameof(ShowQuickNoPassword))]
    public partial TreeItemViewModel? PrimarySelectedItem { get; set; }

    /// <summary>
    /// Bridge property for the quick properties CredentialMode ComboBox.
    /// Binding directly to <c>PrimarySelectedItem.CredentialMode</c> caused the
    /// ComboBox's SelectionBoxItem to render placeholder glyphs ("- - -") when
    /// collapsed; the ViewModel-owned bridge mirrors the pattern used by the
    /// editor dialog ComboBox and renders the selected display text correctly.
    /// </summary>
    public CredentialMode SelectedItemCredentialMode
    {
        get => (PrimarySelectedItem as ConnectionTreeItemViewModel)?.CredentialMode
            ?? CredentialMode.Inherit;
        set
        {
            if (PrimarySelectedItem is ConnectionTreeItemViewModel item && item.CredentialMode != value)
            {
                item.CredentialMode = value;
                SaveConnectionFromQuickEdit(item);
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsQuickCredentialFieldsVisible));
                OnPropertyChanged(nameof(IsQuickCredentialFieldsEnabled));
                OnPropertyChanged(nameof(IsQuickPasswordVisible));
                RefreshStoredCredentialState();
            }
        }
    }

    /// <summary>
    /// True only when CredentialMode is Own — password field in quick properties
    /// is only shown in Own mode since showing empty/disabled password fields in
    /// Inherit/Prompt modes is confusing.
    /// </summary>
    public bool IsQuickPasswordVisible =>
        SelectedItemCredentialMode == CredentialMode.Own;

    private bool _isQuickChangingPassword;

    public bool ShowQuickPasswordButton =>
        IsQuickPasswordVisible && HasStoredCredential && !_isQuickChangingPassword;

    public bool ShowQuickPasswordField =>
        IsQuickPasswordVisible && _isQuickChangingPassword;

    public bool ShowQuickPasswordCancel => _isQuickChangingPassword;

    public bool ShowQuickNoPassword =>
        IsQuickPasswordVisible && !HasStoredCredential && !_isQuickChangingPassword;

    public void StartQuickPasswordChange()
    {
        _isQuickChangingPassword = true;
        RefreshStoredCredentialState();
    }

    public void CancelQuickPasswordChange()
    {
        if (!_isQuickChangingPassword) return;
        _isQuickChangingPassword = false;
        RefreshStoredCredentialState();
    }

    /// <summary>Deletes the saved password of the selected connection.</summary>
    [RelayCommand]
    private void RemoveQuickPassword()
    {
        if (PrimarySelectedItem is not ConnectionTreeItemViewModel connVm) return;
        if (_connectionStore.GetById(connVm.Id) is not { } model) return;
        try
        {
            StoredLogin.Remove(_credentialService, model);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to delete the password of connection {ConnectionId}", model.Id);
            ShowError("Password not removed", "Windows Credential Manager did not delete it.");
        }
        _isQuickChangingPassword = false;
        RefreshStoredCredentialState();
    }

    public void RefreshStoredCredentialState()
    {
        OnPropertyChanged(nameof(HasStoredCredential));
        OnPropertyChanged(nameof(ShowQuickPasswordButton));
        OnPropertyChanged(nameof(ShowQuickPasswordField));
        OnPropertyChanged(nameof(ShowQuickPasswordCancel));
        OnPropertyChanged(nameof(ShowQuickNoPassword));
    }

    public void RefreshQuickProperties()
    {
        _isQuickChangingPassword = false;
        OnPropertyChanged(nameof(PrimarySelectedItem));
        OnPropertyChanged(nameof(IsConnectionSelected));
        OnPropertyChanged(nameof(IsGroupSelected));
        OnPropertyChanged(nameof(SelectedItemCredentialMode));
        OnPropertyChanged(nameof(IsQuickPasswordVisible));
        OnPropertyChanged(nameof(IsQuickCredentialFieldsVisible));
        OnPropertyChanged(nameof(IsQuickCredentialFieldsEnabled));
        RefreshStoredCredentialState();
    }

    /// <summary>Selects one item, for example the connection that was just added.</summary>
    private void SelectById(Guid itemId)
    {
        if (FindItemById(RootItems, itemId) is { } match) Select([match], match);
    }

    /// <summary>Makes one item the whole selection, or nothing.</summary>
    public void SelectOnly(TreeItemViewModel? item) => Select(item is null ? [] : [item], item);

    private void Select(IReadOnlyList<TreeItemViewModel> items, TreeItemViewModel? primary)
    {
        foreach (var old in SelectedItems.ToList()) old.IsSelected = false;
        SelectedItems.Clear();
        foreach (var item in items)
        {
            item.IsSelected = true;
            SelectedItems.Add(item);
        }
        PrimarySelectedItem = primary;
    }

    private static TreeItemViewModel? FindItemById(
        IEnumerable<TreeItemViewModel> items, Guid id)
    {
        foreach (var item in items)
        {
            if (item.Id == id) return item;
            if (item is GroupTreeItemViewModel group)
            {
                var found = FindItemById(group.Children, id);
                if (found is not null) return found;
            }
        }
        return null;
    }

    public bool HasStoredCredential
    {
        get
        {
            if (PrimarySelectedItem is not ConnectionTreeItemViewModel item) return false;
            if (SelectedItemCredentialMode != CredentialMode.Own) return false;
            try
            {
                var lookup = new ConnectionModel { Id = item.Id };
                return _credentialService.GetForConnection(lookup) is not null;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// True when the current selection's CredentialMode is Inherit or Own (i.e.
    /// the Username/Domain fields should be visible). Prompt hides them because
    /// credentials are requested at connect time.
    /// </summary>
    public bool IsQuickCredentialFieldsVisible =>
        SelectedItemCredentialMode != CredentialMode.Prompt;

    /// <summary>
    /// True only when the current selection's CredentialMode is Own (i.e. the
    /// Username/Domain fields should be editable). In Inherit mode the fields
    /// are visible but disabled, matching the editor dialog behavior.
    /// </summary>
    public bool IsQuickCredentialFieldsEnabled =>
        SelectedItemCredentialMode == CredentialMode.Own;

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsQuickPropertiesExpanded { get; set; } = true;

    /// <summary>Phase 9 (D-01): Connection card expand/collapse state.</summary>
    [ObservableProperty]
    public partial bool IsConnectionCardExpanded { get; set; } = true;

    /// <summary>Phase 9 (D-01): Credentials card expand/collapse state.</summary>
    [ObservableProperty]
    public partial bool IsCredentialsCardExpanded { get; set; } = true;

    /// <summary>
    /// Phase 9 (PROP-02): live connection state for the currently selected connection.
    /// Null when a group is selected, nothing is selected, or the connection has no
    /// active tab. Drives the status dot color in the panel header (D-03).
    /// </summary>
    [ObservableProperty]
    public partial TabState? SelectedConnectionState { get; set; }

    // Local cache of connection states so re-selecting a connection shows the
    // correct state without querying TabHostManager internals.
    private readonly Dictionary<Guid, TabState> _connectionStateMap = new();

    // Display-friendly options for the CredentialMode ComboBox in the quick properties
    // panel. Raw Enum.GetValues() binding rendered as placeholder glyphs ("- - -") under
    // the WPF-UI ComboBox template, so we expose typed display wrappers. See
    // ConnectionEditorViewModel.CredentialModes for the same pattern.
    public IReadOnlyList<CredentialModeOption> CredentialModes { get; } = new[]
    {
        new CredentialModeOption(CredentialMode.Inherit, "Inherit"),
        new CredentialModeOption(CredentialMode.Own, "Own"),
        new CredentialModeOption(CredentialMode.Prompt, "Prompt"),
    };

    // Quick properties (computed from PrimarySelectedItem)
    public bool IsConnectionSelected => PrimarySelectedItem is ConnectionTreeItemViewModel;
    public bool IsGroupSelected => PrimarySelectedItem is GroupTreeItemViewModel;

    /// <summary>Phase 9 (D-02): apply persisted card expand/collapse state from AppSettings.</summary>
    public void ApplyPropertiesPanelSettings(PropertiesPanelRecord settings)
    {
        IsConnectionCardExpanded = settings.IsConnectionCardExpanded;
        IsCredentialsCardExpanded = settings.IsCredentialsCardExpanded;
        _collapsedGroups = [.. settings.CollapsedGroups ?? []];
        foreach (var group in AllGroups(_fullTree)) group.IsExpanded = !_collapsedGroups.Contains(group.Id);
    }

    /// <summary>Phase 9 (D-02): capture current card state for persistence.</summary>
    public PropertiesPanelRecord GetPropertiesPanelSettings() =>
        new(IsConnectionCardExpanded, IsCredentialsCardExpanded,
            CollapsedGroupIds() is { Count: > 0 } collapsed ? collapsed.ToList() : null);

    private HashSet<Guid> CollapsedGroupIds()
    {
        if (_fullTree.Count > 0)
        {
            _collapsedGroups = AllGroups(_fullTree).Where(g => !g.IsExpanded).Select(g => g.Id).ToHashSet();
        }
        return _collapsedGroups;
    }

    private static IEnumerable<GroupTreeItemViewModel> AllGroups(IEnumerable<TreeItemViewModel> items) =>
        items.OfType<GroupTreeItemViewModel>().SelectMany(g => AllGroups(g.Children).Prepend(g));

    internal void ShowError(string title, string message) =>
        _snackbarService.Show(title, message, ControlAppearance.Danger, null, TimeSpan.FromSeconds(6));

    /// <summary>Phase 9 (PROP-02): refresh status dot when selection changes.</summary>
    partial void OnPrimarySelectedItemChanged(TreeItemViewModel? value)
    {
        _isQuickChangingPassword = false;

        if (value is ConnectionTreeItemViewModel conn)
        {
            SelectedConnectionState = _connectionStateMap.TryGetValue(conn.Id, out var state)
                ? state : null;
        }
        else
        {
            SelectedConnectionState = null;
        }
    }

    private void OnTabStateChanged(TabStateChangedEvent evt)
    {
        _ui.Run(() =>
        {
            _connectionStateMap[evt.ConnectionId] = evt.State;

            // TREE-01: propagate state to tree item VM for status dot
            var treeItem = FindItemById(_fullTree, evt.ConnectionId) as ConnectionTreeItemViewModel;
            if (treeItem is not null)
                treeItem.ConnectionState = evt.State;

            if (PrimarySelectedItem is ConnectionTreeItemViewModel conn
                && conn.Id == evt.ConnectionId)
            {
                SelectedConnectionState = evt.State;
            }
        });
    }

    private void OnTabClosed(TabClosedEvent evt) => _ui.Run(() => ClearConnectionState(evt.ConnectionId));

    private void OnConnectionClosed(ConnectionClosedEvent evt) => _ui.Run(() =>
    {
        // Sessions finish in the background. By now the same connection may have a new tab, whose
        // state is not this session's to clear.
        if (!_tabHostManager.TryGetExistingTab(evt.Connection.Id, out _)) ClearConnectionState(evt.Connection.Id);
    });

    private void ClearConnectionState(Guid connectionId)
    {
        _connectionStateMap.Remove(connectionId);
        if (FindItemById(_fullTree, connectionId) is ConnectionTreeItemViewModel item) item.ConnectionState = null;
        if (PrimarySelectedItem is ConnectionTreeItemViewModel selected && selected.Id == connectionId)
            SelectedConnectionState = null;
    }

    /// <summary>
    /// Phase 19 (IMP-04): Refresh the tree after any bulk data mutation
    /// (SaveBatch, DeleteBatch). Marshals to UI thread since the event
    /// may originate from a background import task.
    /// </summary>
    private void OnDataChanged(ConnectionDataChangedEvent _)
    {
        _ui.Run(RefreshTree);
    }

    // --- Tree building ---

    public void LoadTree()
    {
        BuildTree();
    }

    public void RefreshTree()
    {
        BuildTree();
    }

    private void BuildTree()
    {
        var connections = _connectionStore.GetAll();
        var groups = _connectionStore.GetGroups();

        // Build a lookup so the mapper can populate Port/Username/Domain/CredentialMode
        // from the original ConnectionModel (ConnectionNode only carries Id/Name/Hostname/GroupId/SortOrder/Depth)
        var connectionLookup = connections.ToDictionary(c => c.Id);

        _collapsedGroups = CollapsedGroupIds();
        var tree = ConnectionTreeBuilder.Build(connections, groups);
        var rootItems = MapToViewModels(tree, connectionLookup);

        // The new tree has new item objects. Everything about the old ones that the person set up,
        // the selection and a search, is carried over by id.
        var selected = SelectedItems.Select(i => i.Id).ToHashSet();
        var primary = PrimarySelectedItem?.Id;

        _fullTree = rootItems;

        // TREE-01: restore status dots after tree rebuild (Pitfall 4 from RESEARCH.md)
        foreach (var (connId, state) in _connectionStateMap)
        {
            if (FindItemById(_fullTree, connId) is ConnectionTreeItemViewModel treeItem)
                treeItem.ConnectionState = state;
        }

        _searchDebouncer.Cancel();
        ApplySearchFilter(SearchText);

        if (selected.Count == 0 && primary is null) return;
        // The row on screen if there is one: a search has folder rows of its own.
        TreeItemViewModel? Find(Guid id) => FindItemById(RootItems, id) ?? FindItemById(_fullTree, id);
        Select(selected.Select(Find).OfType<TreeItemViewModel>().ToList(), primary is { } p ? Find(p) : null);
        RefreshQuickProperties();
    }

    private ObservableCollection<TreeItemViewModel> MapToViewModels(
        IReadOnlyList<TreeNode> nodes,
        IReadOnlyDictionary<Guid, ConnectionModel> connectionLookup)
    {
        var result = new ObservableCollection<TreeItemViewModel>();
        foreach (var node in nodes)
        {
            switch (node)
            {
                case GroupNode g:
                    var groupVm = new GroupTreeItemViewModel
                    {
                        Id = g.Id,
                        Name = g.Name,
                        ParentGroupId = g.ParentGroupId,
                        SortOrder = g.SortOrder,
                        IsExpanded = !_collapsedGroups.Contains(g.Id),
                        HasCredentials = _credentialService.HasGroupCredentials(g.Id),
                        Depth = g.Depth
                    };
                    foreach (var child in MapToViewModels(g.Children, connectionLookup))
                        groupVm.Children.Add(child);
                    result.Add(groupVm);
                    break;
                case ConnectionNode c:
                    var connVm = new ConnectionTreeItemViewModel
                    {
                        Id = c.Id,
                        Name = c.Name,
                        Hostname = c.Hostname,
                        GroupId = c.GroupId,
                        SortOrder = c.SortOrder,
                        Depth = c.Depth
                    };
                    // Populate fields not carried by ConnectionNode from the original model
                    if (connectionLookup.TryGetValue(c.Id, out var model))
                    {
                        connVm.Port = model.Port;
                        connVm.Username = model.Username;
                        connVm.Domain = model.Domain;
                        connVm.CredentialMode = model.CredentialMode;
                    }
                    result.Add(connVm);
                    break;
            }
        }
        return result;
    }

    // --- Search filter ---

    /// <summary>
    /// Phase 21 (PERF-02): debounce gate. Empty/whitespace bypasses the debounce
    /// and restores the tree synchronously (D-02). Non-empty input schedules the
    /// filter via the injected <see cref="IDebouncer"/> so rapid keystrokes
    /// coalesce into a single trailing-fire filter call (D-01 / D-03 = 250ms).
    /// </summary>
    partial void OnSearchTextChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            _searchDebouncer.Cancel();
            Search(value);
            return;
        }
        var snapshot = value;
        _searchDebouncer.Schedule(() => Search(snapshot));
    }

    /// <summary>Shows what matches. What the search hides is no longer selected, so that nothing
    /// out of sight can be deleted or edited.</summary>
    private void Search(string text)
    {
        ApplySearchFilter(text);
        if (SelectedItems.Count == 0 && PrimarySelectedItem is null) return;
        var shown = SelectedItems.Select(i => FindItemById(RootItems, i.Id)).OfType<TreeItemViewModel>().ToList();
        Select(shown, PrimarySelectedItem is { } primary ? FindItemById(RootItems, primary.Id) : null);
    }

    /// <summary>
    /// Phase 21 (PERF-02): extracted filter body. Called synchronously for the
    /// clear-search path and via the trailing-fire debounce closure for non-empty
    /// search text. Pure VM-side work — no Dispatcher marshal needed because
    /// the production debouncer's Tick already fires on the UI thread.
    /// </summary>
    private void ApplySearchFilter(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            // Restore hierarchical view
            RootItems = new ObservableCollection<TreeItemViewModel>(_fullTree);
            return;
        }

        RootItems = new ObservableCollection<TreeItemViewModel>(Matching(_fullTree, value.Trim(), all: false));
    }

    /// <summary>
    /// The matching connections inside the folders they are in, all open. A folder whose own name
    /// matches shows everything in it.
    /// </summary>
    private static IEnumerable<TreeItemViewModel> Matching(
        IEnumerable<TreeItemViewModel> items, string text, bool all)
    {
        foreach (var item in items)
        {
            if (item is GroupTreeItemViewModel group)
            {
                var named = all || group.Name.Contains(text, StringComparison.OrdinalIgnoreCase);
                var children = new ObservableCollection<TreeItemViewModel>(Matching(group.Children, text, named));
                if (!named && children.Count == 0) continue;
                yield return new GroupTreeItemViewModel
                {
                    Id = group.Id,
                    Name = group.Name,
                    ParentGroupId = group.ParentGroupId,
                    SortOrder = group.SortOrder,
                    HasCredentials = group.HasCredentials,
                    Depth = group.Depth,
                    Children = children,
                };
            }
            else if (all || item is ConnectionTreeItemViewModel connection
                     && (connection.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                         || connection.Hostname.Contains(text, StringComparison.OrdinalIgnoreCase)))
            {
                yield return item;
            }
        }
    }

    // --- Quick properties inline edit ---

    /// <summary>
    /// Saves what was typed in the quick properties panel. Returns false, puts the saved values
    /// back and says why when it could not.
    /// </summary>
    public bool SaveConnectionFromQuickEdit(ConnectionTreeItemViewModel connVm)
    {
        if (_connectionStore.GetById(connVm.Id) is not { } saved) return false;

        var edited = saved.Clone();
        edited.Hostname = connVm.Hostname?.Trim() ?? "";
        edited.Name = string.IsNullOrWhiteSpace(connVm.Name) ? edited.Hostname : connVm.Name.Trim();
        edited.Port = connVm.Port;
        (edited.Username, edited.Domain) = StoredLogin.Clean(connVm.Username, connVm.Domain);
        edited.CredentialMode = connVm.CredentialMode;

        // Validate port range (T-03-07)
        var problem = edited.Hostname.Length == 0 ? "The hostname can't be empty."
            : edited.Port is < 1 or > 65535 ? "The port must be between 1 and 65535."
            : null;
        if (problem is not null)
        {
            CopyToItem(saved, connVm);
            ShowError("Change not saved", problem);
            return false;
        }

        if (SameValues(edited, saved))
        {
            CopyToItem(saved, connVm);
            return true;
        }

        try
        {
            _connectionStore.Save(edited);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Quick edit of connection {ConnectionId} could not be saved", saved.Id);
            CopyToItem(saved, connVm);
            ShowError("Change not saved", "The connections file could not be written.");
            return false;
        }

        CopyToItem(edited, connVm);
        SyncStoredLogin(edited);
        return true;
    }

    private static bool SameValues(ConnectionModel a, ConnectionModel b) =>
        (a.Name, a.Hostname, a.Port, a.Username ?? "", a.Domain ?? "", a.CredentialMode)
        == (b.Name, b.Hostname, b.Port, b.Username ?? "", b.Domain ?? "", b.CredentialMode);

    private static void CopyToItem(ConnectionModel from, ConnectionTreeItemViewModel to)
    {
        to.Name = from.Name;
        to.Hostname = from.Hostname;
        to.Port = from.Port;
        to.Username = from.Username;
        to.Domain = from.Domain;
        to.CredentialMode = from.CredentialMode;
    }

    /// <summary>Keeps the login saved in Windows the same as the connection's.</summary>
    private void SyncStoredLogin(ConnectionModel model)
    {
        try
        {
            StoredLogin.Sync(_credentialService, model);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to sync credentials for connection {ConnectionId}", model.Id);
            ShowError("Saved login not updated", "Windows Credential Manager did not accept the change.");
        }
    }

    /// <summary>
    /// Saves a password typed into the quick properties panel. Only for a connection with its own
    /// login; an empty password is ignored. Returns whether it was saved.
    /// </summary>
    public bool SaveQuickPassword(string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        if (PrimarySelectedItem is not ConnectionTreeItemViewModel { CredentialMode: CredentialMode.Own } connVm) return false;
        if (_connectionStore.GetById(connVm.Id) is not { } model) return false;

        try
        {
            _credentialService.StoreForConnection(model, connVm.Username ?? "", connVm.Domain, password);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to store credentials for connection {ConnectionId} via quick-properties", model.Id);
            ShowError("Password not saved", "Windows Credential Manager did not accept it.");
            return false;
        }
        _isQuickChangingPassword = false;
        RefreshStoredCredentialState();
        return true;
    }

    /// <summary>Saves a folder renamed in the quick properties panel. An empty name is put back.</summary>
    public bool SaveGroupFromQuickEdit(GroupTreeItemViewModel groupVm)
    {
        if (_connectionStore.GetGroupById(groupVm.Id) is not { } saved) return false;

        var name = groupVm.Name?.Trim() ?? "";
        if (name.Length == 0)
        {
            groupVm.Name = saved.Name;
            ShowError("Change not saved", "The name can't be empty.");
            return false;
        }

        groupVm.Name = name;
        if (name == saved.Name) return true;
        try
        {
            _connectionStore.SaveGroup(new ConnectionGroup
            {
                Id = saved.Id,
                Name = name,
                ParentGroupId = saved.ParentGroupId,
                SortOrder = saved.SortOrder,
            });
            // While searching, the list shows copies of the folders.
            if (FindItemById(_fullTree, saved.Id) is { } original) original.Name = name;
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Renaming group {GroupId} could not be saved", saved.Id);
            groupVm.Name = saved.Name;
            ShowError("Change not saved", "The connections file could not be written.");
            return false;
        }
    }

    // --- Move-to group list for context menu ---

    /// <summary>
    /// Returns flat list of (Guid id, string displayName, int depth) for the "Move to..." submenu.
    /// </summary>
    public List<(Guid Id, string DisplayName, int Depth)> GetAvailableGroupsForMove()
    {
        var groups = _connectionStore.GetGroups();
        var result = new List<(Guid Id, string DisplayName, int Depth)>();

        // Build parent->children lookup
        var childLookup = new Dictionary<string, List<ConnectionGroup>>();
        foreach (var g in groups)
        {
            var parentKey = g.ParentGroupId?.ToString() ?? string.Empty;
            if (!childLookup.ContainsKey(parentKey))
                childLookup[parentKey] = [];
            childLookup[parentKey].Add(g);
        }

        // Cycle-safe walk: hand-edited JSON can contain A.Parent=A or A->B->A loops
        // (see WPF-TREEVIEW-PATTERNS.md — always operate on model with cycle guard).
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
                result.Add((child.Id, child.Name, depth));
                WalkGroups(child.Id, depth + 1);
            }
        }

        WalkGroups(null, 0);
        return result;
    }

    // --- Commands ---

    [RelayCommand]
    private Task NewConnectionAsync(Guid? defaultGroupId = null) => Guarded("New Connection", async () =>
    {
        var vm = _serviceProvider.GetRequiredService<ConnectionEditorViewModel>();
        vm.Initialize();
        vm.GroupId = defaultGroupId;
        await ShowConnectionEditorAsync(vm);
    });

    /// <summary>Ctrl+T: connects to a computer once, without adding it to the list.</summary>
    [RelayCommand]
    private Task QuickConnectAsync() => Guarded("Quick Connect", async () =>
    {
        QuickConnectDialog? dialog = null;
        var result = await _dialogs.TryShowAsync(host => dialog = new QuickConnectDialog(host));
        if (result == ContentDialogResult.Primary && dialog?.Target is { } target)
            _eventBus.Publish(new ConnectionRequestedEvent(target.ToConnection()));
    });

    [RelayCommand]
    private Task NewGroupAsync(Guid? parentGroupId = null) => Guarded("New Group", async () =>
    {
        var vm = _serviceProvider.GetRequiredService<GroupEditorViewModel>();
        vm.Initialize();
        if (parentGroupId is not null) vm.ParentGroupId = parentGroupId;
        await ShowGroupEditorAsync(vm);
    });

    [RelayCommand]
    private Task EditItemAsync(TreeItemViewModel? item) => Guarded("Edit", async () =>
    {
        if (item is ConnectionTreeItemViewModel && _connectionStore.GetById(item.Id) is { } connection)
        {
            var vm = _serviceProvider.GetRequiredService<ConnectionEditorViewModel>();
            vm.Initialize(connection);
            await ShowConnectionEditorAsync(vm);
        }
        else if (item is GroupTreeItemViewModel && _connectionStore.GetGroupById(item.Id) is { } group)
        {
            var vm = _serviceProvider.GetRequiredService<GroupEditorViewModel>();
            vm.Initialize(group);
            await ShowGroupEditorAsync(vm);
        }
    });

    // The editors save before they close. If that fails they stay open and say so, with everything
    // that was typed still in them.

    private async Task ShowConnectionEditorAsync(ConnectionEditorViewModel vm)
    {
        var result = await _dialogs.TryShowAsync(host => new ConnectionEditorDialog(host, vm));
        // Saved can be true after Cancel: the connection was written, but Windows refused the password.
        if (result != ContentDialogResult.Primary && !vm.IsSaved) return;
        RefreshTree();
        SelectById(vm.ConnectionId);
    }

    private async Task ShowGroupEditorAsync(GroupEditorViewModel vm)
    {
        var result = await _dialogs.TryShowAsync(host => new GroupEditorDialog(host, vm));
        if (result != ContentDialogResult.Primary && !vm.IsSaved) return;
        RefreshTree();
        SelectById(vm.GroupId);
    }

    /// <summary>These run from button clicks, where an exception would end the app.</summary>
    private async Task Guarded(string what, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "{Dialog} failed", what);
            ShowError($"{what} failed", "The details are in the log.");
        }
    }

    [RelayCommand]
    private Task DeleteSelectedAsync() => Guarded("Delete", async () =>
    {
        // Snapshot (Pitfall 7: the collection may change while the question is open)
        var items = SelectedItems.ToList();
        if (items.Count == 0) return;

        // Everything inside a deleted folder goes with it. From the store, because a search can
        // hide part of the folder.
        var groupIds = items.OfType<GroupTreeItemViewModel>()
            .SelectMany(g => ConnectionTree.GroupWithSubgroups(_connectionStore, g.Id))
            .ToHashSet();
        var connectionIds = ConnectionTree.ConnectionsIn(_connectionStore, groupIds).Select(c => c.Id)
            .Concat(items.OfType<ConnectionTreeItemViewModel>().Select(c => c.Id))
            .ToHashSet();

        var (title, content) = DescribeDelete(items, groupIds.Count, connectionIds.Count);
        var result = await _dialogs.TryShowAsync(host => new ContentDialog(host)
        {
            Title = title,
            Content = new System.Windows.Controls.TextBlock
            {
                Text = content,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420,
            },
            PrimaryButtonText = "Delete",
            PrimaryButtonAppearance = ControlAppearance.Danger,
            CloseButtonText = "Cancel",
        });
        if (result != ContentDialogResult.Primary) return;

        await DeleteAsync(connectionIds, groupIds);
    });

    /// <summary>The question asked before deleting. Says what really goes.</summary>
    internal static (string Title, string Content) DescribeDelete(
        IReadOnlyList<TreeItemViewModel> items, int groupCount, int connectionCount)
    {
        const string End = " Saved passwords go too. This can't be undone.";
        if (items is [ConnectionTreeItemViewModel single])
            return ("Delete connection?", $"Delete {single.Name}?" + End);

        if (items is [GroupTreeItemViewModel group])
        {
            if (connectionCount == 0 && groupCount == 1)
                return ("Delete group?", $"Delete the empty group {group.Name}? This can't be undone.");
            var inside = groupCount > 1
                ? $"{Count(connectionCount, "connection")} and {Count(groupCount - 1, "group")} inside it"
                : $"the {Count(connectionCount, "connection")} inside it";
            return ("Delete group?", $"Delete the group {group.Name} and {inside}?" + End);
        }

        var what = groupCount == 0
            ? Count(connectionCount, "connection")
            : $"{Count(groupCount, "group")} and {Count(connectionCount, "connection")}";
        return ($"Delete {items.Count} items?", $"Delete {what}?" + End);

        static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";
    }

    /// <summary>
    /// Deletes from the file first. Only when that worked do the passwords go and the sessions
    /// close, so a failed delete leaves everything as it was.
    /// </summary>
    internal async Task DeleteAsync(IReadOnlySet<Guid> connectionIds, IReadOnlySet<Guid> groupIds)
    {
        try
        {
            _connectionStore.DeleteBatch(connectionIds, groupIds);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Delete failed");
            ShowError("Nothing was deleted", "The connections file could not be written.");
            return;
        }

        Select([], null);
        RefreshTree();

        foreach (var id in connectionIds) _credentialService.DeleteForConnection(new ConnectionModel { Id = id });
        foreach (var id in groupIds) _credentialService.DeleteForGroup(id);

        await Task.WhenAll(connectionIds
            .Where(id => _tabHostManager.TryGetExistingTab(id, out _))
            .ToList()
            .Select(_tabHostManager.CloseTabAsync));
    }

    // --- Phase 23 bulk operations (BULK-01 / BULK-02 / BULK-03) ---

    /// <summary>
    /// BULK-01/02: recursively collect every <see cref="ConnectionTreeItemViewModel"/> under
    /// <paramref name="group"/> (nested sub-groups included).
    /// </summary>
    private List<ConnectionTreeItemViewModel> CollectDescendantConnections(GroupTreeItemViewModel group)
    {
        var result = new List<ConnectionTreeItemViewModel>();
        Walk(group);
        return result;

        void Walk(GroupTreeItemViewModel g)
        {
            foreach (var child in g.Children)
            {
                if (child is ConnectionTreeItemViewModel connItem)
                    result.Add(connItem);
                else if (child is GroupTreeItemViewModel nestedGroup)
                    Walk(nestedGroup);
            }
        }
    }

    /// <summary>
    /// BULK-02: true iff any descendant connection of <paramref name="group"/> currently has an
    /// active tab. Drives the imperative Disconnect All enable-gate in the context menu
    /// (WPF-UI #1387: IsEnabled is ignored when Command is bound, so the menu sets it at build time).
    /// </summary>
    public bool GroupHasActiveSessions(GroupTreeItemViewModel group) =>
        CollectDescendantConnections(group).Any(c => _tabHostManager.TryGetExistingTab(c.Id, out _));

    /// <summary>
    /// BULK-01: Connect every connection in the group. Only connections that are not already open
    /// are counted as newly opening (<c>toOpen</c>); the projected GDI cost is
    /// <c>ActiveCount + toOpen</c>, so already-open group members are switched to (SwitchTo) rather
    /// than re-opened and are never double-counted. When <c>toOpen</c> is 0 (every member is already
    /// open) the confirmation dialog is skipped entirely; otherwise, when confirmation is enabled and
    /// the projection exceeds the user-configured threshold, the GDI warning dialog is shown first
    /// (airspace-wrapped). Connections are opened by publishing <see cref="ConnectionRequestedEvent"/>
    /// (RDP-05: never call the pipeline directly).
    /// </summary>
    [RelayCommand]
    private async Task ConnectAllAsync(GroupTreeItemViewModel? group)
    {
        if (group is null || _isConnectingAll) return;

        var conns = CollectDescendantConnections(group);
        if (conns.Count == 0) return;

        // WR-03: covers the whole operation, question and connecting, so that a second quick
        // Connect All cannot start before the first one's sessions count towards the limit.
        _isConnectingAll = true;
        try
        {
            // WR-02 / W2 (audit): count only the connections that will actually be NEWLY opened —
            // already-open tabs are switched to, not re-opened. Hoisted above the dialog branch so
            // the projection does not double-count open group members (the old
            // ActiveCount + group.ConnectionCount counted them in both terms → "open 0 sessions").
            var toOpen = conns.Count(c => !_tabHostManager.TryGetExistingTab(c.Id, out _));

            // Projected GDI cost = currently-open tabs + the sessions this operation will newly open.
            var projected = _tabHostManager.ActiveCount + toOpen;

            var settings = await _windowState.LoadAsync();
            var bulk = settings?.BulkOperations ?? BulkOperationsRecord.Default;

            // Boundary: projected == threshold does NOT warn; projected == threshold + 1 warns.
            // Nothing new to open (all members already open) → skip the dialog entirely and just
            // run the switch-to loop below.
            if (toOpen > 0 && bulk.ConfirmBeforeBulkOperations && bulk.GdiWarningThreshold > 0 && projected > bulk.GdiWarningThreshold)
            {
                var result = await _dialogs.TryShowAsync(
                    host => new BulkConnectConfirmDialog(host, toOpen, bulk.GdiWarningThreshold));
                if (result != ContentDialogResult.Primary) return;
            }

            foreach (var conn in conns)
            {
                var model = _connectionStore.GetById(conn.Id);
                if (model is null) continue;

                // D-02: switch to an already-open tab instead of opening a duplicate (bounds GDI growth).
                if (_tabHostManager.TryGetExistingTab(model.Id, out _))
                {
                    _tabHostManager.SwitchTo(model.Id);
                    continue;
                }

                // RDP-05: publish; ConnectionCoordinator marshals to STA and runs the pipeline.
                _eventBus.Publish(new ConnectionRequestedEvent(model));
            }
        }
        finally
        {
            _isConnectingAll = false;
        }
    }

    private bool _isConnectingAll;

    /// <summary>
    /// BULK-02: Close every active session in the group. Non-destructive — no confirmation, no
    /// persistence, no tree refresh. Only descendants with an active tab are closed.
    /// </summary>
    [RelayCommand]
    private async Task DisconnectAllAsync(GroupTreeItemViewModel? group)
    {
        if (group is null) return;

        foreach (var conn in CollectDescendantConnections(group))
        {
            if (_tabHostManager.TryGetExistingTab(conn.Id, out _))
                await _tabHostManager.CloseTabAsync(conn.Id);
        }
    }

    /// <summary>
    /// W3 (audit): bulk edit requires a multi-selection of ≥2 connections. A selection that contains
    /// fewer than two connections (a group alone, a lone connection, or a single connection alongside
    /// any number of groups) disables the menu item via this CanExecute rather than showing an enabled
    /// item that silently no-ops. Any group entries in the selection are ignored — a selection with
    /// ≥2 connections is enabled and only the connections are edited.
    /// </summary>
    private bool CanEditSelected() =>
        SelectedItems.OfType<ConnectionTreeItemViewModel>().Count() >= 2;

    /// <summary>
    /// BULK-03: Open the bulk-edit dialog for the current multi-selection (≥2 connections) and, on
    /// Apply, write only the enabled fields via a single atomic <see cref="IConnectionStore.SaveBatch"/>,
    /// publish <see cref="ConnectionDataChangedEvent"/> (→ tree refresh), and clear the selection.
    /// On persistence failure nothing is saved and the dialog's error InfoBar is shown (all-or-nothing).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditSelected))]
    private async Task EditSelectedAsync()
    {
        // Snapshot the selected connections (Pitfall 7: collection may change during async).
        var selectedConnections = SelectedItems
            .OfType<ConnectionTreeItemViewModel>()
            .ToList();
        if (selectedConnections.Count < 2) return;

        // Resolve the live ConnectionModels for the selection.
        var models = new List<ConnectionModel>(selectedConnections.Count);
        foreach (var connVm in selectedConnections)
        {
            var model = _connectionStore.GetById(connVm.Id);
            if (model is not null) models.Add(model);
        }
        if (models.Count < 2) return;

        // Build the available-group list (Id/DisplayName/Depth) for the Group ComboBox.
        // IN-03: bulk Group edit is assign-only by design — the list intentionally has no "(Root)"
        // entry, so bulk edit can move connections INTO a group but cannot clear a group back to
        // root (use the context-menu "Move to..." for that).
        var availableGroups = GetAvailableGroupsForMove()
            .Select(g => new GroupDisplayItem(g.Id, g.DisplayName, g.Depth))
            .ToList();

        var vm = new BulkEditViewModel(models, availableGroups);

        // WR-01: the save runs INSIDE the dialog's Primary handler so a SaveBatch failure vetoes
        // the close and the error InfoBar renders on the still-open dialog. Returns false on
        // failure (dialog stays open); true on success (dialog closes, Primary result returned).
        bool SaveCallback() => TryCommitBulkEdit(vm, models);

        await Guarded("Bulk edit", async () =>
        {
            // Primary only returns when SaveCallback succeeded (failure vetoes the close).
            var result = await _dialogs.TryShowAsync(host => new BulkEditDialog(host, vm, SaveCallback));
            if (result == ContentDialogResult.Primary) Select([], null);
        });
    }

    /// <summary>
    /// BULK-03 commit step (extracted for unit testing). Applies the dialog's enabled fields to
    /// the selected connections and persists them via a single atomic
    /// <see cref="IConnectionStore.SaveBatch"/>. Returns true on success (nothing thrown), false
    /// on persistence failure (the dialog stays open and shows its error InfoBar).
    /// </summary>
    internal bool TryCommitBulkEdit(BulkEditViewModel vm, IReadOnlyList<ConnectionModel> liveModels)
    {
        // W1 (audit): clone-and-commit. GetById returns the store's LIVE backing references, so
        // applying edits to them directly (the old bug) mutated in-memory state before persistence
        // and left no rollback on failure. Instead we edit CLONES and hand those to SaveBatch: on
        // success its upsert-by-Id swaps the clones into the store (same semantics as Save()); on
        // failure the live models were never touched, so in-memory state matches the dialog's
        // "No changes were saved" message.
        try
        {
            // Apply the edits to CLONES inside the try: a hypothetical ApplyToModels throw returns
            // false (→ error InfoBar) instead of escaping into BulkEditDialog.OnButtonClick.
            var edited = vm.ApplyToModels(liveModels.Select(m => m.Clone()).ToList());
            // IMP-04: single atomic write — never a per-item Save loop. SaveBatch is itself
            // transactional (rolls back its in-memory state if the write throws).
            _connectionStore.SaveBatch(edited, Array.Empty<ConnectionGroup>());
            foreach (var model in edited) SyncStoredLogin(model);
            // T-23-08: atomic all-or-nothing succeeded → notify the tree to refresh.
            _eventBus.Publish(new ConnectionDataChangedEvent());
            return true;
        }
        catch (Exception ex)
        {
            // T-23-07: log IDs/counts only — never field values (Info-Disclosure).
            Serilog.Log.Error(ex, "Bulk edit failed for {Count} connections", liveModels.Count);
            // T-23-08: all-or-nothing — nothing persisted and the live models are untouched
            // (edits were applied to clones); the dialog surfaces the error InfoBar.
            return false;
        }
    }

    [RelayCommand]
    private void ToggleQuickProperties()
    {
        IsQuickPropertiesExpanded = !IsQuickPropertiesExpanded;
    }

    [RelayCommand]
    private void Connect(TreeItemViewModel? item = null)
    {
        // Phase 4 (RDP-05): publish ConnectionRequestedEvent. ConnectionCoordinator subscribes,
        // marshals to STA (D-11), and runs IConnectionPipeline.ConnectAsync. Failures surface
        // via ConnectionFailedEvent on the bus — do not call IConnectionPipeline directly here.
        var target = item as ConnectionTreeItemViewModel
                     ?? PrimarySelectedItem as ConnectionTreeItemViewModel;
        if (target is null) return;
        var model = _connectionStore.GetById(target.Id);
        if (model is null) return;

        // D-02 (Phase 5): switch to existing tab if one is already open. Publisher-side
        // check breaks the would-be circular DI between ConnectionCoordinator and
        // ITabHostManager (Pitfall 5 — both are singletons, ctor-injecting each other
        // throws CircularDependency). The duplicate-click guard previously at
        // ConnectionCoordinator.OnConnectionRequested was deleted in the same Phase 5
        // refactor; this is the single chokepoint that owns switch-to-existing.
        if (_tabHostManager.TryGetExistingTab(model.Id, out _))
        {
            _tabHostManager.SwitchTo(model.Id);
            return;
        }

        _eventBus.Publish(new ConnectionRequestedEvent(model));
    }

    [RelayCommand]
    private void CopyHostname(ConnectionTreeItemViewModel? item)
    {
        if (item is null) return;

        try
        {
            Clipboard.SetText(item.Hostname);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another program has the clipboard open.
            ShowError("Not copied", "The clipboard is in use by another program. Try again.");
            return;
        }
        _snackbarService.Show(
            "Copied",
            "Hostname copied to clipboard",
            ControlAppearance.Info,
            null,
            TimeSpan.FromSeconds(2));
    }

    [RelayCommand]
    private void DuplicateConnection(ConnectionTreeItemViewModel? item)
    {
        if (item is null) return;

        var original = _connectionStore.GetById(item.Id);
        if (original is null) return;

        // T-03-14: the password is not copied. A connection that had its own login gets the group's
        // until somebody sets one, everything else is the same.
        var copy = original.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = $"{original.Name} (Copy)";
        if (copy.CredentialMode == CredentialMode.Own) copy.CredentialMode = CredentialMode.Inherit;
        copy.CreatedAt = copy.UpdatedAt = DateTime.UtcNow;
        copy.LastUsedAt = null;

        if (!TrySave(() => _connectionStore.Save(copy))) return;
        RefreshTree();
        SelectById(copy.Id);
    }

    [RelayCommand]
    private void MoveToGroup(Guid? targetGroupId) => Move(SelectedItems.ToList(), targetGroupId, target: null, after: true);

    /// <summary>
    /// Moves dragged items to the end of the top level. Used when they are dropped on the empty
    /// area below the tree.
    /// </summary>
    public void MoveItemsToRoot(IReadOnlyList<TreeItemViewModel> draggedItems) =>
        Move(draggedItems, groupId: null, target: null, after: true);

    /// <summary>
    /// Drops dragged items just before or after <paramref name="target"/>, wherever that is, or
    /// into it when it is a group.
    /// </summary>
    public void ReorderItems(
        IReadOnlyList<TreeItemViewModel> draggedItems,
        TreeItemViewModel target,
        DropPosition position)
    {
        if (position == DropPosition.Into)
        {
            if (target is GroupTreeItemViewModel) Move(draggedItems, target.Id, target: null, after: true);
            return;
        }
        var groupId = (target as ConnectionTreeItemViewModel)?.GroupId ?? (target as GroupTreeItemViewModel)?.ParentGroupId;
        Move(draggedItems, groupId, target.Id, after: position == DropPosition.After);
    }

    private void Move(IReadOnlyList<TreeItemViewModel> items, Guid? groupId, Guid? target, bool after)
    {
        // A group can't go into itself or anything inside it. Something whose group is moving as
        // well stays in that group.
        var insideMovedGroups = items.OfType<GroupTreeItemViewModel>()
            .SelectMany(g => ConnectionTree.GroupWithSubgroups(_connectionStore, g.Id))
            .ToHashSet();
        if (groupId is { } destination && insideMovedGroups.Contains(destination)) return;

        var moved = items
            .Where(i => i switch
            {
                ConnectionTreeItemViewModel c => c.GroupId is not { } id || !insideMovedGroups.Contains(id),
                GroupTreeItemViewModel g => g.ParentGroupId is not { } id || !insideMovedGroups.Contains(id),
                _ => false,
            })
            .Select(i => i.Id)
            .ToList();
        if (moved.Count == 0) return;

        var arrangedByHand = target is not null || ConnectionTree.SortOrderForNewItem(_connectionStore, groupId) != 0;
        var (connections, groups) = ConnectionTree.Arrange(_connectionStore, moved, groupId, target, after);
        if (!arrangedByHand)
        {
            // Nobody has put this group in order yet, so it shows by name. Moving something into it
            // is no reason to change that.
            connections.RemoveAll(c => !moved.Contains(c.Id));
            groups.RemoveAll(g => !moved.Contains(g.Id));
            foreach (var c in connections) c.SortOrder = 0;
            foreach (var g in groups) g.SortOrder = 0;
        }

        if (TrySave(() => _connectionStore.SaveBatch(connections, groups))) RefreshTree();
    }

    private bool TrySave(Action save)
    {
        try
        {
            save();
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "A change to the tree could not be saved");
            ShowError("Change not saved", "The connections file could not be written.");
            return false;
        }
    }
}
