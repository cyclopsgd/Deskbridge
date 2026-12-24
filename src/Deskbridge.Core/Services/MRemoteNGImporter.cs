using System.IO;
using System.Xml;
using System.Xml.Linq;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;

namespace Deskbridge.Core.Services;

public class MRemoteNGImporter : IConnectionImporter
{
    public string SourceName => "mRemoteNG";
    public string FileFilter => "mRemoteNG Config (*.xml)|*.xml";

    public Task<ImportResult> ParseAsync(Stream stream, CancellationToken ct = default)
    {
        XDocument doc;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit
            };
            using var reader = XmlReader.Create(stream, settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new ImportException(
                "The selected file is not a valid mRemoteNG configuration file.", ex);
        }

        var root = doc.Root;
        if (root is null)
        {
            throw new ImportException(
                "The selected file is not a valid mRemoteNG configuration file.");
        }

        if (root.Name.LocalName != "Connections")
        {
            throw new ImportException(
                "This is not an mRemoteNG connections file. mRemoteNG keeps its connections in confCons.xml.");
        }

        if (IsTrue(root, "FullFileEncryption"))
        {
            throw new ImportException(
                "This file appears to be encrypted. Please export an unencrypted version from mRemoteNG (File > Export).");
        }

        ct.ThrowIfCancellationRequested();

        var nodes = new List<ImportedNode>();
        int totalConnections = 0;
        int totalFolders = 0;

        foreach (var el in root.Elements("Node"))
        {
            var node = ParseNode(el, ref totalConnections, ref totalFolders);
            nodes.Add(node);
        }

        if (totalConnections == 0 && totalFolders == 0)
            throw new ImportException("There are no connections in this file.");

        var result = new ImportResult(nodes, totalConnections, totalFolders);
        return Task.FromResult(result);
    }

    private static ImportedNode ParseNode(XElement el, ref int totalConnections, ref int totalFolders)
    {
        var typeAttr = el.Attribute("Type")?.Value;
        var nodeType = typeAttr == "Container"
            ? ImportNodeType.Container
            : ImportNodeType.Connection;

        if (nodeType == ImportNodeType.Container)
            totalFolders++;
        else
            totalConnections++;

        var protocolName = NullIfEmpty(el.Attribute("Protocol")?.Value);
        var protocol = MapProtocol(protocolName);
        var port = int.TryParse(el.Attribute("Port")?.Value, out var p) && p is >= 1 and <= 65535 ? p : 3389;

        var hostname = NullIfEmpty(el.Attribute("Hostname")?.Value?.Trim());
        var name = SanitizeName(el.Attribute("Name")?.Value ?? string.Empty);
        if (string.IsNullOrWhiteSpace(name)) name = hostname ?? "(no name)";
        // "CORP\bob" in the user name alone is common. Everything else here has the two apart.
        var (username, domain) = StoredLogin.Clean(el.Attribute("Username")?.Value, el.Attribute("Domain")?.Value);
        // mRemoteNG itself writes "Descr"
        var description = NullIfEmpty((el.Attribute("Descr") ?? el.Attribute("Description"))?.Value);

        // Password attribute is EXPLICITLY SKIPPED -- never read, stored, or logged (MIG-03).
        // Inheritance attribute is also ignored: group-level credentials are not migrated,
        // so there is nothing for an imported connection to inherit from.

        var children = new List<ImportedNode>();
        foreach (var child in el.Elements("Node"))
        {
            children.Add(ParseNode(child, ref totalConnections, ref totalFolders));
        }

        return new ImportedNode(
            name, nodeType, hostname, port,
            NullIfEmpty(username), NullIfEmpty(domain), protocol, description,
            children,
            protocolName,
            MapAuthenticationLevel(el.Attribute("RDPAuthenticationLevel")?.Value),
            el.Attribute("UseCredSsp") is null || IsTrue(el, "UseCredSsp"));
    }

    private static bool IsTrue(XElement el, string attribute) =>
        bool.TryParse(el.Attribute(attribute)?.Value, out var value) && value;

    private static Protocol MapProtocol(string? value) => value?.ToUpperInvariant() switch
    {
        null or "RDP" => Protocol.Rdp,
        "SSH2" or "SSH1" => Protocol.Ssh,
        "VNC" => Protocol.Vnc,
        _ => Protocol.Other
    };

    /// <summary>What the person chose in mRemoteNG for servers that cannot be verified.</summary>
    private static uint MapAuthenticationLevel(string? value) => value switch
    {
        "NoAuth" => 0,
        "AuthRequired" => 1,
        _ => 2
    };

    /// <summary>
    /// Sanitize imported names: strip path separators and control characters
    /// to prevent path traversal or UI injection (T-07-10).
    /// </summary>
    private static string SanitizeName(string name)
    {
        var chars = name.ToCharArray();
        var sb = new System.Text.StringBuilder(chars.Length);
        foreach (var c in chars)
        {
            // Skip path separators
            if (c is '/' or '\\')
                continue;

            // Skip control characters (< 0x20) except tab and newline
            if (c < '\x20' && c is not ('\t' or '\n' or '\r'))
                continue;

            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrEmpty(value) ? null : value;
}
