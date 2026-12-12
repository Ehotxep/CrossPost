using System.Text.Json;

namespace CrossPost.Core;

public sealed partial class Store
{
    public async Task<HashSet<Guid>> RetriedQueueIdsAsync()
    {
        using var connection = await OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT source_id FROM queue_retries";
        using var reader = await command.ExecuteReaderAsync();
        var ids = new HashSet<Guid>();
        while (await reader.ReadAsync()) ids.Add(Guid.Parse(reader.GetString(0)));
        return ids;
    }

    public Task<ScheduledPost?> RetryRefusedQueueAsync(Guid id, DateTimeOffset now, CancellationToken ct = default) =>
        RetryQueueAsync(id, now, QueueState.Refused, ct);

    public Task<ScheduledPost?> RetryUnknownQueueAfterVerificationAsync(Guid id, DateTimeOffset now, CancellationToken ct = default) =>
        RetryQueueAsync(id, now, QueueState.Unknown, ct);

    public static bool CanRetryUnknownAfterVerification(Publication? publication) => publication is null
        || (publication.Delivery.State == DeliveryState.Unknown && HasNoConfirmation(publication));

    private async Task<ScheduledPost?> RetryQueueAsync(Guid id, DateTimeOffset now, QueueState expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var select = connection.CreateCommand(); select.Transaction = transaction;
        select.CommandText = """
            SELECT json FROM queue WHERE id=$source AND state=$expected
            AND NOT EXISTS (SELECT 1 FROM queue_retries WHERE source_id=$source)
            """;
        select.Parameters.AddWithValue("$source", id.ToString());
        select.Parameters.AddWithValue("$expected", (int)expected);
        if (await select.ExecuteScalarAsync(ct) is not string json) return null;
        var source = JsonSerializer.Deserialize<ScheduledPost>(json)!;
        var publication = await ReadPublicationAsync(connection, transaction, id);
        if (expected == QueueState.Unknown)
        {
            if (!CanRetryUnknownAfterVerification(publication)) return null;
        }
        else if (publication is not null && (publication.Delivery.State != DeliveryState.Refused || !HasNoConfirmation(publication))) return null;

        // Queue snapshots are immutable and remain available to the original history entry.
        DestinationRouting.ValidateTopic(source.Options);
        source.Draft.Validate(source.Options.Platform);
        new PublishTarget(source.Options, source.BotId).ValidateConnection();
        var attempt = source with
        {
            Id = Guid.NewGuid(), Created = now.ToUniversalTime(), Due = now.ToUniversalTime(),
            State = QueueState.Pending, Error = "", WorkId = publication?.WorkId ?? source.WorkId ?? source.Id, SendNow = false, EditToken = null,
            StartedAt = null, FinishedAt = null, RequestStartedAt = null, NetworkResult = null
        };
        await InsertQueueRowAsync(connection, transaction, attempt, ct);
        using var insert = connection.CreateCommand(); insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO queue_retries(source_id,attempt_id) VALUES($source,$attempt)";
        insert.Parameters.AddWithValue("$source", id.ToString());
        insert.Parameters.AddWithValue("$attempt", attempt.Id.ToString());
        await insert.ExecuteNonQueryAsync(ct);
        if (expected == QueueState.Unknown && publication is not null)
            await AppendPublicationEventAsync(connection, transaction, id,
                "Пользователь проверил площадку и поставил новую попытку в очередь.");
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return attempt;
    }

    private static bool HasNoConfirmation(Publication publication)
    {
        var delivery = publication.Delivery;
        // Bluesky reserves its URL before the request. A CID records the actual confirmation.
        return delivery.EditMessageId is null && delivery.MediaMessageId is null
            && delivery.AllMediaMessageIds.Length == 0 && delivery.TelegramOriginals is null
            && string.IsNullOrEmpty(delivery.ContentId) && delivery.AttachmentIds is not { Length: > 0 }
            && (publication.Platform == "bluesky" || (string.IsNullOrEmpty(delivery.RemoteMessageId) && string.IsNullOrEmpty(delivery.Link)));
    }
}
