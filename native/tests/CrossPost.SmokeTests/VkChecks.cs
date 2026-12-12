using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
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
        await run("VK checks wall text and attachments before editing and does not repeat uncertain edits", async () =>
        {
            var delivery = new Delivery(DeliveryState.Sent, "42", Kind: "vk", RemoteMessageId: "wall-42_9", AttachmentIds: ["photo-42_5"]);
            var post = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, new("", "old", "a.png"), false, "123", delivery, "old", Platform: "vk");
            foreach (var mode in new[] { "ok", "changed", "missing", "timeout" })
            {
                var sent = false;
                var handler = new ScriptedHandler(User, Group, (request, _) =>
                {
                    Check(request.RequestUri!.AbsolutePath == "/method/wall.getById", "Missing readback");
                    return Task.FromResult(Json("""{"response":{"items":[{"owner_id":-42,"id":9,"text":"old","attachments":[{"type":"photo","photo":{"owner_id":-42,"id":5}}]}]}}"""
                        .Replace("old", mode == "changed" ? "external" : "old").Replace(":5", mode == "missing" ? ":6" : ":5")));
                }, async (request, ct) =>
                {
                    var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                    sent = request.RequestUri!.AbsolutePath == "/method/wall.edit" && form["owner_id"] == "-42" &&
                        form["post_id"] == "9" && form["message"] == "new" && form["attachments"] == "photo-42_5";
                    if (mode == "timeout") throw new TaskCanceledException();
                    return Json("""{"response":1}""");
                });
                using var http = new HttpClient(handler);
                var result = await new VkClient(http, Token, "42", "123").EditAsync(post, "new", default);
                Check(result.Confirmed == (mode == "ok") && result.Unknown == (mode == "timeout") &&
                    sent == (mode is "ok" or "timeout") && handler.Calls == (sent ? 4 : 3), "VK edit outcome: " + mode);
            }
        });
        await run("VK attaches confirmed group video and skips wall.post when upload confirmation is missing", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-vk-video-");
            try
            {
                var clip = Path.Combine(folder.FullName, "clip.mp4");
                var bytes = Convert.FromHexString("000000146674797069736F6D000000006D703432");
                await File.WriteAllBytesAsync(clip, bytes);
                foreach (var confirmed in new[] { true, false })
                {
                    var handler = new ScriptedHandler(User, Group, async (request, ct) =>
                    {
                        var data = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                        Check(request.RequestUri?.AbsolutePath == "/method/video.save" && data["group_id"] == "42" && data["wallpost"] == "0", "VK reserved video in the wrong group");
                        return Json("""{"response":{"upload_url":"https://pu.vk.com/video","owner_id":-42,"video_id":717}}""");
                    }, async (request, ct) =>
                    {
                        var file = ((MultipartFormDataContent)request.Content!).Single();
                        Check(request.RequestUri?.AbsoluteUri == "https://pu.vk.com/video" && request.Headers.Authorization is null &&
                            file.Headers.ContentDisposition?.Name?.Trim('"') == "video_file" && (await file.ReadAsByteArrayAsync(ct)).SequenceEqual(bytes), "VK received the wrong video upload");
                        return confirmed ? Json("""{"video_id":717}""") : Json("""{"video_id":999}""");
                    }, async (request, ct) =>
                    {
                        var data = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                        Check(request.RequestUri?.AbsolutePath == "/method/wall.post" && data["attachments"] == "video-42_717", "VK wall post used the wrong video reference");
                        return Json("""{"response":{"post_id":818}}""");
                    });
                    using var http = new HttpClient(handler);
                    var sent = await new VkClient(http, Token, "42", "123").SendAsync("42", new("Video", ImagePath: clip), CancellationToken.None);
                    Check(confirmed ? sent is { State: DeliveryState.Sent, Link: "https://vk.com/wall-42_818" } && handler.Calls == 5
                        : sent.State == DeliveryState.Refused && handler.Calls == 4, "Video failure or confirmed wall post was misclassified");
                }
            }
            finally { folder.Delete(true); }
        });
        await run("VK ID validates the callback and rotates credentials for the same account", async () =>
        {
            const string redirect = "https://localhost:8765/callback";
            var login = new VkIdLogin("1234", redirect);
            var auth = HttpUtility.ParseQueryString(login.AuthorizationUrl.Query);
            Check(auth["scope"]?.Split(' ').Contains("video") == true, "VK ID did not request access to video");
            var handler = new ScriptedHandler(async (request, ct) =>
            {
                var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(fields["code_verifier"]!)))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                Check(request.Method == HttpMethod.Post && request.RequestUri == new Uri("https://id.vk.com/oauth2/auth") &&
                    fields["client_id"] == "1234" && fields["device_id"] == "fixture-device" && fields["code"] == "fixture-code" &&
                    fields["redirect_uri"] == redirect && fields["state"] == auth["state"] && challenge == auth["code_challenge"],
                    "VK ID OAuth exchange did not bind the expected code, device and PKCE verifier");
                return Json("""{"access_token":"vk1.a.initial-token","refresh_token":"initial-refresh","user_id":123,"expires_in":3600}""");
            }, async (request, ct) =>
            {
                var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                Check(fields["grant_type"] == "refresh_token" && fields["refresh_token"] == "initial-refresh" &&
                    fields["device_id"] == "fixture-device" && !string.IsNullOrWhiteSpace(fields["state"]), "VK ID refresh lost the saved device or token");
                return Json("""{"access_token":"vk1.a.rotated-token","refresh_token":"rotated-refresh","user_id":123,"expires_in":3600}""");
            }, (_, _) => Task.FromResult(Json("""{"access_token":"vk1.a.wrong-account","user_id":999}""")));
            using var http = new HttpClient(handler);
            var payload = Uri.EscapeDataString(JsonSerializer.Serialize(new { state = auth["state"], code = "fixture-code", device_id = "fixture-device" }));
            var valid = redirect + "?payload=" + payload;
            foreach (var invalid in new[] { redirect + "?code=fixture-code", valid + "&state=old",
                         valid.Replace("localhost", "example.test") })
            {
                var rejected = false;
                try { await login.CompleteAsync(http, "1234", redirect, invalid, CancellationToken.None); }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected && handler.Calls == 0, "Invalid VK ID callback reached the network");
            }
            var session = await login.CompleteAsync(http, "1234", redirect, valid, CancellationToken.None);
            Check(session.UserId == "123" && session.Redirect == redirect && ReferenceEquals(session, await session.RefreshAsync(http, CancellationToken.None)),
                "VK ID session lost its identity or refreshed before expiry");
            var renewed = await (session with { ExpiresAt = DateTimeOffset.UtcNow }).RefreshAsync(http, CancellationToken.None);
            Check(renewed.RefreshToken == "rotated-refresh" && renewed.AccessToken == "vk1.a.rotated-token" && handler.Calls == 2,
                "VK ID did not retain token rotation");
            var switched = false;
            try { await (renewed with { ExpiresAt = DateTimeOffset.UtcNow }).RefreshAsync(http, CancellationToken.None); }
            catch (InvalidOperationException) { switched = true; }
            Check(switched && handler.Calls == 3, "VK ID refresh accepted another account");
        });

        await run("VK falls back to managed groups if group details omit the administrator flag", async () =>
        {
            var handler = new ScriptedHandler(User, (_, _) => Task.FromResult(Json("""{"response":{"groups":[{"id":42}]}}""")),
                async (request, ct) =>
                {
                    var body = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                    Check(request.RequestUri?.AbsolutePath == "/method/groups.get" && body["filter"] == "admin,editor",
                        "VK membership check used the wrong API");
                    return Json("""{"response":{"items":[11,42]}}""");
                });
            using var http = new HttpClient(handler);
            Check(await new VkClient(http, Token, "42", "123").InspectAsync(CancellationToken.None) == "123" && handler.Calls == 3,
                "VK lost the documented fallback for manager permissions");
        });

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
