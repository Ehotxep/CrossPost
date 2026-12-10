using System.Net;
using CrossPost.Core;

internal static class TelegramVideoChecks
{
    private const string Token = "123:abcdefghijklmnopqrstuvwxyzAB";
    private static byte[] Container => [0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
        (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0, (byte)'m', (byte)'p', (byte)'4', (byte)'2'];

    private static HttpResponseMessage Message(long id) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
        {
            ok = true, result = new { message_id = id, message_thread_id = 17, chat = new { id = -10042 } }
        }))
    };

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("Telegram MP4 preserves media and topic and checkpoints long text before an unknown upload", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-mp4-");
            try
            {
                var path = Path.Combine(folder.FullName, "original.MP4");
                foreach (var loseResponse in new[] { false, true })
                {
                    await File.WriteAllBytesAsync(path, Container);
                    var draft = new Draft(Text: loseResponse ? new string('x', 1025) : "Caption <test>", ImagePath: path, ContentLabel: "erotic");
                    var options = new AppOptions(false, "-10042", Spoiler: true, TelegramTopicId: 17);
                    Check(PublicationPreview.Build(draft, options) is { Error: null, ImageCount: 1 } preview &&
                        preview.Media.Contains("Видео MP4") && PublicationPreview.Build(draft, new(Platform: "deviantart")).Error is not null,
                        "MP4 preview accepted an unsupported destination or lost its format");
                    var store = new Store(Path.Combine(folder.FullName, loseResponse ? "lost" : "success"));
                    await store.InitializeAsync();
                    var now = DateTimeOffset.UtcNow;
                    var job = await new QueuePlanner(store).AddAsync(draft, options, "123", now);
                    await File.WriteAllTextAsync(path, "modified source");
                    async Task<HttpResponseMessage> Upload(HttpRequestMessage request, CancellationToken ct)
                    {
                        var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                        Check(request.RequestUri?.AbsolutePath.EndsWith("/sendVideo", StringComparison.Ordinal) == true &&
                            !parts.ContainsKey("photo") && parts["video"].Headers.ContentType?.MediaType == "video/mp4" &&
                            parts["video"].Headers.ContentDisposition?.FileName?.Trim('"') == "original.MP4" &&
                            (await parts["video"].ReadAsByteArrayAsync(ct)).SequenceEqual(Container) &&
                            await parts["message_thread_id"].ReadAsStringAsync(ct) == "17" &&
                            await parts["has_spoiler"].ReadAsStringAsync(ct) == "true", "Telegram upload lost the original MP4 or topic");
                        if (loseResponse)
                        {
                            var saved = await store.PublicationAsync(job.Id);
                            Check(saved?.Delivery is { EditMessageId: 61, State: DeliveryState.Sending } &&
                                !parts.ContainsKey("caption"), "Long text was not checkpointed independently");
                            throw new TaskCanceledException();
                        }
                        Check(await parts["caption"].ReadAsStringAsync(ct) == "Caption &lt;test&gt;", "Short caption was not attached to video");
                        return Message(62);
                    }
                    var handler = loseResponse
                        ? new ScriptedHandler((request, _) =>
                        {
                            Check(request.RequestUri?.AbsolutePath.EndsWith("/sendMessage", StringComparison.Ordinal) == true, "Expected text first");
                            return Task.FromResult(Message(61));
                        }, Upload)
                        : new ScriptedHandler(Upload);
                    using var http = new HttpClient(handler);
                    var runner = new QueueRunner(store);
                    Task<IPublisher> Client(ScheduledPost row) => Task.FromResult<IPublisher>(
                        new TelegramClient(http, Token, row.Options.TelegramTopicId, spoilerNsfw: row.Options.Spoiler));
                    Check(await runner.RunNextAsync(now, Client, CancellationToken.None), "Telegram queue did not run video");
                    var reopened = new Store(store.Folder);
                    await reopened.InitializeAsync();
                    await reopened.RecoverQueueAsync();
                    var saved = await reopened.PublicationAsync(job.Id);
                    Check((loseResponse
                            ? saved?.Delivery is { State: DeliveryState.Unknown, EditMessageId: 61, MediaMessageId: null }
                            : saved?.Delivery is { State: DeliveryState.Sent, EditMessageId: 62, MediaMessageId: 62, Kind: "caption" }) &&
                        !await new QueueRunner(reopened).RunNextAsync(now, Client, CancellationToken.None) &&
                        handler.Calls == (loseResponse ? 2 : 1), "Video outcome or message ID was lost after restart");
                }
                var invalid = new Draft(ImagePath: path);
                Check(PublicationPreview.Build(invalid, new()).Error?.Contains("заголовка MP4") == true,
                    "A renamed file was accepted as MP4");
                var mixed = new Draft(ImagePath: path, AdditionalImagePaths: ["second.png"]);
                Check(PublicationPreview.Build(mixed, new()).Error?.Contains("один файл") == true, "A mixed photo/video draft was accepted");
            }
            finally { folder.Delete(true); }
        });
    }
}
