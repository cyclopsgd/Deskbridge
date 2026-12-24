using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Serilog;

namespace Deskbridge.Core.Services;

/// <summary>
/// Connections and groups in <c>%AppData%/Deskbridge/connections.json</c>.
///
/// <para>This file is the one thing in the app that cannot be recreated, so:</para>
/// <list type="bullet">
/// <item>A file that cannot be read is never overwritten. A damaged one is copied aside and the
/// backup from the last good start is used; one that cannot be opened at all blocks saving.
/// <see cref="LoadProblem"/> says what happened.</item>
/// <item>Memory only changes when the disk did. After a failed write the store goes back to what
/// the file holds, and the caller gets the exception.</item>
/// </list>
/// </summary>
public sealed class JsonConnectionStore : IConnectionStore
{
    private const int SupportedVersion = 1;

    private readonly string _filePath;
    private ConnectionsFile _data = new();

    /// <summary>The last state that was loaded or written, to go back to when a write fails.</summary>
    private string? _committed;

    /// <summary>Why saving is off, or null when it is on.</summary>
    private string? _savingBlocked;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private sealed class ConnectionsFile
    {
        public int Version { get; set; } = SupportedVersion;
        public List<ConnectionModel> Connections { get; set; } = [];
        public List<ConnectionGroup> Groups { get; set; } = [];
    }

