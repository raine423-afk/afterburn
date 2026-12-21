using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace NexusMods.Games.CreationEngine.Xbox;

/// <summary>
/// Afterburn: what Windows needs to start an Xbox / Microsoft Store game (its package family name and app id) and the
/// game's version, read from the game's appxmanifest.xml. The Xbox version's exe is encrypted, so it can't be read.
/// </summary>
public sealed record XboxAppManifest(string IdentityName, string Publisher, string ApplicationId, Version? Version)
{
    /// <summary>
    /// The package family name, e.g. BethesdaSoftworks.ProjectGold_3275kfvn8vcwc.
    /// </summary>
    public string PackageFamilyName => $"{IdentityName}_{PublisherId(Publisher)}";

    /// <summary>
    /// What to give explorer.exe to start the game: shell:AppsFolder\{family name}!{app id}.
    /// </summary>
    public string ShellTarget => $@"shell:AppsFolder\{PackageFamilyName}!{ApplicationId}";

    public static XboxAppManifest Parse(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException e)
        {
            throw new InvalidDataException("appxmanifest.xml is not valid XML", e);
        }

        var identity = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Identity")
                       ?? throw new InvalidDataException("appxmanifest.xml has no Identity");
        var name = identity.Attribute("Name")?.Value;
        var publisher = identity.Attribute("Publisher")?.Value;
        var application = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Application" && e.Attribute("Id") is not null);
        var appId = application?.Attribute("Id")?.Value;

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(publisher) || string.IsNullOrWhiteSpace(appId))
            throw new InvalidDataException("appxmanifest.xml is missing the package name, publisher or app id");

        Version.TryParse(identity.Attribute("Version")?.Value, out var version);
        return new XboxAppManifest(name, publisher, appId, version);
    }

    private const string Alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

    /// <summary>
    /// Windows' publisher id: the first 8 bytes of SHA-256 of the publisher (UTF-16), written as 13 base-32 letters.
    /// </summary>
    public static string PublisherId(string publisher)
    {
        var hash = SHA256.HashData(Encoding.Unicode.GetBytes(publisher));
        ulong bits = 0;
        for (var i = 0; i < 8; i++) bits = (bits << 8) | hash[i];

        // 64 bits padded with one zero bit make 13 groups of 5 bits.
        var sb = new StringBuilder(13);
        for (var i = 0; i < 13; i++)
        {
            var shift = 59 - i * 5;
            var index = shift >= 0 ? (int)((bits >> shift) & 0x1F) : (int)((bits << 1) & 0x1F);
            sb.Append(Alphabet[index]);
        }

        return sb.ToString();
    }
}
