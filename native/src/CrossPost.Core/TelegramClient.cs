using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

public sealed record TelegramDestinationAccess(string Name, bool? CanSendText, bool? CanSendPhotos, bool? CanSendDocuments);

public sealed partial class TelegramClient(HttpClient http, string token, int? topicId = null, bool sendPngOriginals = false,
    bool spoilerNsfw = false, bool pngInDiscussion = false, TelegramMt? mt = null) : IPublisher
{
    private sealed class ApiFailure(string message, bool unknown) : Exception(message)
    { public bool Unknown { get; } = unknown; }
    public static string BotId(string value)
    {
        if (!Regex.IsMatch(value, @"^\d+:[A-Za-z0-9_-]{25,}$"))
            throw new InvalidOperationException("Проверьте токен бота из @BotFather.");
        return value.Split(':')[0];
    }
    private async Task<JsonElement> CallAsync(string method, HttpContent content, CancellationToken ct)
    {
        BotId(token);
        try
        {
            using var response = await http.PostAsync("https://api.telegram.org/bot" + token + "/" + method, content, ct);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            if ((int)response.StatusCode >= 500)
                throw new ApiFailure("Telegram временно недоступен; результат запроса неизвестен.", true);
            if (!root.GetProperty("ok").GetBoolean())
            {
                var description = root.TryGetProperty("description", out var error) ? error.GetString() : "Telegram отклонил запрос.";
                throw new ApiFailure((description ?? "Ошибка Telegram").Replace(token, "***"), false);
            }
            return root.GetProperty("result").Clone();
        }
        catch (ApiFailure) { throw; }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && error.InnerException is TimeoutException)
        { throw new ApiFailure("Telegram не ответил за отведённое время. Результат запроса неизвестен. Проверьте канал перед повтором.", true); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        { throw new ApiFailure("Ответ Telegram не подтверждён. Проверьте канал перед повтором.", true); }
    }
    private static FormUrlEncodedContent Form(params (string Key, string Value)[] values) =>
        new(values.Select(value => new KeyValuePair<string, string>(value.Key, value.Value)));
    public async Task<string> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var content = Form();
            var me = await CallAsync("getMe", content, ct);
            return "@" + me.GetProperty("username").GetString();
        }
        catch (ApiFailure error) { throw new InvalidOperationException(error.Message); }
    }
    public async Task<TelegramDestinationAccess> CheckDestinationAsync(string chat, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(chat)) throw new InvalidOperationException("Укажите адрес канала или группы Telegram.");
        try
        {
            using var chatRequest = Form(("chat_id", chat));
            var info = await CallAsync("getChat", chatRequest, ct);
            var type = info.GetProperty("type").GetString();
            if (type is not ("channel" or "group" or "supergroup"))
                throw new InvalidOperationException("Проверка предназначена для каналов и групп Telegram.");
            if (topicId.HasValue && !Allowed(info, "is_forum"))
                throw new InvalidOperationException("У чата нет форума. Проверьте группу или очистите ID темы.");

            using var botRequest = Form();
            var bot = await CallAsync("getMe", botRequest, ct);
            using var memberRequest = Form(("chat_id", info.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)),
                ("user_id", bot.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)));
            var member = await CallAsync("getChatMember", memberRequest, ct);
            var name = info.TryGetProperty("title", out var title) ? title.GetString() ?? chat : chat;
            TelegramDestinationAccess Uniform(bool? allowed) => new(name, allowed, allowed, allowed);
            TelegramDestinationAccess Permissions(JsonElement source) => new(name, Allowed(source, "can_send_messages"),
                Allowed(source, "can_send_photos"), Allowed(source, "can_send_documents"));
            return member.GetProperty("status").GetString() switch
            {
                "creator" => Uniform(true),
                "administrator" => Uniform(type != "channel" || Allowed(member, "can_post_messages")),
                "member" when type != "channel" && info.TryGetProperty("permissions", out var permissions) =>
                    Permissions(permissions),
                "member" when type != "channel" => Uniform(null),
                "restricted" when type != "channel" && Allowed(member, "is_member") => Permissions(member),
                "member" or "restricted" or "left" or "kicked" => Uniform(false),
                _ => Uniform(null)
            };
        }
        catch (ApiFailure error)
        {
            throw new InvalidOperationException(error.Unknown ? "Telegram не подтвердил сведения о правах бота." : error.Message);
        }
        catch (Exception error) when (error is KeyNotFoundException or FormatException)
        { throw new InvalidOperationException("Telegram вернул неполные сведения о правах бота."); }
    }

    private static bool Allowed(JsonElement source, string property) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.True;

    private (string Chat, long Id, string? Link) Message(JsonElement message)
    {
        if (topicId is { } expected && (!message.TryGetProperty("message_thread_id", out var topic)
            || topic.ValueKind != JsonValueKind.Number || !topic.TryGetInt32(out var actual) || actual != expected))
            throw new ApiFailure("Telegram не подтвердил отправку в выбранную тему. Проверьте группу перед повтором.", true);
        var id = message.GetProperty("message_id").GetInt64();
        var chat = message.GetProperty("chat");
        var chatId = chat.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
        var username = chat.TryGetProperty("username", out var name) ? name.GetString() : null;
        var link = username is { Length: > 0 } ? $"https://t.me/{username}/{id}"
            : chatId.StartsWith("-100", StringComparison.Ordinal) ? $"https://t.me/c/{chatId[4..]}/{id}" : null;
        return (chatId, id, link);
    }
    public async Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct,
        Func<Delivery, Task>? checkpoint = null)
    {
        draft = draft.ForPlatform("telegram"); draft.Validate();
        if (string.IsNullOrWhiteSpace(chat)) throw new InvalidOperationException("Укажите канал Telegram.");
        if (topicId is <= 0) throw new InvalidOperationException("Для темы Telegram укажите положительный числовой ID.");
        BotId(token);
        ct.ThrowIfCancellationRequested();
        var thread = topicId?.ToString(CultureInfo.InvariantCulture);
        var images = draft.Images;
        var video = images.Length == 1 && Draft.IsMp4(images[0]);
        var spoiler = spoilerNsfw && draft.ContentLabel is ("erotic" or "explicit");
        if (mt is { Posts: true } && !video)
        {
            var message = await mt.PublishAsync(token, chat, draft, topicId, spoiler, checkpoint, ct);
            if (message.State != DeliveryState.Sent || images.Length == 0) return message;
            var png = sendPngOriginals ? images.Where(Draft.IsPng).ToArray() : [];
            if (png.Length > 0) message = message with { State = DeliveryState.Sending,
                TelegramOriginals = new(TelegramOriginalsState.Pending, png.Length, []) };
            if (checkpoint != null) await checkpoint(message);
            if (png.Length == 0) return message;
            return await SendOriginalsAsync(message, png, thread, ct, checkpoint);
        }
        var confirmed = new Delivery(DeliveryState.Sending, chat);
        try
        {
            if (images.Length == 0 || draft.PlainText.Length > PublishLimits.TelegramCaption)
            {
                (string Key, string Value)[] fields = [("chat_id", chat), ("text", draft.Html), ("parse_mode", "HTML")];
                using var body = Form(thread is null ? fields : [.. fields, ("message_thread_id", thread)]);
                var message = Message(await CallAsync("sendMessage", body, ct));
                confirmed = new(images.Length == 0 ? DeliveryState.Sent : DeliveryState.Sending,
                    message.Chat, message.Id, Kind: "text", Link: message.Link);
                if (checkpoint is not null) await checkpoint(confirmed);
                if (images.Length == 0) return confirmed;
            }
            // Every confirmed text is durably checkpointed before uploading any photos.
            ct.ThrowIfCancellationRequested();
            using var photo = new MultipartFormDataContent();
            photo.Add(new StringContent(confirmed.ChatId), "chat_id");
            if (thread is not null) photo.Add(new StringContent(thread), "message_thread_id");
            var separateText = confirmed.EditMessageId.HasValue;
            for (var index = 0; index < images.Length; index++)
            {
                var stream = new StreamContent(File.OpenRead(images[index]));
                if (video) stream.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
                photo.Add(stream, video ? "video" : images.Length == 1 ? "photo" : "photo" + index,
                    Path.GetFileName(images[index]));
            }
            if (images.Length == 1)
            {
                if (spoiler) photo.Add(new StringContent("true"), "has_spoiler");
                if (!separateText)
                {
                    photo.Add(new StringContent(draft.Html), "caption");
                    photo.Add(new StringContent("HTML"), "parse_mode");
                }
            }
            else
            {
                var media = images.Select((_, index) =>
                {
                    var item = new Dictionary<string, object>
                    { ["type"] = "photo", ["media"] = "attach://photo" + index };
                    if (spoiler) item["has_spoiler"] = true;
                    if (index == 0 && !separateText)
                    { item["caption"] = draft.Html; item["parse_mode"] = "HTML"; }
                    return item;
                });
                photo.Add(new StringContent(JsonSerializer.Serialize(media)), "media");
            }
            var response = await CallAsync(video ? "sendVideo" : images.Length == 1 ? "sendPhoto" : "sendMediaGroup", photo, ct);
            var posted = images.Length == 1 ? new[] { Message(response) }
                : response.EnumerateArray().Select(Message).ToArray();
            var available = posted.Where(p => p.Id > 0).ToArray();
            if (available.Length > 0)
                confirmed = new(DeliveryState.Sending, available[0].Chat, confirmed.EditMessageId ?? available[0].Id,
                    available[0].Id, separateText ? "text" : "caption", Link: available[0].Link,
                    MediaMessageIds: available.Select(p => p.Id).ToArray());
            if (posted.Length != images.Length || available.Length != posted.Length || posted.Select(p => p.Id).Distinct().Count() != posted.Length
                || posted.Any(p => p.Chat != posted[0].Chat))
                throw new ApiFailure(video ? "Telegram не подтвердил загрузку видео. Проверьте канал перед повтором." :
                    "Telegram вернул неполное подтверждение альбома. Проверьте канал перед повтором.", true);
            var originals = sendPngOriginals ? images.Where(Draft.IsPng).ToArray() : [];
            if (originals.Length == 0)
            {
                confirmed = confirmed with { State = DeliveryState.Sent };
                if (checkpoint is not null) await checkpoint(confirmed);
                return confirmed;
            }

            confirmed = confirmed with { TelegramOriginals = new(TelegramOriginalsState.Pending, originals.Length, []) };
            if (checkpoint is not null) await checkpoint(confirmed);
            return await SendOriginalsAsync(confirmed, originals, thread, ct, checkpoint);
        }
        catch (ApiFailure error)
        {
            return confirmed with
            {
                State = error.Unknown ? DeliveryState.Unknown : confirmed.EditMessageId.HasValue
                    ? DeliveryState.Partial : DeliveryState.Refused,
                Error = error.Message
            };
        }
        catch (OperationCanceledException)
        {
            // Cancellation between requests cannot undo already confirmed text.
            return confirmed with { State = confirmed.EditMessageId.HasValue ? DeliveryState.Partial : DeliveryState.Refused,
                Error = "Отправка отменена до загрузки медиа." };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return confirmed with { State = confirmed.EditMessageId.HasValue ? DeliveryState.Partial : DeliveryState.Refused,
                Error = video ? "Не удалось прочитать видео." : "Не удалось прочитать изображение." };
        }
    }
    internal Task<Delivery> ResendOriginalsAsync(Delivery post, string[] files, CancellationToken ct,
        Func<Delivery, Task> checkpoint) => SendOriginalsAsync(post, files, topicId?.ToString(CultureInfo.InvariantCulture), ct, checkpoint);

    private async Task<Delivery> SendOriginalsAsync(Delivery post, string[] files, string? thread, CancellationToken ct,
        Func<Delivery, Task>? checkpoint)
    {
        var originals = post.TelegramOriginals!;
        var chat = post.ChatId;
        var reply = post.MediaMessageId;
        if (pngInDiscussion)
        {
            try
            {
                if (originals is { ReplyChatId: { } savedChat, ReplyMessageId: > 0 and var savedMessage })
                    (chat, reply) = (savedChat, savedMessage);
                else
                {
                    var target = await FindDiscussionReplyAsync(post, ct);
                    (chat, reply) = (target.Chat, target.Message);
                    originals = originals with { ReplyChatId = chat, ReplyMessageId = reply };
                    post = post with { TelegramOriginals = originals };
                    if (checkpoint is not null) await checkpoint(post);
                }
                thread = null;
            }
            catch (Exception error) when (error is ApiFailure or OperationCanceledException or JsonException or InvalidOperationException)
            {
                return post with { State = DeliveryState.Partial, TelegramOriginals = originals with { State = TelegramOriginalsState.Refused },
                    Error = error is InvalidOperationException ? error.Message :
                        "Пост опубликован. Не удалось получить копию в обсуждении Telegram. PNG не отправлены." };
            }
        }
        if (mt is { Originals: true } && reply is > 0)
            return await mt.SendAsync(token, post, files, chat, reply.Value, thread is null ? null : topicId, ct, checkpoint);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var body = new MultipartFormDataContent();
            body.Add(new StringContent(chat), "chat_id");
            body.Add(new StringContent(JsonSerializer.Serialize(new { message_id = reply, allow_sending_without_reply = false })), "reply_parameters");
            body.Add(new StringContent("true"), "disable_notification");
            if (thread is not null) body.Add(new StringContent(thread), "message_thread_id");
            var album = files.Length > 1;
            for (var index = 0; index < files.Length; index++)
                body.Add(new StreamContent(File.OpenRead(files[index])), album ? $"file{index}" : "document", Path.GetFileName(files[index]));
            if (album)
            {
                var media = files.Select((_, index) => new { type = "document", media = $"attach://file{index}" });
                body.Add(new StringContent(JsonSerializer.Serialize(media)), "media");
            }

            var response = await CallAsync(album ? "sendMediaGroup" : "sendDocument", body, ct);
            var sent = album ? response.EnumerateArray().Select(Message).ToArray() : [Message(response)];
            var ids = sent.Where(message => message.Chat == chat && message.Id > 0)
                .Select(message => message.Id).Distinct().ToArray();
            originals = originals with { MessageIds = ids };
            if (sent.Length != files.Length || ids.Length != files.Length)
                throw new ApiFailure("Telegram вернул неполное подтверждение документов. Проверьте ответы к посту.", true);
            return post with { State = DeliveryState.Sent, Error = "", TelegramOriginals = originals with { State = TelegramOriginalsState.Sent } };
        }
        catch (ApiFailure error)
        {
            return post with { State = DeliveryState.Partial,
                TelegramOriginals = originals with { State = error.Unknown ? TelegramOriginalsState.Unknown : TelegramOriginalsState.Refused },
                Error = "Пост опубликован. PNG: " + error.Message };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return post with { State = DeliveryState.Partial, TelegramOriginals = originals with { State = TelegramOriginalsState.Refused },
                Error = "Пост опубликован. Отправка PNG отменена или не удалось прочитать файл." };
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return (post with { TelegramOriginals = originals }).Interrupted("Проверьте ответы к посту.");
        }
    }
    public async Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct)
    {
        if (publication.Delivery.EditMessageId is null) throw new InvalidOperationException("Нет подтверждённого сообщения для редактирования.");
        if (publication.BotId != BotId(token)) throw new InvalidOperationException("Пост отправлен другим ботом.");
        var isText = publication.Delivery.Kind == "text";
        if (text.Length > (isText ? 4096 : 1024) || (isText && string.IsNullOrWhiteSpace(text)))
            throw new InvalidOperationException(isText ? "Текст: от 1 до 4096 символов." : "Подпись: до 1024 символов.");
        if (mt is { Posts: true })
            return await mt.EditAsync(token, publication.Delivery.ChatId, publication.Delivery.EditMessageId.Value, text, ct);
        using var body = Form(("chat_id", publication.Delivery.ChatId),
            ("message_id", publication.Delivery.EditMessageId.Value.ToString(CultureInfo.InvariantCulture)),
            (isText ? "text" : "caption", WebUtility.HtmlEncode(text)), ("parse_mode", "HTML"));
        try
        {
            await CallAsync(isText ? "editMessageText" : "editMessageCaption", body, ct);
            return new(true);
        }
        catch (ApiFailure error) when (!error.Unknown && error.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
        { return new(true); }
        catch (ApiFailure error) { return new(false, error.Unknown, error.Message); }
    }

    public async Task<EditResult> ReplaceMediaAsync(Publication publication, int index, string path, CancellationToken ct)
    {
        if (publication.BotId != BotId(token)) return new(false, Error: "Пост отправлен другим ботом.");
        var messageId = publication.Delivery.AllMediaMessageIds[index];
        var caption = publication.Delivery.Kind == "caption" && publication.Delivery.EditMessageId == messageId ? publication.EditText : "";
        var media = new
        {
            type = Draft.IsMp4(path) ? "video" : "photo", media = "attach://replacement",
            caption = WebUtility.HtmlEncode(caption), parse_mode = "HTML",
            has_spoiler = publication.Options?.Spoiler == true && publication.Draft.ContentLabel is ("erotic" or "explicit")
        };
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(File.OpenRead(path));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(Draft.MediaMimeType(path));
        form.Add(file, "replacement", Path.GetFileName(path));
        form.Add(new StringContent(publication.Delivery.ChatId), "chat_id");
        form.Add(new StringContent(messageId.ToString(CultureInfo.InvariantCulture)), "message_id");
        form.Add(new StringContent(JsonSerializer.Serialize(media)), "media");
        try
        {
            var response = await CallAsync("editMessageMedia", form, ct);
            var confirmed = Message(response);
            if (confirmed.Chat == publication.Delivery.ChatId && confirmed.Id == messageId &&
                response.TryGetProperty(media.type, out _)) return new(true);
            return new(false, true, "Telegram не подтвердил замену в исходном сообщении.");
        }
        catch (ApiFailure error) { return new(false, error.Unknown, error.Message); }
    }
}

