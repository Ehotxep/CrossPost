namespace CrossPost.Core;

public sealed class Workflow(Store store)
{
    public async Task<Publication> SendAsync(IPublisher publisher, string botId, AppOptions options, Draft draft, CancellationToken ct, Guid? queueId = null, Guid? workId = null)
    {
        options = options with { TextLanguage = draft.PlatformTexts is not null || draft.Language != "ru" ? draft.LanguageFor(options.Platform) : options.TextLanguage };
        draft = draft.ForPlatform(options.Platform);
        draft.Validate(options.Platform);
        var publication = new Publication(queueId ?? Guid.NewGuid(), DateTimeOffset.UtcNow, draft, options.Demo, botId,
            new(DeliveryState.Sending, options.Chat), draft.PlainText, QueueId: queueId, Platform: options.Platform, Options: options, WorkId: workId);
        await store.SavePublicationAsync(publication);
        var latest = publication.Delivery;
        Delivery result;
        try
        {
            result = await publisher.SendAsync(options.Chat, draft, ct, async confirmed =>
            {
                latest = confirmed;
                try { await store.SavePublicationAsync(publication with { Delivery = confirmed, EditText = confirmed.SentText ?? publication.EditText }); }
                catch (Exception error) { throw new CheckpointFailure(error); }
            });
        }
        catch (OperationCanceledException)
        { result = latest.Interrupted("Отправка прервана. Проверьте канал перед повтором."); }
        catch (Exception)
        { result = latest.Interrupted("Результат отправки неизвестен. Проверьте канал перед повтором."); }
        publication = publication with { Delivery = result, EditText = result.SentText ?? publication.EditText };
        try { await store.SavePublicationAsync(publication); }
        catch (Exception error)
        { throw new InvalidOperationException("Результат не сохранён в истории. Не отправляйте повторно до проверки канала.", error); }
        return publication;
    }
    public static bool CanResendTelegramOriginals(Publication? publication) =>
        CanResendTelegramOriginals(publication, TelegramOriginalsState.Refused);

    public static bool CanResendTelegramOriginalsAfterVerification(Publication? publication) =>
        CanResendTelegramOriginals(publication, TelegramOriginalsState.Unknown);

    private static bool CanResendTelegramOriginals(Publication? publication, TelegramOriginalsState expected) => publication is
    {
        Demo: false,
        Platform: "telegram",
        Options: { SendTelegramPngOriginals: true },
        Delivery:
        {
            State: DeliveryState.Partial,
            MediaMessageId: > 0,
            TelegramOriginals: { Count: > 0, MessageIds.Length: 0 } originals
        }
    } && originals.State == expected;

    public Task<Publication> ResendTelegramOriginalsAsync(HttpClient http, string token, Guid id, CancellationToken ct) =>
        ResendTelegramOriginalsAsync(http, token, id, verifiedRevision: null, ct);

    public Task<Publication> ResendTelegramOriginalsAfterVerificationAsync(HttpClient http, string token, Guid id, int revision, CancellationToken ct) =>
        ResendTelegramOriginalsAsync(http, token, id, revision, ct);

    private async Task<Publication> ResendTelegramOriginalsAsync(HttpClient http, string token, Guid id, int? verifiedRevision, CancellationToken ct)
    {
        var botId = TelegramClient.BotId(token);
        ct.ThrowIfCancellationRequested();
        var (pending, files) = await store.BeginTelegramOriginalsRetryAsync(id, botId, verifiedRevision);
        Delivery result;
        try
        {
            var client = new TelegramClient(http, token, pending.Options!.TelegramTopicId, pngInDiscussion: pending.Options.TelegramPngInDiscussion);
            result = await client.ResendOriginalsAsync(pending.Delivery, files, ct, async confirmed =>
            {
                var checkpoint = pending with { Delivery = confirmed };
                await store.SavePublicationAsync(checkpoint);
                pending = checkpoint;
            });
        }
        catch (Exception)
        {
            result = pending.Delivery.Interrupted("Проверьте ответы к посту.");
        }

        var finished = pending with { Delivery = result };
        try { await store.FinishTelegramOriginalsRetryAsync(finished); }
        catch (Exception error)
        { throw new InvalidOperationException("Результат досылки не сохранён. Проверьте ответы к посту.", error); }

        return finished;
    }

    public async Task<(Publication Publication, EditResult Result)> EditAsync(IPublisher publisher, Publication publication, string text, CancellationToken ct)
    {
        // Persist attempted edit before network I/O so a restart cannot conceal uncertainty.
        var pending = publication with { Revision = publication.Revision + 1, EditState = "Результат изменения не подтверждён" };
        await store.SavePublicationAsync(pending);
        EditResult result;
        try { result = await publisher.EditAsync(publication, text, ct); }
        catch (OperationCanceledException) { result = new(false, true, "Редактирование прервано. Проверьте сообщение."); }
        catch (Exception error) { result = new(false, true, error.Message); }
        var updated = pending with { EditText = result.Confirmed ? text : publication.EditText,
            EditState = result.Confirmed ? "Изменено" : result.Unknown ? "Результат изменения неизвестен" : "Изменение отклонено" };
        await store.SavePublicationAsync(updated);
        return (updated, result);
    }
}

// A failed durable checkpoint must stop the adapter before its next network request.
internal sealed class CheckpointFailure(Exception inner) : Exception("Не удалось сохранить подтверждение отправки.", inner);
