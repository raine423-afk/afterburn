using JetBrains.Annotations;
using Mutagen.Bethesda.Plugins;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Abstractions.Diagnostics.References;
using NexusMods.Abstractions.Diagnostics.Values;
using NexusMods.Generators.Diagnostics;

namespace NexusMods.Games.CreationEngine;

internal static partial class Diagnostics
{
    private const string Source = "NexusMods.Games.CreationEngine";

    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate MissingMaster = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 1))
        .WithTitle("Missing Master")
        .WithSeverity(DiagnosticSeverity.Critical)
        .WithSummary("{PluginName} requires {MissingMasterPluginName} which is not installed")
        .WithDetails("""
The mod **{PluginName}** requires **{MissingMasterPluginName}** to function, but **{MissingMasterPluginName}** is not provided by any mods.

This means the plugin can’t find one of its required “master files.” Masters contain important data that other mods depend on—without them, the plugin is left pointing to records that don’t exist.

If you try to launch the game in this state, it won’t start. Bethesda games stop loading when a master is missing to prevent crashes, broken saves, or corrupted load orders. 
To fix this, you’ll need to install the missing master before playing.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddDataReference<LoadoutItemGroupReference>("Mod")
            .AddValue<ModKey>("PluginName")
            .AddValue<ModKey>("MissingMasterPluginName")
        )
        .Finish();

    
    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate MissingMasterIsDisabled = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 2))
        .WithTitle("Disabled Master")
        .WithSeverity(DiagnosticSeverity.Critical)
        .WithSummary("{PluginName} requires {MissingMasterPluginName} which is installed in {MissingMasterMod} but is disabled")
        .WithDetails("""
The mod **{PluginName}** requires **{MissingMasterPluginName}** to function, but it is not provided by any enabled mods. The 
mod **{MissingMasterMod}** provides this file, but it is disabled. Enable the mod to fix this issue.

This means the plugin can’t find one of its required “master files.” Masters contain important data that other mods depend on—without them, the plugin is left pointing to records that don’t exist.

If you try to launch the game in this state, it won’t start. Bethesda games stop loading when a master is missing to prevent crashes, broken saves, or corrupted load orders. 
To fix this, you’ll need to install the missing master before playing.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddDataReference<LoadoutItemGroupReference>("Mod")
            .AddValue<ModKey>("PluginName")
            .AddValue<ModKey>("MissingMasterPluginName")
            .AddValue<LoadoutItemGroupReference>("MissingMasterMod")
        )
        .Finish();

  

    // Afterburn: Starfield health checks.

    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate StarfieldTestFilesIgnoreLoadOrder = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 3))
        .WithTitle("Starfield is ignoring your load order")
        .WithSeverity(DiagnosticSeverity.Warning)
        .WithSummary("Old sTestFile settings make Starfield ignore your load order")
        .WithDetails("""
Your Starfield settings contain **sTestFile** lines ({Files}). While they are there, Starfield ignores its load order file (Plugins.txt) completely, so the mods you switch on in Afterburn won't load in the right order, or at all.

These lines are left over from before Starfield supported mods properly (before game version 1.12.30). They aren't needed any more.

**To fix:** open **Documents\My Games\Starfield\StarfieldCustom.ini** (and **StarfieldPrefs.ini** if it has them) in Notepad, delete every line that starts with **sTestFile**, save, then press **Apply** in Afterburn.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddValue<string>("Files")
        )
        .Finish();

    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate StarfieldDocumentsFolderHidesMods = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 4))
        .WithTitle("A Documents folder is hiding your mods")
        .WithSeverity(DiagnosticSeverity.Warning)
        .WithSummary("Documents\\My Games\\Starfield\\Data\\{FolderName} hides {FileCount} mod files")
        .WithDetails("""
Starfield has two Data folders: the one in the game folder, where Afterburn puts mods, and one in **Documents\My Games\Starfield\Data**. When the Documents one has a folder called **{FolderName}**, Starfield ignores the whole **{FolderName}** folder in the game folder. So **{FileCount}** files from your mods are never loaded.

The game often makes this folder itself: photo mode saves pictures in **Data\Textures\Photos** there, and the news screen saves an image there too.

**To fix:** close the game, move the folder **Documents\My Games\Starfield\Data\{FolderName}** somewhere safe (for example your Desktop), then start the game again. To stop the game making a Textures folder again, add **bEnableMessageOfTheDay=0** under **[General]** in **StarfieldCustom.ini**, and avoid photo mode, or move the Photos folder out again after using it.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddValue<string>("FolderName")
            .AddValue<string>("FileCount")
        )
        .Finish();

    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate StarfieldEspPlugin = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 5))
        .WithTitle("Old-style plugin")
        .WithSeverity(DiagnosticSeverity.Suggestion)
        .WithSummary("{PluginName} from {Mod} is an .esp plugin")
        .WithDetails("""
**{PluginName}** (from **{Mod}**) is an **.esp** plugin. Starfield treats .esp files as unfinished work: they can't be sorted properly alongside the usual .esm plugins and can cause bugs in game.

It may still work, but if you see problems, check the mod's page on Nexus Mods for an .esm version.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddDataReference<LoadoutItemGroupReference>("Mod")
            .AddValue<string>("PluginName")
        )
        .Finish();

    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate StarfieldScriptExtenderOnXbox = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 6))
        .WithTitle("This mod can't work on Xbox / Game Pass")
        .WithSeverity(DiagnosticSeverity.Warning)
        .WithSummary("{Mod} needs the Starfield Script Extender, which doesn't work on Xbox / Game Pass")
        .WithDetails("""
**{Mod}** includes **{FileName}**, which needs the **Starfield Script Extender (SFSE)**. SFSE only works with the Steam version of Starfield; it refuses to run on the Xbox / Game Pass version. So this mod won't do anything for you.

This is a limit of SFSE itself, not of Afterburn. Plugin mods, archive mods, loose-file mods and ASI mods do work on Xbox / Game Pass. You can disable or remove this mod.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddDataReference<LoadoutItemGroupReference>("Mod")
            .AddValue<string>("FileName")
        )
        .Finish();

    [DiagnosticTemplate]
    [UsedImplicitly]
    internal static IDiagnosticTemplate StarfieldArchiveWontLoad = DiagnosticTemplateBuilder
        .Start()
        .WithId(new DiagnosticId(Source, number: 7))
        .WithTitle("Archive won't load")
        .WithSeverity(DiagnosticSeverity.Warning)
        .WithSummary("{ArchiveName} from {Mod} won't be loaded by Starfield")
        .WithDetails("""
**{ArchiveName}** (from **{Mod}**) is a Starfield archive, but Starfield will skip it: {Reason}

Starfield only loads a mod's archive when it is named **<plugin> - Main.ba2**, **<plugin> - Textures.ba2**, **<plugin> - Localization.ba2** or **<plugin> - Voices_<language>.ba2**, and that plugin is installed. Archives ending in **_Xbox** are made for the console and are never loaded on PC.

**To fix:** check the mod's page on Nexus Mods; you may need another file from it (for example its plugin), or a PC version.
""")
        .WithMessageData(messageBuilder => messageBuilder
            .AddDataReference<LoadoutItemGroupReference>("Mod")
            .AddValue<string>("ArchiveName")
            .AddValue<string>("Reason")
        )
        .Finish();
}
