using OrderTrackerBot.Application.Abstractions;
using OrderTrackerBot.Infrastructure.Alerts;
using OrderTrackerBot.Infrastructure.Backup;

namespace OrderTrackerBot.Api;

public static class BackupStartup
{
    /// <summary>
    /// Runs before the database is opened. If the Sqlite file is corrupt or missing, the newest healthy backup replaces it
    /// and the founder is alerted. A healthy file never touches the backups, so a Drive outage cannot stop the bot from starting.
    /// When a damaged or missing file cannot be restored, startup stops: going on would create an empty database, and its
    /// backups would in time push the good ones out.
    /// </summary>
    public static async Task RestoreIfNeededAsync(WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("BackupStartup");
        var options = app.Configuration.GetSection(BackupOptions.SectionName).Get<BackupOptions>() ?? new BackupOptions();
        if (options.Enabled && !options.IsConfigured)
            logger.LogWarning("Backup:FolderId/ClientId/ClientSecret/RefreshToken are not all set: backups are kept on this machine only, so a lost disk or volume loses them too.");

        var manager = app.Services.GetService<SqliteBackupManager>();
        if (manager is null) return;

        var path = SqliteBackupManager.ResolveDbPath(app.Configuration.GetConnectionString("Default")!);
        var reporter = app.Services.GetRequiredService<IIssueReporter>();
        try
        {
            var outcome = await manager.RestoreIfNeededAsync(path, CancellationToken.None);
            switch (outcome.Result)
            {
                case RestoreResult.Restored:
                    await reporter.ReportAsync(IssueCodes.DatabaseRestored, null,
                        $"Restored from {outcome.BackupName}. Damaged file kept as {outcome.CorruptCopy ?? "(none, file was missing)"}. Data after that backup is lost.");
                    break;
                case RestoreResult.NoUsableBackup:
                    var problem = $"{path} is corrupt/missing and no backup passed its integrity check.";
                    await reporter.ReportAsync(IssueCodes.DatabaseRestoreFailed, null, problem);
                    throw await StopAsync(app, problem);
            }
        }
        catch (Exception ex) when (ex is not RestoreFailedException)
        {
            logger.LogError(ex, "Database restore check failed");
            const string problem = "Could not check/restore the database from the backups.";
            await reporter.ReportAsync(IssueCodes.DatabaseRestoreFailed, null, problem, ex);
            throw await StopAsync(app, problem, ex);
        }
    }

    // The background flush never starts when startup stops, so the error log and its email go out here.
    private static async Task<Exception> StopAsync(WebApplication app, string problem, Exception? cause = null)
    {
        if (app.Services.GetService<ErrorLogWriter>() is { } errorLog)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await errorLog.FlushAsync(limit.Token); }
            catch (Exception ex) { app.Logger.LogWarning(ex, "Could not flush the error log"); }
        }
        return new RestoreFailedException($"Startup stopped so no empty database is created. {problem}", cause);
    }

    private sealed class RestoreFailedException(string message, Exception? cause) : InvalidOperationException(message, cause);
}
