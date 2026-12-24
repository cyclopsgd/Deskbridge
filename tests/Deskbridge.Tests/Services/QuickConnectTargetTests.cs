using Deskbridge.Core.Models;
using Deskbridge.Core.Services;

namespace Deskbridge.Tests.Services;

public sealed class QuickConnectTargetTests
{
    [Theory]
    [InlineData("server", "server", 3389)]
    [InlineData("  server.lab.example  ", "server.lab.example", 3389)]
    [InlineData("server:3390", "server", 3390)]
    [InlineData("10.0.0.5:3390", "10.0.0.5", 3390)]
    [InlineData("::1", "::1", 3389)]
    [InlineData("fe80::1", "fe80::1", 3389)]
    [InlineData("[::1]:3390", "::1", 3390)]
    [InlineData("[::1]", "::1", 3389)]
    public void Parse_UnderstandsHostsWithAndWithoutPort(string text, string host, int port) =>
        QuickConnectTarget.Parse(text).Should().Be(new QuickConnectTarget(host, port));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("two words")]
    [InlineData("server:")]
    [InlineData("server:abc")]
    [InlineData("server:0")]
    [InlineData("server:65536")]
    [InlineData(":3389")]
    [InlineData("a:b:c")]
    [InlineData("[::1")]
    [InlineData("[::1]x")]
    [InlineData("[::1x:3389")]
    [InlineData("[server]:3389")]
    public void Parse_RejectsWhatCannotBeAServer(string? text) => QuickConnectTarget.Parse(text).Should().BeNull();

    [Fact]
    public void ToConnection_AsksForTheLogin_AndDoesNotTrustTheServerBlindly()
    {
        var connection = new QuickConnectTarget("server", 3390).ToConnection();

        (connection.Name, connection.Hostname, connection.Port).Should().Be(("server", "server", 3390));
        connection.CredentialMode.Should().Be(CredentialMode.Prompt);
        connection.AuthenticationLevel.Should().Be(2);
    }
}
