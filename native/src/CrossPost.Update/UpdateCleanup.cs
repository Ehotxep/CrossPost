using System.Text.Json;

namespace CrossPost.Update;

public static class UpdateCleanup
{
    public static async Task RunAsync(string install, string data, DateTime utcNow)
    {
        try
        {
            var updates = Path.Combine(data, "updates");
            if (!OrdinaryDirectory(updates) || UpdateGate.IsHeld(data)) return;
            foreach (var folder in Folders(Path.Combine(updates, "downloads")))
            {
                var zip = Path.Combine(folder, "package.zip");
                if (Directory.GetLastWriteTimeUtc(folder) > utcNow.AddDays(-7) ||
                    File.GetLastWriteTimeUtc(zip) > utcNow.AddDays(-7)) continue;
                if (File.Exists(zip)) File.Delete(zip);
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }

            var transactions = Folders(Path.Combine(updates, "transactions"))
                .Where(folder => File.Exists(Path.Combine(folder, "commit")))
                .OrderByDescending(folder => File.GetLastWriteTimeUtc(Path.Combine(folder, "commit"))).Skip(2);
            foreach (var folder in transactions)
            {
                var commit = Path.Combine(folder, "commit");
                var token = Path.GetFileName(folder);
                if (File.GetLastWriteTimeUtc(commit) > utcNow.AddDays(-30) ||
                    await File.ReadAllTextAsync(commit) != token) continue;
                var request = JsonSerializer.Deserialize<UpdateRequest>(await File.ReadAllTextAsync(Path.Combine(folder, "request.json")));
                var result = JsonSerializer.Deserialize<UpdateResult>(await File.ReadAllTextAsync(Path.Combine(folder, "result.json")));
                var backup = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(install))!, ".crosspost-previous-" + token);
                if (request?.Token != token || request.DataDirectory != data ||
                    request.InstallDirectory != Path.TrimEndingDirectorySeparator(install) ||
                    result?.State != "committed" || result.Backup != backup) continue;
                if (Directory.Exists(backup))
                {
                    if (!await UnmodifiedPackageAsync(backup)) continue;
                    Directory.Delete(backup, recursive: true);
                }
                var database = Path.Combine(folder, "database-before");
                if (OrdinaryDirectory(database))
                {
                    File.Delete(Path.Combine(database, "prototype.db"));
                    File.Delete(Path.Combine(database, "prototype.db-wal"));
                    if (!Directory.EnumerateFileSystemEntries(database).Any()) Directory.Delete(database);
                }
                File.Delete(Path.Combine(folder, "CrossPost.Updater.exe"));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // Leave locked or incomplete backups for the next launch.
        }
    }

    private static bool OrdinaryDirectory(string folder) => Directory.Exists(folder) &&
        !File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint);

    private static IEnumerable<string> Folders(string parent) => OrdinaryDirectory(parent)
        ? Directory.EnumerateDirectories(parent).Where(folder =>
            Guid.TryParseExact(Path.GetFileName(folder), "N", out _) && OrdinaryDirectory(folder)) : [];

    // A portable installation may contain user files. Keep the entire backup in that case.
    private static async Task<bool> UnmodifiedPackageAsync(string folder)
    {
        if (!OrdinaryDirectory(folder)) return false;
        var path = Path.Combine(folder, UpdatePackage.ManifestName);
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) return false;
        var manifest = JsonSerializer.Deserialize<PackageManifest>(await File.ReadAllTextAsync(path));
        if (manifest is not { Product: "CrossPost.Native", Rid: "win-x64", Files.Length: > 0 }) return false;
        var expected = new Dictionary<string, PackageFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
            if (file?.Path is null || !UpdatePackage.SafePath(file.Path) || !expected.TryAdd(file.Path, file)) return false;
        if (!expected.ContainsKey("CrossPost.Native.exe") || !expected.ContainsKey("CrossPost.Updater.exe")) return false;
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.TryPop(out var current))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                if (attributes.HasFlag(FileAttributes.Directory)) { pending.Push(entry); continue; }
                if (entry == path) continue;
                var name = Path.GetRelativePath(folder, entry).Replace(Path.DirectorySeparatorChar, '/');
                if (!expected.Remove(name, out var file) || new FileInfo(entry).Length != file.Length ||
                    !string.Equals(await UpdatePackage.HashAsync(entry), file.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        return expected.Count == 0;
    }
}
