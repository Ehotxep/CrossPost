using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CrossPost.Core;

public sealed partial class Store
{
    private async Task InitializeQueueAsync()
    {
        using var connection = await OpenAsync(); using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS queue(id TEXT PRIMARY KEY, state INTEGER NOT NULL, due INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS queue_due ON queue(state, due);
            CREATE TABLE IF NOT EXISTS queue_imports(import_key TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS queue_retries(source_id TEXT PRIMARY KEY, attempt_id TEXT NOT NULL);
            """;
        await command.ExecuteNonQueryAsync();
    }
    public async Task InsertQueueAsync(ScheduledPost job)
    {
        await InsertQueueBatchAsync([job]);
    }
    public Task InsertQueueBatchAsync(IEnumerable<ScheduledPost> jobs) => InsertQueueBatchAsync(jobs, null);

    internal async Task InsertQueueBatchAsync(IEnumerable<ScheduledPost> jobs, Guid? importKey)
    {
        using var connection = await OpenAsync(); using var transaction = connection.BeginTransaction(deferred: false);
        if (importKey is { } key)
        {
            using var marker = connection.CreateCommand();
            marker.Transaction = transaction;
            marker.CommandText = "INSERT OR IGNORE INTO queue_imports(import_key) VALUES($key)";
            marker.Parameters.AddWithValue("$key", key.ToString());
            if (await marker.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("Задание уже переносилось для этого назначения. Проверьте очередь и историю.");
        }
        foreach (var job in jobs) await InsertQueueRowAsync(connection, transaction, job);
        transaction.Commit();
    }
    private static async Task InsertQueueRowAsync(SqliteConnection connection, SqliteTransaction transaction, ScheduledPost job,
        CancellationToken ct = default)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO queue(id,state,due,json) VALUES($id,$state,$due,$json)";
        QueueParameters(command, job);
        await command.ExecuteNonQueryAsync(ct);
    }
    private static void QueueParameters(SqliteCommand command, ScheduledPost job)
    {
        command.Parameters.AddWithValue("$id", job.Id.ToString());
        command.Parameters.AddWithValue("$state", (int)job.State);
        command.Parameters.AddWithValue("$due", job.Due.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(job));
    }
    public async Task<IReadOnlyList<ScheduledPost>> QueueAsync()
    {
        using var connection = await OpenAsync(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM queue ORDER BY due,id";
        using var reader = await command.ExecuteReaderAsync(); var jobs = new List<ScheduledPost>();
        while (await reader.ReadAsync()) jobs.Add(JsonSerializer.Deserialize<ScheduledPost>(reader.GetString(0))!);
        return jobs;
    }
    public async Task<ScheduledPost?> ClaimDueAsync(DateTimeOffset now)
    {
        using var connection = await OpenAsync(); using var transaction = connection.BeginTransaction(deferred: false);
        using var select = connection.CreateCommand(); select.Transaction = transaction;
        select.CommandText = """
            SELECT q.json FROM queue q WHERE q.state=$pending AND q.due<=$now
            AND NOT EXISTS (
                SELECT 1 FROM queue busy WHERE busy.state=$running AND
                    replace(json_extract(busy.json,'$.Options.Platform'),'vk-browser','vk') =
                    replace(json_extract(q.json,'$.Options.Platform'),'vk-browser','vk')
            )
            AND (coalesce(json_extract(q.json,'$.Options.BooruUseLinkedSources'),0)=0 OR NOT EXISTS (
                SELECT 1 FROM queue peer
                WHERE peer.state IN ($running,$pending) AND peer.due<=$now
                AND json_extract(peer.json,'$.WorkId')=json_extract(q.json,'$.WorkId')
                AND (peer.state=$running OR coalesce(json_extract(peer.json,'$.Options.BooruUseLinkedSources'),0)=0)
            ))
            ORDER BY COALESCE(json_extract(json, '$.SendNow'), 0) DESC,due,
                     COALESCE(json_extract(json, '$.Options.BooruUseLinkedSources'),0),id LIMIT 1
            """;
        select.Parameters.AddWithValue("$pending", (int)QueueState.Pending);
        select.Parameters.AddWithValue("$running", (int)QueueState.Running);
        select.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        if (await select.ExecuteScalarAsync() is not string json) { transaction.Commit(); return null; }
        var job = JsonSerializer.Deserialize<ScheduledPost>(json)! with { State = QueueState.Running, Error = "", SendNow = false,
            EditToken = null, StartedAt = now, FinishedAt = null, RequestStartedAt = null, NetworkResult = null };
        using var update = connection.CreateCommand(); update.Transaction = transaction;
        update.CommandText = "UPDATE queue SET state=$state,due=$due,json=$json WHERE id=$id AND state=$pending";
        QueueParameters(update, job); update.Parameters.AddWithValue("$pending", (int)QueueState.Pending);
        if (await update.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Задание уже занято.");
        transaction.Commit(); return job;
    }
    public async Task FinishQueueAsync(ScheduledPost job)
    {
        using var connection = await OpenAsync(); using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE queue SET state=$state,due=$due,
                json=json_set($json,'$.NetworkResult',json_extract(json,'$.NetworkResult'))
            WHERE id=$id AND state=$running
            """;
        QueueParameters(command, job with { FinishedAt = DateTimeOffset.UtcNow, RequestStartedAt = null }); command.Parameters.AddWithValue("$running", (int)QueueState.Running);
        if (await command.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Задание больше не выполняется.");
    }
    public Task<bool> ChangeQueueAsync(Guid id, QueueState state, DateTimeOffset? due = null) =>
        ChangeQueueAsync(id, state, due, sendNow: false);

    public Task<bool> RequestQueueSendNowAsync(Guid id, DateTimeOffset now) =>
        ChangeQueueAsync(id, QueueState.Pending, now.ToUniversalTime(), sendNow: true);

    private async Task<bool> ChangeQueueAsync(Guid id, QueueState state, DateTimeOffset? due, bool sendNow)
    {
        if (state is not (QueueState.Pending or QueueState.Paused or QueueState.Cancelled))
            throw new ArgumentOutOfRangeException(nameof(state));
        using var connection = await OpenAsync(); using var transaction = connection.BeginTransaction(deferred: false);
        var job = await ReadQueueRowAsync(connection, transaction, id);
        if (job is null || job.State is not (QueueState.Pending or QueueState.Paused) || (sendNow && job.SendNow))
        { transaction.Commit(); return false; }
        job = job with { State = state, Due = due ?? job.Due, Error = "", SendNow = sendNow, EditToken = null,
            StartedAt = null, FinishedAt = null, NetworkResult = null, RequestStartedAt = null };
        await UpdateQueueRowAsync(connection, transaction, job);
        transaction.Commit(); return true;
    }
    private static async Task<ScheduledPost?> ReadQueueRowAsync(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT json FROM queue WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        return await command.ExecuteScalarAsync() is string json ? JsonSerializer.Deserialize<ScheduledPost>(json) : null;
    }
    private static async Task UpdateQueueRowAsync(SqliteConnection connection, SqliteTransaction transaction, ScheduledPost job)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE queue SET state=$state,due=$due,json=$json WHERE id=$id";
        QueueParameters(command, job);
        await command.ExecuteNonQueryAsync();
    }
    public async Task<Publication?> PublicationAsync(Guid id)
    {
        using var connection = await OpenAsync();
        return await ReadPublicationAsync(connection, null, id);
    }
    private static async Task<Publication?> ReadPublicationAsync(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT json FROM publications WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        return await command.ExecuteScalarAsync() is string json ? JsonSerializer.Deserialize<Publication>(json) : null;
    }
    // Call only after acquiring the exclusive worker lock, never from window startup.
    public async Task RecoverQueueAsync()
    {
        foreach (var job in (await QueueAsync()).Where(job => job.State == QueueState.Running))
        {
            using var connection = await OpenAsync();
            using var transaction = connection.BeginTransaction(deferred: false);
            var current = await ReadQueueRowAsync(connection, transaction, job.Id);
            if (current?.State != QueueState.Running) continue;
            var publication = await ReadPublicationAsync(connection, transaction, job.Id);
            if (publication?.Delivery.State == DeliveryState.Sending)
            {
                publication = publication with { Delivery = publication.Delivery.Interrupted("Фоновый процесс прервался во время отправки. Проверьте площадку.") };
                await WritePublicationAsync(connection, transaction, publication);
            }
            await UpdateQueueRowAsync(connection, transaction, current with
            {
                State = publication is null ? QueueState.Unknown : QueueRunner.StateFor(publication.Delivery.State),
                Error = publication?.Delivery.Error ?? "Процесс прервался после начала задания. Проверьте площадку перед повтором.",
                RequestStartedAt = null, FinishedAt = DateTimeOffset.UtcNow
            });
            transaction.Commit();
        }
    }
}
