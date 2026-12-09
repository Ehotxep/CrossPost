using System.Net;
using CrossPost.Core;
using Microsoft.Data.Sqlite;

internal static class VkChecks
{
    private const string Token = "vk1.a.isolated-test-token";
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static Task<HttpResponseMessage> User(HttpRequestMessage _, CancellationToken ct) =>
        Task.FromResult(Json("""{"response":[{"id":123}]}"""));

    private static Task<HttpResponseMessage> Group(HttpRequestMessage _, CancellationToken ct) =>
        Task.FromResult(Json("""{"response":{"groups":[{"id":42,"is_admin":1}]}}"""));

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("VK queue uploads photos without sending the token to the upload host and posts once", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-vk-");
            try
            {
                var image = Path.Combine(folder.FullName, "photo.png");
                await File.WriteAllTextAsync(image, "test file");
                var store = new Store(folder.FullName);
                await store.InitializeAsync();
                var now = DateTimeOffset.UtcNow;
                var job = await new QueuePlanner(store).AddAsync(new("Title", "Body", image),
                    new(false, "42", "vk", DestinationId: "vk-fixture"), "123", now);
                var handler = new ScriptedHandler(User, Group, (request, _) =>
                {
                    Check(request.RequestUri?.AbsolutePath == "/method/photos.getWallUploadServer", "Unexpected upload discovery request");
                    return Task.FromResult(Json("""{"response":{"upload_url":"https://pu.vk.com/upload"}}"""));
                }, async (request, ct) =>
                {
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    Check(request.RequestUri == new Uri("https://pu.vk.com/upload") && !body.Contains(Token) &&
                        request.Headers.Authorization is null && body.Contains("test file"), "Wrong photo upload destination or token exposure");
                    return Json("""{"photo":"[fixture]","server":22,"hash":"upload-hash"}""");
                }, async (request, ct) =>
                {
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    Check(request.RequestUri?.AbsolutePath == "/method/photos.saveWallPhoto" &&
                        body.Contains("group_id=42") && body.Contains("access_token=" + Token), "Photo save is misrouted");
                    return Json("""{"response":[{"owner_id":-42,"id":717}]}""");
                }, async (request, ct) =>
                {
                    var body = await request.Content!.ReadAsStringAsync(ct);
                    var pending = await store.PublicationAsync(job.Id);
                    Check(pending?.Delivery.State == DeliveryState.Sending && request.RequestUri?.AbsolutePath == "/method/wall.post" &&
                        body.Contains("owner_id=-42") && body.Contains("from_group=1") && body.Contains("attachments=photo-42_717") &&
                        body.Contains("message=Title%0A%0ABody"), "VK post was not checkpointed or lost its payload");
                    return Json("""{"response":{"post_id":818}}""");
                });
                using var http = new HttpClient(handler);
                var runner = new QueueRunner(store);
                Task<IPublisher> Client(ScheduledPost row) => Task.FromResult<IPublisher>(new VkClient(http, Token, row.Options.Chat, row.BotId));
                Check(await runner.RunNextAsync(now, Client, CancellationToken.None) &&
                    !await runner.RunNextAsync(now, Client, CancellationToken.None), "The queue did not complete or tried again");
                var result = await store.PublicationAsync(job.Id);
                Check(handler.Calls == 6 && result?.Delivery is { State: DeliveryState.Sent, Link: "https://vk.com/wall-42_818" } &&
                    (await store.LibraryAsync()).Posts.Single().Platform == "vk" &&
                    (await store.PublicationEventsAsync(job.Id)).Count == 2, "VK confirmation was not saved in history and journal");
                var sourcePath = Path.Combine(folder.FullName, "python.db");
                using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Pooling = false }.ToString()))
                {
                    await db.OpenAsync();
                    using var command = db.CreateCommand();
                    command.CommandText = """
                        CREATE TABLE ext_posts(key TEXT PRIMARY KEY, platform TEXT, date INTEGER, text TEXT, link TEXT, views INTEGER, likes INTEGER,
                          reposts INTEGER, replies INTEGER, updated_at INTEGER);
                        INSERT INTO ext_posts VALUES('vk:-42_818','vk',1793491200,'VK','https://vk.com/wall-42_818',100,3,1,2,1793664000);
                        """;
                    await command.ExecuteNonQueryAsync();
                }
                await new LegacyImporter(store).ImportAsync(sourcePath);
                var library = await store.LibraryAsync();
                Check(library.Posts.Single().Target == "-42" && Library.Latest(library, job.Id)?.Values.Views == 100,
                    "Native VK post and imported history did not share one identity");
            }
            finally { folder.Delete(true); }
        });

        await run("VK does not upload to a foreign host or post under an unexpected account", async () =>
        {
            var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".png");
            try
            {
                await File.WriteAllTextAsync(file, "image");
                var handler = new ScriptedHandler(User, Group, (_, _) => Task.FromResult(Json(
                    """{"response":{"upload_url":"https://pu.vk.com.example.test/upload"}}""")));
                using var http = new HttpClient(handler);
                var client = new VkClient(http, Token, "42", "123");
                var refused = await client.SendAsync("42", new("Title", ImagePath: file), CancellationToken.None);
                Check(refused.State == DeliveryState.Refused && handler.Calls == 3, "Unexpected upload host was contacted");

                var other = new ScriptedHandler(User);
                using var otherHttp = new HttpClient(other);
                var switched = await new VkClient(otherHttp, Token, "42", "999").SendAsync("42", new("Title"), CancellationToken.None);
                Check(switched.State == DeliveryState.Refused && other.Calls == 1, "Wrong account reached group or post API");
            }
            finally { File.Delete(file); }
        });

        await run("VK treats a lost post response as unknown and keeps a definite API refusal separate", async () =>
        {
            foreach (var lost in new[] { true, false })
            {
                var handler = new ScriptedHandler(User, Group, (_, _) => lost ? throw new HttpRequestException(Token) :
                    Task.FromResult(Json("""{"error":{"error_code":214,"error_msg":"Sensitive response"}}""")));
                using var http = new HttpClient(handler);
                var delivery = await new VkClient(http, Token, "42", "123")
                    .SendAsync("42", new("Title"), CancellationToken.None);
                Check(delivery.State == (lost ? DeliveryState.Unknown : DeliveryState.Refused) &&
                    handler.Calls == 3 && !delivery.Error.Contains(Token) && !delivery.Error.Contains("Sensitive response"),
                    "VK lost/refused outcome was retried, misclassified or exposed credentials");
            }
        });
    }
}
