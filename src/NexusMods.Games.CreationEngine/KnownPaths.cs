
using NexusMods.Sdk.Games;

namespace NexusMods.Games.CreationEngine;

public static class KnownPaths
{
    public static readonly GamePath Game = new(LocationId.Game, "");
    public static readonly GamePath Data = new(LocationId.Game, "Data");
    
    /// <summary>
    /// Common top level folders for use in the StopPatternInstaller.
    /// </summary>
    public static readonly string[] CommonTopLevelFolders =
    [
        "asi",
        "calientetools",
        "distantlod",
        "facegen",
        "fonts",
        "interface",
        "lodsettings",
        "lsdata",
        "menus",
        "meshes",
        "music",
        "scripts",
        "shaders",
        "sound",
        "strings",
        "textures",
        "tools",
        "trees",
        "video",
    ];
}
