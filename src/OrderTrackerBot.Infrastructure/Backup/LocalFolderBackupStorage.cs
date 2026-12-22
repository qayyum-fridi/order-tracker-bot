namespace OrderTrackerBot.Infrastructure.Backup;

/// <summary>
/// Backups in a folder on the same machine, used when Google Drive is not set up. It covers a corrupt or deleted database file,
/// not a lost disk or Docker volume: only the Drive copy covers that.
/// </summary>
public sealed class LocalFolderBackupStorage : IBackupStorage
{
    private const string PartialSuffix = ".partial";
    private readonly string _folder;

    public LocalFolderBackupStorage(string folder) => _folder = Path.GetFullPath(folder);

    /// <summary><see cref="BackupOptions.LocalFolder"/>, or "backups" next to the database file when it is empty.</summary>
    public static string ResolveFolder(BackupOptions options, string dbPath) =>
        string.IsNullOrWhiteSpace(options.LocalFolder) ? Path.Combine(Path.GetDirectoryName(dbPath)!, "backups") : Path.GetFullPath(options.LocalFolder);

    public async Task UploadAsync(string name, Stream content, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_folder);
        var target = PathOf(name);
        // Written under another name first: a crash or a full disk halfway never leaves a cut-off file that looks like the newest backup.
        var partial = target + PartialSuffix;
        try
        {
            await using (var file = File.Create(partial))
                await content.CopyToAsync(file, cancellationToken);
            File.Move(partial, target, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    public Task<IReadOnlyList<BackupFile>> ListNewestFirstAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<BackupFile> files = !Directory.Exists(_folder)
            ? Array.Empty<BackupFile>()
            : new DirectoryInfo(_folder).GetFiles(BackupOptions.FilePrefix + "*.db.gz")
                .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal)
                .Select(f => new BackupFile(f.Name, f.Name, f.LastWriteTimeUtc)).ToList();
        return Task.FromResult(files);
    }

    public async Task DownloadAsync(BackupFile file, Stream destination, CancellationToken cancellationToken)
    {
        await using var source = File.OpenRead(PathOf(file.Id));
        await source.CopyToAsync(destination, cancellationToken);
    }

    public Task DeleteAsync(BackupFile file, CancellationToken cancellationToken)
    {
        File.Delete(PathOf(file.Id));
        return Task.CompletedTask;
    }

    private string PathOf(string name) => Path.Combine(_folder, Path.GetFileName(name));
}
