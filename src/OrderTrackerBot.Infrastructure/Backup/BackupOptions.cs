namespace OrderTrackerBot.Infrastructure.Backup;

/// <summary>
/// Automatic Sqlite backups (section "Backup"), on by default (off in appsettings.Development.json). They go to Google Drive when its four
/// settings are filled in, otherwise to <see cref="LocalFolder"/> on the same machine.
/// Drive auth is an OAuth refresh token for the Drive owner with the narrow <c>drive.file</c> scope, so the bot can only
/// see the backup files it created itself. See README "Backups".
/// </summary>
public sealed class BackupOptions
{
    public const string SectionName = "Backup";
    public const string FilePrefix = "ordertrackerbot-";

    public bool Enabled { get; set; } = true;

    /// <summary>A new backup is taken when the newest one is at least this old. Also the most data a restore can lose.</summary>
    public int IntervalHours { get; set; } = 6;

    /// <summary>Newest backups kept; older ones are deleted after each successful backup.</summary>
    public int KeepCount { get; set; } = 40;

    /// <summary>Folder for backups while Drive is not set up. Empty = "backups" next to the database file.</summary>
    public string LocalFolder { get; set; } = "";

    /// <summary>Drive folder id (the last part of the folder's URL).</summary>
    public string FolderId { get; set; } = "";

    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string RefreshToken { get; set; } = "";

    /// <summary>All four Drive settings are filled in.</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(FolderId) && !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) && !string.IsNullOrWhiteSpace(RefreshToken);
}
