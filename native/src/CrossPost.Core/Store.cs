using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CrossPost.Core;

public sealed partial class Store
{
    private readonly string _connectionString;
    public string Folder { get; }
    public Store(string folder)
    {
        Folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(Folder);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(folder, "prototype.db"), Pooling = false, DefaultTimeout = 5
        }.ToString();
    }
    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        try { await connection.OpenAsync(); return connection; }
        catch { connection.Dispose(); throw; }
    }
    public async Task InitializeAsync(bool recoverUnfinished = true)
    {
        await InitializeLibraryAsync();
        using var connection = await OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS documents(key TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS publications(id TEXT PRIMARY KEY, created TEXT NOT NULL, json TEXT NOT NULL, revision INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS publication_events(id INTEGER PRIMARY KEY, publication_id TEXT NOT NULL, at TEXT NOT NULL, message TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS publication_events_by_post ON publication_events(publication_id,id);
            CREATE TABLE IF NOT EXISTS library_calendar_hidden(post_id TEXT PRIMARY KEY);
            """;
        await command.ExecuteNonQueryAsync();
        await InitializeQueueAsync();
        if (!recoverUnfinished) return;
        foreach (var publication in await HistoryAsync())
        {
            var interruption = "Приложение завершилось во время отправки. Проверьте канал перед повтором.";
            if (publication.Delivery is { State: DeliveryState.Partial, TelegramOriginals.State: TelegramOriginalsState.Pending })
                await FinishTelegramOriginalsRetryAsync(publication with { Delivery = publication.Delivery.Interrupted(interruption) });
            // Only the exclusive worker owner recovers an initial send from the queue.
            else if (publication.QueueId is null && publication.Delivery.State == DeliveryState.Sending)
                await SavePublicationAsync(publication with { Delivery = publication.Delivery.Interrupted(interruption) });
        }
    }
    public async Task SaveDocumentAsync<T>(string key, T value)
    {
        using var connection = await OpenAsync();
        await WriteDocumentAsync(connection, null, key, value);
    }
    private static async Task WriteDocumentAsync<T>(SqliteConnection connection, SqliteTransaction? transaction, string key, T value)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO documents(key,json) VALUES($key,$json) ON CONFLICT(key) DO UPDATE SET json=excluded.json";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(value));
        await command.ExecuteNonQueryAsync();
    }
    public async Task<T?> ReadDocumentAsync<T>(string key)
    {
        using var connection = await OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM documents WHERE key=$key";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync() is string value ? JsonSerializer.Deserialize<T>(value) : default;
    }
    private async Task<List<T>> ReadDocumentsAsync<T>(string prefix) where T : class
    {
        using var connection = await OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM documents WHERE key GLOB $pattern";
        command.Parameters.AddWithValue("$pattern", prefix + "*");
        using var reader = await command.ExecuteReaderAsync();
        var documents = new List<T>();
        while (await reader.ReadAsync())
            if (JsonSerializer.Deserialize<T>(reader.GetString(0)) is { } document) documents.Add(document);
        return documents;
    }
    private static async Task DeleteDocumentAsync(SqliteConnection connection, SqliteTransaction? transaction, string key)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "DELETE FROM documents WHERE key=$key";
        command.Parameters.AddWithValue("$key", key);
        await command.ExecuteNonQueryAsync();
    }
    public async Task SavePublicationAsync(Publication publication)
    {
        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        await WritePublicationAsync(connection, transaction, publication);
        transaction.Commit();
    }
    internal async Task<bool> UpdatePublicationAsync(Publication publication, int expectedRevision)
    {
        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        if ((await ReadPublicationAsync(connection, transaction, publication.Id))?.Revision != expectedRevision) return false;
        await WritePublicationAsync(connection, transaction, publication);
        transaction.Commit();
        return true;
    }
    private static async Task WritePublicationAsync(SqliteConnection connection, SqliteTransaction transaction, Publication publication)
    {
        var previous = await ReadPublicationAsync(connection, transaction, publication.Id);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO publications(id,created,json,revision) VALUES($id,$created,$json,$revision)
            ON CONFLICT(id) DO UPDATE SET json=excluded.json,revision=excluded.revision
            """;
        command.Parameters.AddWithValue("$id", publication.Id.ToString());
        command.Parameters.AddWithValue("$created", publication.Created.ToString("O"));
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(publication));
        command.Parameters.AddWithValue("$revision", publication.Revision);
        await command.ExecuteNonQueryAsync();
        await ProjectNativeAsync(connection, transaction, publication);
        await RecordPublicationEventAsync(connection, transaction, publication, previous);
    }
    public async Task<IReadOnlyList<Publication>> HistoryAsync()
    {
        using var connection = await OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM publications ORDER BY created DESC";
        using var reader = await command.ExecuteReaderAsync();
        var list = new List<Publication>();
        while (await reader.ReadAsync())
            if (JsonSerializer.Deserialize<Publication>(reader.GetString(0)) is { } publication) list.Add(publication);
        return list;
    }
}
