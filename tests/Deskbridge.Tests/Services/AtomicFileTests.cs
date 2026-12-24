using System.IO;
using System.Text;
using Deskbridge.Core.Services;
using Deskbridge.Tests.Logging;

namespace Deskbridge.Tests.Services;

/// <summary>A virus scanner or backup program that has the file open must not cost a change.</summary>
public sealed class AtomicFileTests : IDisposable
{
    private readonly TempDirScope _folder = new();
    private string FilePath => Path.Combine(_folder.Path, "settings.json");

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task AFileInUseForAMoment_IsStillWritten()
    {
        AtomicFile.Write(FilePath, "old", Encoding.UTF8);
        var reader = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var write = Task.Run(() => AtomicFile.Write(FilePath, "new", Encoding.UTF8), TestContext.Current.CancellationToken);
        while (!File.Exists(FilePath + ".tmp")) await Task.Delay(5, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);  // time to run into the open file
        await reader.DisposeAsync();
        await write;

        File.ReadAllText(FilePath).Should().Be("new");
        File.Exists(FilePath + ".tmp").Should().BeFalse();
    }

    [Fact]
    public void AFileInUseTheWholeTime_IsLeftWhole_AndSaysSo()
    {
        AtomicFile.Write(FilePath, "old", Encoding.UTF8);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var write = () => AtomicFile.Write(FilePath, "new", Encoding.UTF8);
            write.Should().Throw<Exception>();
        }
        File.ReadAllText(FilePath).Should().Be("old");
    }
}
