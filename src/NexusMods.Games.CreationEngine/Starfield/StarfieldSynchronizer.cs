using NexusMods.Games.CreationEngine.Abstractions;

namespace NexusMods.Games.CreationEngine.Starfield;

public class StarfieldSynchronizer : ACreationEngineSynchronizer
{
    public StarfieldSynchronizer(IServiceProvider provider, ICreationEngineGame game) : base(provider, game)
    {
    }
}
