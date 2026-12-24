using System.Collections.Specialized;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Deskbridge.ViewModels;

namespace Deskbridge.Views;

public partial class ConnectionTreeControl : UserControl
{
    private readonly ConnectionTreeViewModel _viewModel;

    public ConnectionTreeControl(ConnectionTreeViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        // handledEventsToo: the rows mark the arrow keys as handled when they act on them.
        ConnectionTree.AddHandler(KeyDownEvent, new KeyEventHandler(TreeView_KeyDown), handledEventsToo: true);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel.LoadTree();
        UpdateEmptyState();

        // Track RootItems changes for empty state visibility
        _subscribedRootItems = _viewModel.RootItems;
        _subscribedRootItems.CollectionChanged += RootItems_CollectionChanged;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Unsubscribe to avoid leaking the control via the ViewModel's event list.
        // The ViewModel is DI-resolved and can outlive the control (transient vs singleton).
        if (_subscribedRootItems is not null)
        {
            _subscribedRootItems.CollectionChanged -= RootItems_CollectionChanged;
            _subscribedRootItems = null;
        }
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }

    // Track the collection we're subscribed to, so we can unsubscribe when RootItems changes
    private System.Collections.ObjectModel.ObservableCollection<TreeItemViewModel>? _subscribedRootItems;

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionTreeViewModel.RootItems))
        {
            UpdateEmptyState();
            if (_subscribedRootItems is not null)
            {
                _subscribedRootItems.CollectionChanged -= RootItems_CollectionChanged;
            }
            _subscribedRootItems = _viewModel.RootItems;
            _subscribedRootItems.CollectionChanged += RootItems_CollectionChanged;
        }
    }

    private void RootItems_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        var empty = _viewModel.RootItems.Count == 0;
        var searching = !string.IsNullOrWhiteSpace(_viewModel.SearchText);
        EmptyStateOverlay.Visibility = Show(empty && !searching);
        NoMatchesText.Visibility = Show(empty && searching);

        static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    }

    // --- Keyboard shortcuts in TreeView ---

    private void TreeView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Delete:
                // Delete: Delete selected items with confirmation
                if (_viewModel.SelectedItems.Count > 0)
                {
                    _viewModel.DeleteSelectedCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.Enter:
                // Enter on connection: connect. On group: open or close it.
                if (_viewModel.PrimarySelectedItem is GroupTreeItemViewModel group)
                {
                    group.IsExpanded = !group.IsExpanded;
                    e.Handled = true;
                }
                else if (_viewModel.PrimarySelectedItem is ConnectionTreeItemViewModel)
                {
                    _viewModel.ConnectCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.C when e.KeyboardDevice.Modifiers == ModifierKeys.Control:
                // Ctrl+C: Copy hostname of PrimarySelectedItem
                if (_viewModel.PrimarySelectedItem is ConnectionTreeItemViewModel connForCopy)
                {
                    _viewModel.CopyHostnameCommand.Execute(connForCopy);
                    e.Handled = true;
                }
                break;

            case Key.F2:
                if (_viewModel.PrimarySelectedItem is { } toEdit)
                {
                    _viewModel.EditItemCommand.Execute(toEdit);
                    e.Handled = true;
                }
                break;

            case Key.Apps:
            case Key.System when e.SystemKey == Key.F10 && e.KeyboardDevice.Modifiers == ModifierKeys.Shift:
                // WPF opens the menu of the row that has the keyboard, right after this.
                if (Keyboard.FocusedElement is TreeViewItem { DataContext: TreeItemViewModel item } row)
                    row.ContextMenu = BuildMenu(item);
                break;

            case Key.Escape:
                _viewModel.SelectOnly(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// The arrow keys move WPF's own selection. This makes the app's selection follow, so that
    /// Enter, F2 and Delete act on the row the keyboard is on.
    /// </summary>
    private void TreeView_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End
            or Key.PageUp or Key.PageDown)) return;
        if (Keyboard.FocusedElement is not TreeViewItem { DataContext: TreeItemViewModel item }) return;
        if (item != _viewModel.PrimarySelectedItem || _viewModel.SelectedItems.Count != 1) _viewModel.SelectOnly(item);
    }

    // --- Double-click: connect (or toggle group expand) ---

    private void TreeView_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject dblClickSource) return;
        // Two quick clicks on the arrow or on one of the row's buttons are just that.
        if (FindAncestor<ButtonBase>(dblClickSource) is not null) return;
        var treeViewItem = FindAncestor<TreeViewItem>(dblClickSource);
        if (treeViewItem is null) return;

        if (treeViewItem.DataContext is not TreeItemViewModel item) return;

        if (item is ConnectionTreeItemViewModel)
        {
            _viewModel.ConnectCommand.Execute(item);
            e.Handled = true;
        }
        else if (item is GroupTreeItemViewModel group)
        {
            // Double-click group: toggle expand/collapse
            group.IsExpanded = !group.IsExpanded;
            e.Handled = true;
        }
    }

    // --- A row's menu: right-click, the "…" button, or the menu key ---

    private void TreeView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || FindAncestor<TreeViewItem>(source) is not { } row) return;
        if (row.DataContext is not TreeItemViewModel item) return;

        // WPF opens it when the button is released.
        row.ContextMenu = BuildMenu(item);
        row.Focus();
    }

    private void RowMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TreeItemViewModel item } button) OpenBelow(BuildMenu(item), button);
    }

    private void AddButton_Click(object sender, RoutedEventArgs e) => OpenBelow(AddButton.ContextMenu!, AddButton);

    private static void OpenBelow(ContextMenu menu, FrameworkElement button)
    {
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>
    /// The menu for a row, or for the whole selection when the row is one of several selected.
    /// Selects the row if it isn't yet.
    ///
    /// <para>The menus are x:Shared="False" resources, so this is a new one each time. Its commands
    /// come from the tree's view model through DataContext, and their parameter is the item of the
    /// element it opens on, through PlacementTarget. A binding that looks for the TreeView finds
    /// nothing, because a menu is not in the window's visual tree.</para>
    /// </summary>
    private ContextMenu BuildMenu(TreeItemViewModel item)
    {
        if (!item.IsSelected) _viewModel.SelectOnly(item);

        var several = _viewModel.SelectedItems.Count > 1;
        var menu = (ContextMenu)FindResource(
            several ? "MultiSelectContextMenu"
            : item is GroupTreeItemViewModel ? "GroupContextMenu"
            : "ConnectionContextMenu");
        menu.DataContext = _viewModel;
        PopulateMoveToSubmenu(menu);

        if (several)
        {
            if (menu.Items[0] is MenuItem header) header.Header = $"{_viewModel.SelectedItems.Count} items selected";
        }
        else if (item is GroupTreeItemViewModel group && FindMenuItemByName(menu, "DisconnectAllMenuItem") is { } disconnectAll)
        {
            // WPF-UI #1387: a MenuItem's IsEnabled is ignored in XAML once Command is bound.
            disconnectAll.IsEnabled = _viewModel.GroupHasActiveSessions(group);
        }
        return menu;
    }

    /// <summary>
    /// Find a top-level <see cref="MenuItem"/> in a freshly-created (x:Shared="False") context menu
    /// by its <c>x:Name</c>. Named elements inside x:Shared="False" resources do not register in the
    /// control NameScope, so a direct field reference would be null/stale — search the instance items.
    /// </summary>
    private static MenuItem? FindMenuItemByName(ContextMenu menu, string name)
    {
        foreach (var obj in menu.Items)
        {
            if (obj is MenuItem mi && mi.Name == name)
                return mi;
        }
        return null;
    }

    /// <summary>
    /// Populate the "Move to…" submenu with available groups.
    /// </summary>
    private void PopulateMoveToSubmenu(ContextMenu menu)
    {
        // Find the "Move to…" MenuItem in the context menu. Header must match the
        // XAML label exactly (U+2026 ellipsis — audit U8) or the submenu never fills.
        MenuItem? moveToItem = null;
        foreach (var obj in menu.Items)
        {
            if (obj is MenuItem mi && mi.Header is string headerStr && headerStr == "Move to…")
            {
                moveToItem = mi;
                break;
            }
        }

        if (moveToItem is null) return;

        moveToItem.Items.Clear();

        // Add "(No group)" option
        var rootMenuItem = new MenuItem
        {
            Header = "(No group)",
            Command = _viewModel.MoveToGroupCommand,
            CommandParameter = (Guid?)null,
        };

        // Disable if all selected items are already at root
        bool allAtRoot = _viewModel.SelectedItems.All(i =>
            (i is ConnectionTreeItemViewModel c && c.GroupId is null) ||
            (i is GroupTreeItemViewModel g && g.ParentGroupId is null));
        rootMenuItem.IsEnabled = !allAtRoot;

        moveToItem.Items.Add(rootMenuItem);
        moveToItem.Items.Add(new Separator());

        // Add all groups with depth indentation
        var groups = _viewModel.GetAvailableGroupsForMove();
        foreach (var (id, displayName, depth) in groups)
        {
            var groupMenuItem = new MenuItem
            {
                Header = displayName,
                Padding = new Thickness(16 * depth, 0, 0, 0),
                Command = _viewModel.MoveToGroupCommand,
                CommandParameter = (Guid?)id,
            };

            // Disable the current parent group
            bool isCurrentParent = _viewModel.SelectedItems.All(i =>
                (i is ConnectionTreeItemViewModel c && c.GroupId == id) ||
                (i is GroupTreeItemViewModel g && g.ParentGroupId == id));
            if (isCurrentParent && _viewModel.SelectedItems.Count > 0)
            {
                groupMenuItem.IsEnabled = false;
            }

            moveToItem.Items.Add(groupMenuItem);
        }
    }

    // --- Visual tree helper ---

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T target) return target;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
