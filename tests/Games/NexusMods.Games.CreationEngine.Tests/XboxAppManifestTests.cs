using FluentAssertions;
using NexusMods.Games.CreationEngine.Xbox;
using Xunit;

namespace NexusMods.Games.CreationEngine.Tests;

public class XboxAppManifestTests
{
    [Fact]
    public void PublisherIdMatchesWindowsForMicrosoft()
    {
        // Every Microsoft-published app's package family name ends in _8wekyb3d8bbwe.
        XboxAppManifest.PublisherId("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US")
            .Should().Be("8wekyb3d8bbwe");
    }

    [Fact]
    public void PublisherIdMatchesStarfieldsPackage()
    {
        // Starfield's publisher and package family name, from Microsoft's store catalogue.
        XboxAppManifest.PublisherId("CN=21E520D9-F467-4438-A16E-79ADDBE4ECB1").Should().Be("3275kfvn8vcwc");
    }

    private const string StarfieldManifest = """
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10" IgnorableNamespaces="uap">
  <Identity Name="BethesdaSoftworks.ProjectGold" Publisher="CN=21E520D9-F467-4438-A16E-79ADDBE4ECB1" Version="1.16.244.0" ProcessorArchitecture="x64" />
  <Properties>
    <DisplayName>Starfield</DisplayName>
    <PublisherDisplayName>Bethesda Softworks</PublisherDisplayName>
  </Properties>
  <Applications>
    <Application Id="Game" Executable="Starfield.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements DisplayName="Starfield" Description="Starfield" />
    </Application>
  </Applications>
</Package>
""";

    [Fact]
    public void ReadsStarfieldsManifest()
    {
        var manifest = XboxAppManifest.Parse(StarfieldManifest);
        manifest.IdentityName.Should().Be("BethesdaSoftworks.ProjectGold");
        manifest.ApplicationId.Should().Be("Game");
        manifest.Version.Should().Be(new Version(1, 16, 244, 0));
        manifest.PackageFamilyName.Should().Be("BethesdaSoftworks.ProjectGold_3275kfvn8vcwc");
        manifest.ShellTarget.Should().Be(@"shell:AppsFolder\BethesdaSoftworks.ProjectGold_3275kfvn8vcwc!Game");
    }

    [Theory]
    [InlineData("<Package><Properties /></Package>")]
    [InlineData("not xml at all")]
    public void BrokenManifestIsBadData(string xml)
    {
        var act = () => XboxAppManifest.Parse(xml);
        act.Should().Throw<InvalidDataException>();
    }
}

public class XboxGameLauncherTests
{
    [Fact]
    public async Task MissingManifestGivesAClearMessage()
    {
        var fs = NexusMods.Paths.FileSystem.Shared;
        var dir = Directory.CreateTempSubdirectory("afterburn-xbox-");
        try
        {
            var manifest = fs.FromUnsanitizedFullPath(Path.Combine(dir.FullName, "appxmanifest.xml"));
            var exe = fs.FromUnsanitizedFullPath(Path.Combine(dir.FullName, "Starfield.exe"));
            var act = () => XboxGameLauncher.Run(manifest, exe, "Starfield", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
            var error = await act.Should().ThrowAsync<NexusMods.Abstractions.Loadouts.Exceptions.ToolFailedException>();
            error.Which.Advice.Should().Contain("Xbox app");
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
