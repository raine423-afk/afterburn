using System.Reflection;
using CliWrap;
using DynamicData.Kernel;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Exceptions;
using NexusMods.Games.Generic;
using NexusMods.Games.RedEngine.Cyberpunk2077.SortOrder;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Loadouts;
using R3;
using static NexusMods.Games.RedEngine.Constants;

namespace NexusMods.Games.RedEngine;

public class RedModDeployTool : ITool
{
    private readonly GameToolRunner _toolRunner;
    private readonly TemporaryFileManager _temporaryFileManager;
    private readonly ILogger _logger;
    private readonly RedModSortOrderVariety _redModSortOrderVariety;

    public RedModDeployTool(GameToolRunner toolRunner, TemporaryFileManager temporaryFileManager, ILogger<RedModDeployTool> logger, RedModSortOrderVariety sortOrderVariety)
    {
        _logger = logger;
        _toolRunner = toolRunner;
        _temporaryFileManager = temporaryFileManager;
        _redModSortOrderVariety = sortOrderVariety;
    }
    
    public IEnumerable<GameId> GameIds => [Cyberpunk2077.Cyberpunk2077Game.GameId];

    public async Task Execute(Loadout.ReadOnly loadout, CancellationToken cancellationToken)
    {
        var exe = loadout.InstallationInstance.Locations.ToAbsolutePath(RedModPath);
        var deployFolder = loadout.InstallationInstance.Locations.ToAbsolutePath(RedModDeployFolder);

        await using var loadorderFile = _temporaryFileManager.CreateFile();
        await WriteLoadOrderFile(loadorderFile.Path, loadout);
        
        // RedMod deploys to this folder and freaks out if it doesn't exist, but our synchronizer will
        // delete it if it's empty, so we need to recreate it here.
        if (!deployFolder.DirectoryExists())
            deployFolder.CreateDirectory();

        // Note (halgari): When we change the redmod order, we need to force redmod to re-run. This is due to a bug in redmod
        // not recognizing order as a change in the mod configuration. If that bug ever gets fixed (does an order check) then  
        // we can resolve this by removing the -force flag.
        var fs = FileSystem.Shared;
        if (fs.OS.IsWindows)
        {
            // Afterburn: a missing redMod.exe used to surface as a raw crash report.
            if (!exe.FileExists)
                throw new ToolFailedException(ToolDisplayName, exitCode: null,
                    output: $"redMod.exe wasn't found at {exe}.",
                    advice: "REDmod is a free DLC for Cyberpunk 2077. Install it in your store (Steam: Cyberpunk 2077 > Properties > DLC, tick REDmod), then press Apply again.",
                    logFolder: null);

            var toolOutput = new ToolOutputTail();
            var command = Cli.Wrap(exe.ToString())
                .WithArguments(["deploy", "-force", "-modlist=" + loadorderFile.Path], true)
                .WithWorkingDirectory(exe.Parent.ToString())
                .WithStandardOutputPipe(PipeTarget.ToDelegate(toolOutput.Add))
                .WithStandardErrorPipe(PipeTarget.ToDelegate(toolOutput.AddError))
                .WithValidation(CommandResultValidation.None);
            var result = await _toolRunner.ExecuteAsync(loadout, command, true, cancellationToken);
            ThrowIfFailed(result.ExitCode, toolOutput);
        }
        else
        {
            if (loadout.Installation.Store == GameStore.Steam)
            {
                var linuxCompatibilityDataProvider = loadout.InstallationInstance.LocatorResult.LinuxCompatabilityDataProvider;
                if (linuxCompatibilityDataProvider is null) return;

                var wineDirectory = linuxCompatibilityDataProvider.WinePrefixDirectoryPath;
                var cDriveDirectory = wineDirectory.Combine("drive_c");

                if (!cDriveDirectory.DirectoryExists()) cDriveDirectory.CreateDirectory();
                var tmpFile = cDriveDirectory.Combine("modlist.txt");
                await using (var input = loadorderFile.Path.Read())
                await using (var output = tmpFile.Open(FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    await input.CopyToAsync(output, cancellationToken: cancellationToken);
                }

                await using var batchPath = await ExtractTemporaryDeployScript();
                var toolOutput = new ToolOutputTail();
                var command = Cli.Wrap(batchPath.ToString()).WithArguments(["deploy", "-force", "-modlist=C:\\modlist.txt"], escape: true)
                    .WithStandardOutputPipe(PipeTarget.ToDelegate(toolOutput.Add))
                    .WithStandardErrorPipe(PipeTarget.ToDelegate(toolOutput.AddError))
                    .WithValidation(CommandResultValidation.None);
                var result = await _toolRunner.ExecuteAsync(loadout, command, true, cancellationToken);
                ThrowIfFailed(result.ExitCode, toolOutput);
            }            
            else
            {
                _logger.LogWarning("Skip running redmod, it's only supported for Steam on Linux at the moment");
            }
        }
    }

    private const string ToolDisplayName = "REDmod";

    private const string DeployAdvice =
        "Apply stopped because REDmod (Cyberpunk's own mod tool) reported a problem while preparing your REDmod mods. " +
        "Its own explanation is shown below. Things that usually fix it:\n" +
        "1. If it names a mod, update or disable that mod in Afterburn, then press Apply again.\n" +
        "2. Close the game and anything else using its files (including REDmod or WolvenKit), then press Apply again.\n" +
        "3. Let REDmod write to the game folder: if the game is in a protected place (such as Program Files) or your antivirus blocks redMod.exe, allow it.\n" +
        "4. Repair the game: Steam > Cyberpunk 2077 > Properties > Installed Files > Verify integrity of game files (GOG Galaxy: Manage installation > Verify / Repair).\n" +
        "REDmod's full output is saved in Afterburn's Logs\\ProcessLogs folder (files starting with redMod.exe).";

    private static void ThrowIfFailed(int exitCode, ToolOutputTail output)
    {
        if (exitCode == 0) return;
        throw new ToolFailedException(ToolDisplayName, exitCode, output.Summary(), DeployAdvice, logFolder: null);
    }

    /// <summary>
    /// Afterburn: keeps the last lines a tool printed (and the lines that look like errors), so a failure can say why
    /// without holding thousands of lines in memory.
    /// </summary>
    internal sealed class ToolOutputTail
    {
        private const int MaxTail = 25;
        private const int MaxErrors = 15;
        private const int MaxLineLength = 300;
        private readonly object _gate = new();
        private readonly Queue<string> _tail = new();
        private readonly Queue<string> _errors = new();

        public void Add(string line) => Add(line, isStdErr: false);

        public void AddError(string line) => Add(line, isStdErr: true);

        private void Add(string line, bool isStdErr)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            line = line.TrimEnd();
            if (line.Length > MaxLineLength) line = line[..MaxLineLength] + "…";
            var looksLikeError = isStdErr
                                 || line.Contains("error", StringComparison.OrdinalIgnoreCase)
                                 || line.Contains("fail", StringComparison.OrdinalIgnoreCase)
                                 || line.Contains("invalid", StringComparison.OrdinalIgnoreCase)
                                 || line.Contains("exception", StringComparison.OrdinalIgnoreCase)
                                 || line.Contains("not found", StringComparison.OrdinalIgnoreCase)
                                 || line.Contains("non-existant", StringComparison.OrdinalIgnoreCase)
                                 || line.Contains("non-existent", StringComparison.OrdinalIgnoreCase)
                                 || line.Contains("cannot", StringComparison.OrdinalIgnoreCase)
                                 || line.Contains("can't", StringComparison.OrdinalIgnoreCase);
            lock (_gate)
            {
                _tail.Enqueue(line);
                while (_tail.Count > MaxTail) _tail.Dequeue();
                if (!looksLikeError) return;
                _errors.Enqueue(line);
                while (_errors.Count > MaxErrors) _errors.Dequeue();
            }
        }

        public string Summary()
        {
            lock (_gate)
            {
                var lines = new List<string>();
                if (_errors.Count > 0)
                {
                    lines.AddRange(_errors);
                    var rest = _tail.Where(l => !_errors.Contains(l)).ToList();
                    if (rest.Count > 0)
                    {
                        lines.Add("--- last lines ---");
                        lines.AddRange(rest.TakeLast(10));
                    }
                }
                else
                {
                    lines.AddRange(_tail);
                }

                return string.Join("\n", lines);
            }
        }
    }

