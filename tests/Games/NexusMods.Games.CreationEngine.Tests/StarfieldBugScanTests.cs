using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.Loadouts.Synchronizers.Rules;
using NexusMods.Games.CreationEngine.Starfield;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using Xunit;

namespace NexusMods.Games.CreationEngine.Tests;

/// <summary>
/// Afterburn: checks for the problems found in the Starfield bug scan.
/// </summary>
public class StarfieldBugScanTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "afterburn-sf-" + Guid.NewGuid().ToString("N"));

    public StarfieldBugScanTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch { /* temp */ }
    }

    private static SyncNodePart Part(ulong hash) => new() { Hash = Hash.From(hash), Size = Size.From(1), LastModifiedTicks = 0 };

    [Fact]
    public void ACreationOnDiskButNotYetInTheLoadoutStaysInPluginsTxt()
    {
        // Downloaded by the game since the last Apply: on disk only, and this Apply keeps (ingests) it.
        StarfieldPluginsFile.WillBeOnDisk(new SyncNode { Disk = Part(1), Actions = Actions.BackupFile | Actions.IngestFromDisk })
            .Should().BeTrue();
        // From the loadout.
        StarfieldPluginsFile.WillBeOnDisk(new SyncNode { Loadout = Part(2), Actions = Actions.ExtractToDisk }).Should().BeTrue();
        // A plugin whose mod was removed: deleted by this Apply.
        StarfieldPluginsFile.WillBeOnDisk(new SyncNode { Disk = Part(3), Actions = Actions.BackupFile | Actions.DeleteFromDisk })
            .Should().BeFalse();
    }

    [Fact]
    public void ResetPutsBackTheOriginalIni()
    {
        var ini = Path.Combine(_folder, "StarfieldCustom.ini");
        File.WriteAllText(ini, "[Display]\r\nfoo=1\r\n");
        StarfieldCustomIni.Apply(ini, NullLogger.Instance).Should().BeTrue();
        File.ReadAllText(ini).Should().Contain("bInvalidateOlderFiles=1");

        StarfieldCustomIni.Restore(ini, NullLogger.Instance).Should().BeTrue();
        File.ReadAllText(ini).Should().Be("[Display]\r\nfoo=1\r\n");
        File.Exists(ini + StarfieldCustomIni.BackupSuffix).Should().BeFalse();

        // Applying again makes a fresh backup of the original.
        StarfieldCustomIni.Apply(ini, NullLogger.Instance).Should().BeTrue();
        File.ReadAllText(ini + StarfieldCustomIni.BackupSuffix).Should().Be("[Display]\r\nfoo=1\r\n");
    }

    [Fact]
    public void ResetRemovesAnIniAfterburnCreated()
    {
        var ini = Path.Combine(_folder, "My Games", "Starfield", "StarfieldCustom.ini");
        StarfieldCustomIni.Apply(ini, NullLogger.Instance).Should().BeTrue();
        File.Exists(ini + StarfieldCustomIni.CreatedSuffix).Should().BeTrue();

        StarfieldCustomIni.Restore(ini, NullLogger.Instance).Should().BeTrue();
        File.Exists(ini).Should().BeFalse();
        File.Exists(ini + StarfieldCustomIni.CreatedSuffix).Should().BeFalse();

        // Nothing to put back the second time.
        StarfieldCustomIni.Restore(ini, NullLogger.Instance).Should().BeFalse();
    }

    [Fact]
    public void ResetLeavesAnIniAfterburnNeverTouched()
    {
        var ini = Path.Combine(_folder, "StarfieldCustom.ini");
        File.WriteAllText(ini, "[Archive]\r\nbInvalidateOlderFiles=1\r\nsResourceDataDirsFinal=\r\n");
        StarfieldCustomIni.Apply(ini, NullLogger.Instance).Should().BeFalse("it already has the settings");
        StarfieldCustomIni.Restore(ini, NullLogger.Instance).Should().BeFalse();
        File.Exists(ini).Should().BeTrue();
    }

    private static readonly Installers.StopPatternInstaller Installer = StarfieldInstallers.CreateStopPatternInstaller(
        new ServiceCollection().AddLogging().BuildServiceProvider());

    private static string[] Install(params string[] files)
    {
        var plan = Installer.Plan(files.Select(f => RelativePath.FromUnsanitizedInput(f)).ToArray());
        return plan.Select(p => p is null ? "(skipped)" : $"{p.Value.LocationId}:{p.Value.Path}").ToArray();
    }

    [Fact]
    public void AModsReadmeDoesntGoNextToStarfieldExe()
    {
        Install("MyMod.esm", "readme.txt", "Read Me - MyMod.txt", "CHANGELOG.txt", "License.txt")
            .Should().Equal("Game:Data/MyMod.esm", "(skipped)", "(skipped)", "(skipped)", "(skipped)");
        // Console batch files still go next to Starfield.exe.
        Install("ships.txt").Should().Equal("Game:ships.txt");
    }
}
