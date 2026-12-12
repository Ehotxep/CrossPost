using Microsoft.Data.Sqlite;

namespace CrossPost.Core;

public static partial class PythonProfile
{
    public static Task<ImportReport> ImportHistoryAsync(EncryptedProfileArchive archive, Store store,
        CancellationToken ct = default, IProgress<string>? progress = null) =>
        WithDatabaseAsync(archive, connection => new LegacyImporter(store).ImportAsync(connection.DataSource, ct, progress,
            sourceIdentity: Path.Combine(archive.Source, "posts.db"), retainSource: false), ct);

    // Both paths must see the same committed pages, even if Python has not checkpointed its WAL.
    private static async Task<T> WithDatabaseAsync<T>(EncryptedProfileArchive archive, Func<SqliteConnection, Task<T>> read, CancellationToken ct)
    {
        if (!archive.Files.Any(f => f.Path == "posts.db"))
            throw new InvalidOperationException("В этой копии профиля нет базы posts.db.");
        var temporary = Path.Combine(archive.Folder, "reading-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            var database = Path.Combine(temporary, "posts.db");
            await archive.CopyAsync("posts.db", database, ct);
            if (archive.Files.Any(f => f.Path == "posts.db-wal"))
                await archive.CopyAsync("posts.db-wal", database + "-wal", ct);

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await connection.OpenAsync(ct);
            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA quick_check(1)";
            if (await check.ExecuteScalarAsync(ct) is not "ok")
                throw new InvalidDataException("Проверка целостности posts.db не пройдена. Импорт остановлен.");
            return await read(connection);
        }
        finally { Directory.Delete(temporary, true); }
    }
}
