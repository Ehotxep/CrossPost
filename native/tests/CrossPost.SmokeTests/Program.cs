using System.Net;
using System.Text;
using System.Text.Json;
using CrossPost.Core;

var failures = 0;
const string token = "123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task Run(string name, Func<Task> test)
{
    try { await test(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures++; Console.Error.WriteLine("FAIL " + name + ": " + error); }
}
static HttpResponseMessage Message(long id) => new(HttpStatusCode.OK)
{
    Content = new StringContent(JsonSerializer.Serialize(new { ok = true, result = new { message_id = id, chat = new { id = -100777L, username = "test_channel" } } }))
};
static HttpResponseMessage Refused() => new(HttpStatusCode.Forbidden)
{ Content = new StringContent("""{"ok":false,"description":"Forbidden: bot cannot post"}""") };
static string TemporaryFolder()
{
    var path = Path.Combine(Path.GetTempPath(), "crosspost-native-" + Guid.NewGuid());
    Directory.CreateDirectory(path); return path;
}
await Run("draft and history survive restart; interrupted send becomes unknown", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var draft = new Draft("Русский / English", "Текст & <tags>");
        await store.SaveDocumentAsync("draft", draft);
        var publication = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, draft, true, "demo", new(DeliveryState.Sending, "demo"), draft.PlainText);
        await store.SavePublicationAsync(publication);
        var reopened = new Store(folder); await reopened.InitializeAsync();
        Check(await reopened.ReadDocumentAsync<Draft>("draft") == draft, "Draft changed on restart");
        Check((await reopened.HistoryAsync()).Single().Delivery.State == DeliveryState.Unknown, "Interrupted submission lost");
    }
    finally { Directory.Delete(folder, true); }
});
await DraftCollectionChecks.RunAsync(Run, Check);
await PublicationTemplateChecks.RunAsync(Run, Check);
await TranslationChecks.RunAsync(Run, Check);
await Run("demo makes no network requests and supports edits", async () =>
{
    var demo = new DemoTelegram(); var draft = new Draft("Demo", "Body");
    var delivery = await demo.SendAsync("ignored", draft, CancellationToken.None);
    Check(delivery.State == DeliveryState.Sent && delivery.ChatId == "demo-channel", "Wrong demo destination");
    var publication = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, draft, true, "demo", delivery, draft.PlainText);
    Check((await demo.EditAsync(publication, "Edited", CancellationToken.None)).Confirmed, "Demo edit failed");
});
await Run("text is HTML escaped and confirmed message ID is recorded", async () =>
{
    var handler = new ScriptedHandler(async (request, ct) =>
    {
        Check(request.RequestUri!.AbsolutePath.EndsWith("/sendMessage"), "Wrong method");
        var body = WebUtility.UrlDecode(await request.Content!.ReadAsStringAsync(ct));
        Check(body.Contains("&lt;b&gt;") && body.Contains("parse_mode=HTML"), "Unescaped input");
        Check(!body.Contains("message_thread_id"), "Existing channels gained a topic");
        return Message(42);
    });
    using var http = new HttpClient(handler);
    var delivery = await new TelegramClient(http, token).SendAsync("@test_channel", new Draft("<b>", "Body"), CancellationToken.None);
    Check(delivery.State == DeliveryState.Sent && delivery.EditMessageId == 42 && delivery.ChatId == "-100777", "Confirmation lost");
    Check(handler.Calls == 1, "Unexpected retry");
});
await Run("Telegram topic covers text, photo and album; a mismatched reply stops the send", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var images = await MakeImages(folder, 2);
        object Posted(long id, int topic = 77) => new { message_id = id, message_thread_id = topic, chat = new { id = -100777L } };
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Expect(string method, object result) =>
            async (request, ct) =>
            {
                Check(request.RequestUri!.AbsolutePath.EndsWith("/" + method), "Wrong Telegram method");
                var content = request.Content!;
                if (content is MultipartFormDataContent parts)
                {
                    var field = parts.Single(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "message_thread_id");
                    Check(await field.ReadAsStringAsync(ct) == "77", "Wrong multipart topic");
                }
                else Check((await content.ReadAsStringAsync(ct)).Split('&').Contains("message_thread_id=77"), "Missing text topic");
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { ok = true, result })) };
            };
        var handler = new ScriptedHandler(
            Expect("sendMessage", Posted(51)), Expect("sendPhoto", Posted(52)),
            Expect("sendMessage", Posted(53)), Expect("sendMediaGroup", new[] { Posted(54), Posted(55) }),
            Expect("sendMessage", Posted(56, 78)));
        using var http = new HttpClient(handler);
        var publisher = new TelegramClient(http, token, 77);
        const string chat = "-100777";
        var ct = CancellationToken.None;
        Check((await publisher.SendAsync(chat, new Draft("Text"), ct)).State == DeliveryState.Sent, "Topic text not sent");
        Check((await publisher.SendAsync(chat, new Draft("Photo", ImagePath: images[0]), ct)).State == DeliveryState.Sent, "Topic photo not sent");
        var album = new Draft("", new string('a', 1100), images[0], [images[1]]);
        var result = await publisher.SendAsync(chat, album, ct);
        Check(result.State == DeliveryState.Sent && result.EditMessageId == 53 && result.AllMediaMessageIds.SequenceEqual([54L, 55L]),
            "Topic album checkpoints lost");
        Check((await publisher.SendAsync(chat, album, ct)).State == DeliveryState.Unknown, "Wrong topic accepted");
        Check(handler.Calls == 5, "Media upload continued after topic mismatch");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("queued Telegram PNGs retain names and bytes, and reply after the durable photo checkpoint", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var first = Path.Combine(folder, "original.png");
        var jpeg = Path.Combine(folder, "preview.jpg");
        var last = Path.Combine(folder, "second.PNG");
        await File.WriteAllBytesAsync(first, [7, 8, 9]);
        await File.WriteAllBytesAsync(jpeg, [1, 2]);
        await File.WriteAllBytesAsync(last, [4, 5, 6]);
        var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new Draft("Post", ImagePath: first, AdditionalImagePaths: [jpeg, last]),
            new(false, "-100777", TelegramTopicId: 77, SendTelegramPngOriginals: true), "123", now);
        File.Delete(first); File.Delete(last);

        HttpResponseMessage Posted(params long[] ids) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                ok = true, result = ids.Select(id => new { message_id = id, message_thread_id = 77, chat = new { id = -100777L } })
            }))
        };
        var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Posted(91, 92, 93)),
            async (request, ct) =>
            {
                var saved = await new Store(folder).PublicationAsync(job.Id);
                Check(saved?.Delivery.AllMediaMessageIds.SequenceEqual([91L, 92L, 93L]) == true &&
                    saved.Delivery.TelegramOriginals?.State == TelegramOriginalsState.Pending, "Photo was not checkpointed before reply");
                Check(request.RequestUri!.AbsolutePath.EndsWith("/sendMediaGroup"), "Originals should be grouped as documents");
                var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                using var reply = JsonDocument.Parse(await parts["reply_parameters"].ReadAsStringAsync(ct));
                Check(reply.RootElement.GetProperty("message_id").GetInt64() == 91 &&
                    !reply.RootElement.GetProperty("allow_sending_without_reply").GetBoolean(), "PNG would not reply to the photo");
                Check(await parts["message_thread_id"].ReadAsStringAsync(ct) == "77", "Reply left the forum topic");
                using var media = JsonDocument.Parse(await parts["media"].ReadAsStringAsync(ct));
                Check(media.RootElement.GetArrayLength() == 2 && media.RootElement.EnumerateArray().All(item =>
                    item.GetProperty("type").GetString() == "document"), "PNG files were re-encoded as photos or included the JPEG");
                Check(parts["file0"].Headers.ContentDisposition!.FileName!.Trim('"') == "original.png" &&
                    parts["file1"].Headers.ContentDisposition!.FileName!.Trim('"') == "second.PNG", "PNG names changed");
                Check((await parts["file0"].ReadAsByteArrayAsync(ct)).SequenceEqual(new byte[] { 7, 8, 9 }) &&
                    (await parts["file1"].ReadAsByteArrayAsync(ct)).SequenceEqual(new byte[] { 4, 5, 6 }), "PNG bytes changed");
                return Posted(94, 95);
            });
        using var http = new HttpClient(handler);
        await new QueueRunner(store).RunNextAsync(now, queued =>
            Task.FromResult<IPublisher>(new TelegramClient(http, token, queued.Options.TelegramTopicId, queued.Options.SendTelegramPngOriginals)),
            CancellationToken.None);
        var result = await store.PublicationAsync(job.Id);
        Check(result?.Delivery.State == DeliveryState.Sent && result.Delivery.EditMessageId == 91 &&
            result.Delivery.TelegramOriginals?.MessageIds.SequenceEqual([94L, 95L]) == true, "Originals changed the post's identity or lost their confirmation");
        Check(handler.Calls == 2, "Unexpected duplicate Telegram send");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("a failed PNG reply preserves the published post and is never retried", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var image = Path.Combine(folder, "original.png"); await File.WriteAllTextAsync(image, "test");
        foreach (var expected in new[] { TelegramOriginalsState.Refused, TelegramOriginalsState.Unknown })
        {
            var handler = new ScriptedHandler((_, _) => Task.FromResult(Message(61)), (request, _) =>
            {
                Check(request.RequestUri!.AbsolutePath.EndsWith("/sendDocument"), "Single PNG should be a document");
                if (expected == TelegramOriginalsState.Unknown) throw new HttpRequestException("Response lost");
                return Task.FromResult(Refused());
            });
            using var http = new HttpClient(handler);
            var result = await new TelegramClient(http, token, sendPngOriginals: true)
                .SendAsync("@test_channel", new Draft("Post", ImagePath: image), CancellationToken.None);
            Check(result.State == DeliveryState.Partial && result.MediaMessageId == 61 &&
                result.TelegramOriginals?.State == expected && handler.Calls == 2, "Failed reply lost the confirmed post or was retried");
        }

        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var draft = new Draft("Post", ImagePath: image);
        var options = new AppOptions(false, "-100777", SendTelegramPngOriginals: true);
        var job = await new QueuePlanner(store).AddAsync(draft, options, "123", now);
        Check((await store.ClaimDueAsync(now))?.Id == job.Id, "Recovery job was not claimed");
        await store.SavePublicationAsync(new Publication(job.Id, now, draft, false, "123",
            new(DeliveryState.Sending, "-100777", EditMessageId: 61, MediaMessageId: 61,
                TelegramOriginals: new(TelegramOriginalsState.Pending, 1, [])), draft.PlainText, QueueId: job.Id));
        var reopened = new Store(folder);
        await reopened.RecoverQueueAsync();
        var recovered = await reopened.PublicationAsync(job.Id);
        Check(recovered?.Delivery.State == DeliveryState.Partial && recovered.Delivery.MediaMessageId == 61 &&
            recovered.Delivery.TelegramOriginals?.State == TelegramOriginalsState.Unknown, "Interrupted reply lost the published post");
        Check((await reopened.QueueAsync()).Single().State == QueueState.Partial &&
            await reopened.ClaimDueAsync(now) is null, "Interrupted reply was requeued");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("history retries only PNG against the saved post and atomically records the result", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var image = Path.Combine(folder, "original.png"); await File.WriteAllBytesAsync(image, [7, 8, 9]);
        var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new Draft("Post", ImagePath: image), new(false, "@test_channel",
            TelegramTopicId: 77, SendTelegramPngOriginals: true), "123", now);
        HttpResponseMessage Posted(long id) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            { ok = true, result = new { message_id = id, message_thread_id = 77, chat = new { id = -100777L } } }))
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptedHandler(
            (_, _) => Task.FromResult(Posted(61)),
            (_, _) => Task.FromResult(Refused()),
            async (request, ct) =>
            {
                Check(request.RequestUri!.AbsolutePath.EndsWith("/sendDocument"), "Resend attempted to create another post");
                var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                Check(await parts["chat_id"].ReadAsStringAsync(ct) == "-100777" &&
                    await parts["message_thread_id"].ReadAsStringAsync(ct) == "77", "Original chat or topic was lost");
                using var reply = JsonDocument.Parse(await parts["reply_parameters"].ReadAsStringAsync(ct));
                Check(reply.RootElement.GetProperty("message_id").GetInt64() == 61 &&
                    !reply.RootElement.GetProperty("allow_sending_without_reply").GetBoolean(), "Wrong reply target");
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                return Posted(62);
            });
        using var http = new HttpClient(handler);
        var workflow = new Workflow(store);
        var ct = CancellationToken.None;
        await new QueueRunner(store).RunNextAsync(now, _ => Task.FromResult<IPublisher>(
            new TelegramClient(http, token, 77, sendPngOriginals: true)), ct);
        var original = await store.PublicationAsync(job.Id);
        Check(Workflow.CanResendTelegramOriginals(original), "Known refusal not eligible");
        var wrongBotRejected = false;
        try { await workflow.ResendTelegramOriginalsAsync(http, "456:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", job.Id, ct); }
        catch (InvalidOperationException) { wrongBotRejected = true; }
        Check(wrongBotRejected && handler.Calls == 2, "A different bot was allowed to resend");

        var retry = workflow.ResendTelegramOriginalsAsync(http, token, job.Id, ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var checkpoint = await new Store(folder).PublicationAsync(job.Id);
            Check(checkpoint?.Delivery.TelegramOriginals?.State == TelegramOriginalsState.Pending, "Retry was not checkpointed before I/O");
            var duplicateRejected = false;
            try { await new Workflow(new Store(folder)).ResendTelegramOriginalsAsync(http, token, job.Id, ct); }
            catch (InvalidOperationException) { duplicateRejected = true; }
            Check(duplicateRejected && handler.Calls == 3, "Concurrent retry sent a duplicate");
        }
        finally { release.SetResult(); }
        var finished = await retry;
        Check(finished.Delivery.State == DeliveryState.Sent && finished.Delivery.MediaMessageId == 61 &&
            finished.Delivery.TelegramOriginals?.MessageIds.SequenceEqual([62L]) == true,
            "Retry changed the original post or lost the document confirmation");
        Check((await store.QueueAsync()).Single().State == QueueState.Completed &&
            !Workflow.CanResendTelegramOriginals(await store.PublicationAsync(job.Id)), "Queue and history disagree after resend");
        var steps = await new Store(folder).PublicationEventsAsync(job.Id);
        Check(steps.Select(step => step.Message).SequenceEqual([
            "Началась отправка.",
            "Пост подтверждён. Начинается отправка PNG-оригиналов.",
            "Пост опубликован. PNG не отправлены.",
            "Началась досылка PNG к сохранённому посту.",
            "Подтверждены PNG: 1 из 1."
        ]), "Journal lost the failure or the successful retry");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("desktop restart leaves an interrupted PNG retry unresolved in history and queue", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var image = Path.Combine(folder, "original.png"); await File.WriteAllTextAsync(image, "test");
        var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new Draft("Post", ImagePath: image),
            new(false, "-100777", SendTelegramPngOriginals: true), "123", now);
        var claimed = await store.ClaimDueAsync(now);
        Check(claimed?.Id == job.Id, "Test job was not claimed");
        await store.SavePublicationAsync(new Publication(job.Id, now, job.Draft, false, "123",
            new(DeliveryState.Partial, "-100777", EditMessageId: 61, MediaMessageId: 61,
                TelegramOriginals: new(TelegramOriginalsState.Pending, 1, [])), job.Draft.PlainText,
            QueueId: job.Id, Options: job.Options));
        await store.FinishQueueAsync(claimed! with { State = QueueState.Partial, Error = "Earlier refusal" });

        var reopened = new Store(folder); await reopened.InitializeAsync();
        var result = await reopened.PublicationAsync(job.Id);
        var queue = (await reopened.QueueAsync()).Single();
        Check(result?.Delivery.TelegramOriginals?.State == TelegramOriginalsState.Unknown &&
            result.Delivery.MediaMessageId == 61 && !Workflow.CanResendTelegramOriginals(result), "Interrupted retry is unsafe to repeat");
        Check(queue.State == QueueState.Partial && queue.Error == result!.Delivery.Error &&
            await reopened.ClaimDueAsync(now) is null, "Interrupted retry left stale queue information or was requeued");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("journal paginates recent sends, filters failures and does not invent old events", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var draft = new Draft("secret post content");
        for (var i = 0; i <= Store.PublicationJournalPageSize; i++)
            await store.SavePublicationAsync(new Publication(Guid.NewGuid(), now.AddSeconds(i), draft, true,
                "demo", new(i == 0 ? DeliveryState.Unknown : DeliveryState.Sent, "demo", Error: "private diagnostic"),
                draft.PlainText));
        var first = await store.PublicationJournalAsync(false);
        var last = await store.PublicationJournalAsync(false, Store.PublicationJournalPageSize);
        var problems = await store.PublicationJournalAsync(true);
        Check(first.HasMore && first.Items.Length == Store.PublicationJournalPageSize &&
            !last.HasMore && last.Items.Single().Id == problems.Items.Single().Id, "Journal pagination or issue filter failed");

        var old = last.Items.Single();
        var events = await store.PublicationEventsAsync(old.Id);
        Check(events.Count == 1 && events.All(item => !item.Message.Contains("private") && !item.Message.Contains("secret")),
            "Raw post data leaked into journal events");
        using (var database = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = Path.Combine(folder, "prototype.db"), Pooling = false }.ToString()))
        {
            await database.OpenAsync();
            using var delete = database.CreateCommand();
            delete.CommandText = "DELETE FROM publication_events WHERE publication_id=$id";
            delete.Parameters.AddWithValue("$id", old.Id.ToString());
            await delete.ExecuteNonQueryAsync();
        }
        await store.SavePublicationAsync(old with { Revision = old.Revision + 1, EditState = "Изменено" });
        Check((await store.PublicationEventsAsync(old.Id)).Count == 0 && (await store.PublicationJournalAsync(true)).Items.Length == 1,
            "An old record disappeared or acquired an invented delivery event");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("Telegram spoilers follow the saved rating in photos and every album item", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var images = await MakeImages(folder, 2);
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Photo(bool expected) =>
            async (request, ct) =>
            {
                var media = (MultipartFormDataContent)request.Content!;
                var field = media.SingleOrDefault(part => part.Headers.ContentDisposition?.Name?.Trim('"') == "has_spoiler");
                Check(expected ? field is not null && await field.ReadAsStringAsync(ct) == "true" : field is null,
                    "Wrong spoiler value for single photo");
                return Message(65);
            };
        var handler = new ScriptedHandler(
            Photo(true),
            async (request, ct) =>
            {
                var media = ((MultipartFormDataContent)request.Content!).Single(part => part.Headers.ContentDisposition?.Name?.Trim('"') == "media");
                using var album = JsonDocument.Parse(await media.ReadAsStringAsync(ct));
                Check(album.RootElement.EnumerateArray().All(item => item.GetProperty("has_spoiler").GetBoolean()),
                    "Album must include a JSON boolean spoiler for every photo");
                return Album(66, 67);
            },
            Photo(false), Photo(false));
        using var http = new HttpClient(handler);
        var ct = CancellationToken.None;
        var tg = new TelegramClient(http, token, spoilerNsfw: true);
        var draft = new Draft("Art", ImagePath: images[0], ContentLabel: "erotic");
        foreach (var (client, post) in new[]
        {
            (tg, draft),
            (tg, draft with { AdditionalImagePaths = [images[1]], ContentLabel = "explicit" }),
            (tg, draft with { ContentLabel = "sfw" }),
            (new TelegramClient(http, token), draft with { ContentLabel = "explicit" })
        })
            Check((await client.SendAsync("@test_channel", post, ct)).State == DeliveryState.Sent, "Telegram fixture did not confirm send");
        Check(handler.Calls == 4, "Unexpected number of requests");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("Telegram access check reads permissions without creating a post", async () =>
{
    Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Reply(string method, object result, string? fields = null) =>
        async (request, ct) =>
        {
            Check(request.RequestUri!.AbsolutePath.EndsWith("/" + method), "Access check used a write method");
            if (fields is not null) Check((await request.Content!.ReadAsStringAsync(ct)).Contains(fields), "Wrong chat or bot identity");
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { ok = true, result })) };
        };
    var forum = new { id = -100777L, type = "supergroup", is_forum = true, title = "Forum" };
    var channel = new { id = -100888L, type = "channel", title = "Channel" };
    var handler = new ScriptedHandler(
        Reply("getChat", forum), Reply("getMe", new { id = 123L }),
        Reply("getChatMember", new { status = "restricted", is_member = true, can_send_messages = true, can_send_photos = false, can_send_documents = true },
            "chat_id=-100777&user_id=123"),
        Reply("getChat", channel), Reply("getMe", new { id = 123L }),
        Reply("getChatMember", new { status = "administrator", can_post_messages = false }),
        Reply("getChat", channel));
    using var http = new HttpClient(handler);
    var topic = new TelegramClient(http, token, topicId: 17);
    var ct = CancellationToken.None;
    var limited = await topic.CheckDestinationAsync("@art_forum", ct);
    Check(limited is { Name: "Forum", CanSendText: true, CanSendPhotos: false, CanSendDocuments: true }, "Forum permissions were overstated");
    var denied = await new TelegramClient(http, token).CheckDestinationAsync("@art_channel", ct);
    Check(denied is { CanSendText: false, CanSendPhotos: false, CanSendDocuments: false }, "Channel admin without send rights was accepted");
    var rejected = false;
    try { await topic.CheckDestinationAsync("@art_channel", ct); }
    catch (InvalidOperationException error) when (error.Message.Contains("нет форума")) { rejected = true; }
    Check(rejected && handler.Calls == 7, "Topic on a non-forum chat was accepted or probed further");
});
await Run("long photo caption retains separate editable text ID", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var image = Path.Combine(folder, "test.png"); await File.WriteAllTextAsync(image, "test");
        var handler = new ScriptedHandler(
            (request, ct) => { Check(request.RequestUri!.AbsolutePath.EndsWith("/sendMessage"), "Text must be first"); return Task.FromResult(Message(51)); },
            (request, ct) => { Check(request.RequestUri!.AbsolutePath.EndsWith("/sendPhoto"), "Photo must be second"); return Task.FromResult(Message(52)); });
        using var http = new HttpClient(handler);
        var delivery = await new TelegramClient(http, token).SendAsync("@test_channel", new Draft("", new string('я', 1100), image), CancellationToken.None);
        Check(delivery.State == DeliveryState.Sent && delivery.EditMessageId == 51 && delivery.MediaMessageId == 52 && delivery.Kind == "text", "Wrong editable message");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("photo refusal after confirmed text is partial, not total refusal", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var image = Path.Combine(folder, "test.png"); await File.WriteAllTextAsync(image, "test");
        var handler = new ScriptedHandler((_, _) => Task.FromResult(Message(60)), (_, _) => Task.FromResult(Refused()));
        using var http = new HttpClient(handler);
        var delivery = await new TelegramClient(http, token).SendAsync("@test_channel", new Draft("", new string('a', 1100), image), CancellationToken.None);
        Check(delivery.State == DeliveryState.Partial && delivery.EditMessageId == 60, "Partial success was lost");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("network failure is unknown and is never retried", async () =>
{
    var handler = new ScriptedHandler((_, _) => throw new HttpRequestException("connection lost"));
    using var http = new HttpClient(handler);
    var delivery = await new TelegramClient(http, token).SendAsync("@test_channel", new Draft("Title"), CancellationToken.None);
    Check(delivery.State == DeliveryState.Unknown && handler.Calls == 1, "Ambiguous request retried");
    Check(!delivery.Error.Contains(token), "Token leaked");
});
await Run("explicit Telegram refusal is recorded as refused", async () =>
{
    using var http = new HttpClient(new ScriptedHandler((_, _) => Task.FromResult(Refused())));
    var delivery = await new TelegramClient(http, token).SendAsync("@test_channel", new Draft("Title"), CancellationToken.None);
    Check(delivery.State == DeliveryState.Refused, "Explicit refusal classified incorrectly");
});
await Run("editing targets recorded caption and prevents switching bots", async () =>
{
    var publication = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, new Draft("Old"), false, "123",
        new(DeliveryState.Sent, "-100777", 77, 77, "caption"), "Old");
    var handler = new ScriptedHandler(async (request, ct) =>
    {
        var body = WebUtility.UrlDecode(await request.Content!.ReadAsStringAsync(ct));
        Check(request.RequestUri!.AbsolutePath.EndsWith("/editMessageCaption") && body.Contains("message_id=77") && body.Contains("caption=New"), "Wrong edit target");
        return Message(77);
    });
    using var http = new HttpClient(handler);
    var client = new TelegramClient(http, token);
    Check((await client.EditAsync(publication, "New", CancellationToken.None)).Confirmed, "Edit failed");
    var blocked = false;
    try { await client.EditAsync(publication with { BotId = "999" }, "New", CancellationToken.None); }
    catch (InvalidOperationException) { blocked = true; }
    Check(blocked && handler.Calls == 1, "Wrong bot was allowed");
});
await Run("failed edits preserve recorded text and successful edit updates history", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var publication = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, new Draft("Old"), false, "123",
            new(DeliveryState.Sent, "-100777", 80, Kind: "text"), "Old");
        await store.SavePublicationAsync(publication);
        var handler = new ScriptedHandler((_, _) => Task.FromResult(Refused()), (_, _) => Task.FromResult(Message(80)));
        using var http = new HttpClient(handler);
        var workflow = new Workflow(store); var client = new TelegramClient(http, token);
        var failed = await workflow.EditAsync(client, publication, "New", CancellationToken.None);
        Check(!failed.Result.Confirmed && (await store.HistoryAsync()).Single().EditText == "Old", "Refused edit changed text");
        var edited = await workflow.EditAsync(client, failed.Publication, "New", CancellationToken.None);
        Check(edited.Result.Confirmed && (await store.HistoryAsync()).Single().EditText == "New", "Successful edit not stored");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("workflow stores uncertain delivery for recovery", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var handler = new ScriptedHandler((_, _) => throw new HttpRequestException());
        using var http = new HttpClient(handler);
        await new Workflow(store).SendAsync(new TelegramClient(http, token), "123", new(false, "@test_channel"), new Draft("Test"), CancellationToken.None);
        Check((await store.HistoryAsync()).Single().Delivery.State == DeliveryState.Unknown, "Uncertain result not persisted");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("album multipart keeps image order, one escaped caption and every confirmed message ID", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 3);
        var handler = new ScriptedHandler(async (request, ct) =>
        {
            Check(request.RequestUri!.AbsolutePath.EndsWith("/sendMediaGroup"), "Album must use sendMediaGroup");
            var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
            using var json = JsonDocument.Parse(await parts["media"].ReadAsStringAsync(ct));
            var items = json.RootElement.EnumerateArray().ToArray();
            Check(items.Length == 3 && items[0].GetProperty("caption").GetString() == "&lt;Album&gt;", "Caption is missing or unsafe");
            for (var index = 0; index < items.Length; index++)
            {
                Check(items[index].GetProperty("media").GetString() == "attach://photo" + index, "Wrong attachment order");
                Check(await parts["photo" + index].ReadAsStringAsync(ct) == "image " + index, "Wrong image data");
                if (index > 0) Check(!items[index].TryGetProperty("caption", out _), "Caption duplicated on every image");
            }
            return Album(100, 101, 102);
        });
        using var http = new HttpClient(handler);
        var result = await new TelegramClient(http, token).SendAsync("@test_channel", new("<Album>", ImagePath: paths[0], AdditionalImagePaths: paths[1..]), CancellationToken.None);
        Check(result.State == DeliveryState.Sent && result.AllMediaMessageIds.SequenceEqual(new long[] { 100, 101, 102 }), "Album IDs lost");
        Check(result.EditMessageId == 100 && result.Kind == "caption" && handler.Calls == 1, "Wrong album edit target");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("confirmed text is on disk before album request and survives a lost response", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 2);
        var store = new Store(folder); await store.InitializeAsync();
        var handler = new ScriptedHandler((_, _) => Task.FromResult(Message(150)), async (_, _) =>
        {
            var checkpoint = (await store.HistoryAsync()).Single();
            Check(checkpoint.Delivery.State == DeliveryState.Sending && checkpoint.Delivery.EditMessageId == 150, "Text was not durably checkpointed");
            throw new HttpRequestException("response lost");
        });
        using var http = new HttpClient(handler);
        var draft = new Draft(Text: new string('a', 1100), ImagePath: paths[0], AdditionalImagePaths: paths[1..]);
        await new Workflow(store).SendAsync(new TelegramClient(http, token), "123", new(false, "@test_channel"), draft, CancellationToken.None);
        var reopened = new Store(folder); await reopened.InitializeAsync();
        var saved = (await reopened.HistoryAsync()).Single();
        Check(saved.Delivery.State == DeliveryState.Unknown && saved.Delivery.EditMessageId == 150, "Confirmed text lost on failure/restart");
        Check(handler.Calls == 2 && saved.Draft.SameContent(draft), "Unexpected retry or album order changed");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("album with long text edits the separate message and persists all media IDs", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 2);
        var store = new Store(folder); await store.InitializeAsync();
        var handler = new ScriptedHandler((_, _) => Task.FromResult(Message(200)), async (request, ct) =>
        {
            var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
            using var json = JsonDocument.Parse(await parts["media"].ReadAsStringAsync(ct));
            Check(json.RootElement.EnumerateArray().All(item => !item.TryGetProperty("caption", out _)), "Long text duplicated into album captions");
            return Album(201, 202);
        }, async (request, ct) =>
        {
            var body = WebUtility.UrlDecode(await request.Content!.ReadAsStringAsync(ct));
            Check(request.RequestUri!.AbsolutePath.EndsWith("/editMessageText") && body.Contains("message_id=200"), "Editing targeted a photo");
            return Message(200);
        });
        using var http = new HttpClient(handler); var client = new TelegramClient(http, token); var workflow = new Workflow(store);
        var sent = await workflow.SendAsync(client, "123", new(false, "@test_channel"), new(Text: new string('a', 1100), ImagePath: paths[0], AdditionalImagePaths: paths[1..]), CancellationToken.None);
        Check(sent.Delivery.EditMessageId == 200 && sent.Delivery.AllMediaMessageIds.SequenceEqual(new long[] { 201, 202 }), "Wrong message identities");
        var updated = await workflow.EditAsync(client, sent, "Edited", CancellationToken.None);
        Check(updated.Result.Confirmed && (await store.HistoryAsync()).Single().Delivery.AllMediaMessageIds.SequenceEqual(new long[] { 201, 202 }), "Edit lost album IDs");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("an incomplete album confirmation is unknown and is not retried", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 2);
        var handler = new ScriptedHandler((_, _) => Task.FromResult(Album(300)));
        using var http = new HttpClient(handler);
        var result = await new TelegramClient(http, token).SendAsync("@test_channel", new("Album", ImagePath: paths[0], AdditionalImagePaths: paths[1..]), CancellationToken.None);
        Check(result.State == DeliveryState.Unknown && handler.Calls == 1 && result.AllMediaMessageIds.SequenceEqual(new long[] { 300 }), "Incomplete album was treated as confirmed/retried or returned ID lost");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("invalid image counts and duplicates fail before network", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 11);
        var handler = new ScriptedHandler(); using var http = new HttpClient(handler);
        foreach (var extra in new[] { paths[1..], new[] { paths[0] } })
        {
            var rejected = false;
            try { await new TelegramClient(http, token).SendAsync("@test_channel", new("Album", ImagePath: paths[0], AdditionalImagePaths: extra), CancellationToken.None); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && handler.Calls == 0, "Invalid album reached network");
        }
    }
    finally { Directory.Delete(folder, true); }
});
await Run("old single-image documents load and new album order survives restart", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var legacy = JsonSerializer.Deserialize<Draft>("""{"Title":"Old","Text":"Body","ImagePath":"old.png"}""")!;
        Check(legacy.Images.SequenceEqual(new[] { "old.png" }), "Legacy draft broken");
        var delivery = JsonSerializer.Deserialize<Delivery>("""{"State":1,"ChatId":"-100777","MediaMessageId":7}""")!;
        Check(delivery.AllMediaMessageIds.SequenceEqual(new long[] { 7 }), "Legacy media ID lost");
        var paths = await MakeImages(folder, 3);
        var draft = new Draft("Ordered", ImagePath: paths[2], AdditionalImagePaths: new[] { paths[0], paths[1] });
        var store = new Store(folder); await store.InitializeAsync(); await store.SaveDocumentAsync("draft", draft);
        var reopened = new Store(folder); await reopened.InitializeAsync();
        Check((await reopened.ReadDocumentAsync<Draft>("draft"))!.SameContent(draft), "Album order not retained");
        Check(!draft.SameContent(draft with { AdditionalImagePaths = new[] { paths[1], paths[0] } }), "Order ignored by duplicate-send guard");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("failed checkpoint stops before the next Telegram request", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 2);
        var handler = new ScriptedHandler((_, _) => Task.FromResult(Message(400)));
        using var http = new HttpClient(handler); var stopped = false;
        try
        {
            await new TelegramClient(http, token).SendAsync("@test_channel", new(Text: new string('a', 1100), ImagePath: paths[0], AdditionalImagePaths: paths[1..]), CancellationToken.None,
                _ => throw new ApplicationException("storage unavailable"));
        }
        catch (ApplicationException) { stopped = true; }
        Check(stopped && handler.Calls == 1, "Network continued after failed checkpoint");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("interrupted checkpoint retains separate text identity on recovery", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var publication = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, new("Album"), false, "123",
            new(DeliveryState.Sending, "-100777", 500, Kind: "text"), "Album");
        await store.SavePublicationAsync(publication);
        var reopened = new Store(folder); await reopened.InitializeAsync();
        var delivery = (await reopened.HistoryAsync()).Single().Delivery;
        Check(delivery.State == DeliveryState.Unknown && delivery.EditMessageId == 500, "Recovery dropped checkpoint identity");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("cancellation after confirmed text stops before album and keeps editable identity", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 2);
        var handler = new ScriptedHandler((_, _) => Task.FromResult(Message(600)));
        using var http = new HttpClient(handler); using var cancellation = new CancellationTokenSource();
        var result = await new TelegramClient(http, token).SendAsync("@test_channel",
            new(Text: new string('a', 1100), ImagePath: paths[0], AdditionalImagePaths: paths[1..]), cancellation.Token,
            _ => { cancellation.Cancel(); return Task.CompletedTask; });
        Check(result.State == DeliveryState.Partial && result.EditMessageId == 600 && handler.Calls == 1, "Cancellation lost text or uploaded album");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("queue snapshots media and destination independently of the current draft/settings", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 2); var store = new Store(folder); await store.InitializeAsync();
        var draft = new Draft("Scheduled", "Body", paths[1], [paths[0]]);
        var job = await new QueuePlanner(store).AddAsync(draft, new(false, "@original_channel"), "123", DateTimeOffset.UtcNow.AddHours(1));
        await File.WriteAllTextAsync(paths[1], "changed"); File.Delete(paths[0]);
        await store.SaveDocumentAsync("options", new AppOptions(false, "@different_channel"));
        var restored = (await new Store(folder).QueueAsync()).Single();
        Check(restored.Draft.Images.All(File.Exists) && await File.ReadAllTextAsync(restored.Draft.Images[0]) == "image 1", "Queued media changed with originals");
        Check(restored.Options.Chat == "@original_channel" && restored.BotId == "123" && restored.Draft.Title == "Scheduled", "Destination snapshot changed");
        Check(job.Id == restored.Id && restored.Due.Offset == TimeSpan.Zero, "Queue identity/time changed");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("atomic claiming allows only one owner and never claims a future job", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new("Due"), new(), "demo", now);
        var future = await new QueuePlanner(store).AddAsync(new("Future"), new(), "demo", now.AddHours(1));
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => new Store(folder).ClaimDueAsync(now))));
        Check(claims.Count(value => value?.Id == job.Id) == 1 && claims.Count(value => value is not null) == 1, "Job claimed twice or too early");
        Check((await store.QueueAsync()).Single(value => value.Id == future.Id).State == QueueState.Pending, "Future job changed state");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("paused and cancelled jobs do not run; terminal jobs cannot be resumed", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var planner = new QueuePlanner(store);
        var paused = await planner.AddAsync(new("Pause"), new(), "demo", now);
        var cancelled = await planner.AddAsync(new("Cancel"), new(), "demo", now);
        Check(await store.ChangeQueueAsync(paused.Id, QueueState.Paused), "Pause failed");
        Check(await store.ChangeQueueAsync(cancelled.Id, QueueState.Cancelled), "Cancel failed");
        Check(await store.ClaimDueAsync(now) is null, "Paused/cancelled job was claimed");
        Check(!await store.ChangeQueueAsync(cancelled.Id, QueueState.Pending), "Cancelled job could be silently retried");
        Check(await store.ChangeQueueAsync(paused.Id, QueueState.Pending, now.AddMinutes(5)), "Resume failed");
        Check(await store.ClaimDueAsync(now) is null, "Resumed job ignored new time");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("queue runner executes once and links the result to publication history", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new("Queue demo"), new(), "demo", now);
        var runner = new QueueRunner(store); var calls = 0;
        Task<IPublisher> Client(ScheduledPost _) { calls++; return Task.FromResult<IPublisher>(new DemoTelegram()); }
        Check(!await runner.RunNextAsync(now.AddSeconds(-1), Client, CancellationToken.None) && calls == 0, "Job ran early");
        Check(await runner.RunNextAsync(now, Client, CancellationToken.None), "Due job did not run");
        Check(!await runner.RunNextAsync(now.AddSeconds(1), Client, CancellationToken.None) && calls == 1, "Job repeated");
        var publication = (await store.HistoryAsync()).Single();
        Check(publication.Id == job.Id && publication.QueueId == job.Id && publication.Delivery.State == DeliveryState.Sent, "Queue/history link lost");
        Check((await store.QueueAsync()).Single().State == QueueState.Completed, "Queue completion not stored");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("opening the window does not recover an active worker publication", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new("Active"), new(), "demo", now);
        await store.ClaimDueAsync(now);
        var publication = new Publication(job.Id, now, job.Draft, true, "demo", new(DeliveryState.Sending, "demo", 700), "Active", QueueId: job.Id);
        await store.SavePublicationAsync(publication);
        await new Store(folder).InitializeAsync();
        Check((await store.PublicationAsync(job.Id))!.Delivery.State == DeliveryState.Sending, "Window modified active worker publication");
        await store.RecoverQueueAsync();
        Check((await store.PublicationAsync(job.Id))!.Delivery is { State: DeliveryState.Unknown, EditMessageId: 700 }, "Worker recovery lost confirmed identity");
        Check((await store.QueueAsync()).Single().State == QueueState.Unknown && await store.ClaimDueAsync(now) is null, "Interrupted queue was retried");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("recovery recognizes confirmed sends even if queue completion was interrupted", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new("Confirmed"), new(), "demo", now);
        await store.ClaimDueAsync(now);
        await new Workflow(store).SendAsync(new DemoTelegram(), "demo", new(), job.Draft, CancellationToken.None, job.Id);
        await store.RecoverQueueAsync();
        Check((await store.QueueAsync()).Single().State == QueueState.Completed && (await store.HistoryAsync()).Count == 1, "Confirmed send not recovered");
        Check(await store.ClaimDueAsync(now) is null, "Confirmed send retried");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("interruption after claim without a publication is never silently retried", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        await new QueuePlanner(store).AddAsync(new("Claimed"), new(), "demo", now); await store.ClaimDueAsync(now);
        await store.RecoverQueueAsync();
        Check((await store.QueueAsync()).Single().State == QueueState.Unknown && await store.ClaimDueAsync(now) is null, "Claim-only interruption retried");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("long overdue jobs pause before any client/network creation", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        await new QueuePlanner(store).AddAsync(new("Missed"), new(), "demo", now.AddHours(-1));
        await new QueueRunner(store).RunNextAsync(now, _ => throw new Exception("Client must not be created"), CancellationToken.None);
        Check((await store.QueueAsync()).Single().State == QueueState.Paused && (await store.HistoryAsync()).Count == 0, "Overdue job did not pause");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("changed bot or enabled demo pauses a real job before sending", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        await new QueuePlanner(store).AddAsync(new("Real"), new(false, "@saved_target"), "123", now);
        await new QueueRunner(store).RunNextAsync(now, _ => throw new QueuePausedException("Different bot"), CancellationToken.None);
        Check((await store.QueueAsync()).Single().State == QueueState.Paused && (await store.HistoryAsync()).Count == 0, "Preflight pause failed");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("an unknown queued send remains unknown across restart without a retry", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var handler = new ScriptedHandler((_, _) => throw new HttpRequestException()); using var http = new HttpClient(handler);
        await new QueuePlanner(store).AddAsync(new("Uncertain"), new(false, "@saved_target"), "123", now);
        await new QueueRunner(store).RunNextAsync(now, _ => Task.FromResult<IPublisher>(new TelegramClient(http, token)), CancellationToken.None);
        await new Store(folder).InitializeAsync(); await store.RecoverQueueAsync();
        Check((await store.QueueAsync()).Single().State == QueueState.Unknown && handler.Calls == 1, "Unknown queued send retried");
        Check(await store.ClaimDueAsync(now) is null && (await store.HistoryAsync()).Single().Delivery.State == DeliveryState.Unknown, "Unknown result lost");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("invalid queued media is refused before constructing a client", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync(); var now = DateTimeOffset.UtcNow;
        var paths = await MakeImages(folder, 1);
        var job = await new QueuePlanner(store).AddAsync(new("Missing", ImagePath: paths[0]), new(), "demo", now);
        File.Delete(job.Draft.Images[0]);
        await new QueueRunner(store).RunNextAsync(now, _ => throw new Exception("Unexpected client creation"), CancellationToken.None);
        Check((await store.QueueAsync()).Single().State == QueueState.Refused, "Missing queued media not refused");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("schedule converts local time to UTC and rejects invalid or ambiguous clock times", () =>
{
    var zone = TimeZoneInfo.CreateCustomTimeZone("test+10", TimeSpan.FromHours(10), "test", "test");
    var due = ScheduleTime.FromLocal(new DateTime(2026, 11, 11), "12:30", zone);
    Check(due == new DateTimeOffset(2026, 11, 11, 2, 30, 0, TimeSpan.Zero), "Local timezone ignored");
    var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2020, 1, 1), new DateTime(2040, 12, 31), TimeSpan.FromHours(1),
        TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
        TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday));
    var dst = TimeZoneInfo.CreateCustomTimeZone("test-dst", TimeSpan.FromHours(-5), "dst", "std", "summer", [rule]);
    foreach (var (date, time) in new[] { (new DateTime(2026, 11, 11), "24:00"), (new DateTime(2026, 3, 8), "02:30"), (new DateTime(2026, 11, 1), "01:30") })
    {
        var rejected = false; try { ScheduleTime.FromLocal(date, time, dst); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "Invalid/ambiguous local time accepted");
    }
    return Task.CompletedTask;
});
await ImportChecks.RunAsync(Run);
await MigrationChecks.RunAsync(Run);
await DestinationChecks.RunAsync(Run);
await DiscordChecks.RunAsync(Run);
await BlueskyChecks.RunAsync(Run);
await BatchChecks.RunAsync(Run);
await TextChecks.RunAsync(Run);
await UpdateChecks.RunAsync(Run);
Console.WriteLine($"Checks completed; failures: {failures}");
return failures == 0 ? 0 : 1;

static HttpResponseMessage Album(params long[] ids) => new(HttpStatusCode.OK)
{
    Content = new StringContent(JsonSerializer.Serialize(new { ok = true, result = ids.Select(id => new { message_id = id, chat = new { id = -100777L, username = "test_channel" } }) }))
};
static async Task<string[]> MakeImages(string folder, int count)
{
    var paths = Enumerable.Range(0, count).Select(index => Path.Combine(folder, index + ".png")).ToArray();
    for (var index = 0; index < count; index++) await File.WriteAllTextAsync(paths[index], "image " + index);
    return paths;
}

sealed class ScriptedHandler(params Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] responses) : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _responses = new(responses);
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        if (_responses.Count == 0) throw new Exception("Unexpected network request");
        return _responses.Dequeue()(request, cancellationToken);
    }
}
