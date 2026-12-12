using System.Net;
using CrossPost.Core;

internal static class TelegramTopicChecks
{
    private const string Token = "123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static HttpResponseMessage Telegram(string result) =>
        new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":" + result + "}") };
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("Telegram discussion PNG uses the matching automatic copy and retains the destination for a retry", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-tg-discussion-");
            try
            {
                var path = Path.Combine(folder.FullName, "original.png");
                await File.WriteAllTextAsync(path, "image");
                var store = new Store(folder.FullName);
                await store.InitializeAsync();
                Guid? postId = null;
                var handler = new ScriptedHandler(
                    (_, _) => Task.FromResult(Telegram("""{"message_id":61,"chat":{"id":-100777}}""")),
                    (_, _) => Task.FromResult(Telegram("""{"linked_chat_id":-100888}""")),
                    (_, _) => Task.FromResult(Telegram("""
                        [{"update_id":1,"message":{"message_id":99,"chat":{"id":-100888},"is_automatic_forward":true,
                           "forward_origin":{"chat":{"id":-100777},"message_id":999}}}]
                        """)),
                    async (request, ct) =>
                    {
                        Check(request.RequestUri!.AbsolutePath.EndsWith("/getUpdates", StringComparison.Ordinal) &&
                            (await request.Content!.ReadAsStringAsync(ct)) == "timeout=5&limit=100", "Discussion lookup must preserve unrelated updates and subscriptions");
                        return Telegram("""
                            [{"update_id":2,"message":{"message_id":81,"chat":{"id":-100888},"is_automatic_forward":true,
                               "forward_origin":{"chat":{"id":-100777},"message_id":61}}}]
                            """);
                    },
                    async (request, ct) =>
                    {
                        var post = (await store.HistoryAsync()).Single();
                        postId = post.Id;
                        Check(post.Delivery is { ChatId: "-100777", MediaMessageId: 61,
                            TelegramOriginals: { ReplyChatId: "-100888", ReplyMessageId: 81 } }, "Discussion was not stored before image upload");
                        await CheckReplyAsync(request, ct);
                        return new HttpResponseMessage(HttpStatusCode.BadRequest)
                            { Content = new StringContent("""{"ok":false,"description":"Temporary permissions failure"}""") };
                    });
                using var http = new HttpClient(handler);
                var workflow = new Workflow(store);
                var post = await workflow.SendAsync(new TelegramClient(http, Token, sendPngOriginals: true, pngInDiscussion: true),
                    "123", new(false, "-100777", SendTelegramPngOriginals: true, TelegramPngInDiscussion: true),
                    new("Post", ImagePath: path), CancellationToken.None);
                Check(post.Id == postId && post.Delivery.TelegramOriginals?.State == TelegramOriginalsState.Refused && handler.Calls == 5,
                    "Refused discussion reply lost the original publication or retried itself");
                var retry = new ScriptedHandler(async (request, ct) =>
                {
                    await CheckReplyAsync(request, ct);
                    return Telegram("""{"message_id":82,"chat":{"id":-100888}}""");
                });
                using var retryHttp = new HttpClient(retry);
                var result = await workflow.ResendTelegramOriginalsAsync(retryHttp, Token, post.Id, CancellationToken.None);
                Check(retry.Calls == 1 && result.Delivery is { State: DeliveryState.Sent, MediaMessageId: 61 } &&
                    result.Delivery.TelegramOriginals?.MessageIds.SequenceEqual([82L]) == true, "Retry did not reuse the discussion root");
            }
            finally { folder.Delete(true); }
        });
        await run("A full Telegram update page preserves unrelated events and the original post", async () =>
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            try
            {
                await File.WriteAllTextAsync(path, "image");
                var updates = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1, 100).Select(id => new { update_id = id }));
                var handler = new ScriptedHandler(
                    (_, _) => Task.FromResult(Telegram("""{"message_id":61,"chat":{"id":-100777}}""")),
                    (_, _) => Task.FromResult(Telegram("""{"linked_chat_id":-100888}""")),
                    async (request, ct) =>
                    {
                        Check(await request.Content!.ReadAsStringAsync(ct) == "timeout=5&limit=100", "Unexpected Telegram update cursor or filter");
                        return Telegram(updates);
                    });
                using var http = new HttpClient(handler);
                var post = await new TelegramClient(http, Token, sendPngOriginals: true, pngInDiscussion: true)
                    .SendAsync("-100777", new("Post", ImagePath: path), CancellationToken.None);
                Check(handler.Calls == 3 && post is { State: DeliveryState.Partial, MediaMessageId: 61,
                    TelegramOriginals.State: TelegramOriginalsState.Refused } && post.Error.Contains("заполнена"),
                    "Full page discarded events or lost the confirmed post");
            }
            finally { File.Delete(path); }
        });
        await run("Telegram PNG with no linked discussion preserves the post and never sends documents elsewhere", async () =>
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            try
            {
                await File.WriteAllTextAsync(path, "image");
                var handler = new ScriptedHandler(
                    (_, _) => Task.FromResult(Telegram("""{"message_id":61,"chat":{"id":-100777}}""")),
                    (_, _) => Task.FromResult(Telegram("{}")));
                using var http = new HttpClient(handler);
                var post = await new TelegramClient(http, Token, sendPngOriginals: true, pngInDiscussion: true)
                    .SendAsync("-100777", new("Post", ImagePath: path), CancellationToken.None);
                Check(handler.Calls == 2 && post is { State: DeliveryState.Partial, MediaMessageId: 61,
                    TelegramOriginals.State: TelegramOriginalsState.Refused }, "PNG fell back to another destination");
            }
            finally { File.Delete(path); }
        });
        await run("Telegram topic forwarding sends ordered unique IDs once and preserves partial or unknown outcomes", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-tg-forward-");
            try
            {
                var store = new Store(folder.FullName);
                await store.InitializeAsync();
                var source = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, new("Post"), false, "123",
                    new(DeliveryState.Sent, "-100777", EditMessageId: 59, MediaMessageId: 61, MediaMessageIds: [61, 60, 61]), "Post");
                await store.SavePublicationAsync(source);
                var target = new AppOptions(false, "-100888", TelegramTopicId: 71);
                var handler = new ScriptedHandler(async (request, ct) =>
                {
                    var record = (await store.HistoryAsync()).Single(post => post.Id != source.Id);
                    Check(record.Delivery.State == DeliveryState.Sending && record.WorkId == source.Id, "Forwarding did not checkpoint before making the request");
                    var body = Uri.UnescapeDataString(await request.Content!.ReadAsStringAsync(ct));
                    Check(request.RequestUri!.AbsolutePath.EndsWith("/forwardMessages", StringComparison.Ordinal) &&
                        body.Contains("from_chat_id=-100777") && body.Contains("chat_id=-100888") &&
                        body.Contains("message_thread_id=71") && body.Contains("message_ids=[59,60,61]"), "Incorrect forward target or source IDs");
                    return Telegram("""[{"message_id":101},{"message_id":102}]""");
                }, (_, _) => throw new HttpRequestException("Lost reply"));
                using var http = new HttpClient(handler);
                var part = await store.ForwardTelegramPostAsync(http, Token, source.Id, target, CancellationToken.None);
                var other = target with { TelegramTopicId = 72 };
                var lost = await store.ForwardTelegramPostAsync(http, Token, source.Id, other, CancellationToken.None);
                Check(part.Delivery is { State: DeliveryState.Partial, Link: "https://t.me/c/888/71/101" } &&
                    lost.Delivery.State == DeliveryState.Unknown, "Lost the forwarded identity or uncertainty");
                var reopened = new Store(folder.FullName);
                await reopened.InitializeAsync();
                foreach (var destination in new[] { target, other })
                {
                    var blocked = false;
                    try { await reopened.ForwardTelegramPostAsync(http, Token, source.Id, destination, CancellationToken.None); }
                    catch (InvalidOperationException) { blocked = true; }
                    Check(blocked, "An already attempted forward could be sent again");
                }
                Check(handler.Calls == 2, "Restart caused another forward");
            }
            finally { folder.Delete(true); }
        });
    }

    private static async Task CheckReplyAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = await request.Content!.ReadAsStringAsync(ct);
        Check(request.RequestUri!.AbsolutePath.EndsWith("/sendDocument", StringComparison.Ordinal) &&
            body.Contains("-100888") && body.Contains("\"message_id\":81") &&
            body.Contains("\"allow_sending_without_reply\":false") && !body.Contains("message_thread_id"),
            "PNG upload did not reply to the automatic copy in the linked group");
    }
}
