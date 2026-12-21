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
