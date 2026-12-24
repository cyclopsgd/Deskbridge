using System.Net;
using System.Windows.Forms.Integration;
using Deskbridge.Core.Pipeline;
using Deskbridge.Protocols.Rdp;

namespace Deskbridge.UiTests.Harness;

/// <summary>A remote session with a plain coloured window in place of the ActiveX control.</summary>
public sealed class FakeSession : IProtocolHost, ISessionView
{
    private readonly FakeServer _server;
    private WindowsFormsHost? _view;

    public FakeSession(FakeServer server, Guid connectionId)
    {
        _server = server;
        ConnectionId = connectionId;
        var colour = System.Drawing.Color.FromArgb(0x1B, 0x3A, 0x5C + (server.Sessions.Count * 40 % 160));
        _view = new WindowsFormsHost { Child = new System.Windows.Forms.TextBox { Multiline = true, BackColor = colour } };
    }

    public Guid ConnectionId { get; }
    public bool IsConnected { get; private set; }
    public bool IsDisposed => _view is null;
    public ConnectionContext? Context { get; private set; }
    public int LastExtendedDisconnectReason { get; private set; }
    public WindowsFormsHost Host => _view ?? throw new ObjectDisposedException(nameof(FakeSession));

    /// <summary>Whether a person looking at the screen sees it.</summary>
    public bool IsOnScreen => _view is { IsVisible: true };

    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler<int>? DisconnectedAfterConnect;
    public event EventHandler? ServerResponded;

    public async Task ConnectAsync(ConnectionContext context)
    {
        Context = context;
        ServerResponded?.Invoke(this, EventArgs.Empty);
        await _server.Answer(context);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        IsConnected = true;
    }

    /// <summary>The connection is lost. 516 is "could not reach the server".</summary>
    public void Drop(int reason = 516, int extended = 0)
    {
        IsConnected = false;
        LastExtendedDisconnectReason = extended;
        DisconnectedAfterConnect?.Invoke(this, reason);
    }

    public Task DisconnectAsync()
    {
        IsConnected = false;
        _ = ErrorOccurred;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _view?.Dispose();
        _view = null;
    }

    public void SetViewportDimensions(int pixelWidth, int pixelHeight, double dpiPercent) { }
    public void UpdateResolution(int pixelWidth, int pixelHeight, double dpiPercent) { }
    public (int Width, int Height) GetSessionResolution() => IsConnected ? (1280, 720) : (0, 0);
}

/// <summary>Stands in for every remote computer.</summary>
public sealed class FakeServer : IProtocolHostFactory
{
    public List<FakeSession> Sessions { get; } = [];

    /// <summary>How the computers answer a connection attempt. They accept everybody at first.</summary>
    public Func<ConnectionContext, Task> Answer { get; set; } = _ => Task.CompletedTask;

    public IProtocolHost Create(Protocol protocol, Guid connectionId)
    {
        var session = new FakeSession(this, connectionId);
        Sessions.Add(session);
        return session;
    }
}

/// <summary>Windows Credential Manager, in memory.</summary>
public sealed class FakeCredentials : ICredentialService
{
    private readonly Dictionary<Guid, NetworkCredential> _saved = [];

    public NetworkCredential? GetForConnection(ConnectionModel connection) => _saved.GetValueOrDefault(connection.Id);
    public void StoreForConnection(ConnectionModel connection, string username, string? domain, string password) =>
        _saved[connection.Id] = new NetworkCredential(username, password, domain);
    public void DeleteForConnection(ConnectionModel connection) => _saved.Remove(connection.Id);
    public NetworkCredential? GetForGroup(Guid groupId) => _saved.GetValueOrDefault(groupId);
    public void StoreForGroup(Guid groupId, string username, string? domain, string password) =>
        _saved[groupId] = new NetworkCredential(username, password, domain);
    public void DeleteForGroup(Guid groupId) => _saved.Remove(groupId);
    public bool HasGroupCredentials(Guid groupId) => _saved.ContainsKey(groupId);

    public NetworkCredential? ResolveInherited(ConnectionModel connection, IConnectionStore connectionStore)
    {
        for (var id = connection.GroupId; id is { } groupId; id = connectionStore.GetGroupById(groupId)?.ParentGroupId)
        {
            if (_saved.TryGetValue(groupId, out var login)) return login;
        }
        return null;
    }
}

/// <summary>The app password, in memory and without the deliberately slow hashing.</summary>
public sealed class FakePassword : IMasterPasswordService
{
    public string? Value { get; set; }
    public string Mode { get; set; } = "password";

    public bool IsMasterPasswordSet() => Value is not null;
    public void SetMasterPassword(string password) => SetMasterPassword(password, "password");
    public void SetMasterPassword(string password, string authMode) => (Value, Mode) = (password, authMode);
    public string GetAuthMode() => Mode;
    public void DeleteAuthFile() => Value = null;
    public bool VerifyMasterPassword(string password) => password == Value;
}
