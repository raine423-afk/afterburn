using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.App.UI.Settings;
using NexusMods.Sdk.Games;

namespace NexusMods.UI.Tests;

/// <summary>
/// Afterburn: My Games only shows games listed in <see cref="ExperimentalSettings.SupportedGames"/>. Starfield was
/// registered in 1.5.0 but not listed there, so it was found and then hidden.
/// </summary>
public class SupportedGamesTests(IServiceProvider provider)
{
    [Fact]
    public void EveryRegisteredGameIsShown()
    {
        var registered = provider.GetServices<IGameData>().Select(game => game.GameId.ToString()).Distinct().ToArray();
        var shown = new ExperimentalSettings().SupportedGames.Select(id => id.ToString()).ToArray();

        registered.Should().Contain(GameId.From("CreationEngine.Starfield").ToString());
        shown.Should().BeEquivalentTo(registered);
    }
}
