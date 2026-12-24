using System.IO;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Logging;

namespace Deskbridge.Tests.Services;

/// <summary>The connections file is the one thing nobody can recreate. It must survive everything.</summary>
public sealed class JsonConnectionStoreDamageTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private string FilePath => Path.Combine(_folder.Path, "connections.json");

    public void Dispose() => _folder.Dispose();

    private JsonConnectionStore Loaded()
    {
        var store = new JsonConnectionStore(FilePath);
        store.Load();
        return store;
    }

    private static ConnectionModel Server(string name) => new() { Name = name, Hostname = name };

    [Fact]
    public void ADamagedFile_IsKept_AndTheBackupIsUsed()
    {
        Loaded().Save(Server("one"));
        Loaded();  // a good start makes the backup
        const string damaged = """{ "version": 1, "connections": [ { "name": "on""";
        File.WriteAllText(FilePath, damaged);

        var store = Loaded();

        store.GetAll().Should().ContainSingle().Which.Name.Should().Be("one");
        store.LoadProblem.Should().Contain("backup").And.Contain("connections.damaged-");
        store.Save(Server("two"));
        Loaded().GetAll().Should().HaveCount(2);
        var kept = Directory.GetFiles(_folder.Path, "connections.damaged-*.json").Should().ContainSingle().Subject;
        File.ReadAllText(kept).Should().Be(damaged);
    }

    [Fact]
    public void ADamagedFileWithoutABackup_IsKept()
    {
        File.WriteAllText(FilePath, "garbage");

        var store = Loaded();
        store.Save(Server("new"));

        store.LoadProblem.Should().Contain("no backup");
        var kept = Directory.GetFiles(_folder.Path, "connections.damaged-*.json").Should().ContainSingle().Subject;
        File.ReadAllText(kept).Should().Be("garbage");
    }

    [Fact]
    public void AFileThatCannotBeOpened_IsNeverOverwritten()
    {
        Loaded().Save(Server("one"));
        var store = new JsonConnectionStore(FilePath);
        using (File.Open(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.Load();
        }

        store.LoadProblem.Should().Contain("still there");
        var act = () => store.Save(Server("two"));
        act.Should().Throw<IOException>("the list in memory is empty, and saving it would erase the file");
        Loaded().GetAll().Should().ContainSingle().Which.Name.Should().Be("one");
    }

    [Fact]
    public void AFileFromANewerVersion_IsKept()
    {
        File.WriteAllText(FilePath, """{"version":2,"connections":[{"id":"6f0d3c52-4a4b-4d0b-9a63-1d0f0f0a0001","name":"one","hostname":"one"}],"groups":[]}""");

        var store = Loaded();

        store.GetAll().Should().ContainSingle();
        store.LoadProblem.Should().Contain("newer version");
        Directory.GetFiles(_folder.Path, "connections.newer-*.json").Should().ContainSingle();
    }

    [Fact]
    public void AnEditThatWasNeverWritten_DoesNotReachTheDiskLater()
    {
        var store = Loaded();
        var one = Server("one");
        store.Save(one);
        Directory.CreateDirectory(FilePath + ".tmp");
        store.GetAll()[0].Hostname = "changed";
        FluentActions.Invoking(() => store.Save(store.GetAll()[0])).Should().Throw<Exception>();
        Directory.Delete(FilePath + ".tmp");

        store.Save(Server("two"));

        Loaded().GetById(one.Id)!.Hostname.Should().Be("one");
    }

    [Fact]
    public void GroupsThatContainEachOther_AndReferencesToNothing_AreRepaired()
    {
        const string a = "6f0d3c52-4a4b-4d0b-9a63-1d0f0f0a0001", b = "6f0d3c52-4a4b-4d0b-9a63-1d0f0f0a0002", gone = "6f0d3c52-4a4b-4d0b-9a63-1d0f0f0a0009";
        File.WriteAllText(FilePath, $$"""
            {"version":1,
             "groups":[{"id":"{{a}}","name":"a","parentGroupId":"{{b}}"},{"id":"{{b}}","name":"b","parentGroupId":"{{a}}"}],
             "connections":[{"id":"{{a}}","name":"same id as a group","hostname":"x"},{"id":"{{gone}}","name":"lost","hostname":"y","groupId":"{{gone}}"}]}
            """);

        var store = Loaded();

        store.GetGroups().Should().ContainSingle(g => g.ParentGroupId == null);
        store.GetGroups().Select(g => g.Id).Should().NotIntersectWith(store.GetAll().Select(c => c.Id));
        store.GetAll().Should().OnlyContain(c => c.GroupId == null);
    }
}
