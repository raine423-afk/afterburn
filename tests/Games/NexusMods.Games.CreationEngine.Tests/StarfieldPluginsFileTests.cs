using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using NexusMods.Games.CreationEngine.Starfield;
using Xunit;
using static NexusMods.Games.CreationEngine.Starfield.StarfieldPluginsFile;

namespace NexusMods.Games.CreationEngine.Tests;

public class StarfieldPluginsFileTests
{
    private const int Master = 0x1;
    private const int Blueprint = 0x800;

    private static IMod MakeHeader(string name, int flags = Master, params string[] masters) =>
        StarfieldPluginHeaderTests.Read(name, StarfieldPluginHeaderTests.MakePluginBytes(flags, masters));

    private static PluginInfo P(string name, int flags = Master, string[]? masters = null, bool inInstall = true) =>
        new(name, MakeHeader(name, flags, masters ?? ["Starfield.esm"]), inInstall);

    private static Dictionary<string, PluginInfo> Plugins(params PluginInfo[] plugins) =>
        plugins.ToDictionary(p => p.FileName, StringComparer.OrdinalIgnoreCase);

    private static StarfieldLoadOrderState State(string? text, string[]? ccc = null, string[]? testFiles = null) =>
        new(text, new HashSet<string>(ccc ?? [], StringComparer.OrdinalIgnoreCase), testFiles ?? []);

