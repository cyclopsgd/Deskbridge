using System.IO;
using System.Text;
using Deskbridge.Core.Models;
using Deskbridge.Core.Services;
using FluentAssertions;

namespace Deskbridge.Tests.Import;

public class MRemoteNGImporterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly MRemoteNGImporter _importer = new();

    private static Stream GetFixtureStream()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "sample-confcons.xml");
        return File.OpenRead(path);
    }

    private static MemoryStream ToStream(string content)
        => new(Encoding.UTF8.GetBytes(content));

    // Test 1: ParseAsync with valid confCons.xml returns ImportResult with correct total connections count
    [Fact]
    public async Task ParseAsync_ValidFile_ReturnsTotalConnectionsCount()
    {
        using var stream = GetFixtureStream();
        var result = await _importer.ParseAsync(stream, Ct);
        result.TotalConnections.Should().Be(5);
    }

    // Test 2: ParseAsync with valid confCons.xml returns ImportResult with correct total folders count
    [Fact]
    public async Task ParseAsync_ValidFile_ReturnsTotalFoldersCount()
    {
        using var stream = GetFixtureStream();
        var result = await _importer.ParseAsync(stream, Ct);
        result.TotalFolders.Should().Be(2);
    }

    // Test 3: ParseAsync preserves folder/connection hierarchy (children nested under containers)
    [Fact]
    public async Task ParseAsync_ValidFile_PreservesHierarchy()
    {
        using var stream = GetFixtureStream();
        var result = await _importer.ParseAsync(stream, Ct);

        // Root should have 3 items: 2 containers + 1 connection
        result.RootNodes.Should().HaveCount(3);

        // First container "Production Servers" should have 2 children
        var prod = result.RootNodes[0];
        prod.Name.Should().Be("Production Servers");
        prod.Type.Should().Be(ImportNodeType.Container);
        prod.Children.Should().HaveCount(2);

        // Second container "Dev Environment" should have 2 children
        var dev = result.RootNodes[1];
        dev.Name.Should().Be("Dev Environment");
        dev.Type.Should().Be(ImportNodeType.Container);
        dev.Children.Should().HaveCount(2);

        // Third item is a standalone connection
        var standalone = result.RootNodes[2];
        standalone.Name.Should().Be("Standalone Server");
        standalone.Type.Should().Be(ImportNodeType.Connection);
        standalone.Children.Should().BeEmpty();
    }

    // Test 4: ParseAsync maps RDP protocol correctly
    [Fact]
    public async Task ParseAsync_RdpProtocol_MappedCorrectly()
    {
        using var stream = GetFixtureStream();
        var result = await _importer.ParseAsync(stream, Ct);

        var webServer = result.RootNodes[0].Children[0];
        webServer.Protocol.Should().Be(Protocol.Rdp);
    }

    // Test 5: ParseAsync maps SSH2 protocol to Protocol.Ssh
    [Fact]
    public async Task ParseAsync_Ssh2Protocol_MappedToSsh()
    {
        using var stream = GetFixtureStream();
        var result = await _importer.ParseAsync(stream, Ct);

        var devLinux = result.RootNodes[1].Children[0];
        devLinux.Name.Should().Be("Dev Linux Box");
        devLinux.Protocol.Should().Be(Protocol.Ssh);
    }

    // Test 6: something that is not RDP must not turn into an RDP connection
    [Fact]
    public async Task ParseAsync_UnknownProtocol_IsNotTakenForRdp()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections Name="Connections" FullFileEncryption="false" ConfVersion="2.6">
                <Node Name="Telnet Box" Type="Connection"
                      Protocol="Telnet" Hostname="telnet.local" Port="23"
                      Username="" Domain="" Description="" />
            </Connections>
            """;
        using var stream = ToStream(xml);
        var result = await _importer.ParseAsync(stream, Ct);

        result.RootNodes[0].Protocol.Should().Be(Protocol.Other);
        result.RootNodes[0].ProtocolName.Should().Be("Telnet");
    }

    // Test 7: ParseAsync ignores Password attribute (imported nodes have no password data)
    [Fact]
    public async Task ParseAsync_PasswordAttribute_IsIgnored()
    {
        using var stream = GetFixtureStream();
        var result = await _importer.ParseAsync(stream, Ct);

        // ImportedNode record has no password field -- the fact that it compiles
        // and returns data without password proves the attribute is skipped.
        // We verify the node otherwise parses correctly.
        var webServer = result.RootNodes[0].Children[0];
        webServer.Name.Should().Be("Web Server 01");
        webServer.Hostname.Should().Be("web01.prod.local");
    }

    // Test 8: ParseAsync with FullFileEncryption="True" throws ImportException with user-friendly message
    [Fact]
    public async Task ParseAsync_EncryptedFile_ThrowsImportException()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections Name="Connections" FullFileEncryption="True" ConfVersion="2.6">
                <Node Name="Server" Type="Connection" Protocol="RDP"
                      Hostname="server.local" Port="3389" Username="" Domain="" Description="" />
            </Connections>
            """;
        using var stream = ToStream(xml);

        var act = () => _importer.ParseAsync(stream, Ct);

        await act.Should().ThrowAsync<ImportException>()
            .WithMessage("*encrypted*export*unencrypted*");
    }

    // mRemoteNG writes "true", older versions "True"
    [Fact]
    public async Task ParseAsync_EncryptedFileInLowerCase_ThrowsImportException()
    {
        using var stream = ToStream("""<Connections FullFileEncryption="true" ConfVersion="2.7">c29tZXRoaW5n</Connections>""");

        var act = () => _importer.ParseAsync(stream, Ct);

        await act.Should().ThrowAsync<ImportException>().WithMessage("*encrypted*");
    }

    [Theory]
    [InlineData("""<configuration><Node Name="x" /></configuration>""", "*not an mRemoteNG*")]
    [InlineData("""<Connections FullFileEncryption="false" />""", "*no connections*")]
    public async Task ParseAsync_NothingToImport_SaysSo(string xml, string message)
    {
        using var stream = ToStream(xml);

        var act = () => _importer.ParseAsync(stream, Ct);

        await act.Should().ThrowAsync<ImportException>().WithMessage(message);
    }

    // The attributes as mRemoteNG 1.76/1.77 writes them
    [Fact]
    public async Task ParseAsync_FileWrittenByMRemoteNG_KeepsNotesAndRdpSettings()
    {
        using var stream = ToStream("""
            <?xml version="1.0" encoding="utf-8"?>
            <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" Export="false" FullFileEncryption="false" ConfVersion="2.6">
                <Node Name="Careful" Type="Connection" Descr="In rack 4" Hostname="a" Protocol="RDP" Port="3389" UseCredSsp="false" RDPAuthenticationLevel="AuthRequired" />
                <Node Name="Default" Type="Connection" Descr="" Hostname="b" Protocol="RDP" Port="99999" UseCredSsp="true" RDPAuthenticationLevel="NoAuth" />
                <Node Name="" Type="Connection" Hostname="c" />
            </mrng:Connections>
            """);

        var nodes = (await _importer.ParseAsync(stream, Ct)).RootNodes;

        nodes[0].Description.Should().Be("In rack 4");
        nodes[0].AuthenticationLevel.Should().Be(1);
        nodes[0].EnableCredSspSupport.Should().BeFalse();
        nodes[1].Description.Should().BeNull();
        nodes[1].AuthenticationLevel.Should().Be(0);
        nodes[1].Port.Should().Be(3389, "99999 is not a port");
        nodes[2].Name.Should().Be("c", "an entry without a name shows its hostname");
        nodes[2].AuthenticationLevel.Should().Be(2, "a file that does not say gets Deskbridge's default");
    }

    // Test 9: ParseAsync with invalid XML (non-XML content) throws ImportException
    [Fact]
    public async Task ParseAsync_InvalidXml_ThrowsImportException()
    {
        using var stream = ToStream("this is not valid xml content at all");

        var act = () => _importer.ParseAsync(stream, Ct);

        await act.Should().ThrowAsync<ImportException>()
            .WithMessage("*not a valid mRemoteNG configuration file*");
    }

    // Test 10: ParseAsync maps Name, Hostname, Port, Username, Domain correctly
    [Fact]
    public async Task ParseAsync_ValidFile_MapsAttributesCorrectly()
    {
        using var stream = GetFixtureStream();
        var result = await _importer.ParseAsync(stream, Ct);

        var webServer = result.RootNodes[0].Children[0];
        webServer.Name.Should().Be("Web Server 01");
        webServer.Hostname.Should().Be("web01.prod.local");
        webServer.Port.Should().Be(3389);
        webServer.Username.Should().Be("admin");
        webServer.Domain.Should().Be("PROD");
    }

    // Test 11: ParseAsync handles missing optional attributes gracefully (null hostname, default port 3389)
    [Fact]
    public async Task ParseAsync_MissingOptionalAttributes_HandledGracefully()
    {
        var xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <Connections Name="Connections" FullFileEncryption="false" ConfVersion="2.6">
                <Node Name="Minimal" Type="Connection" Protocol="RDP" Description="" />
            </Connections>
            """;
        using var stream = ToStream(xml);
        var result = await _importer.ParseAsync(stream, Ct);

        var node = result.RootNodes[0];
        node.Name.Should().Be("Minimal");
        node.Hostname.Should().BeNull();
        node.Port.Should().Be(3389);
        node.Username.Should().BeNull();
        node.Domain.Should().BeNull();
    }

    // Test 12: SourceName returns "mRemoteNG"
    [Fact]
    public void SourceName_ReturnsMRemoteNG()
    {
        _importer.SourceName.Should().Be("mRemoteNG");
    }

    // Test 13: FileFilter returns "mRemoteNG Config (*.xml)|*.xml"
    [Fact]
    public void FileFilter_ReturnsCorrectFilter()
    {
        _importer.FileFilter.Should().Be("mRemoteNG Config (*.xml)|*.xml");
    }

    [Theory]
    [InlineData(@"CORP\bob", "", "bob", "CORP")]
    [InlineData(@"CORP\bob", "CORP", "bob", "CORP")]
    [InlineData("bob", "CORP", "bob", "CORP")]
    [InlineData("bob@corp.example", "", "bob@corp.example", null)]
    [InlineData("", "", null, null)]
    public async Task ADomainInTheUserName_IsTakenApart(string user, string domain, string? expectedUser, string? expectedDomain)
    {
        var xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <mrng:Connections xmlns:mrng="http://mremoteng.org" Name="Connections" Export="false" EncryptionEngine="AES" BlockCipherMode="GCM" KdfIterations="1000" FullFileEncryption="false" Protected="x" ConfVersion="2.6">
                <Node Name="s" Type="Connection" Hostname="s" Protocol="RDP" Port="3389" Username="{user}" Domain="{domain}" />
            </mrng:Connections>
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));

        var result = await new MRemoteNGImporter().ParseAsync(stream, TestContext.Current.CancellationToken);

        var node = result.RootNodes.Single();
        (node.Username, node.Domain).Should().Be((expectedUser, expectedDomain));
    }
}
