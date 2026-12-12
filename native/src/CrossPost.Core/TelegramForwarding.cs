using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CrossPost.Core;

public sealed partial class TelegramClient
{
    internal async Task<Delivery> ForwardToTopicAsync(string fromChat, long[] messageIds,
        string targetChat, int topic, CancellationToken ct)
    {
        var pending = new Delivery(DeliveryState.Sending, targetChat, Kind: "telegram-forward");
        if (ct.IsCancellationRequested)
            return pending with { State = DeliveryState.Refused, Error = "Пересылка отменена до отправки." };
        if (mt is { Posts: true }) return await mt.ForwardAsync(token, fromChat, messageIds, pending, topic, ct);
        try
        {
            using var content = Form(("chat_id", targetChat), ("message_thread_id", topic.ToString(CultureInfo.InvariantCulture)),
                ("from_chat_id", fromChat), ("message_ids", JsonSerializer.Serialize(messageIds)));
            var response = await CallAsync("forwardMessages", content, ct);
            if (response.ValueKind != JsonValueKind.Array)
                return pending with { State = DeliveryState.Unknown, Error = "Пересылка не подтверждена. Проверьте тему." };

            var ids = response.EnumerateArray().Select(item => Number(item, "message_id")).Where(id => id > 0).Distinct().ToArray();
            if (ids.Length == 0)
                return pending with { State = DeliveryState.Unknown, Error = "Telegram не подтвердил пересылку. Проверьте тему." };
            var complete = ids.Length == messageIds.Length && response.GetArrayLength() == ids.Length;
            return pending with
            {
                State = complete ? DeliveryState.Sent : DeliveryState.Partial,
                MediaMessageId = ids[0], MediaMessageIds = ids,
                Link = $"https://t.me/c/{targetChat[4..]}/{topic}/{ids[0]}",
                Error = complete ? "" : "Telegram подтвердил только часть пересланных сообщений. Проверьте тему."
            };
        }
        catch (ApiFailure error)
        {
            return pending with { State = error.Unknown ? DeliveryState.Unknown : DeliveryState.Refused, Error = error.Message };
        }
    }
}

public sealed partial class Store
{
    public static bool CanForwardTelegramPost(Publication? post) => post is
    {
        Demo: false, Platform: "telegram",
        Delivery: { Kind: not "telegram-forward" } delivery
    } && (delivery.State == DeliveryState.Sent ||
        delivery.State == DeliveryState.Partial && delivery.TelegramOriginals is not null) &&
        (delivery.EditMessageId is > 0 || delivery.AllMediaMessageIds.Length > 0);

    public static bool IsTelegramForwardTarget(AppOptions options) =>
        options is { Platform: "telegram", Demo: false, TelegramTopicId: > 0 } &&
        options.Chat.StartsWith("-100", StringComparison.Ordinal) && options.Chat.Length > 4 &&
        long.TryParse(options.Chat, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);

    public async Task<Publication> ForwardTelegramPostAsync(HttpClient http, string token, Guid sourceId, AppOptions target, CancellationToken ct, TelegramMt? mt = null)
    {
        if (!IsTelegramForwardTarget(target))
            throw new InvalidOperationException("Выберите тему Telegram с числовым ID группы.");
        var bot = TelegramClient.BotId(token);
        var topic = target.TelegramTopicId!.Value;
        var identity = FormattableString.Invariant($"telegram-forward:{sourceId}:{target.Chat}:{topic}");
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
        var (source, pending) = await BeginTelegramForwardAsync(id, sourceId, target, bot, ct);
        var messages = source.Delivery.AllMediaMessageIds.Concat([source.Delivery.EditMessageId ?? 0])
            .Where(message => message > 0).Distinct().Order().ToArray();
        var delivery = await new TelegramClient(http, token, mt: mt).ForwardToTopicAsync(source.Delivery.ChatId, messages, target.Chat, topic, ct);
        var result = pending with { Delivery = delivery };
        await SavePublicationAsync(result);
        return result;
    }

    private async Task<(Publication Source, Publication Pending)> BeginTelegramForwardAsync(Guid id, Guid sourceId,
        AppOptions target, string bot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        var source = await ReadPublicationAsync(connection, transaction, sourceId);
        if (!CanForwardTelegramPost(source) || source is null || source.BotId != bot)
            throw new InvalidOperationException("Для пересылки нужен подтверждённый пост и тот же бот Telegram.");
        if (!DestinationRouting.Accepts(target.RatingRule, source.Draft.ContentLabel))
            throw new InvalidOperationException("Рейтинг поста не подходит выбранной теме.");
        if (source.Delivery.ChatId == target.Chat && source.Options?.TelegramTopicId == target.TelegramTopicId)
            throw new InvalidOperationException("Этот пост уже находится в выбранной теме.");
        var previous = await ReadPublicationAsync(connection, transaction, id);
        if (previous is not null && previous.Delivery.State != DeliveryState.Refused)
            throw new InvalidOperationException("Пересылка уже записана в истории. Проверьте результат в выбранной теме.");
        var publication = new Publication(id, previous?.Created ?? DateTimeOffset.UtcNow, source.Draft, false, bot,
            new(DeliveryState.Sending, target.Chat, Kind: "telegram-forward"), source.EditText,
            Revision: (previous?.Revision ?? 0) + 1, Options: target, WorkId: source.WorkId ?? source.Id);
        await WritePublicationAsync(connection, transaction, publication);
        transaction.Commit();
        return (source, publication);
    }
}
