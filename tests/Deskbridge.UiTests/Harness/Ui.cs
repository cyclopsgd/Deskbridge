using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using System.Windows.Threading;
using Deskbridge.Core.Settings;
using Deskbridge.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wpf.Ui.Controls;

namespace Deskbridge.UiTests.Harness;

/// <summary>
/// The running app, with fake remote computers, passwords in memory and its files in a folder of
/// its own. The helpers find things the way a person does, by the text on them, and give input
/// through WPF's own input events, so nothing depends on which window Windows has in front.
/// </summary>
internal sealed class Ui
{
    private Ui() { }

    public required ServiceProvider Services { get; init; }
    public required MainWindow Window { get; init; }
    public required string Folder { get; init; }

    public required FakeServer Server { get; init; }
    public required InMemoryCredentials Credentials { get; init; }
    public required FakePassword Password { get; init; }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();
    public IConnectionStore Store => Get<IConnectionStore>();
    public ITabHostManager Tabs => Get<ITabHostManager>();
    public IEventBus Bus => Get<IEventBus>();
    public MainWindowViewModel Main => Get<MainWindowViewModel>();
    public ConnectionTreeViewModel Tree => Get<ConnectionTreeViewModel>();
    public bool IsLocked => Get<IAppLockState>().IsLocked;
    public string ConnectionsFile => Path.Combine(Folder, "connections.json");

    /// <summary>What is in the connections file right now, read by a store of its own.</summary>
    public IConnectionStore OnDisk()
    {
        var store = new JsonConnectionStore(ConnectionsFile);
        store.Load();
        return store;
    }

    /// <summary>What is in the settings file right now.</summary>
    public AppSettings SettingsOnDisk() =>
        new WindowStateService(Path.Combine(Folder, "settings.json")).LoadAsync().GetAwaiter().GetResult();

    /// <summary>What a test wants different before the window opens.</summary>
    public sealed class Options
    {
        public string? Password { get; set; }
        public bool RequirePassword { get; set; }
        public Size Window { get; set; } = new(1100, 700);
        public List<ConnectionModel> Connections { get; } = [];
        public List<ConnectionGroup> Groups { get; } = [];
        public Action<string>? PrepareFolder { get; set; }
        public Func<AppSettings, AppSettings> Settings { get; set; } = s => s;
    }

    public static Task Run(Func<Ui, Task> test) => Run(_ => { }, test);

    public static Task Run(Action<Options> configure, Func<Ui, Task> test) => TestThread.Run(async app =>
    {
        var options = new Options();
        configure(options);
        var folder = Directory.CreateTempSubdirectory("deskbridge-ui-").FullName;
        var settings = options.Settings(new AppSettings
        {
            Window = new WindowStateRecord(0, 0, options.Window.Width, options.Window.Height, false, true, 280),
            Security = new SecuritySettingsRecord(15, false, options.RequirePassword),
        });
        await new WindowStateService(Path.Combine(folder, "settings.json")).SaveAsync(settings);
        if (options.Connections.Count + options.Groups.Count > 0)
            new JsonConnectionStore(Path.Combine(folder, "connections.json")).SaveBatch(options.Connections, options.Groups);
        options.PrepareFolder?.Invoke(folder);

        var server = new FakeServer();
        var credentials = new InMemoryCredentials();
        var password = new FakePassword { Value = options.Password };
        var update = Substitute.For<IUpdateService>();

        var services = new ServiceCollection();
        App.ConfigureServices(services);
        services.Replace(ServiceDescriptor.Singleton<IProtocolHostFactory>(server));
        services.Replace(ServiceDescriptor.Singleton<IUpdateService>(update));
        services.Replace(ServiceDescriptor.Singleton<IAuditLogger>(_ => new AuditLogger(folder)));
        services.Replace(ServiceDescriptor.Singleton<IWindowStateService>(_ => new WindowStateService(Path.Combine(folder, "settings.json"))));
        services.Replace(ServiceDescriptor.Singleton<IConnectionStore>(sp => new AuditedConnectionStore(
            new JsonConnectionStore(Path.Combine(folder, "connections.json")), sp.GetRequiredService<AuditTrail>())));
        services.Replace(ServiceDescriptor.Singleton<ICredentialService>(sp => new AuditedCredentialService(credentials, sp.GetRequiredService<AuditTrail>())));
        services.Replace(ServiceDescriptor.Singleton<IMasterPasswordService>(sp => new AuditedMasterPasswordService(password, sp.GetRequiredService<AuditTrail>())));

        await app.StartAsync(services);
        var window = (MainWindow)app.MainWindow;
        var ui = new Ui { Services = (ServiceProvider)app.Services!, Window = window, Folder = folder, Server = server, Credentials = credentials, Password = password };
        try
        {
            await ui.Settle();
            await test(ui);
        }
        finally
        {
            await window.Dispatcher.InvokeAsync(window.Close);
            await Until(() => !window.IsLoaded || PresentationSource.FromVisual(window) is null, "the window to close");
            server.Sessions.Should().OnlyContain(s => s.IsDisposed, "closing the app ends every session");
            await ui.Get<AuditTrail>().FlushAsync(TimeSpan.FromSeconds(5));
            await ui.Services.DisposeAsync();
            Directory.Delete(folder, recursive: true);
        }
    });

