using System.Globalization;
using TL;
using WTelegram;

namespace CrossPost.Core;

public sealed partial class TelegramMt
{
    internal bool Posts => settings.Posts;
    internal bool Originals => settings.Originals;

    private async Task<T> WithBotAsync<T>(string token, CancellationToken ct, Func<Client, string, CancellationToken, Task<T>> action)
    {
        var bot = TelegramClient.BotId(token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var lease = await LockBotAsync(bot, timeout.Token);
        await using var client = Open("bot-" + bot);
        var self = await client.LoginBotIfNeeded(token).WaitAsync(timeout.Token);
        if (self.id.ToString(CultureInfo.InvariantCulture) != bot) throw new InvalidDataException();
        return await action(client, bot, timeout.Token);
    }

    private static async Task<(InputPeer Peer, string Chat)> DestinationAsync(Client client, string address, CancellationToken ct)
    {
        if (!address.StartsWith('@')) return (Peer(address), address);
        var result = await client.Contacts_ResolveUsername(address[1..]).WaitAsync(ct);
        if (result.peer is not PeerChannel peer || result.Channel is not { IsActive: true } channel || peer.channel_id != channel.id)
            throw new InvalidDataException();
        return (new InputPeerChannel(channel.id, channel.access_hash), (-ChannelOffset - channel.id).ToString(CultureInfo.InvariantCulture));
    }

    internal static bool MatchesPost(Message message, string chat, long id, int? topic)
    {
        if (message.id != id || message.id <= 0) return false;
        var peer = message.peer_id switch
        {
            PeerChannel channel => -ChannelOffset - channel.channel_id,
            PeerChat group => -group.chat_id,
            PeerUser user => user.user_id,
            _ => 0
        };
        if (peer == 0 || peer.ToString(CultureInfo.InvariantCulture) != chat) return false;
        if (topic is null) return true;
        return message.reply_to is MessageReplyHeader header &&
            (header.reply_to_top_id > 0 ? header.reply_to_top_id : header.reply_to_msg_id) == topic;
    }

    internal static long[] PostedIds(UpdatesBase result, long[] randomIds, string chat, int? topic)
    {
        var ids = SentIds(result, randomIds);
        if (result is UpdateShortSentMessage && topic is null) return ids;
        var messages = result.UpdateList.Select(u => u switch
        {
            UpdateNewChannelMessage channel => channel.message,
            UpdateNewMessage common => common.message,
            _ => null
        }).OfType<Message>().ToArray();
        if (ids.Any(id => messages.Count(m => MatchesPost(m, chat, id, topic)) != 1)) throw new InvalidDataException();
        return ids;
    }

    internal async Task<Delivery> PublishAsync(string token, string chat, Draft draft, int? topic, bool spoiler,
        Func<Delivery, Task>? checkpoint, CancellationToken ct)
    {
        var delivery = new Delivery(DeliveryState.Sending, chat);
        var submitted = false;
        try
        {
            return await WithBotAsync(token, ct, async (client, bot, cancellation) =>
            {
                var (peer, address) = await DestinationAsync(client, chat, cancellation);
                var channel = ChannelId(address);
                string? Link(long id) => channel > 0 ? $"https://t.me/c/{channel}/{id}" : null;
                var reply = topic is int thread ? new InputReplyToMessage { reply_to_msg_id = thread } : null;
                var files = draft.Images;
                var separate = files.Length == 0 || draft.PlainText.Length > PublishLimits.TelegramCaption;
                if (separate)
                {
                    var random = TelegramParts.RandomId();
                    cancellation.ThrowIfCancellationRequested();
                    submitted = true;
                    var result = await client.Messages_SendMessage(peer, draft.PlainText, random, reply).WaitAsync(cancellation);
                    var id = PostedIds(result, [random], address, topic)[0];
                    delivery = new(files.Length == 0 ? DeliveryState.Sent : DeliveryState.Sending, address, id, Link: Link(id));
                    submitted = false;
                    if (checkpoint != null) await checkpoint(delivery);
                    if (files.Length == 0) return delivery;
                }
                var album = new List<InputSingleMedia>();
                foreach (var path in files)
                {
                    var file = await UploadAsync(client, bot + "-photos", path, false, cancellation);
                    var media = await client.Messages_UploadMedia(peer, new InputMediaUploadedPhoto { file = file }).WaitAsync(cancellation);
                    if (media is not MessageMediaPhoto { photo: Photo photo }) throw new InvalidDataException();
                    var image = new InputMediaPhoto
                    {
                        id = new InputPhoto { id = photo.id, access_hash = photo.access_hash, file_reference = photo.file_reference },
                        flags = spoiler ? InputMediaPhoto.Flags.spoiler : 0
                    };
                    album.Add(new InputSingleMedia { random_id = TelegramParts.RandomId(), media = image,
                        message = !separate && album.Count == 0 ? draft.PlainText : "" });
                }
                cancellation.ThrowIfCancellationRequested();
                submitted = true;
                var response = album.Count == 1
                    ? await client.Messages_SendMedia(peer, album[0].media, album[0].message, album[0].random_id, reply).WaitAsync(cancellation)
                    : await client.Messages_SendMultiMedia(peer, album.ToArray(), reply).WaitAsync(cancellation);
                var ids = PostedIds(response, album.Select(a => a.random_id).ToArray(), address, topic);
                return delivery = new(DeliveryState.Sent, address, delivery.EditMessageId ?? ids[0], ids[0],
                    separate ? "text" : "caption", Link: Link(ids[0]), MediaMessageIds: ids);
            });
        }
        catch (Exception)
        {
            if (delivery.State == DeliveryState.Sent) return delivery;
            return delivery with
            {
                State = submitted ? DeliveryState.Unknown : delivery.EditMessageId.HasValue ? DeliveryState.Partial : DeliveryState.Refused,
                Error = submitted ? "MTProto не подтвердил публикацию. Проверьте чат перед повтором."
                    : delivery.EditMessageId.HasValue ? "Текст опубликован. Не удалось отправить фото через MTProto."
                    : "Не удалось подготовить пост через MTProto. Проверьте доступ бота."
            };
        }
    }

    internal async Task<EditResult> EditAsync(string token, string chat, long id, string text, CancellationToken ct)
    {
        var submitted = false;
        try
        {
            return await WithBotAsync<EditResult>(token, ct, async (client, _, cancellation) =>
            {
                var peer = Peer(chat);
                var message = checked((int)id);
                cancellation.ThrowIfCancellationRequested();
                submitted = true;
                var response = await client.Messages_EditMessage(peer, message, text).WaitAsync(cancellation);
                var confirmed = response.UpdateList.Select(u => u switch
                {
                    UpdateEditChannelMessage channel => channel.message,
                    UpdateEditMessage common => common.message,
                    _ => null
                }).OfType<Message>().Any(m => MatchesPost(m, chat, id, null) && m.message == text);
                return confirmed ? new(true) : new(false, true, "Telegram не подтвердил новый текст. Проверьте сообщение.");
            });
        }
        catch (RpcException e) when (submitted && e.Message == "MESSAGE_NOT_MODIFIED") { return new(true); }
        catch (Exception) { return new(false, submitted, "Не удалось подтвердить изменение через MTProto. Проверьте сообщение."); }
    }

    internal async Task<Delivery> ForwardAsync(string token, string from, long[] ids, Delivery target, int topic, CancellationToken ct)
    {
        var submitted = false;
        try
        {
            return await WithBotAsync(token, ct, async (client, _, cancellation) =>
            {
                var source = Peer(from);
                var destination = Peer(target.ChatId);
                var messages = ids.Select(n => checked((int)n)).ToArray();
                var random = ids.Select(_ => TelegramParts.RandomId()).ToArray();
                cancellation.ThrowIfCancellationRequested();
                submitted = true;
                var response = await client.Messages_ForwardMessages(source, messages, random, destination, top_msg_id: topic).WaitAsync(cancellation);
                var posted = PostedIds(response, random, target.ChatId, topic);
                return target with { State = DeliveryState.Sent, MediaMessageId = posted[0], MediaMessageIds = posted,
                    Link = $"https://t.me/c/{ChannelId(target.ChatId)}/{topic}/{posted[0]}" };
            });
        }
        catch (Exception)
        {
            return target with { State = submitted ? DeliveryState.Unknown : DeliveryState.Refused,
                Error = submitted ? "Пересылка не подтверждена. Проверьте тему." : "Не удалось подготовить пересылку через MTProto." };
        }
    }
}
