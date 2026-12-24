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

    // Persist user-resized panel height across collapse/expand cycles. See
    // WPF-TREEVIEW-PATTERNS.md Section 3 — GridSplitter writes pixel values
    // with GridUnitType.Star (dotnet/wpf#4392), so we capture ActualHeight
    // in DragCompleted rather than binding RowDefinition.Height directly.
    //
    // Row 3 now contains BOTH the 28px header and the body, so heights below
    // include the header strip. Collapsed = HeaderHeight (28). Expanded min =
    // HeaderHeight + ~80px of body = 108.
    private const double HeaderHeight = 28;
    private const double MinExpandedPanelHeight = 108;
    private GridLength _savedPanelHeight = new(290, GridUnitType.Pixel);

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
        UpdateQuickPropertiesRowHeight();

        // Track RootItems changes for empty state visibility
        _subscribedRootItems = _viewModel.RootItems;
        _subscribedRootItems.CollectionChanged += RootItems_CollectionChanged;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        UpdatePasswordFieldVisibility();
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
        else if (e.PropertyName == nameof(ConnectionTreeViewModel.IsQuickPropertiesExpanded))
        {
            UpdateQuickPropertiesRowHeight();
        }
        else if (e.PropertyName is nameof(ConnectionTreeViewModel.ShowQuickPasswordField)
              or nameof(ConnectionTreeViewModel.PrimarySelectedItem))
        {
            UpdatePasswordFieldVisibility();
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

    /// <summary>
    /// Expand/collapse the combined quick-properties row. Row 3 holds both the
    /// 28px header (always visible) and the body (toggled via Visibility). On
    /// collapse we save the current height so re-expanding restores the user's
    /// preferred size, and shrink the row to HeaderHeight.
    /// </summary>
    private void UpdateQuickPropertiesRowHeight()
    {
        if (_viewModel.IsQuickPropertiesExpanded)
        {
            QuickPropertiesRow.MinHeight = MinExpandedPanelHeight;
            QuickPropertiesRow.Height = _savedPanelHeight;
        }
        else
        {
            // Save current height before collapsing (only if not already collapsed)
            double actual = QuickPropertiesRow.ActualHeight;
            if (actual >= MinExpandedPanelHeight)
                _savedPanelHeight = new GridLength(actual, GridUnitType.Pixel);

            QuickPropertiesRow.MinHeight = HeaderHeight;
            QuickPropertiesRow.Height = new GridLength(HeaderHeight, GridUnitType.Pixel);
        }
    }

    /// <summary>
    /// Persist user-resized panel height after a GridSplitter drag completes.
    /// Critical: read ActualHeight, not RowDefinition.Height — dotnet/wpf#4392
    /// causes GridSplitter to write GridUnitType.Star values that corrupt the
    /// stored GridLength.
    /// </summary>
    private void PanelSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        double actual = QuickPropertiesRow.ActualHeight;
        if (actual >= MinExpandedPanelHeight)
            _savedPanelHeight = new GridLength(actual, GridUnitType.Pixel);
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
                // Enter on connection: Connect (stub). On group: toggle expand/collapse.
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

            case Key.Escape:
                _viewModel.SelectOnly(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// The arrow keys move WPF's own selection. This makes the app's selection follow, so that
    /// Enter, Delete and the properties panel act on the row the keyboard is on.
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
        var treeViewItem = FindAncestor<TreeViewItem>(dblClickSource);
        if (treeViewItem is null) return;

        if (treeViewItem.DataContext is not TreeItemViewModel item) return;

        if (item is ConnectionTreeItemViewModel)
        {
            // Double-click connection: connect (Phase 4/5 will wire this to the RDP pipeline)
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

    // --- Right-click: assign context menu dynamically ---

    private void TreeView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject rightClickSource) return;
        var treeViewItem = FindAncestor<TreeViewItem>(rightClickSource);
        if (treeViewItem is null) return;

        if (treeViewItem.DataContext is not TreeItemViewModel item) return;

        if (!item.IsSelected) _viewModel.SelectOnly(item);

        // Determine which context menu to show
        //
        // CONTEXT-MENU BINDING CONTRACT (see ConnectionTreeControl.xaml)
        // -- The menus are x:Shared="False" resources; each FindResource() call returns a
        //    FRESH ContextMenu instance.
        // -- We set menu.DataContext = _viewModel (the tree VM). MenuItem Command bindings
        //    resolve against the tree VM via inherited DataContext. CommandParameter bindings
        //    use PlacementTarget.DataContext (i.e. the TreeViewItem's item VM).
        // -- RelativeSource AncestorType=TreeView bindings DO NOT work here because the
        //    menu's logical tree is rooted in the UserControl.Resources, not the TreeView.
        if (_viewModel.SelectedItems.Count > 1)
        {
            // Multi-select context menu
            var menu = (ContextMenu)FindResource("MultiSelectContextMenu");
            menu.DataContext = _viewModel;
            // Update the header item with count
            if (menu.Items[0] is MenuItem header)
            {
                header.Header = $"{_viewModel.SelectedItems.Count} items selected";
            }
            PopulateMoveToSubmenu(menu);
            treeViewItem.ContextMenu = menu;
        }
        else if (item is ConnectionTreeItemViewModel)
        {
            var menu = (ContextMenu)FindResource("ConnectionContextMenu");
            menu.DataContext = _viewModel;
            PopulateMoveToSubmenu(menu);
            treeViewItem.ContextMenu = menu;
        }
        else if (item is GroupTreeItemViewModel group)
        {
            var menu = (ContextMenu)FindResource("GroupContextMenu");
            menu.DataContext = _viewModel;
            PopulateMoveToSubmenu(menu);

            // WPF-UI #1387: a MenuItem's IsEnabled is ignored once Command is bound, so the
            // Disconnect All enable-state must be set imperatively at build time (same approach
            // as PopulateMoveToSubmenu disables the current-parent group item). The menus are
            // x:Shared="False" resources, so the named element does not register in the control
            // NameScope — locate it on the fresh instance by name. The clicked group VM is the
            // right-click hit-test target (PlacementTarget is not yet assigned at build time).
            var disconnectAllItem = FindMenuItemByName(menu, "DisconnectAllMenuItem");
            if (disconnectAllItem is not null)
                disconnectAllItem.IsEnabled = _viewModel.GroupHasActiveSessions(group);

            treeViewItem.ContextMenu = menu;
        }

        treeViewItem.Focus();
        e.Handled = false; // Let WPF show the context menu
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

        // Add "(Root)" option
        var rootMenuItem = new MenuItem
        {
            Header = "(Root)",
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

    // --- Quick properties: a field is saved when it loses focus or Enter is pressed ---

    private void QuickProperty_LostFocus(object sender, RoutedEventArgs e) => SaveQuickField(sender);

    private void GroupQuickProperty_LostFocus(object sender, RoutedEventArgs e) => SaveQuickField(sender);

    /// <summary>
    /// Before the selection changes, because the fields then show the next item and what was typed
    /// for this one would be gone.
    /// </summary>
    private void TreeView_PreviewMouseDown(object sender, MouseButtonEventArgs e) => CommitQuickEdit();

    /// <summary>Saves the field that is being typed in, if any.</summary>
    /// <param name="password">Whether that goes for a new password as well.</param>
    internal void CommitQuickEdit(bool password = true)
    {
        if (QuickPasswordArea.IsKeyboardFocusWithin) EndPasswordEdit(save: password);
        else if (Keyboard.FocusedElement is TextBox box && QuickPropertiesBody.IsAncestorOf(box)) SaveQuickField(box);
    }

    private void SaveQuickField(object sender)
    {
        // Exceptions here would go back into WPF's input handling and end the app.
        try
        {
            // This runs before the binding's own LostFocus update, so the new text has to be sent
            // to the view model first. Without it the old value is what gets saved.
            if (sender is TextBox box && box.GetBindingExpression(TextBox.TextProperty) is { } binding)
            {
                binding.UpdateSource();
                if (binding.HasError)
                {
                    binding.UpdateTarget();
                    _viewModel.ShowError("Change not saved", "The port must be a number.");
                    return;
                }
            }

            switch (_viewModel.PrimarySelectedItem)
            {
                case ConnectionTreeItemViewModel connection:
                    _viewModel.SaveConnectionFromQuickEdit(connection);
                    break;
                case GroupTreeItemViewModel group:
                    _viewModel.SaveGroupFromQuickEdit(group);
                    break;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Saving a quick property failed");
        }
    }

    private void QuickProperties_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        if (QuickPasswordArea.IsKeyboardFocusWithin)
        {
            // Enter on the Cancel button means cancel.
            if (Keyboard.FocusedElement is ButtonBase && e.Key == Key.Enter) return;
            EndPasswordEdit(save: e.Key == Key.Enter);
            e.Handled = true;
        }
        else if (Keyboard.FocusedElement is TextBox box)
        {
            if (e.Key == Key.Enter) SaveQuickField(box);
            else box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            box.SelectAll();
            e.Handled = true;
        }
    }

    private void UpdatePasswordFieldVisibility()
    {
        QuickPasswordBox.Password = "";
        if (_viewModel.ShowQuickPasswordField)
        {
            Dispatcher.InvokeAsync(() => QuickPasswordBox.Focus(), System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void QuickPassword_LostFocus(object sender, RoutedEventArgs e)
    {
        // Moving to the Save, Cancel or show-password button is not leaving.
        if (QuickPasswordArea.IsKeyboardFocusWithin) return;
        EndPasswordEdit(save: true);
    }

    private void EndPasswordEdit(bool save)
    {
        try
        {
            var password = QuickPasswordBox.Password;
            QuickPasswordBox.Password = "";
            if (save && password.Length > 0) _viewModel.SaveQuickPassword(password);
            _viewModel.CancelQuickPasswordChange();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Saving the quick password failed");
        }
    }

    private void QuickPasswordChange_Click(object sender, RoutedEventArgs e) => _viewModel.StartQuickPasswordChange();

    private void QuickPasswordCancel_Click(object sender, RoutedEventArgs e) => EndPasswordEdit(save: false);

    private void QuickPasswordSave_Click(object sender, RoutedEventArgs e) => EndPasswordEdit(save: true);

    private void ComboBox_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        e.Handled = true;
        var parent = FindAncestor<System.Windows.Controls.ScrollViewer>((DependencyObject)sender);
        parent?.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        });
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
