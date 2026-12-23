using JetBrains.Annotations;
using NexusMods.Sdk.Settings;

namespace NexusMods.Networking.NexusWebApi;

/// <summary>
/// Afterburn: who opens Nexus Mods' "Mod Manager Download" (nxm://) links.
/// </summary>
public class NxmLinkSettings : ISettings
{
    /// <summary>
    /// When on, Afterburn makes itself the program that opens nxm:// links every time it starts, even if another mod
    /// manager (Vortex, the official Nexus Mods app) has them. Off by default, so Afterburn only takes them when no
    /// other program has them, or when you sign in through Afterburn.
    /// </summary>
    public bool AlwaysOpenNxmLinks { get; [UsedImplicitly] set; }

    /// <inheritdoc />
    public static ISettingsBuilder Configure(ISettingsBuilder settingsBuilder)
    {
        return settingsBuilder
            .ConfigureBackend(StorageBackendOptions.Use(StorageBackends.Json))
            .ConfigureProperty(
                x => x.AlwaysOpenNxmLinks,
                new PropertyOptions<NxmLinkSettings, bool>
                {
                    Section = Sections.General,
                    DisplayName = "Always open Nexus Mods download links in Afterburn",
                    DescriptionFactory = _ => "When on, \"Mod Manager Download\" buttons on nexusmods.com always open Afterburn, even if you also have Vortex or the official Nexus Mods app. When off, Afterburn only takes those links when no other mod manager has them (or when you sign in through Afterburn), so it doesn't take them away from another mod manager you use.",
                    RequiresRestart = true,
                },
                new BooleanContainerOptions()
            );
    }
}
