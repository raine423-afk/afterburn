using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Afterburn: sign-ins are no longer kept in the application database. Earlier versions (and the official Nexus Mods
/// app, whose data folder older Afterburn versions took over) stored OAuth tokens and personal API keys there in
/// plain text. They are never used; this removes them for good (excised, not just hidden) when Afterburn starts.
/// </summary>
public sealed class LegacyCredentialCleanup(IConnection connection, ILogger<LegacyCredentialCleanup> logger) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var removed = await RemoveAsync(connection);
            if (removed > 0) logger.LogInformation("Removed {Count} old sign-in record(s) from the database; sign-ins are now kept in the system's credential store", removed);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Couldn't remove old sign-in records from the database");
        }
    }

    /// <summary>Removes every stored OAuth token and API key entity. Returns how many were removed.</summary>
    public static async Task<int> RemoveAsync(IConnection connection)
    {
        var db = connection.Db;
        var ids = JWTToken.All(db).Select(e => e.Id)
            .Concat(ApiKey.All(db).Select(e => e.Id))
            .Distinct()
            .ToArray();
        if (ids.Length == 0) return 0;

        // Retract first so anything watching updates, then excise so the values are gone from the history too.
        using (var tx = connection.BeginTransaction())
        {
            foreach (var id in ids) tx.Delete(id, recursive: false);
            await tx.Commit();
        }

        await connection.Excise(ids);
        return ids.Length;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
