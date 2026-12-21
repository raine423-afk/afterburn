using JetBrains.Annotations;
using NexusMods.Sdk;
using NexusMods.Sdk.Settings;

namespace NexusMods.Backend.Games.Locators;

public record GameLocatorSettings : ISettings
{
    // Afterburn: on by default (it was test builds only). Only games that list an Xbox package are looked for. Saved
    // under a new name so an "off" value saved by an older version doesn't keep it switched off.
    public bool FindXboxGames { get; [UsedImplicitly] set; } = true;

    public static ISettingsBuilder Configure(ISettingsBuilder settingsBuilder)
    {
        return settingsBuilder
            .ConfigureBackend(StorageBackendOptions.Use(StorageBackends.Json))
            .ConfigureProperty(
                x => x.FindXboxGames,
                new PropertyOptions<GameLocatorSettings, bool>
                {
                    Section = Sections.General,
                    DisplayName = "Find Xbox / Game Pass games",
                    DescriptionFactory = _ => "Looks for games installed with the Xbox app (Xbox Game Pass or the Microsoft Store) so you can mod them. The game must be installed in an Xbox games folder (for example C:\\XboxGames), not in the protected WindowsApps folder.",
                    RequiresRestart = true,
                },
                new BooleanContainerOptions()
            );
    }
}
