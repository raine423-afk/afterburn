using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.StandardGameLocators.TestHelpers;
using Xunit.Abstractions;

namespace NexusMods.DataModel.Synchronizer.Tests;

/// <summary>
/// Afterburn: for a game the downloaded game-file database knows nothing about (Starfield, any Xbox install),
/// the game's own files must never be deleted: not by a second loadout, a loadout switch, a reset or unmanaging.
/// </summary>
public class LocalGameFilesTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<LocalGameFilesTests>(helper)
{
    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        base.AddServices(services);
        services.AddSingleton<StubbedFileHasherService>();
        services.AddSingleton<IFileHashesService>(sp => UnknownGameProxy.Wrap(sp.GetRequiredService<StubbedFileHasherService>()));
        return services;
    }

    private static readonly GamePath GameExe = new(LocationId.Game, "bin/x64/TheGame.exe");
    private static readonly GamePath GameArchive = new(LocationId.Game, "Data/TheGame - Textures.ba2");
    // Like StarfieldPrefs.ini in Documents: the player's settings. (Kept inside the test's own game folder: the test
    // game's other folders are shared by every test running at the same time.)
    private static readonly GamePath PlayerSettings = new(LocationId.Game, "engine/config/UserSettings.json");

    private async Task WriteGameFiles()
    {
        foreach (var (path, text) in new[] { (GameExe, "the game itself"), (GameArchive, "the game's textures"), (PlayerSettings, "the player's settings") })
        {
            var full = GameInstallation.Locations.ToAbsolutePath(path);
            full.Parent.CreateDirectory();
            await full.WriteAllTextAsync(text);
        }
    }

    private bool OnDisk(GamePath path) => GameInstallation.Locations.ToAbsolutePath(path).FileExists;

    [Fact]
    public async Task GameFilesAreRecordedAndNeverDeleted()
    {
        await WriteGameFiles();

        var loadoutA = await CreateLoadout();
        var recorded = LocalGameFile.FindByGame(Connection.Db, loadoutA.InstallationId).Select(f => (GamePath)f.Path).ToArray();
        recorded.Should().Contain([GameExe, GameArchive, PlayerSettings], "the game's files are recorded the first time the game is managed");

        // The game files are the game, not "overrides" the user made
        var overrides = LoadoutItem.FindByLoadout(Connection.Db, loadoutA.LoadoutId).OfTypeLoadoutItemWithTargetPath()
            .Select(i => (GamePath)i.TargetPath).ToArray();
        overrides.Should().NotContain(GameExe).And.NotContain(GameArchive);

        // A file the user adds afterwards is not a game file
        var userFile = new GamePath(LocationId.Game, "Data/UserAdded.esm");
        var userFull = GameInstallation.Locations.ToAbsolutePath(userFile);
        await userFull.WriteAllTextAsync("added by the user");
        loadoutA = await Synchronizer.Synchronize(loadoutA);
        LocalGameFile.FindByGame(Connection.Db, loadoutA.InstallationId).Select(f => (GamePath)f.Path).Should().NotContain(userFile);

        // A second loadout, and switching to it, keeps the game's own files
        var loadoutB = await CreateLoadout();
        await Synchronizer.Synchronize(loadoutB);
        OnDisk(GameExe).Should().BeTrue();
        OnDisk(GameArchive).Should().BeTrue();
        OnDisk(userFile).Should().BeFalse("the user's file belongs to loadout A only");

        // Switching back brings the user's file back
        await Synchronizer.Synchronize(loadoutA.Rebase());
        OnDisk(userFile).Should().BeTrue();

        // Reset to the original game keeps the game files and removes the user's
        await Synchronizer.ResetToOriginalGameState(GameInstallation, GameInstallation.LocatorResult.LocatorIds.Distinct().ToArray());
        OnDisk(GameExe).Should().BeTrue();
        OnDisk(GameArchive).Should().BeTrue();
        OnDisk(PlayerSettings).Should().BeTrue("the player's own settings are never deleted");
        OnDisk(userFile).Should().BeFalse();
    }

    [Fact]
    public async Task UnmanagingKeepsTheGameAndForgetsTheRecord()
    {
        await WriteGameFiles();
        var loadout = await CreateLoadout();
        var metadataId = loadout.InstallationId;
        LocalGameFile.FindByGame(Connection.Db, metadataId).Should().NotBeEmpty();

        await LoadoutManager.UnManage(GameInstallation);

        OnDisk(PlayerSettings).Should().BeTrue();
        OnDisk(GameExe).Should().BeTrue();
        OnDisk(GameArchive).Should().BeTrue();
        LocalGameFile.FindByGame(Connection.Db, metadataId).Should().BeEmpty();
    }

    /// <summary>
    /// Passes everything through to the stubbed service, except that it knows no game files: like Starfield.
    /// </summary>
    public class UnknownGameProxy : DispatchProxy
    {
        private IFileHashesService _inner = null!;

        public static IFileHashesService Wrap(IFileHashesService inner)
        {
            var proxy = Create<IFileHashesService, UnknownGameProxy>();
            ((UnknownGameProxy)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IFileHashesService.GetGameFiles))
                return Enumerable.Empty<GameFileRecord>();
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }
}
