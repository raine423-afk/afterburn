using Microsoft.Extensions.DependencyInjection;

namespace NexusMods.Games.CreationEngine;

public static class Services
{
    // Afterburn: of the Creation Engine games only Starfield is supported (Skyrim SE and Fallout 4 are not included).
    public static IServiceCollection AddCreationEngine(this IServiceCollection services)
    {
        return services;
    }
}