    // ------------------------------------------------------------------ waiting

    /// <summary>Lets everything that is waiting to run, run: layout, bindings, focus changes.</summary>
    public async Task Settle()
    {
        for (var i = 0; i < 3; i++) await Window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    public static async Task Until(Func<bool> condition, string what)
    {
        var limit = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > limit) throw new TimeoutException($"Waited 10 seconds for {what}.");
            await Task.Delay(15);
        }
    }

    // ------------------------------------------------------------------ sessions

    public ConnectionModel Connection(string name) => Store.GetAll().Single(c => c.Name == name);

    public async Task<FakeSession> Open(string name)
    {
        var connection = Connection(name);
        Bus.Publish(new ConnectionRequestedEvent(connection));
        await Until(() => Server.Sessions.Any(s => s.ConnectionId == connection.Id && s.IsConnected), $"{name} to connect");
        await Settle();
        return Server.Sessions.Last(s => s.ConnectionId == connection.Id);
    }

    /// <summary>The sessions a person can see right now.</summary>
    public IEnumerable<string> Visible() => Server.Sessions.Where(s => s.IsOnScreen).Select(s => s.Context!.Connection.Name);

    public async Task Lock()
    {
        Bus.Publish(new AppLockedEvent(LockReason.Timeout));
        await Settle();
    }

    /// <summary>Types the app password on the lock screen and presses the button.</summary>
    public async Task Unlock(string password)
    {
        var screen = Find<LockScreenView>(Window).Single();
        Find<Wpf.Ui.Controls.PasswordBox>(screen).First(f => f.IsVisible).Password = password;
        await Click("Unlock", screen);
        await Settle();
    }

    // ------------------------------------------------------------------ finding

    /// <summary>The dialog on screen, or null.</summary>
    public ContentDialog? Dialog => Find<ContentDialogHost>(Window).Single().Content as ContentDialog;

    public async Task<T> WaitForDialog<T>() where T : ContentDialog
    {
        await Until(() => Dialog is T { IsLoaded: true }, typeof(T).Name);
        await Settle();
        return (T)Dialog!;
    }

    public async Task WaitForNoDialog()
    {
        await Until(() => Dialog is null, "the dialog to close");
        await Settle();
    }

    public static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in Find<T>(child)) yield return deeper;
        }
    }

    /// <summary>All text a person can read in the element.</summary>
    public static string TextIn(DependencyObject root) => string.Join("\n",
        Find<System.Windows.Controls.TextBlock>(root).Where(t => t.IsVisible && t.Text.Length > 0).Select(t => t.Text));

    /// <summary>The visible control with this label: its text, tooltip, placeholder or accessible name.</summary>
    public T Named<T>(string name, DependencyObject? root = null) where T : FrameworkElement
    {
        var all = Find<T>(root ?? Window).Where(e => e.IsVisible).ToList();
        return all.FirstOrDefault(e => Labels(e).Contains(name))
            ?? throw new InvalidOperationException(
                $"No visible {typeof(T).Name} called \"{name}\". There are: {string.Join(", ", all.Select(e => $"\"{Labels(e).FirstOrDefault()}\""))}");
    }

    /// <summary>The control with this name in the XAML, for the fields that have a label next to them.</summary>
    public T Field<T>(string xamlName) where T : FrameworkElement =>
        Find<T>(Window).First(e => e.Name == xamlName && e.IsVisible);

    private static IEnumerable<string> Labels(FrameworkElement e)
    {
        if (AutomationProperties.GetName(e) is { Length: > 0 } name) yield return name;
        if (e is ContentControl { Content: string content }) yield return content;
        if (e is Wpf.Ui.Controls.TextBox { PlaceholderText: { Length: > 0 } hint }) yield return hint;
        if (e is Wpf.Ui.Controls.PasswordBox { PlaceholderText: { Length: > 0 } secret }) yield return secret;
        if (e.ToolTip is string tip) yield return tip;
        if (e is not TextBox)
        {
            foreach (var text in Find<System.Windows.Controls.TextBlock>(e)) yield return text.Text;
        }
    }

    // ------------------------------------------------------------------ input

    private sealed class Keys(ModifierKeys modifiers) : KeyboardDevice(InputManager.Current)
    {
        protected override KeyStates GetKeyStatesFromSystem(Key key) => key switch
        {
            Key.LeftCtrl when modifiers.HasFlag(ModifierKeys.Control) => KeyStates.Down,
            Key.LeftShift when modifiers.HasFlag(ModifierKeys.Shift) => KeyStates.Down,
            Key.LeftAlt when modifiers.HasFlag(ModifierKeys.Alt) => KeyStates.Down,
            _ => KeyStates.None,
        };
    }

    /// <summary>
    /// Presses a key where the keyboard focus is, or on <paramref name="on"/>. Returns whether
    /// something reacted to it.
    /// </summary>
    public async Task<bool> Press(Key key, ModifierKeys modifiers = ModifierKeys.None, UIElement? on = null)
    {
        var target = on ?? Keyboard.FocusedElement as UIElement ?? Window;
        var source = PresentationSource.FromVisual(target) ?? PresentationSource.FromVisual(Window);
        var args = new KeyEventArgs(new Keys(modifiers), source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        target.RaiseEvent(args);
        if (!args.Handled)
        {
            args.RoutedEvent = Keyboard.KeyDownEvent;
            target.RaiseEvent(args);
        }
        // Enter and Esc that nothing used press the default and the cancel button.
        if (!args.Handled && modifiers == ModifierKeys.None && key is Key.Enter or Key.Escape)
            args.Handled = AccessKeyManager.ProcessKey(source, key == Key.Enter ? "\r" : "\u001B", isMultiple: false);
        await Settle();
        return args.Handled;
    }

    /// <summary>Clicks a button, also one in a dialog's footer.</summary>
    public async Task Click(string name, DependencyObject? root = null)
    {
        Click(Named<System.Windows.Controls.Primitives.ButtonBase>(name, root ?? Dialog ?? (DependencyObject)Window));
        await Settle();
    }

    private static void Click(System.Windows.Controls.Primitives.ButtonBase button)
    {
        button.IsEnabled.Should().BeTrue("a disabled button can't be clicked");
        var peer = UIElementAutomationPeer.CreatePeerForElement(button);
        if (peer.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle) toggle.Toggle();
        else ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    /// <summary>Presses and releases a mouse button over the element.</summary>
    public async Task MouseClick(UIElement element, MouseButton button = MouseButton.Left)
    {
        foreach (var (preview, bubble) in new[]
                 {
                     (Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent),
                     (Mouse.PreviewMouseUpEvent, Mouse.MouseUpEvent),
                 })
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button) { RoutedEvent = preview };
            element.RaiseEvent(args);
            if (args.Handled) continue;
            args.RoutedEvent = bubble;
            element.RaiseEvent(args);
        }
        await Settle();
    }

    /// <summary>Double-clicks the element.</summary>
    public async Task DoubleClick(UIElement element)
    {
        // Two clicks this close together count as one double click, wherever they come from.
        for (var click = 0; click < 2; click++)
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
            typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(args, [click + 1]);
            element.RaiseEvent(args);
        }
        await Settle();
    }

    /// <summary>
    /// Right-clicks a row and chooses an item in the menu that opens, or in its submenu. Returns
    /// what the menu had to offer.
    /// </summary>
    public async Task<IReadOnlyList<string>> Menu(string row, params string[] path)
    {
        var target = Row(row);
        await MouseClick(target, MouseButton.Right);
        var menu = target.ContextMenu ?? throw new InvalidOperationException($"\"{row}\" has no menu.");
        menu.PlacementTarget = target;
        menu.IsOpen = true;
        await Settle();
        ItemsControl level = menu;
        var labels = level.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToList();
        foreach (var label in path)
        {
            var item = level.Items.OfType<MenuItem>().Single(i => (string)i.Header == label);
            item.IsEnabled.Should().BeTrue($"\"{label}\" is chosen");
            if (label != path[^1]) { level = item; continue; }
            item.Command.Should().NotBeNull($"\"{label}\" has to do something");
            item.Command.CanExecute(item.CommandParameter).Should().BeTrue();
            item.Command.Execute(item.CommandParameter);
        }
        menu.IsOpen = false;
        await Settle();
        return labels;
    }

    /// <summary>Goes to a text field and replaces what is in it, without leaving the field.</summary>
    public async Task Type(TextBox field, string text)
    {
        FocusManager.SetFocusedElement(FocusManager.GetFocusScope(field), field);
        Keyboard.Focus(field);
        field.SelectAll();
        field.SelectedText = text;
        await Settle();
    }

    /// <summary>Moves the keyboard to another element, as Tab or a click there would.</summary>
    public async Task Leave(UIElement field, UIElement to)
    {
        FocusManager.SetFocusedElement(FocusManager.GetFocusScope(to), to);
        Keyboard.Focus(to);
        field.IsKeyboardFocused.Should().BeFalse();
        await Settle();
    }

    // ------------------------------------------------------------------ the connection tree

    /// <summary>The row of a connection or group in the tree.</summary>
    public FrameworkElement Row(string name) =>
        Find<TreeViewItem>(Window).FirstOrDefault(r => r.IsVisible && r.DataContext is TreeItemViewModel item && item.Name == name)
        ?? throw new InvalidOperationException($"\"{name}\" is not in the tree. There are: {string.Join(", ", Rows())}");

    /// <summary>The names in the tree, from top to bottom.</summary>
    public IReadOnlyList<string> Rows() => Find<TreeViewItem>(Window)
        .Where(r => r.IsVisible && r.DataContext is TreeItemViewModel)
        .Select(r => ((TreeItemViewModel)r.DataContext).Name).ToList();
}
