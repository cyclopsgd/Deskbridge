using AdysTech.CredentialManager;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;

namespace Deskbridge.Tests;

public sealed class CredentialMigrationTests
{
    [Fact]
    public void BuildConnectionTarget_ReturnsDesKbridgeConnFormat()
    {
        var id = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var target = WindowsCredentialService.BuildConnectionTarget(id);
        target.Should().Be("DESKBRIDGE/CONN/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    }

    [Fact]
    public void BuildConnectionTarget_UsesConnectionId_NotHostname()
    {
        var id = Guid.NewGuid();
        var target = WindowsCredentialService.BuildConnectionTarget(id);
        target.Should().StartWith("DESKBRIDGE/CONN/");
        target.Should().EndWith(id.ToString());
    }

    [Fact]
    public void BuildLegacyTarget_ReturnsTermsrvFormat()
    {
        var target = WindowsCredentialService.BuildLegacyTarget("server1.local");
        target.Should().Be("TERMSRV/server1.local");
    }

    // These two use the real Windows Credential Manager, under names nothing else has.

    private static readonly System.Net.NetworkCredential Login = new("bob", "old-secret", "CORP");

    private static (ConnectionModel, IConnectionStore) Connection(CredentialMode mode)
    {
        var connection = new ConnectionModel
        {
            Name = "legacy", Hostname = $"deskbridge-test-{Guid.NewGuid():N}", CredentialMode = mode,
        };
        var store = Substitute.For<IConnectionStore>();
        store.GetAll().Returns([connection]);
        return (connection, store);
    }

    [Fact]
    public void CopyLegacyLogins_CopiesTheLogin_AndLeavesTheOriginal()
    {
        var (connection, store) = Connection(CredentialMode.Own);
        var service = new WindowsCredentialService();
        var legacy = WindowsCredentialService.BuildLegacyTarget(connection.Hostname);
        CredentialManager.SaveCredentials(legacy, Login, CredentialType.Generic);
        try
        {
            service.CopyLegacyLogins(store).Should().Be(1);
            service.GetForConnection(connection)!.Password.Should().Be("old-secret");
            CredentialManager.GetCredentials(legacy, CredentialType.Generic).Should().NotBeNull(
                "Windows' own Remote Desktop app uses the same entry");

            service.CopyLegacyLogins(store).Should().Be(0, "the connection has its login now");
        }
        finally
        {
            CredentialManager.RemoveCredentials(legacy, CredentialType.Generic);
            service.DeleteForConnection(connection);
        }
    }

    [Theory]
    [InlineData(CredentialMode.Inherit)]
    [InlineData(CredentialMode.Prompt)]
    public void CopyLegacyLogins_SkipsConnectionsWithoutALoginOfTheirOwn(CredentialMode mode)
    {
        var (connection, store) = Connection(mode);
        var service = new WindowsCredentialService();
        var legacy = WindowsCredentialService.BuildLegacyTarget(connection.Hostname);
        CredentialManager.SaveCredentials(legacy, Login, CredentialType.Generic);
        try
        {
            service.CopyLegacyLogins(store).Should().Be(0);
            service.GetForConnection(connection).Should().BeNull();
        }
        finally
        {
            CredentialManager.RemoveCredentials(legacy, CredentialType.Generic);
        }
    }
}