    /// <summary>
    /// Afterburn: the REDmod load order exactly as it is passed to redMod.exe (one mod per line).
    /// </summary>
    internal string GetLoadOrderText(Loadout.ReadOnly loadout)
    {
        var order = _redModSortOrderVariety.GetRedModOrder(loadout, Optional.None<CollectionGroupId>(), loadout.Db);
        return order.Count > 0 ? string.Join("\r\n", order) : string.Empty;
    }

    internal async Task WriteLoadOrderFile(AbsolutePath loadorderFilePath, Loadout.ReadOnly loadout)
    {
        // TODO: this currently uses the loadout sort order, change this to use the "Active" sort order,
        // once we support switching between collection and loadout sort orders
        var collectionId = Optional.None<CollectionGroupId>();
        
        var output = string.Empty;
        // Note(AL12rs): this will get the Load Order for the specific revision of the DB of loadout, which might not be the latest
        var order = _redModSortOrderVariety.GetRedModOrder(loadout, collectionId, loadout.Db);
        
        // NOTE(erri120): redmod only accepts CRLR line breaks, everything else breaks the program
        // and results in getting errors like `Non-existant mod selected`
        output = order.Count > 0 ? string.Join("\r\n", order) : string.Empty;
        
        await loadorderFilePath.WriteAllTextAsync(output);
    }
    public string Name => "RedMod Deploy";

    public IJobTask<ITool, Unit> StartJob(Loadout.ReadOnly loadout, IJobMonitor monitor, CancellationToken cancellationToken)
    {
        return monitor.Begin<ITool, Unit>(this, async _ =>
        {
            await Execute(loadout, cancellationToken);
            return Unit.Default;
        });
    }

    private async Task<TemporaryPath> ExtractTemporaryDeployScript()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resourceName = "deploy_redmod.bat";

        await using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
            throw new InvalidOperationException($"Resource {resourceName} not found in assembly.");

        using var reader = new StreamReader(stream);
        var file = _temporaryFileManager.CreateFile((Extension?)".bat");
        await file.Path.WriteAllTextAsync(await reader.ReadToEndAsync());
        return file;
    }
}
