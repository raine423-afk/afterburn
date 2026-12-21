using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.CreationEngine.Xbox;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.CreationEngine;

public class RunGameViaScriptExtenderTool<TGame> : RunGameTool<TGame> where TGame : IGame
{
    private readonly GamePath _scriptExtenderPath;
    private readonly TGame _game;
    private readonly ILogger _logger;

    private RunGameViaScriptExtenderTool(IServiceProvider serviceProvider, TGame game, GamePath scriptExtenderPath) : base(serviceProvider, game)
    {
        _scriptExtenderPath = scriptExtenderPath;
        _game = game;
        _logger = serviceProvider.GetRequiredService<ILogger<RunGameViaScriptExtenderTool<TGame>>>();
    }

    public static IRunGameTool Create(IServiceProvider serviceProvider, GamePath scriptExtenderPath)
    {
        return new RunGameViaScriptExtenderTool<TGame>(serviceProvider, serviceProvider.GetRequiredService<TGame>(), scriptExtenderPath);
    }

    public override async Task Execute(Loadout.ReadOnly loadout, CancellationToken cancellationToken, string[]? commandLineArgs)
    {
        // Afterburn: Xbox / Game Pass games are started through the Xbox app. Script extenders don't support them.
        var installation = loadout.InstallationInstance;
        if (OperatingSystem.IsWindows() && installation.LocatorResult.Store == GameStore.XboxGamePass)
        {
            var manifest = installation.Locations.ToAbsolutePath(new GamePath(LocationId.Game, "appxmanifest.xml"));
            var exe = installation.Locations.ToAbsolutePath(_game.GetPrimaryFile(installation));
            await XboxGameLauncher.Run(manifest, exe, _game.DisplayName, _logger, cancellationToken);
            return;
        }

        await base.Execute(loadout, cancellationToken, commandLineArgs);
    }

    protected override ValueTask<AbsolutePath> GetGamePath(Loadout.ReadOnly loadout)
    {
        var installationInstance = loadout.InstallationInstance;
        var extenderPath = installationInstance.Locations.ToAbsolutePath(_scriptExtenderPath);
        if (extenderPath.FileExists) return ValueTask.FromResult(extenderPath);
        return base.GetGamePath(loadout);
    }
}