    private static string[] Lines(string text) => text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    private static string File(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    [Fact]
    public void KeepsOffPluginsAndOrderAndAddsNewModsSwitchedOn()
    {
        var existing = File(
            "# This file is used by Starfield to keep track of your downloaded content.",
            "*CreationA.esm",
            "MyDisabledMod.esm",
            "*OtherMod.esm",
            "*RemovedMod.esm");

        var plugins = Plugins(
            P("Starfield.esm", masters: []),
            P("CreationA.esm"),
            P("MyDisabledMod.esm"),
            P("OtherMod.esm"),
            P("NewMod.esm"));

        var text = BuildText(State(existing), plugins, NullLogger.Instance);
        Lines(text).Should().Equal(
            Header,
            Header2,
            "*CreationA.esm",
            "MyDisabledMod.esm",
            "*OtherMod.esm",
            "*NewMod.esm");
        text.Should().Contain("\r\n").And.NotContain("\n\n");
    }

    [Fact]
    public void LeavesOutPluginsTheGameLoadsItself()
    {
        var plugins = Plugins(
            P("Starfield.esm", masters: []),
            P("ShatteredSpace.esm"),
            P("SFBGS050.esm"),
            P("BlueprintShips-Starfield.esm", Master | Blueprint),
            P("BlueprintShips-MyShips.esm", Master),
            P("MyShips.esm"),
            P("FlaggedBlueprint.esm", Master | Blueprint),
            P("EarlyLoader.esm"),
            P("Normal.esm"));

        var text = BuildText(State(File("*ShatteredSpace.esm", "*BlueprintShips-MyShips.esm", "*EarlyLoader.esm"), ccc: ["EarlyLoader.esm"]), plugins, NullLogger.Instance);
        Lines(text).Skip(2).Should().BeEquivalentTo("*MyShips.esm", "*Normal.esm");
    }

    [Fact]
    public void MastersComeBeforeThePluginsThatNeedThem()
    {
        // The patch is listed first, but it needs both mods, which need each other in this order.
        var existing = File("*Patch.esm", "*ModB.esm", "*ModA.esm");
        var plugins = Plugins(
            P("Patch.esm", masters: ["Starfield.esm", "ModA.esm", "ModB.esm"]),
            P("ModB.esm", masters: ["Starfield.esm", "ModA.esm"]),
            P("ModA.esm"));

        Lines(BuildText(State(existing), plugins, NullLogger.Instance)).Skip(2)
            .Should().Equal("*ModA.esm", "*ModB.esm", "*Patch.esm");
    }

    [Fact]
    public void MasterFilesComeBeforeOtherFiles()
    {
        var existing = File("*Old.esp", "*Mod.esm");
        var plugins = Plugins(P("Old.esp", flags: 0), P("Mod.esm"));
        Lines(BuildText(State(existing), plugins, NullLogger.Instance)).Skip(2).Should().Equal("*Mod.esm", "*Old.esp");
    }

    [Fact]
    public void DocumentsOnlyPluginsAreKeptButNotAdded()
    {
        // A Creation already listed and only in Documents\My Games\Starfield\Data stays as it is; a new one there
        // isn't added (the game wouldn't load it without a same-named file in the install's Data).
        var existing = File("SomeCreation.esm");
        var plugins = Plugins(
            P("SomeCreation.esm", inInstall: false),
            P("DocumentsOnly.esm", inInstall: false));

        Lines(BuildText(State(existing), plugins, NullLogger.Instance)).Skip(2).Should().Equal("SomeCreation.esm");
    }

    [Fact]
    public void LastEntryWinsForDuplicatesAndCaseIsIgnored()
    {
        var existing = File("*Mod.esm", "mod.esm");
        var plugins = Plugins(P("Mod.esm"));
        Lines(BuildText(State(existing), plugins, NullLogger.Instance)).Skip(2).Should().Equal("Mod.esm");
    }

    [Fact]
    public void TestFileSettingsLeaveTheFileExactlyAsItIs()
    {
        var existing = "whatever the user had\nwith odd line endings";
        var plugins = Plugins(P("NewMod.esm"));
        BuildText(State(existing, testFiles: ["Test.esm"]), plugins, NullLogger.Instance).Should().BeSameAs(existing);
    }

    [Fact]
    public void NoFileYetGivesJustTheModsSwitchedOn()
    {
        var plugins = Plugins(P("Starfield.esm", masters: []), P("B.esm"), P("A.esm"));
        Lines(BuildText(State(null), plugins, NullLogger.Instance)).Should().Equal(Header, Header2, "*A.esm", "*B.esm");
    }

    [Fact]
    public void NamesTheFileCantStoreAreLeftOut()
    {
        var plugins = Plugins(P("Fine Café.esm"), new PluginInfo("名前.esm", null, true));
        Lines(BuildText(State(null), plugins, NullLogger.Instance)).Skip(2).Should().Equal("*Fine Café.esm");
        StarfieldLoadOrderState.FileEncoding.GetBytes("*Fine Café.esm").Should().HaveCount(14);
    }

    [Fact]
    public void UnreadablePluginIsStillListed()
    {
        var plugins = Plugins(new PluginInfo("Broken.esm", null, true));
        Lines(BuildText(State(null), plugins, NullLogger.Instance)).Skip(2).Should().Equal("*Broken.esm");
    }

    [Fact]
    public void ReadsTestFileSettings()
    {
        var ini = """
                  [Display]
                  sTestFile1=NotGeneral.esm
                  [General]
                  ; sTestFile2=Commented.esm
                  sTestFile3 = Real.esm
                  sTestFile11=OutOfRange.esm
                  sTestFileX=Bad.esm
                  sTestFile4=
                  """;
        StarfieldLoadOrderState.ParseTestFiles(ini).Should().Equal((3, "Real.esm"), (4, ""));
    }
}

public class StarfieldLoadOrderTextTests
{
    [Fact]
    public void ReadsWindows1252Text()
    {
        var bytes = new byte[] { (byte)'*', (byte)'C', (byte)'a', (byte)'f', 0xE9, (byte)'.', (byte)'e', (byte)'s', (byte)'m' };
        StarfieldLoadOrderState.DecodeText(bytes).Should().Be("*Café.esm");
    }

    [Fact]
    public void ReadsVortexUtf8TextAndDropsTheBom()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes("*Café.esm\n")];
        StarfieldLoadOrderState.DecodeText(bytes).Should().Be("*Café.esm\n");
    }

    [Fact]
    public void GameRewrittenFileGetsTheNewModSwitchedOn()
    {
        // What Starfield writes at launch: its own two-line header, lowercase names, a mod switched off in the game.
        var gameWrote = "# This file is used by Starfield to keep track of your downloaded content.\r\n# Please do not modify this file.\r\n*mymod.esm\r\nsomecreation.esm\r\n";
        var plugins = new Dictionary<string, StarfieldPluginsFile.PluginInfo>(StringComparer.OrdinalIgnoreCase)
        {
            ["MyMod.esm"] = new("MyMod.esm", null, true),
            ["SomeCreation.esm"] = new("SomeCreation.esm", null, true),
            ["BrandNew.esm"] = new("BrandNew.esm", null, true),
        };
        var state = new StarfieldLoadOrderState(gameWrote, new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);
        StarfieldPluginsFile.BuildText(state, plugins, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(2)
            .Should().Equal("*MyMod.esm", "SomeCreation.esm", "*BrandNew.esm");
    }
}
