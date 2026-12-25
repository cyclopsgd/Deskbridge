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
    public void AFileInUseForAMoment_IsStillWritten()
    {
        AtomicFile.Write(FilePath, "old", Encoding.UTF8);
        var reader = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        var waits = 0;
        AtomicFile.Write(FilePath, "new", Encoding.UTF8, wait: () => { if (++waits == 3) reader.Dispose(); });

        waits.Should().Be(3);
        File.ReadAllText(FilePath).Should().Be("new");
        File.Exists(FilePath + ".tmp").Should().BeFalse();
    }

    [Fact]
    public void AFileInUseTheWholeTime_IsLeftWhole_AndSaysSo()
    {
        AtomicFile.Write(FilePath, "old", Encoding.UTF8);
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var write = () => AtomicFile.Write(FilePath, "new", Encoding.UTF8, wait: () => { });
            write.Should().Throw<Exception>();
        }
        File.ReadAllText(FilePath).Should().Be("old");
    }
}