    public JsonConnectionStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Deskbridge",
            "connections.json"))
    {
    }

    public JsonConnectionStore(string filePath)
    {
        _filePath = filePath;
    }

    /// <summary>Copy of the file as it was the last time it loaded without problems.</summary>
    internal string BackupPath => Path.ChangeExtension(_filePath, ".backup.json");

    public string? LoadProblem { get; private set; }

    public void Load()
    {
        LoadProblem = null;
        _savingBlocked = null;
        _committed = null;
        _data = new ConnectionsFile();
        if (!File.Exists(_filePath)) return;

        string json;
        try
        {
            json = ReadPatiently();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "connections.json could not be opened; saving is off");
            _savingBlocked = "The connections file could not be opened when Deskbridge started, so "
                + "nothing can be saved. Restart Deskbridge to try again.";
            LoadProblem = "Your connections could not be loaded because the file is in use or not "
                + "accessible. They are still there. Close whatever is using it and restart Deskbridge.";
            return;
        }

        try
        {
            Use(json);
        }
        catch (JsonException ex)
        {
            Log.Error(ex, "connections.json is damaged");
            LoadFromBackup(SetAside("damaged"));
            return;
        }

        if (_data.Version > SupportedVersion)
        {
            Log.Warning("connections.json version {Version} is newer than supported ({Supported})", _data.Version, SupportedVersion);
            LoadProblem = "Your connections were last saved by a newer version of Deskbridge, so some "
                + $"details may be missing. The original file is kept as {SetAside("newer")}.";
            return;
        }

        TryCopy(_filePath, BackupPath);
    }

    private void Use(string json)
    {
        _data = Parse(json);
        _committed = JsonSerializer.Serialize(_data, _jsonOptions);  // after repairs, so ids stay the same
    }

    /// <summary>
    /// Phase 21 (PERF-03): async load wrapper. Dispatches sync Load() to the threadpool
    /// via Task.Run so file I/O + JSON parse run off the calling (UI) thread. Sync Load()
    /// remains the canonical implementation; this is purely a dispatch shim per D-06.
    /// </summary>
    public Task LoadAsync() => Task.Run(Load);

    /// <summary>A virus scanner or backup can hold the file for a moment, so tries for two seconds.</summary>
    private string ReadPatiently()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(_filePath, Encoding.UTF8);
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(200);
            }
        }
    }

    private void LoadFromBackup(string damagedCopy)
    {
        try
        {
            if (File.Exists(BackupPath))
            {
                Use(File.ReadAllText(BackupPath, Encoding.UTF8));
                LoadProblem = $"The connections file was damaged. Deskbridge loaded the backup from {File.GetLastWriteTime(BackupPath):g}. "
                    + $"The damaged file is kept as {damagedCopy}.";
                return;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "The backup of connections.json could not be used either");
        }

        _data = new ConnectionsFile();
        LoadProblem = "The connections file was damaged and there is no backup to load, so the list is "
            + $"empty. The damaged file is kept as {damagedCopy}.";
    }

    /// <summary>Copies the file aside before anything can replace it. Returns the copy's name.</summary>
    private string SetAside(string why)
    {
        var name = $"{Path.GetFileNameWithoutExtension(_filePath)}.{why}-{DateTime.Now:yyyyMMdd-HHmmss}.json";
        if (TryCopy(_filePath, Path.Combine(Path.GetDirectoryName(_filePath) ?? "", name))) return name;

        _savingBlocked = "The connections file could not be read, and no copy of it could be made. "
            + "Nothing is saved, so that it is not overwritten.";
        return Path.GetFileName(_filePath);
    }

    private static bool TryCopy(string from, string to)
    {
        try
        {
            File.Copy(from, to, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not copy the connections file");
            return false;
        }
    }

    private static ConnectionsFile Parse(string json)
    {
        var data = JsonSerializer.Deserialize<ConnectionsFile>(json, _jsonOptions)
            ?? throw new JsonException("The file contains no data.");
        Repair(data);
        return data;
    }

    /// <summary>
    /// Puts right what would otherwise break the tree or hide a connection from it: missing lists,
    /// two items with one id, folders that contain themselves, and references to folders that are gone.
    /// </summary>
    private static void Repair(ConnectionsFile data)
    {
        data.Connections = (data.Connections ?? []).Where(c => c is not null).ToList();
        data.Groups = (data.Groups ?? []).Where(g => g is not null).ToList();

        var ids = new HashSet<Guid>();
        foreach (var group in data.Groups)
        {
            while (!ids.Add(group.Id)) group.Id = Guid.NewGuid();
        }
        foreach (var connection in data.Connections)
        {
            while (!ids.Add(connection.Id)) connection.Id = Guid.NewGuid();
        }

        var groups = data.Groups.ToDictionary(g => g.Id);
        foreach (var group in data.Groups)
        {
            if (group.ParentGroupId is { } id && !groups.ContainsKey(id)) group.ParentGroupId = null;
        }
        foreach (var group in data.Groups)
        {
            var seen = new HashSet<Guid>();
            for (var parent = group.ParentGroupId; parent is { } id && seen.Add(id); parent = groups[id].ParentGroupId)
            {
                if (id != group.Id) continue;
                group.ParentGroupId = null;
                break;
            }
        }
        foreach (var connection in data.Connections)
        {
            if (connection.GroupId is { } id && !groups.ContainsKey(id)) connection.GroupId = null;
        }
    }

    public IReadOnlyList<ConnectionModel> GetAll() => _data.Connections.AsReadOnly();

    public ConnectionModel? GetById(Guid id) =>
        _data.Connections.FirstOrDefault(c => c.Id == id);

    public void Save(ConnectionModel connection) => Commit(() => Upsert(connection));

    public void RecordLastUsed(Guid id, DateTime whenUtc)
    {
        if (GetById(id) is not { } connection) return;
        Commit(() => connection.LastUsedAt = whenUtc);
    }

    public void Delete(Guid id) => Commit(() => _data.Connections.RemoveAll(c => c.Id == id));

    public IReadOnlyList<ConnectionGroup> GetGroups() => _data.Groups.AsReadOnly();

    public ConnectionGroup? GetGroupById(Guid id) =>
        _data.Groups.FirstOrDefault(g => g.Id == id);

    public void SaveGroup(ConnectionGroup group) => Commit(() => Upsert(group));

    public void DeleteGroup(Guid groupId) => Commit(() => RemoveGroup(groupId));

    /// <summary>
    /// Persists multiple connections and groups in a single atomic file write.
    /// Upserts by Id -- existing items are updated, new items are added.
    /// Groups are processed before connections to prevent transient orphans.
    /// </summary>
    /// <remarks>
    /// Callers MUST publish <see cref="Core.Events.ConnectionDataChangedEvent"/>
    /// after calling this method to notify the tree and other subscribers.
    /// </remarks>
    public void SaveBatch(IEnumerable<ConnectionModel> connections, IEnumerable<ConnectionGroup> groups) =>
        Commit(() =>
        {
            foreach (var group in groups) Upsert(group);
            foreach (var connection in connections) Upsert(connection);
        });

    public void DeleteBatch(IEnumerable<Guid> connectionIds, IEnumerable<Guid> groupIds) =>
        Commit(() =>
        {
            // Connections first, so that removing a group does not move them to the top level.
            var ids = connectionIds.ToHashSet();
            _data.Connections.RemoveAll(c => ids.Contains(c.Id));
            foreach (var groupId in groupIds) RemoveGroup(groupId);
        });

    private void Upsert(ConnectionModel connection)
    {
        var existing = _data.Connections.FindIndex(c => c.Id == connection.Id);
        if (existing < 0)
        {
            _data.Connections.Add(connection);
            return;
        }
        connection.UpdatedAt = DateTime.UtcNow;
        _data.Connections[existing] = connection;
    }

    private void Upsert(ConnectionGroup group)
    {
        var existing = _data.Groups.FindIndex(g => g.Id == group.Id);
        if (existing >= 0) _data.Groups[existing] = group;
        else _data.Groups.Add(group);
    }

    /// <summary>Removes a group. Whatever is still in it moves to the top level.</summary>
    private void RemoveGroup(Guid groupId)
    {
        _data.Groups.RemoveAll(g => g.Id == groupId);
        foreach (var child in _data.Groups.Where(g => g.ParentGroupId == groupId)) child.ParentGroupId = null;
        foreach (var connection in _data.Connections.Where(c => c.GroupId == groupId)) connection.GroupId = null;
    }

    /// <summary>
    /// Makes a change and writes it. If either fails, goes back to the last written state. It re-reads
    /// that rather than undoing the change, because callers may have edited the live objects before
    /// calling, and an edit that was never written must not reach the disk with a later save.
    /// </summary>
    private void Commit(Action change)
    {
        try
        {
            if (_savingBlocked is not null) throw new IOException(_savingBlocked);
            change();
            var json = JsonSerializer.Serialize(_data, _jsonOptions);
            WriteAtomically(json);
            _committed = json;
        }
        catch
        {
            _data = _committed is null ? new ConnectionsFile() : Parse(_committed);
            throw;
        }
    }

    private void WriteAtomically(string json)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tmpPath = _filePath + ".tmp";
        using (var stream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true)) writer.Write(json);
            // On the disk before the rename, or a power cut can leave an empty file under the real name.
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmpPath, _filePath, overwrite: true);
    }
}
