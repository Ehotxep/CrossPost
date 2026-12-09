using System.Globalization;
using System.Text.Json;

namespace CrossPost.Core;

public sealed partial class TelegramClient
{
    private static long Number(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var id) ? id : 0;

    private static JsonElement Object(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var child) ? child : default;

    private async Task<(string Chat, long Message)> FindDiscussionReplyAsync(Delivery post, CancellationToken ct)
    {
        if (topicId is not null || post.MediaMessageId is not > 0 ||
            !long.TryParse(post.ChatId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var channel))
            throw new InvalidOperationException("Обсуждение PNG требует подтверждённый пост канала Telegram.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var chat = Form(("chat_id", post.ChatId));
        var linked = Number(await CallAsync("getChat", chat, deadline.Token), "linked_chat_id");
        if (linked == 0)
            throw new InvalidOperationException("Пост опубликован. У канала нет связанной группы обсуждений. PNG не отправлены.");

        long offset = 0;
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            using var query = offset == 0 ? Form(("timeout", "5"), ("allowed_updates", "[\"message\"]")) :
                Form(("timeout", "5"), ("allowed_updates", "[\"message\"]"), ("offset", offset.ToString(CultureInfo.InvariantCulture)));
            var updates = await CallAsync("getUpdates", query, deadline.Token);
            if (updates.ValueKind != JsonValueKind.Array) throw new JsonException();
            foreach (var update in updates.EnumerateArray())
            {
                var message = Object(update, "message");
                var origin = Object(message, "forward_origin");
                var sourceChat = origin.ValueKind == JsonValueKind.Object ? Object(origin, "chat") : Object(message, "forward_from_chat");
                var sourceId = Number(origin.ValueKind == JsonValueKind.Object ? origin : message,
                    origin.ValueKind == JsonValueKind.Object ? "message_id" : "forward_from_message_id");
                if (Object(message, "is_automatic_forward").ValueKind == JsonValueKind.True &&
                    Number(Object(message, "chat"), "id") == linked && Number(sourceChat, "id") == channel &&
                    sourceId == post.MediaMessageId && Number(message, "message_id") is > 0 and var copy)
                    return (linked.ToString(CultureInfo.InvariantCulture), copy);
                var updateId = Number(update, "update_id");
                if (updateId is > 0 and < long.MaxValue) offset = Math.Max(offset, updateId + 1);
            }
        }
    }
}
