namespace CrossPost.Core;

public sealed class Workflow(Store store, TelegramMt? mt = null)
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
            var client = new TelegramClient(http, token, pending.Options!.TelegramTopicId, pngInDiscussion: pending.Options.TelegramPngInDiscussion, mt: mt);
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
        if (publication.PendingMediaPath is not null)
            throw new InvalidOperationException("Сначала проверьте результат замены вложения на площадке.");
        // Persist attempted edit before network I/O so a restart cannot conceal uncertainty.
        var pending = publication with { Revision = publication.Revision + 1, EditState = "Результат изменения не подтверждён" };
        if (!await store.UpdatePublicationAsync(pending, publication.Revision))
            throw new InvalidOperationException("Запись изменилась. Обновите историю и повторите действие.");
        EditResult result;
        try { result = await publisher.EditAsync(publication, text, ct); }
        catch (OperationCanceledException) { result = new(false, true, "Редактирование прервано. Проверьте сообщение."); }
        catch (Exception error) { result = new(false, true, error.Message); }
        var updated = pending with { EditText = result.Confirmed ? text : publication.EditText,
            EditState = result.Confirmed ? "Изменено" : result.Unknown ? "Результат изменения неизвестен" : "Изменение отклонено" };
        if (!await store.UpdatePublicationAsync(updated, pending.Revision))
            throw new InvalidOperationException("Запись изменилась во время редактирования. Проверьте сообщение на площадке.");
        return (updated, result);
    }

    public static bool CanReplaceMedia(Publication? publication)
    {
        if (publication is not { Delivery.State: DeliveryState.Sent, PendingMediaPath: null } || publication.Draft.Images.Length == 0) return false;
        var count = publication.Draft.Images.Length;
        return publication.Platform switch
        {
            "telegram" => publication.Delivery.Kind is "caption" or "text" && publication.Delivery.AllMediaMessageIds.Length == count &&
                publication.Delivery.TelegramOriginals is null && publication.Options?.SendTelegramPngOriginals != true,
            "discord" => publication.Delivery.RemoteMessageId is not null && publication.Delivery.AttachmentIds?.Length == count,
            _ => false
        };
    }

    public async Task<EditResult> ReplaceMediaAsync(IPublisher publisher, Publication publication, int index, string path, CancellationToken ct)
    {
        if (!CanReplaceMedia(publication) || index < 0 || index >= publication.Draft.Images.Length)
            throw new InvalidOperationException("Замена вложения для этой записи недоступна.");
        if (Draft.IsVideo(path) != Draft.IsVideo(publication.Draft.Images[index]))
            throw new InvalidOperationException("Выберите файл того же типа: изображение или видео.");
        new Draft(ImagePath: path).Validate(publication.Platform);
        var folder = Path.Combine(store.Folder, "edited-media", Guid.NewGuid().ToString("N"));
        var media = Path.Combine(folder, Path.GetFileName(path));
        Publication pending;
        Draft updatedDraft;
        try
        {
            Directory.CreateDirectory(folder);
            await using (var source = File.OpenRead(path))
            await using (var target = File.Create(media))
                await source.CopyToAsync(target, ct);
            new Draft(ImagePath: media).Validate(publication.Platform);
            await publication.Draft.CheckReplacementContentAsync(index, media, ct);
            updatedDraft = publication.Draft.ReplaceImage(index, media);
            ct.ThrowIfCancellationRequested();
            pending = publication with { Revision = publication.Revision + 1, PendingMediaPath = media, PendingMediaIndex = index, MediaEditState = "Подтверждение замены не получено. Проверьте сообщение на площадке." };
            if (!await store.UpdatePublicationAsync(pending, publication.Revision))
                throw new InvalidOperationException("Запись изменилась. Обновите историю и повторите действие.");
        }
        catch
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            throw;
        }

        EditResult result;
        try { result = publication.Demo ? new(true) : await publisher.ReplaceMediaAsync(publication, index, media, ct); }
        catch (Exception)
        { result = new(false, true, "Результат замены неизвестен. Проверьте сообщение на площадке."); }
        var updated = pending with
        {
            Revision = pending.Revision + 1,
            Draft = result.Confirmed ? updatedDraft : publication.Draft,
            Delivery = result.Confirmed && result.AttachmentIds is not null ? publication.Delivery with { AttachmentIds = result.AttachmentIds } : publication.Delivery,
            MediaEditState = result.Confirmed ? "Вложение заменено." : result.Error,
            PendingMediaPath = result.Unknown ? media : null, PendingMediaIndex = result.Unknown ? index : null
        };
        if (!await store.UpdatePublicationAsync(updated, pending.Revision))
            throw new InvalidOperationException("История изменилась во время замены. Проверьте сообщение на площадке.");
        if (!result.Confirmed && !result.Unknown) Directory.Delete(folder, true);
        return result;
    }

    public async Task ConfirmMediaReplacedAsync(Publication post, int index, DiscordClient? discord, CancellationToken ct)
    {
        if (post.PendingMediaPath is not { } path || !File.Exists(path) ||
            post.PendingMediaIndex is { } saved && saved != index ||
            index < 0 || index >= post.Draft.Images.Length || post.Platform is not ("telegram" or "discord"))
            throw new InvalidOperationException("Проверьте файл и номер заменённого вложения.");
        var delivery = post.Delivery;
        if (post.Platform == "discord")
        {
            if (discord is null) throw new InvalidOperationException("Подключите исходный webhook Discord.");
            delivery = delivery with { AttachmentIds = await discord.ReadReplacementIdsAsync(post, index, ct) };
        }
        ct.ThrowIfCancellationRequested();
        var updated = post with
        {
            Revision = post.Revision + 1, Draft = post.Draft.ReplaceImage(index, path), Delivery = delivery,
            PendingMediaPath = null, PendingMediaIndex = null,
            MediaEditState = $"Пользователь подтвердил замену вложения {index + 1} на площадке."
        };
        if (!await store.UpdatePublicationAsync(updated, post.Revision))
            throw new InvalidOperationException("Запись изменилась. Обновите историю.");
    }

    public async Task ConfirmMediaUnchangedAsync(Publication publication)
    {
        if (publication.PendingMediaPath is null || !await store.UpdatePublicationAsync(publication with
        {
            Revision = publication.Revision + 1, PendingMediaPath = null, PendingMediaIndex = null,
            MediaEditState = "Пользователь подтвердил, что вложение на площадке осталось прежним."
        }, publication.Revision))
            throw new InvalidOperationException("Запись изменилась. Обновите историю.");
    }
}

// A failed durable checkpoint must stop the adapter before its next network request.
internal sealed class CheckpointFailure(Exception inner) : Exception("Не удалось сохранить подтверждение отправки.", inner);
