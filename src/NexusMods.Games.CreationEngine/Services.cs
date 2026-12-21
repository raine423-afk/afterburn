using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;

namespace NexusMods.Games.CreationEngine;

public static class Services
{
    // Afterburn: of the Creation Engine games only Starfield is supported (Skyrim SE and Fallout 4 are not included).
    public static IServiceCollection AddCreationEngine(this IServiceCollection services)
    {
        services.AddGame<Starfield.Starfield>();
        services.AddSingleton<ITool>(s => RunGameViaScriptExtenderTool<Starfield.Starfield>.Create(s, Starfield.StarfieldKnownPaths.SFSELoader));
        return services;
    }
}
