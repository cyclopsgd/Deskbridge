using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Deskbridge.Core.Events;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;

namespace Deskbridge.ViewModels;

/// <summary>
/// One computer on the home page: a saved connection, or the address that was typed.
/// </summary>
public sealed record HomeItem(string Name, string Detail, string When, bool IsOpen, ConnectionModel Connection, bool IsAddress)
{
    public static HomeItem For(ConnectionModel connection, bool isOpen, DateTime now) => new(
        string.IsNullOrWhiteSpace(connection.Name) ? connection.Hostname : connection.Name,
        connection.Hostname,
        isOpen ? "Open now"
            : connection.LastUsedAt is { } used ? Describe(ToLocal(used), now)
            : "",
        isOpen,
        connection,
        IsAddress: false);

    public static HomeItem For(string typed, QuickConnectTarget target) => new(
        $"Connect to {typed}", "Asks who to sign in as. Not added to your list.", "", false, target.ToConnection(), IsAddress: true);

    /// <summary>"Today, 09:15", "Yesterday, 16:20", "Monday", "12 December" or "3 May 2025".</summary>
    internal static string Describe(DateTime used, DateTime now)
    {
        // The app is in English whatever Windows is set to. The clock follows Windows: 16:20 or 4:20 PM.
        var english = CultureInfo.InvariantCulture;
        var time = used.ToString("t", CultureInfo.CurrentCulture);
        return (now.Date - used.Date).Days switch
        {
            <= 0 => $"Today, {time}",
            1 => $"Yesterday, {time}",
            < 7 => used.ToString("dddd", english),
            _ when used.Year == now.Year => used.ToString("d MMMM", english),
            _ => used.ToString("d MMMM yyyy", english),
        };
    }

    private static DateTime ToLocal(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
}

/// <summary>
/// The home page: one box that takes a name from the list or any address, and the computers that
/// were used last.
/// </summary>
public partial class HomeViewModel : ObservableObject
{
    private const int MaxRecent = 9;
    private const int MaxMatches = 8;

    private readonly IConnectionStore _store;
    private readonly IConnectionQuery _query;
    private readonly ITabHostManager _tabs;
    private readonly IEventBus _bus;

    public HomeViewModel(IConnectionStore store, ITabHostManager tabs, IEventBus bus)
    {
        _store = store;
        _query = new ConnectionQueryService(store);
        _tabs = tabs;
        _bus = bus;
    }

    /// <summary>What is typed in the box.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearching))]
    [NotifyPropertyChangedFor(nameof(ShowNothingUsedYet))]
    public partial string Text { get; set; } = "";

    /// <summary>The match that Enter opens.</summary>
    [ObservableProperty]
    public partial HomeItem? Selected { get; set; }

    /// <summary>What was typed is not in the list and can't be an address either.</summary>
    [ObservableProperty]
    public partial bool HasNoMatches { get; private set; }

    /// <summary>The list of connections is empty: the page offers to fill it.</summary>
    [ObservableProperty]
    public partial bool HasNoConnections { get; private set; }

    public ObservableCollection<HomeItem> Recent { get; } = [];
    public ObservableCollection<HomeItem> Matches { get; } = [];

    public bool IsSearching => !string.IsNullOrWhiteSpace(Text);
    public bool ShowNothingUsedYet => !IsSearching && Recent.Count == 0;

    partial void OnTextChanged(string value) => UpdateMatches();

    /// <summary>Call when the page comes on screen and when connections or open tabs change.</summary>
    public void Refresh()
    {
        var now = DateTime.Now;
        Recent.Clear();
        foreach (var connection in _query.GetRecent(MaxRecent)) Recent.Add(HomeItem.For(connection, IsOpen(connection), now));
        HasNoConnections = _store.GetAll().Count == 0;
        OnPropertyChanged(nameof(ShowNothingUsedYet));
        UpdateMatches();
    }

    private bool IsOpen(ConnectionModel connection) => _tabs.TryGetExistingTab(connection.Id, out _);

    private void UpdateMatches()
    {
        Matches.Clear();
        var text = Text.Trim();
        if (text.Length > 0)
        {
            var now = DateTime.Now;
            var target = QuickConnectTarget.Parse(text);
            // Ordering keeps the search's own order within each half.
            var found = _query.Search(text)
                .OrderByDescending(c => IsExactly(c, text, target))
                .Take(MaxMatches)
                .ToList();
            foreach (var connection in found) Matches.Add(HomeItem.For(connection, IsOpen(connection), now));

            if (target is not null && !found.Any(c => IsExactly(c, text, target)))
            {
                // The search also finds names that only resemble the text. Enter must not open one
                // of those, or 10.0.0.50, for somebody who typed the address 10.0.0.5.
                var meansAddress = IsWholeIpAddress(target.Hostname)
                    || (text.AsSpan().ContainsAny('.', ':') && !found.Any(c => Contains(c, text)));
                Matches.Insert(meansAddress ? 0 : Matches.Count, HomeItem.For(text, target));
            }
        }
        Selected = Matches.FirstOrDefault();
        HasNoMatches = text.Length > 0 && Matches.Count == 0;
    }

    private static bool IsExactly(ConnectionModel connection, string text, QuickConnectTarget? target) =>
        connection.Name.Equals(text, StringComparison.OrdinalIgnoreCase)
        || (target is not null
            && connection.Port == target.Port
            && connection.Hostname.Equals(target.Hostname, StringComparison.OrdinalIgnoreCase));

    private static bool Contains(ConnectionModel connection, string text) =>
        connection.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
        || connection.Hostname.Contains(text, StringComparison.OrdinalIgnoreCase);

    private static bool IsWholeIpAddress(string host) =>
        IPAddress.TryParse(host, out var ip)
        && (ip.AddressFamily != AddressFamily.InterNetwork || host.Count(c => c == '.') == 3);

    /// <summary>The arrow keys. Stops at both ends.</summary>
    public void MoveSelection(int by)
    {
        if (Matches.Count == 0) return;
        var from = Selected is null ? -1 : Matches.IndexOf(Selected);
        Selected = Matches[Math.Clamp(from + by, 0, Matches.Count - 1)];
    }

    /// <summary>Enter, or the Connect button: opens the selected match.</summary>
    [RelayCommand]
    private void Connect() => Open(Selected);

    /// <summary>Goes to the computer's tab, or opens one. The box is emptied when the tab opens.</summary>
    [RelayCommand]
    private void Open(HomeItem? item)
    {
        if (item is null) return;
        if (_tabs.TryGetExistingTab(item.Connection.Id, out _))
        {
            Text = "";
            _tabs.SwitchTo(item.Connection.Id);
            return;
        }
        // The saved connection as it is now. It can have been edited or deleted since the page was filled.
        var connection = item.IsAddress ? item.Connection : _store.GetById(item.Connection.Id);
        if (connection is null) Refresh();
        else _bus.Publish(new ConnectionRequestedEvent(connection));
    }
}
