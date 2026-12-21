using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Games.CreationEngine.Starfield;
using Xunit;

namespace NexusMods.Games.CreationEngine.Tests;

public class StarfieldCustomIniTests
{
    private static string L(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    [Fact]
    public void MissingFileGetsTheTwoSettings()
    {
        StarfieldCustomIni.Merge(null).Should().Be(L("[Archive]", "bInvalidateOlderFiles=1", "sResourceDataDirsFinal="));
    }

    [Fact]
    public void KeepsEverythingElseAndFixesWrongValues()
    {
        var before = L(
            "; my comment",
            "[General]",
            "bEnableMessageOfTheDay=0",
            "",
            "[Archive]",
            "bInvalidateOlderFiles=0",
            "sResourceDataDirsFinal=STRINGS\\",
            "sResourceIndexFileList=Starfield - Textures01.ba2, MyMod - Textures.ba2",
            "",
            "[Display]",
            "fDefaultFOV=90");

        StarfieldCustomIni.Merge(before).Should().Be(L(
            "; my comment",
            "[General]",
            "bEnableMessageOfTheDay=0",
            "",
            "[Archive]",
            "bInvalidateOlderFiles=1",
            "sResourceDataDirsFinal=",
            "sResourceIndexFileList=Starfield - Textures01.ba2, MyMod - Textures.ba2",
            "",
            "[Display]",
            "fDefaultFOV=90"));
    }

    [Fact]
    public void NeverAddsThePhotoModeSetting()
    {
        StarfieldCustomIni.Merge(L("[Display]", "fDefaultFOV=90")).Should().NotContain("sPhotoModeFolder");
    }

    [Fact]
    public void AlreadyCorrectFileIsUnchanged()
    {
        var good = L("[archive]", "BINVALIDATEOLDERFILES = 1", "sResourceDataDirsFinal=");
        StarfieldCustomIni.Merge(good).Should().BeSameAs(good);
    }

    [Fact]
    public void CommentedOutSettingsDontCount()
    {
        StarfieldCustomIni.Merge(L("[Archive]", ";bInvalidateOlderFiles=1"))
            .Should().Be(L("[Archive]", ";bInvalidateOlderFiles=1", "bInvalidateOlderFiles=1", "sResourceDataDirsFinal="));
    }

    [Fact]
    public void KeepsUnixNewlines()
    {
        StarfieldCustomIni.Merge("[Archive]\nbInvalidateOlderFiles=1\n")
            .Should().Be("[Archive]\nbInvalidateOlderFiles=1\nsResourceDataDirsFinal=\n");
    }

    [Fact]
    public void ApplyBacksUpOnceClearsReadOnlyAndIsStable()
    {
        var dir = Directory.CreateTempSubdirectory("afterburn-ini-");
        try
        {
            var path = Path.Combine(dir.FullName, "StarfieldCustom.ini");
            var original = L("[General]", "sStartingConsoleCommand=");
            File.WriteAllText(path, original);
            File.SetAttributes(path, FileAttributes.ReadOnly);

            StarfieldCustomIni.Apply(path, NullLogger.Instance).Should().BeTrue();
            File.ReadAllText(path + StarfieldCustomIni.BackupSuffix).Should().Be(original);
            File.ReadAllText(path).Should().Contain("bInvalidateOlderFiles=1").And.Contain("sStartingConsoleCommand=");

            StarfieldCustomIni.Apply(path, NullLogger.Instance).Should().BeFalse();
            File.ReadAllText(path + StarfieldCustomIni.BackupSuffix).Should().Be(original);
        }
        finally
        {
            foreach (var f in dir.GetFiles()) f.Attributes = FileAttributes.Normal;
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void ApplyCreatesAMissingFileAndKeepsABom()
    {
        var dir = Directory.CreateTempSubdirectory("afterburn-ini-");
        try
        {
            var path = Path.Combine(dir.FullName, "sub", "StarfieldCustom.ini");
            StarfieldCustomIni.Apply(path, NullLogger.Instance).Should().BeTrue();
            File.ReadAllText(path).Should().Be(StarfieldCustomIni.Merge(null));
            File.ReadAllBytes(path)[0].Should().Be((byte)'[');

            var bomPath = Path.Combine(dir.FullName, "bom.ini");
            File.WriteAllBytes(bomPath, [0xEF, 0xBB, 0xBF, .. "[General]\r\n"u8.ToArray()]);
            StarfieldCustomIni.Apply(bomPath, NullLogger.Instance).Should().BeTrue();
            File.ReadAllBytes(bomPath)[..3].Should().Equal(0xEF, 0xBB, 0xBF);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
