using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Games.CreationEngine.Starfield;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using Xunit;

namespace NexusMods.Games.CreationEngine.Tests;

/// <summary>
/// Afterburn: the player's own settings must survive Apply, loadout switches, updates from 1.5.0 and unmanaging.
/// </summary>
public class StarfieldPlayerSettingsTests : IDisposable
{
    private const string Player = "[Imagespace]\r\nfSharpenAmount=1.0\r\n";
    private readonly string _folder = Directory.CreateTempSubdirectory("afterburn-settings-").FullName;
    private string Ini => Path.Combine(_folder, "StarfieldCustom.ini");
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("StarfieldPrefs.ini", true)]
    [InlineData("starfieldprefs.ini", true)]
    [InlineData("StarfieldPrefs - backup before High.ini", true)]
    [InlineData("StarfieldCustom.ini", true)]
    [InlineData("Starfield.ini", false)]
    [InlineData("Starfield.ccc", false)]
    [InlineData("Data/StarfieldPrefs.ini", false)]
    public void KnowsThePlayersSettingsFiles(string path, bool expected)
        => StarfieldSynchronizer.IsPlayerSettingsFile(new GamePath(LocationId.Preferences, path)).Should().Be(expected);

    [Fact]
    public void AModsFileInTheGameFolderIsNotAPlayerSetting()
        => StarfieldSynchronizer.IsPlayerSettingsFile(new GamePath(LocationId.Game, "StarfieldPrefs.ini")).Should().BeFalse();

    [Fact]
    public void KeepsThePlayersLinesAndGoesBackExactly()
    {
        File.WriteAllText(Ini, Player);
        StarfieldCustomIni.Apply(Ini, NullLogger.Instance).Should().BeTrue();
        File.ReadAllText(Ini).Should().Be(Player + "\r\n[Archive]\r\nbInvalidateOlderFiles=1\r\n");
        StarfieldCustomIni.Restore(Ini, NullLogger.Instance).Should().BeTrue();
        File.ReadAllText(Ini).Should().Be(Player);
        Directory.GetFiles(_folder).Should().ContainSingle();
    }

    [Fact]
    public void EditsMadeAfterApplyAreKeptWhenUnmanaging()
    {
        File.WriteAllText(Ini, Player);
        StarfieldCustomIni.Apply(Ini, NullLogger.Instance);
        File.AppendAllText(Ini, "\r\n[Display]\r\nfDefaultFOV=90\r\n");
        StarfieldCustomIni.Restore(Ini, NullLogger.Instance).Should().BeTrue();
        var text = File.ReadAllText(Ini);
        text.Should().Contain("fSharpenAmount=1.0").And.Contain("fDefaultFOV=90");
        text.Should().NotContain("bInvalidateOlderFiles").And.NotContain("[Archive]");
    }

    [Fact]
    public void AFileAfterburnMadeIsKeptWhenThePlayerAddedToIt()
    {
        StarfieldCustomIni.Apply(Ini, NullLogger.Instance);
        File.AppendAllText(Ini, "\r\n" + Player);
        StarfieldCustomIni.Restore(Ini, NullLogger.Instance).Should().BeTrue();
        File.ReadAllText(Ini).Should().Contain("fSharpenAmount=1.0").And.NotContain("bInvalidateOlderFiles");
    }

    [Fact]
    public void RestoringPutsBackAValueThatWasDifferent()
    {
        File.WriteAllText(Ini, "[Archive]\r\nbInvalidateOlderFiles=0\r\n");
        StarfieldCustomIni.Apply(Ini, NullLogger.Instance);
        File.AppendAllText(Ini, "[Display]\r\nx=1\r\n");
        StarfieldCustomIni.Restore(Ini, NullLogger.Instance);
        File.ReadAllText(Ini).Should().Be("[Archive]\r\nbInvalidateOlderFiles=0\r\n[Display]\r\nx=1\r\n");
    }

    [Fact]
    public void TakesOutTheExtraLineVersion150Added()
    {
        // As 1.5.0 left it: the original saved next to it, and both settings added.
        File.WriteAllText(Ini + StarfieldCustomIni.BackupSuffix, Player);
        File.WriteAllText(Ini, Player + "\r\n[Archive]\r\nbInvalidateOlderFiles=1\r\nsResourceDataDirsFinal=\r\n");
        StarfieldCustomIni.Apply(Ini, NullLogger.Instance).Should().BeTrue();
        File.ReadAllText(Ini).Should().Be(Player + "\r\n[Archive]\r\nbInvalidateOlderFiles=1\r\n");
        StarfieldCustomIni.Apply(Ini, NullLogger.Instance).Should().BeFalse();
        StarfieldCustomIni.Restore(Ini, NullLogger.Instance);
        File.ReadAllText(Ini).Should().Be(Player);
    }

    [Theory]
    [InlineData("[Archive]\r\nbInvalidateOlderFiles=1\r\nsResourceDataDirsFinal=\r\n")]
    [InlineData("[Archive]\r\nbInvalidateOlderFiles=1\r\nsResourceDataDirsFinal=STRINGS\\\r\n")]
    public void LeavesThatLineAloneWhenAnotherToolWroteIt(string text)
    {
        File.WriteAllText(Ini, text);
        StarfieldCustomIni.Apply(Ini, NullLogger.Instance).Should().BeFalse();
        File.ReadAllText(Ini).Should().Be(text);
    }

    /// <summary>
    /// Every plugin in a clean Steam install of 1.16.244 with Shattered Space and Terran Armada (21 Dec 2026).
    /// </summary>
    [Fact]
    public void ACleanSteamInstallListsNoPlugins()
    {
        string[] files =
        [
            "BlueprintShips-SFBGS050.esm", "BlueprintShips-Starfield.esm", "Constellation.esm", "OldMars.esm",
            "SFBGS003.esm", "SFBGS004.esm", "SFBGS006.esm", "SFBGS007.esm", "SFBGS008.esm", "SFBGS00D.esm",
            "SFBGS047.esm", "SFBGS050.esm", "ShatteredSpace.esm", "Starfield.esm",
        ];
        var plugins = files.ToDictionary(f => f, f => new StarfieldPluginsFile.PluginInfo(f, null, true), StringComparer.OrdinalIgnoreCase);
        Lines(StarfieldPluginsFile.BuildText(StarfieldLoadOrderState.Empty, plugins, NullLogger.Instance)).Should().BeEmpty();

        plugins["MyMod.esm"] = new StarfieldPluginsFile.PluginInfo("MyMod.esm", null, true);
        Lines(StarfieldPluginsFile.BuildText(StarfieldLoadOrderState.Empty, plugins, NullLogger.Instance)).Should().Equal("*MyMod.esm");
    }

    private static string[] Lines(string text) => text.Split("\r\n").Where(l => l.Length > 0 && !l.StartsWith('#')).ToArray();
}
