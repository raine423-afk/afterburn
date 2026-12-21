using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Games.CreationEngine.Starfield;
using NexusMods.Paths;
using Xunit;

namespace NexusMods.Games.CreationEngine.Tests;

/// <summary>
/// Where the files of typical Starfield mod archives end up (layouts taken from real Nexus Mods archives).
/// </summary>
public class StarfieldInstallerTests
{
    private static readonly Installers.StopPatternInstaller Installer = StarfieldInstallers.CreateStopPatternInstaller(
        new ServiceCollection().AddLogging().BuildServiceProvider());

    private static string[] Install(params string[] files)
    {
        var plan = Installer.Plan(files.Select(f => RelativePath.FromUnsanitizedInput(f)).ToArray());
        return plan.Select(p => p is null ? "(skipped)" : $"{p.Value.LocationId}:{p.Value.Path}").ToArray();
    }

    [Fact]
    public void PluginAndArchivesAtTheTop()
    {
        Install("MyMod.esm", "MyMod - Main.ba2", "MyMod - Textures.ba2")
            .Should().Equal("Game:Data/MyMod.esm", "Game:Data/MyMod - Main.ba2", "Game:Data/MyMod - Textures.ba2");
    }

    [Fact]
    public void ArchivesAloneInAWrapperFolder()
    {
        // Was broken: archives weren't recognised, so the wrapper folder was copied into Data.
        Install("Cool Mod v1.2/CoolMod - Main.ba2", "Cool Mod v1.2/CoolMod - Textures.ba2")
            .Should().Equal("Game:Data/CoolMod - Main.ba2", "Game:Data/CoolMod - Textures.ba2");
    }

    [Fact]
    public void DataWrapperInsideAModFolder()
    {
        Install("BetterHUD/Data/Interface/hud.swf", "BetterHUD/Data/BetterHUD.esm")
            .Should().Equal("Game:Data/Interface/hud.swf", "Game:Data/BetterHUD.esm");
    }

    [Fact]
    public void LooseFoldersAtTheTopAnyCase()
    {
        Install("TEXTURES/a.dds", "Meshes/b.nif", "geometries/c.mesh")
            .Should().Equal("Game:Data/TEXTURES/a.dds", "Game:Data/Meshes/b.nif", "Game:Data/geometries/c.mesh");
    }

    [Fact]
    public void ScriptExtenderPluginWithoutData()
    {
        Install("SFSE/Plugins/AddressLibrary/versionlib-1-16-244-0.bin", "SFSE/Plugins/MyPlugin.dll")
            .Should().Equal("Game:Data/SFSE/Plugins/AddressLibrary/versionlib-1-16-244-0.bin", "Game:Data/SFSE/Plugins/MyPlugin.dll");
    }

    [Fact]
    public void ScriptExtenderItself()
    {
        Install(
                "sfse_0_2_21/sfse_loader.exe",
                "sfse_0_2_21/sfse_1_16_244.dll",
                "sfse_0_2_21/sfse_readme.txt",
                "sfse_0_2_21/sfse_whatsnew.txt",
                "sfse_0_2_21/src/sfse-0.2.21.tar.gz")
            .Should().Equal("Game:sfse_loader.exe", "Game:sfse_1_16_244.dll", "(skipped)", "(skipped)", "(skipped)");
    }

    [Fact]
    public void AsiModsAndLoaders()
    {
        Install("bink2w64.dll", "Plugins/ZeroWeight.asi", "Plugins/ZeroWeight.ini")
            .Should().Equal("Game:bink2w64.dll", "Game:Plugins/ZeroWeight.asi", "Game:Plugins/ZeroWeight.ini");
        Install("SFAE/vcruntime140_1.dll").Should().Equal("Game:vcruntime140_1.dll");
        Install("Achievements.asi").Should().Equal("Game:Achievements.asi");
    }

    [Fact]
    public void FilesForTheDocumentsFolder()
    {
        Install("Documents/My Games/Starfield/Data/Textures/x.dds", "Data/Mod.esm")
            .Should().Equal("Preferences:Data/Textures/x.dds", "Game:Data/Mod.esm");
        Install("MyGamesStarfield/Data/Textures/x.dds")
            .Should().Equal("Preferences:Data/Textures/x.dds");
    }

    [Fact]
    public void ModsCopiesOfTheGamesSettingsFilesAreNotInstalled()
    {
        // They would replace the player's whole file; Afterburn adds the loose-file settings itself.
        Install("Documents/My Games/Starfield/StarfieldCustom.ini", "Cleanfield/StarfieldPrefs.ini", "Data/Mod.esm")
            .Should().Equal("(skipped)", "(skipped)", "Game:Data/Mod.esm");
    }

    [Fact]
    public void GraphicsPresetGoesNextToTheExe()
    {
        Install("Ultra.ini").Should().Equal("Game:Ultra.ini");
    }

    [Fact]
    public void GameNamedFolderPutsOtherFilesNextToTheExe()
    {
        Install("Starfield/Data/Mod.esm", "Starfield/MyTool.exe", "Starfield/reshade-shaders/Shaders/a.fx")
            .Should().Equal("Game:Data/Mod.esm", "Game:MyTool.exe", "Game:reshade-shaders/Shaders/a.fx");
        Install("root/dxgi.dll", "root/dxvk.conf").Should().Equal("Game:dxgi.dll", "Game:dxvk.conf");
    }

    [Fact]
    public void ConsoleBatchFileGoesNextToTheExe()
    {
        // The game's "bat" console command reads files next to Starfield.exe.
        Install("ships.txt").Should().Equal("Game:ships.txt");
        Install("Data/readme.txt", "Data/Mod.esm").Should().Equal("Game:Data/readme.txt", "Game:Data/Mod.esm");
    }

    [Fact]
    public void CapitalLettersDontMatter()
    {
        Install("STARFIELD/DATA/MOD.ESM", "STARFIELD/DXGI.DLL").Should().Equal("Game:Data/MOD.ESM", "Game:DXGI.DLL");
        Install("MyMod/SFSE/PLUGINS/x.DLL").Should().Equal("Game:Data/SFSE/PLUGINS/x.DLL");
    }
}
