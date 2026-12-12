using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TL;
using WTelegram;

namespace CrossPost.Core;

// The desktop stores this configuration in the per-user protected vault, never in a job.
public sealed record TelegramMtSettings(int ApiId, string ApiHash, string Key, string Profile, bool Originals, long UserId = 0, bool Posts = false)
{
    public override string ToString() => "Telegram MTProto";
}

public sealed partial class TelegramMt(TelegramMtSettings settings, string directory)
{
    private const long ChannelOffset = 1_000_000_000_000;
    // The desktop and the worker must never open the same bot session simultaneously.
    private async Task<FileStream> LockBotAsync(string bot, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, bot + ".lock");
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 120) { await Task.Delay(500, ct); }
        }
    }

    private Task<InputFileBase> UploadAsync(Client client, string bot, string path, bool preload, CancellationToken ct) =>
        TelegramParts.UploadAsync(directory, settings.Profile + "-" + bot, path,
            (id, n, total, data, big) => big ? client.Upload_SaveBigFilePart(id, n, total, data) : client.Upload_SaveFilePart(id, n, data),
            ct, preload);

    public async Task PreloadAsync(string token, string[] files, CancellationToken ct)
    {
        if (!settings.Originals || files.Length is < 1 or > 10 || !files.All(Draft.IsPng)) throw new InvalidDataException();
        var bot = TelegramClient.BotId(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var lease = await LockBotAsync(bot, timeout.Token);
        await using var client = Open("bot-" + bot);
        var self = await client.LoginBotIfNeeded(token).WaitAsync(timeout.Token);
        if (self.id.ToString(CultureInfo.InvariantCulture) != bot) throw new InvalidDataException();
        foreach (var path in files) await UploadAsync(client, bot, path, true, timeout.Token);
    }

    internal Client Open(string purpose, Func<string, string?>? prompt = null)
    {
        if (purpose != "metrics" && !(purpose.StartsWith("bot-", StringComparison.Ordinal) && purpose.Length > 4 && purpose[4..].All(char.IsAsciiDigit)))
            throw new InvalidOperationException("Неверная сессия Telegram.");
        if (!Guid.TryParseExact(settings.Profile, "N", out _) || settings.ApiId <= 0 ||
            settings.ApiHash.Length != 32 || settings.Key.Length != 64)
            throw new InvalidOperationException("Проверьте настройки MTProto.");
        Directory.CreateDirectory(directory);
        Helpers.Log = (_, _) => { }; // No session, phone or protocol data in application logs.
        return new Client(key => key switch
        {
            "api_id" => settings.ApiId.ToString(CultureInfo.InvariantCulture),
            "api_hash" => settings.ApiHash,
            "session_key" => settings.Key,
            "session_pathname" => Path.Combine(directory, settings.Profile + "-" + purpose + ".session"),
            "user_id" => settings.UserId > 0 ? settings.UserId.ToString(CultureInfo.InvariantCulture) : null,
            "phone_number" or "verification_code" or "password" or "email_verification_code" =>
                prompt?.Invoke(key) ?? throw new InvalidOperationException("Повторите вход Telegram."),
            "first_name" or "email" => throw new InvalidOperationException("Нужен существующий аккаунт Telegram."),
            _ => null
        }) { FloodRetryThreshold = 0 };
    }

    public async Task<long> SignInAsync(Func<string, string?> prompt, CancellationToken ct)
    {
        await using var client = Open("metrics", prompt);
        var user = await client.LoginUserIfNeeded(reloginOnFailedResume: false).WaitAsync(ct);
        return user.id;
    }

    internal static long ChannelId(string chat) =>
        long.TryParse(chat, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id) &&
        id < -ChannelOffset && id > -2 * ChannelOffset ? -id - ChannelOffset : 0;

    private static InputPeer Peer(string chat)
    {
        if (ChannelId(chat) is > 0 and var channel) return new InputPeerChannel(channel, 0);
        if (!long.TryParse(chat, out var id) || id == 0 || id <= -ChannelOffset)
            throw new InvalidOperationException("Не подтверждён получатель Telegram.");
        return id < 0 ? new InputPeerChat(-id) : new InputPeerUser(id, 0);
    }

    internal static MetricValues? Counters(Message message, long channel, int id)
    {
        if (message.id != id || message.peer_id is not PeerChannel peer || peer.channel_id != channel ||
            !message.flags.HasFlag(Message.Flags.has_views) || message.views < 0 || message.forwards < 0) return null;
        return new(message.views, message.reactions?.results?.Sum(r => (long)r.count), message.forwards, message.replies?.replies);
    }

    public async Task<Dictionary<Guid, MetricValues>> MeasureAsync(IEnumerable<LibraryPost> posts, CancellationToken ct)
    {
        if (settings.UserId <= 0) throw new InvalidOperationException("Войдите в Telegram для сбора статистики.");
        await using var client = Open("metrics");
        var user = await client.LoginUserIfNeeded(reloginOnFailedResume: false).WaitAsync(ct);
        if (user.id != settings.UserId) throw new InvalidOperationException("Изменился аккаунт Telegram.");
        var dialogs = await client.Messages_GetAllDialogs().WaitAsync(ct);
        var channels = dialogs.chats.Values.OfType<Channel>().Where(c => c.IsActive && c.access_hash != 0).ToDictionary(c => c.id);
        var result = new Dictionary<Guid, MetricValues>();
        foreach (var group in posts.Where(p => p.Platform == "telegram" && p.State == DeliveryState.Sent && !p.Excluded)
                     .GroupBy(p => ChannelId(p.Target)))
        {
            if (!channels.TryGetValue(group.Key, out var channel)) continue;
            // Use the first post in an album. Reading the message does not increment its view counter.
            var ids = group.Select(p => (p.Id, Message: p.ExternalIds.Select(s => int.TryParse(s, out var n) ? n : 0).FirstOrDefault(i => i > 0)))
                .Where(p => p.Message > 0).ToLookup(p => p.Message);
            foreach (var batch in ids.Select(g => g.Key).Chunk(100))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var messages = await client.Channels_GetMessages(new InputChannel(channel.id, channel.access_hash),
                        batch.Select(id => (InputMessage)new InputMessageID { id = id }).ToArray()).WaitAsync(ct);
                    foreach (var message in messages.Messages.OfType<Message>())
                        if (batch.Contains(message.id) && Counters(message, channel.id, message.id) is { } values)
                            foreach (var post in ids[message.id]) result[post.Id] = values;
                }
                catch (RpcException e) when (e.Code == 420) { return result; }
                catch (RpcException e) when (e.Code is 400 or 403) { break; }
            }
        }
        return result;
    }

    internal static int? DiscussionCopy(IEnumerable<Message> messages, long channel, int post, long linked)
    {
        var copies = messages.Where(m => m.id > 0 && m.peer_id is PeerChannel chat && chat.channel_id == linked &&
            m.fwd_from?.from_id is PeerChannel source && source.channel_id == channel && m.fwd_from.channel_post == post).ToArray();
        return copies.Length == 1 ? copies[0].id : null;
    }

    internal async Task<int?> DiscussionAsync(string token, string channel, long post, string group, CancellationToken ct)
    {
        if (ChannelId(channel) == 0 || ChannelId(group) == 0 || post is <= 0 or > int.MaxValue) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var bot = TelegramClient.BotId(token);
            using var lease = await LockBotAsync(bot, timeout.Token);
            await using var client = Open("bot-" + bot);
            var self = await client.LoginBotIfNeeded(token).WaitAsync(timeout.Token);
            if (self.id.ToString(CultureInfo.InvariantCulture) != bot) return null;
            var response = await client.Messages_GetDiscussionMessage(Peer(channel), (int)post).WaitAsync(timeout.Token);
            return DiscussionCopy(response.messages.OfType<Message>(), ChannelId(channel), (int)post, ChannelId(group));
        }
        // Some bots cannot read the discussion through MTProto. Only the lookup can fall back to Bot API.
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    internal static long[] SentIds(UpdatesBase response, long[] randomIds)
    {
        if (response is UpdateShortSentMessage { id: > 0 } single && randomIds.Length == 1) return [single.id];
        var confirmed = response.UpdateList.OfType<UpdateMessageID>().Where(u => u.id > 0).ToLookup(u => u.random_id);
        if (randomIds.Length == 0 || randomIds.Any(id => confirmed[id].Count() != 1)) throw new InvalidDataException();
        var ids = randomIds.Select(id => (long)confirmed[id].Single().id).ToArray();
        if (ids.Distinct().Count() != randomIds.Length) throw new InvalidDataException();
        return ids;
    }

    internal async Task<Delivery> SendAsync(string token, Delivery post, string[] files, string chat, long reply,
        int? topic, CancellationToken ct, Func<Delivery, Task>? checkpoint)
    {
        var originals = post.TelegramOriginals!;
        var submitted = false;
        Delivery? confirmed = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            ct = timeout.Token;
            var bot = TelegramClient.BotId(token);
            using var lease = await LockBotAsync(bot, ct);
            await using var client = Open("bot-" + bot);
            var self = await client.LoginBotIfNeeded(token).WaitAsync(ct);
            if (self.id.ToString(CultureInfo.InvariantCulture) != bot || reply <= 0) throw new InvalidDataException();
            var peer = Peer(chat);
            var album = new List<InputSingleMedia>();
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                var upload = await UploadAsync(client, bot, path, false, ct);
                var document = new InputMediaUploadedDocument(upload, "image/png",
                    [new DocumentAttributeFilename { file_name = Path.GetFileName(path) }]) { flags = InputMediaUploadedDocument.Flags.force_file };
                var media = await client.Messages_UploadMedia(peer, document).WaitAsync(ct);
                if (media is not MessageMediaDocument { document: Document saved }) throw new InvalidDataException();
                album.Add(new InputSingleMedia { random_id = TelegramParts.RandomId(), message = "",
                    media = new InputMediaDocument { id = new InputDocument { id = saved.id, access_hash = saved.access_hash, file_reference = saved.file_reference } } });
            }
            var target = new InputReplyToMessage { reply_to_msg_id = checked((int)reply) };
            if (topic is > 0) { target.flags |= InputReplyToMessage.Flags.has_top_msg_id; target.top_msg_id = topic.Value; }
            if (checkpoint != null) await checkpoint(post with { Progress = "PNG загружены. Ожидаю подтверждения Telegram…" });
            ct.ThrowIfCancellationRequested();
            submitted = true;
            var response = album.Count == 1
                ? await client.Messages_SendMedia(peer, album[0].media, "", album[0].random_id, target, silent: true).WaitAsync(ct)
                : await client.Messages_SendMultiMedia(peer, album.ToArray(), target, silent: true).WaitAsync(ct);
            var ids = PostedIds(response, album.Select(a => a.random_id).ToArray(), chat, topic);
            return confirmed = post with { State = DeliveryState.Sent, Error = "", TelegramOriginals = originals with { State = TelegramOriginalsState.Sent, MessageIds = ids } };
        }
        catch (Exception)
        {
            if (confirmed != null) return confirmed;
            return post with { State = DeliveryState.Partial,
                Error = submitted ? "Пост опубликован. Telegram не подтвердил PNG. Проверьте ответы перед повтором."
                    : "Пост опубликован. PNG не отправлены. Проверьте MTProto и повторите досылку из истории.",
                TelegramOriginals = originals with { State = submitted ? TelegramOriginalsState.Unknown : TelegramOriginalsState.Refused } };
        }
    }
}