public sealed class DemoTelegram(bool sendPngOriginals = false) : IPublisher
{
    private static int _next = 100;
    public Task<string> CheckAsync(CancellationToken ct) => Task.FromResult("@CrossPostDemo");
    public async Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct,
        Func<Delivery, Task>? checkpoint = null)
    {
        draft = draft.ForPlatform("telegram"); draft.Validate();
        await Task.Delay(600, ct);
        var separateText = draft.Images.Length == 0 || draft.PlainText.Length > PublishLimits.TelegramCaption;
        var textId = separateText ? (long?)Interlocked.Increment(ref _next) : null;
        var ids = draft.Images.Select(_ => (long)Interlocked.Increment(ref _next)).ToArray();
        var editId = textId ?? ids[0];
        var pngCount = sendPngOriginals ? draft.Images.Count(Draft.IsPng) : 0;
        var originals = pngCount > 0 ? new TelegramOriginalsDelivery(TelegramOriginalsState.Sent, pngCount,
            Enumerable.Range(0, pngCount).Select(_ => (long)Interlocked.Increment(ref _next)).ToArray()) : null;
        var delivery = new Delivery(DeliveryState.Sent, "demo-channel", editId,
            ids.Length == 0 ? null : ids[0], separateText ? "text" : "caption", MediaMessageIds: ids, TelegramOriginals: originals);
        if (checkpoint is not null) await checkpoint(delivery);
        return delivery;
    }
    public async Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct)
    {
        var max = publication.Delivery.Kind == "text" ? 4096 : 1024;
        if (text.Length > max || (max == 4096 && string.IsNullOrWhiteSpace(text)))
            throw new InvalidOperationException($"Ограничение текста: {max} символов.");
        await Task.Delay(300, ct);
        return new(true);
    }
}
