using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CrossPost.Core;

public sealed record PublicationEvent(DateTimeOffset At, string Message);
public sealed record PublicationJournalPage(Publication[] Items, bool HasMore);

public sealed partial class Store
{
    public const int PublicationJournalPageSize = 30;

    public async Task<PublicationJournalPage> PublicationJournalAsync(bool problemsOnly, int offset = 0)
    {
        using var connection = await OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT json, 0 AS queued, created, id FROM publications
            WHERE $problems = 0 OR json_extract(json, '$.Delivery.State') IN ($refused, $partial, $unknown)
                OR json_extract(json, '$.PendingMediaPath') IS NOT NULL
            UNION ALL
            SELECT q.json, 1, json_extract(q.json, '$.Created'), q.id FROM queue q
            WHERE q.state IN ($paused, $failed, $uncertain, $cancelled)
                AND length(json_extract(q.json, '$.Error')) > 0
                AND NOT EXISTS (SELECT 1 FROM publications p WHERE p.id=q.id)
            ORDER BY created DESC, id DESC
            LIMIT $limit OFFSET $offset
            """;
        command.Parameters.AddWithValue("$problems", problemsOnly ? 1 : 0);
        command.Parameters.AddWithValue("$refused", (int)DeliveryState.Refused);
        command.Parameters.AddWithValue("$partial", (int)DeliveryState.Partial);
        command.Parameters.AddWithValue("$unknown", (int)DeliveryState.Unknown);
        command.Parameters.AddWithValue("$paused", (int)QueueState.Paused);
        command.Parameters.AddWithValue("$failed", (int)QueueState.Refused);
        command.Parameters.AddWithValue("$uncertain", (int)QueueState.Unknown);
        command.Parameters.AddWithValue("$cancelled", (int)QueueState.Cancelled);
        command.Parameters.AddWithValue("$limit", PublicationJournalPageSize + 1);
        command.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        using var reader = await command.ExecuteReaderAsync();
        var items = new List<Publication>();
        while (await reader.ReadAsync())
        {
            var json = reader.GetString(0);
            if (!reader.GetBoolean(1))
            {
                items.Add(JsonSerializer.Deserialize<Publication>(json)!);
                continue;
            }
            var job = JsonSerializer.Deserialize<ScheduledPost>(json)!;
            var state = job.State == QueueState.Unknown ? DeliveryState.Unknown : DeliveryState.Refused;
            var delivery = new Delivery(state, job.Options.Chat, Kind: "queue-" + job.State, Error: job.Error);
            items.Add(new(job.Id, job.Created, job.Draft, job.Options.Demo, job.BotId, delivery,
                job.Draft.PlainText, QueueId: job.Id, Platform: job.Options.Platform, Options: job.Options, WorkId: job.WorkId));
        }
        return new(items.Take(PublicationJournalPageSize).ToArray(), items.Count > PublicationJournalPageSize);
    }

    public async Task<IReadOnlyList<PublicationEvent>> PublicationEventsAsync(Guid id)
    {
        using var connection = await OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT at,message FROM publication_events WHERE publication_id=$id ORDER BY id";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = await command.ExecuteReaderAsync();
        var events = new List<PublicationEvent>();
        while (await reader.ReadAsync())
            events.Add(new(DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture), reader.GetString(1)));
        return events;
    }

    private static string JournalMessage(Publication publication)
    {
        var delivery = publication.Delivery;
        if (delivery.TelegramOriginals is { } originals)
            return originals.State switch
            {
                TelegramOriginalsState.Pending => delivery.State == DeliveryState.Partial
                    ? "Началась досылка PNG к сохранённому посту."
                    : "Пост подтверждён. Начинается отправка PNG-оригиналов.",
                TelegramOriginalsState.Sent when originals.VerifiedByUser => $"Пользователь подтвердил наличие всех PNG в ответах ({originals.Count}).",
                TelegramOriginalsState.Sent => $"Подтверждены PNG: {originals.MessageIds.Length} из {originals.Count}.",
                TelegramOriginalsState.Refused => "Пост опубликован. PNG не отправлены.",
                _ => "Пост опубликован. Результат отправки PNG неизвестен."
            };

        return delivery.State switch
        {
            DeliveryState.Sending when publication.Platform == "telegram" && delivery.EditMessageId is not null =>
                "Telegram подтвердил сообщение с текстом. Подготавливаются вложения.",
            DeliveryState.Sending => delivery.Progress.Length > 0 ? delivery.Progress : "Началась отправка.",
            DeliveryState.Sent => "Публикация подтверждена.",
            DeliveryState.Refused => "Отправка не состоялась.",
            DeliveryState.Partial => "Подтверждена только часть публикации.",
            _ => "Результат отправки неизвестен. Проверьте площадку."
        };
    }

    private static async Task RecordPublicationEventAsync(SqliteConnection connection, SqliteTransaction transaction,
        Publication publication, Publication? previous)
    {
        var message = JournalMessage(publication);
        if (previous is null || message != JournalMessage(previous))
            await AppendPublicationEventAsync(connection, transaction, publication.Id, message);
        if (!string.IsNullOrWhiteSpace(publication.MediaEditState) && publication.MediaEditState != previous?.MediaEditState)
            await AppendPublicationEventAsync(connection, transaction, publication.Id, publication.MediaEditState);
    }

    private static async Task AppendPublicationEventAsync(SqliteConnection connection, SqliteTransaction transaction, Guid id, string message)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO publication_events(publication_id,at,message) VALUES($id,$at,$message)";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$message", message);
        await command.ExecuteNonQueryAsync();
    }
}