internal static class TelegramParts
{
    internal const int Block = 512 * 1024;
    private sealed record Cursor(long FileId, int Next, DateTimeOffset Started);
    internal static long RandomId() => BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));

    internal static async Task<InputFileBase> UploadAsync(string directory, string bot, string path,
        Func<long, int, int, byte[], bool, Task<bool>> save, CancellationToken ct, bool preload = false)
    {
        await using var input = File.OpenRead(path);
        var total = checked((int)((input.Length + Block - 1) / Block));
        if (total is < 1 or > 4000) throw new InvalidDataException();
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
        var state = Path.Combine(directory, bot + "-" + hash + ".parts");
        var cursor = new Cursor(RandomId(), 0, DateTimeOffset.UtcNow);
        if (File.Exists(state))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Cursor>(await File.ReadAllTextAsync(state, ct));
                if (saved is { Next: > 0 } && saved.Next <= total && saved.Started <= DateTimeOffset.UtcNow && DateTimeOffset.UtcNow - saved.Started < TimeSpan.FromMinutes(30))
                    cursor = saved;
            }
            catch (JsonException) { }
        }
        var big = input.Length > 10 * 1024 * 1024;
        input.Position = (long)cursor.Next * Block;
        for (var n = cursor.Next; n < total; n++)
        {
            var bytes = new byte[Math.Min(Block, input.Length - input.Position)];
            await input.ReadExactlyAsync(bytes, ct);
            for (var attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!await save(cursor.FileId, n, total, bytes, big).WaitAsync(ct)) throw new IOException();
                    break;
                }
                catch (Exception e) when (attempt < 3 && e is IOException or TimeoutException)
                { await Task.Delay(TimeSpan.FromSeconds(attempt), ct); }
            }
            await File.WriteAllTextAsync(state + ".tmp", JsonSerializer.Serialize(cursor with { Next = n + 1 }), ct);
            File.Move(state + ".tmp", state, true);
        }
        if (!preload) File.Delete(state);
        if (big) return new InputFileBig { id = cursor.FileId, parts = total, name = Path.GetFileName(path) };
        input.Position = 0;
        return new InputFile { id = cursor.FileId, parts = total, name = Path.GetFileName(path),
            md5_checksum = Convert.ToHexStringLower(await MD5.HashDataAsync(input, ct)) };
    }
}
