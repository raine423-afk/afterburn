using FluentAssertions;
using NexusMods.Games.CreationEngine.Starfield;
using Xunit;

namespace NexusMods.Games.CreationEngine.Tests;

public class StarfieldHealthTests
{
    private static readonly IReadOnlySet<string> Plugins = new HashSet<string>(["MyMod.esm", "Old.esp"], StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("MyMod - Main.ba2")]
    [InlineData("mymod - textures.BA2")]
    [InlineData("MyMod - Localization.ba2")]
    [InlineData("MyMod - Voices_en.ba2")]
    [InlineData("Old - Main.ba2")]
    public void ArchivesThatLoad(string name)
    {
        StarfieldHealthEmitter.ArchiveProblem(name, Plugins).Should().BeNull();
    }

    [Theory]
    [InlineData("MyMod - Main_Xbox.ba2", "Xbox")]
    [InlineData("MyMod - Textures_xbox.ba2", "Xbox")]
    [InlineData("MyMod.ba2", "name")]
    [InlineData("MyMod - Extra.ba2", "name")]
    [InlineData("Missing - Main.ba2", "Missing.esm")]
    public void ArchivesThatDont(string name, string reasonContains)
    {
        StarfieldHealthEmitter.ArchiveProblem(name, Plugins).Should().Contain(reasonContains);
    }
}

public class StarfieldPathRuleTests
{
    private static NexusMods.Sdk.Games.GamePath G(string path) => new(NexusMods.Sdk.Games.LocationId.Game, path);

    [Theory]
    [InlineData("sfse_loader.exe", true)]
    [InlineData("sfse_1_16_244.dll", true)]
    [InlineData("Data/SFSE/Plugins/MyPlugin.dll", true)]
    [InlineData("Data/sfse/plugins/MyPlugin.DLL", true)]
    [InlineData("Data/SFSE/Plugins/versionlib-1-16-244-0.bin", false)]
    [InlineData("Data/MyMod.esm", false)]
    [InlineData("dxgi.dll", false)]
    public void FindsScriptExtenderFiles(string path, bool expected)
    {
        NexusMods.Games.CreationEngine.Starfield.StarfieldHealthEmitter.IsScriptExtenderFile(G(path)).Should().Be(expected);
    }

    [Fact]
    public void LoadOrderFilePathIgnoresCase()
    {
        var lower = new NexusMods.Sdk.Games.GamePath(NexusMods.Sdk.Games.LocationId.AppData, "plugins.txt");
        (lower == NexusMods.Games.CreationEngine.Starfield.StarfieldKnownPaths.PluginsFile).Should().BeTrue();
    }
}
