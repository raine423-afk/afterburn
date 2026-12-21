using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Games.TestFramework;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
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

    private string Read(GamePath path) => File.ReadAllText(GameInstallation.Locations.ToAbsolutePath(path).ToString());

    private async Task<Loadout.ReadOnly> Sync(Loadout.ReadOnly loadout) => await Synchronizer.Synchronize(loadout.Rebase(Connection.Db));

    [Fact]
    public async Task AGameFileTheGameUpdatesFollowsTheNewVersionInEveryLoadout()
    {
        await WriteGameFiles();
        var loadoutA = await CreateLoadout();
        var loadoutB = await CreateLoadout();
        loadoutA = await Sync(loadoutA);

        // The game updates its exe (or rewrites its settings file).
        await GameInstallation.Locations.ToAbsolutePath(GameExe).WriteAllTextAsync("the game, version 2");
        loadoutA = await Sync(loadoutA);

        LoadoutItem.FindByLoadout(Connection.Db, loadoutA.LoadoutId).OfTypeLoadoutItemWithTargetPath()
            .Select(i => (GamePath)i.TargetPath).Should().NotContain(GameExe, "the change belongs to the game, not to one loadout");

        await Sync(loadoutB);
        Read(GameExe).Should().Be("the game, version 2");
        await Sync(loadoutA);
        Read(GameExe).Should().Be("the game, version 2", "the old version is never put back");
    }

    [Fact]
    public async Task AModInAnotherLoadoutOrADisabledModNeverHidesAGameFile()
    {
        await WriteGameFiles();
        var loadoutA = await CreateLoadout();
        var loadoutB = await CreateLoadout();

        // Loadout B has a mod that replaces the game's exe; loadout A has a disabled mod that replaces the archive.
        LoadoutItemGroupId disabledMod;
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, [GameExe.Path], loadoutB.LoadoutId, "Exe replacer");
            disabledMod = AddEmptyGroup(tx, loadoutA.LoadoutId, "placeholder");
            await tx.Commit();
        }
        using (var tx = Connection.BeginTransaction())
        {
            await AddModAsync(tx, [GameArchive.Path], loadoutA.LoadoutId, "Archive replacer");
            await tx.Commit();
        }
        var archiveMod = LoadoutItem.FindByLoadout(Connection.Db, loadoutA.LoadoutId).First(i => i.Name == "Archive replacer");
        await DisableItem(archiveMod.Id);

        loadoutA = await Sync(loadoutA);
        Read(GameArchive).Should().Be("the game's textures");

        // The record is taken again (as after a game update) while loadout A is applied.
        using (var tx = Connection.BeginTransaction())
        {
            foreach (var record in LocalGameFile.FindByGame(Connection.Db, loadoutA.InstallationId))
                tx.Add(record.Id, LocalGameFile.GameVersionKey, "an older version");
            await tx.Commit();
        }
        loadoutA = await Sync(loadoutA);

        var recorded = LocalGameFile.FindByGame(Connection.Db, loadoutA.InstallationId).Select(f => (GamePath)f.Path).ToArray();
        recorded.Should().Contain([GameExe, GameArchive]);
        Read(GameExe).Should().Be("the game itself");
        Read(GameArchive).Should().Be("the game's textures");

        // Switching to B puts the mod's exe in; switching back puts the game's own exe back.
        await Sync(loadoutB);
        Read(GameExe).Should().NotBe("the game itself");
        await Sync(loadoutA);
        Read(GameExe).Should().Be("the game itself");
        Read(GameArchive).Should().Be("the game's textures");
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
