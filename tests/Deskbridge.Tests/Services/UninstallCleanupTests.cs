using System.IO;
using Deskbridge.Core.Services;
using Deskbridge.Core.Settings;
using Deskbridge.Tests.Logging;

namespace Deskbridge.Tests.Services;

/// <summary>Uninstalling may only delete the person's data when they switched that on.</summary>
public sealed class UninstallCleanupTests : IDisposable
{
    private readonly TempDirScope _temp = new();
    private string Data => Path.Combine(_temp.Path, "Deskbridge");

    public UninstallCleanupTests()
    {
        Directory.CreateDirectory(Path.Combine(Data, "logs"));
        File.WriteAllText(Path.Combine(Data, "connections.json"), "{}");
    }

    public void Dispose() => _temp.Dispose();

    private void ShouldKeepEverything()
    {
        UninstallCleanup.Run(Data).Should().BeFalse();
        File.Exists(Path.Combine(Data, "connections.json")).Should().BeTrue();
        Directory.Exists(Path.Combine(Data, "logs")).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"uninstall":null}""")]
    [InlineData("""{"uninstall":{"cleanUpOnUninstall":false}}""")]
    [InlineData("""{"uninstall":{"cleanUpOnUninstall":"true"}}""")]
    public void WithoutAClearYes_KeepsTheData(string? settings)
    {
        if (settings is not null) File.WriteAllText(Path.Combine(Data, "settings.json"), settings);
        ShouldKeepEverything();
    }

    [Fact]
    public async Task ReadsTheSwitchAsTheAppSavesIt()
    {
        var settings = new WindowStateService(Path.Combine(Data, "settings.json"));

        await settings.SaveAsync(new AppSettings { Uninstall = new UninstallRecord(false) }, TestContext.Current.CancellationToken);
        ShouldKeepEverything();

        await settings.SaveAsync(new AppSettings { Uninstall = new UninstallRecord(true) }, TestContext.Current.CancellationToken);
        UninstallCleanup.Run(Data).Should().BeTrue();
        Directory.Exists(Data).Should().BeFalse();
    }

    [Fact]
    public void AFolderThatIsNotThere_IsNoError() => UninstallCleanup.Run(Path.Combine(_temp.Path, "nothing")).Should().BeFalse();
}
