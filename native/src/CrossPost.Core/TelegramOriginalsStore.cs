using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CrossPost.Core;

public sealed partial class Store
{
    internal async Task<(Publication Publication, string[] Files)> BeginTelegramOriginalsRetryAsync(Guid id, string botId)
    {
        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        var publication = await ReadPublicationAsync(connection, transaction, id);
        if (publication is null || !Workflow.CanResendTelegramOriginals(publication))
            throw new InvalidOperationException("Досылка доступна, когда известно, что PNG не отправлены. Обновите историю и проверьте ответы к посту.");
        if (publication.BotId != botId)
            throw new InvalidOperationException("Пост отправлен другим ботом. Для досылки нужно подключение этого бота.");
        if (publication.QueueId is { } queueId && await ReadPartialJobAsync(connection, transaction, queueId) is null)
            throw new InvalidOperationException("Отправка ещё не завершена в очереди. Обновите историю после завершения задания.");

        var files = publication.Draft.Images.Where(Draft.IsPng).ToArray();
        var originals = publication.Delivery.TelegramOriginals!;
        if (files.Length != originals.Count || files.Any(path => !File.Exists(path) || new FileInfo(path).Length > PublishLimits.TelegramImage))
            throw new InvalidOperationException("Сохранённые PNG отсутствуют или изменились. Добавьте файлы ответом к посту вручную.");

        // Keep the queue terminal. The desktop owns this retry and recovers its checkpoint on startup.
        var pending = publication with
        {
            Revision = publication.Revision + 1,
            Delivery = publication.Delivery with { Error = "", TelegramOriginals = originals with { State = TelegramOriginalsState.Pending } }
        };
        await WritePublicationAsync(connection, transaction, pending);
        transaction.Commit();
        return (pending, files);
    }

    internal async Task FinishTelegramOriginalsRetryAsync(Publication publication)
    {
        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        var current = await ReadPublicationAsync(connection, transaction, publication.Id);
        if (current?.Revision != publication.Revision || current.Delivery.TelegramOriginals?.State != TelegramOriginalsState.Pending)
            throw new InvalidOperationException("Запись уже изменилась.");

        if (publication.QueueId is { } queueId)
        {
            var job = await ReadPartialJobAsync(connection, transaction, queueId)
                ?? throw new InvalidOperationException("Задание больше не связано с досылкой.");
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE queue SET state=$state,due=$due,json=$json WHERE id=$id";
            QueueParameters(update, job with
            {
                State = QueueRunner.StateFor(publication.Delivery.State),
                Error = publication.Delivery.Error
            });
            await update.ExecuteNonQueryAsync();
        }
        await WritePublicationAsync(connection, transaction, publication);
        transaction.Commit();
    }

    private static async Task<ScheduledPost?> ReadPartialJobAsync(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT json FROM queue WHERE id=$id AND state=$partial";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$partial", (int)QueueState.Partial);
        return await command.ExecuteScalarAsync() is string json ? JsonSerializer.Deserialize<ScheduledPost>(json) : null;
    }
}
