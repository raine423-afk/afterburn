using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Sdk.Settings;
using NexusMods.Games.RedEngine.Cyberpunk2077.Emitters;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using R3;

namespace NexusMods.Games.RedEngine.Cyberpunk2077;

public class Cyberpunk2077Synchronizer : ALoadoutSynchronizer
{
    private Cyberpunk2077Settings _settings;
    
    /// <summary>
    /// Redmod deploys combined mods to the redmod cache folder
    /// </summary>
    private static GamePath RedModCacheFolder => new(LocationId.Game, "r6/cache/modded");
    
    /// <summary>
    /// Redmod stages the scripts in the redmod/scripts folder
    /// </summary>
    private static GamePath RedModScriptsFolder => new(LocationId.Game, "tools/redmod/scripts");
    
    /// <summary>
    /// Redmod stages the tweaks in the redmod/tweaks folder
    /// </summary>
    private static GamePath RedModTweaksFolder => new(LocationId.Game, "tools/redmod/tweaks");
    
    private static GamePath ArchivePcContentFolder => new(LocationId.Game, "archive/pc/content");
    
    private static GamePath ArchivePcEp1Folder => new(LocationId.Game, "archive/pc/ep1");
    
    
    private readonly RedModDeployTool _redModTool;
    private readonly IServiceProvider _provider;
    
    protected internal Cyberpunk2077Synchronizer(IServiceProvider provider) : base(provider)
    {
        _provider = provider;
        var settingsManager = provider.GetRequiredService<ISettingsManager>();

        _settings = settingsManager.Get<Cyberpunk2077Settings>();
        settingsManager.GetChanges<Cyberpunk2077Settings>(prependCurrent: false).Subscribe(value => _settings = value);
        _redModTool = provider.GetServices<ITool>().OfType<RedModDeployTool>().First();
    }

    private static readonly GamePath[] IgnoredBackupFolders =
    [
        ArchivePcContentFolder,
        ArchivePcEp1Folder,
    ];

    public override async Task<Loadout.ReadOnly> Synchronize(Loadout.ReadOnly loadout, SynchronizeLoadoutJob? job)
    {
        loadout = await base.Synchronize(loadout, job);
        if (!MissingRedModEmitter.HasRedMods(loadout, out _, out var numRedModDirs)) return loadout;
        if (!MissingRedModEmitter.HasRedModToolInstalled(loadout, out _))
        {
            Logger.LogWarning("RedMod tool isn't installed but the loadout contains `{Count}` red mods", numRedModDirs);
            WarnRedModMissing(numRedModDirs);
            return loadout;
        }

        // Afterburn: redMod.exe deploy -force rebuilds everything and the second sync that follows it takes seconds on
        // large loadouts. Skip both when nothing REDmod depends on has changed since the last deploy in this session.
        var fingerprint = TryGetRedModFingerprint(loadout);
        if (fingerprint is not null
            && LastRedModDeploy.TryGetValue(loadout.Id, out var lastFingerprint)
            && string.Equals(lastFingerprint, fingerprint, StringComparison.Ordinal)
            && HasRedModDeployOutput(loadout))
        {
            Logger.LogInformation("REDmod: nothing changed since the last deploy, skipping redMod deploy");
            return loadout;
        }

        await _redModTool.Execute(loadout, CancellationToken.None);
        var synchronized = await base.Synchronize(loadout, job);

        var after = TryGetRedModFingerprint(synchronized);
        if (after is not null) LastRedModDeploy[loadout.Id] = after;
        else LastRedModDeploy.TryRemove(loadout.Id, out _);
        return synchronized;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<NexusMods.MnemonicDB.Abstractions.EntityId, string> LastRedModDeploy = new();

    // Afterburn: Apply used to say "applied successfully" while REDmod mods were silently left switched off because
    // the free REDmod add-on wasn't installed. Say so plainly. Apply also runs before and after playing, so the same
    // message isn't repeated more than once every few minutes.
    private static long _lastRedModWarningTicks = long.MinValue / 2;
    private static readonly TimeSpan RedModWarningGap = TimeSpan.FromMinutes(5);

    private void WarnRedModMissing(int numRedModDirs)
    {
        try
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastRedModWarningTicks);
            if (now - last < (long)RedModWarningGap.TotalMilliseconds) return;
            if (Interlocked.CompareExchange(ref _lastRedModWarningTicks, now, last) != last) return;

            var notifications = _provider.GetService<NexusMods.UI.Sdk.IWindowNotificationService>();
            if (notifications is null) return;

            var mods = numRedModDirs == 1 ? "1 REDmod mod is" : $"{numRedModDirs:N0} REDmod mods are";
            var text = $"{mods} NOT working: the free \"Cyberpunk 2077 REDmod\" add-on isn't installed. " +
                       "Install it from your game store's DLC page (Steam, GOG or Epic), then start the game with Afterburn's Play button and Afterburn will switch them on. Your other mods are applied.";
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                notifications.ShowToast(text, NexusMods.UI.Sdk.ToastNotificationVariant.Failure, TimeSpan.FromSeconds(25)));
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "Couldn't show the missing REDmod warning");
        }
    }

    /// <summary>
    /// Everything redMod.exe deploy depends on: the REDmod load order, every file in the game's "mods" folder (path, size,
    /// time) and the game executable (so a game update triggers a new deploy). Returns null if it can't be worked out,
    /// in which case REDmod always deploys, exactly as before.
    /// </summary>
    private string? TryGetRedModFingerprint(Loadout.ReadOnly loadout)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(_redModTool.GetLoadOrderText(loadout)).Append('\n');

            var gameRoot = loadout.InstallationInstance.Locations.ToAbsolutePath(new GamePath(LocationId.Game, "")).ToString();
            var exe = new FileInfo(Path.Combine(gameRoot, "bin", "x64", "Cyberpunk2077.exe"));
            sb.Append(exe.Exists ? $"{exe.Length}|{exe.LastWriteTimeUtc.Ticks}" : "no-exe").Append('\n');

            var modsDir = new DirectoryInfo(Path.Combine(gameRoot, "mods"));
            if (modsDir.Exists)
            {
                foreach (var file in modsDir.EnumerateFiles("*", SearchOption.AllDirectories)
                             .Select(f => (Rel: Path.GetRelativePath(modsDir.FullName, f.FullName), f.Length, f.LastWriteTimeUtc.Ticks))
                             .OrderBy(x => x.Rel, StringComparer.Ordinal))
                {
                    sb.Append(file.Rel).Append('|').Append(file.Length).Append('|').Append(file.Ticks).Append('\n');
                }
            }

            return sb.ToString();
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "REDmod: couldn't work out whether anything changed; deploying");
            return null;
        }
    }

    private static bool HasRedModDeployOutput(Loadout.ReadOnly loadout)
    {
        try
        {
            var dir = loadout.InstallationInstance.Locations.ToAbsolutePath(RedModCacheFolder).ToString();
            return Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any();
        }
        catch
        {
            return false;
        }
    }


    public override bool IsIgnoredBackupPath(GamePath path)
    {
        if (_settings.DoFullGameBackup)
            return false;
        
        if (path.LocationId != LocationId.Game)
            return false;
        
        return IgnoredBackupFolders.Any(ignore => path.Path.InFolder(ignore.Path));
    }

}
