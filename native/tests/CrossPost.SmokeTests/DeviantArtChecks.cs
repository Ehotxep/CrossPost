using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using CrossPost.Core;

internal static class DeviantArtChecks
{
    private const string UserId = "01234567-0123-0123-0123-0123456789ab";
    private const string FirstWork = "11111111-1111-1111-1111-111111111111";
    private const string SecondWork = "22222222-2222-2222-2222-222222222222";
    private const string FirstLink = "https://www.deviantart.com/example/art/First-123";
    private const string AccessToken = "fixture-access";
    private static DeviantArtSession Session => new("123", "fixture-secret", AccessToken, "fixture-refresh", DateTimeOffset.UtcNow.AddHours(1), UserId, "example");

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    private static Task<HttpResponseMessage> User(HttpRequestMessage request, CancellationToken ct)
    {
        Check(request.RequestUri?.AbsolutePath.EndsWith("/user/whoami", StringComparison.Ordinal) == true &&
            request.Headers.Authorization?.Parameter == AccessToken && request.Method == HttpMethod.Get, "Account verification request is incorrect");
        return Task.FromResult(Json($$"""{"userid":"{{UserId}}","username":"example"}"""));
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("DeviantArt verifies OAuth state, exchanges the matching PKCE code and rotates refresh credentials", async () =>
        {
            var login = new DeviantArtLogin("123");
            var query = HttpUtility.ParseQueryString(login.AuthorizationUrl.Query);
            var handler = new ScriptedHandler(async (request, ct) =>
            {
                var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(fields["code_verifier"]!)))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                Check(request.RequestUri == new Uri("https://www.deviantart.com/oauth2/token") &&
                    fields["grant_type"] == "authorization_code" && fields["client_secret"] == "fixture-secret" &&
                    fields["code"] == "fixture-code" && challenge == query["code_challenge"], "OAuth exchange did not bind PKCE");
                return Json("""{"access_token":"fixture-access","refresh_token":"fixture-refresh","expires_in":3600}""");
            }, User, async (request, ct) =>
            {
                var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                Check(fields["grant_type"] == "refresh_token" && fields["refresh_token"] == "fixture-refresh", "Refresh did not use the current credential");
                return Json("""{"access_token":"rotated-access","refresh_token":"rotated-refresh","expires_in":3600}""");
            });
            using var http = new HttpClient(handler);
            var rejected = false;
            try { await login.CompleteAsync(http, "123", "fixture-secret", DeviantArtLogin.Redirect + "?state=old&code=fixture-code", CancellationToken.None); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected && handler.Calls == 0 && login.AuthorizationUrl.Host == "www.deviantart.com" &&
                query["code_challenge_method"] == "S256" && !login.AuthorizationUrl.Query.Contains("fixture-secret"), "Mismatched OAuth state reached the network");
            var session = await login.CompleteAsync(http, "123", "fixture-secret", DeviantArtLogin.Redirect + "?state=" + query["state"] + "&code=fixture-code", CancellationToken.None);
            var renewed = await new DeviantArtClient(http, session with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }).RefreshAsync(CancellationToken.None);
            Check(renewed is { UserId: UserId, AccessToken: "rotated-access", RefreshToken: "rotated-refresh" } && handler.Calls == 3 &&
                !renewed.ToString().Contains("fixture-secret"), "OAuth identity or rotated credentials were lost");
        });

        await run("DeviantArt reads gallery folders across pages without publishing", async () =>
        {
            var handler = new ScriptedHandler(User, (request, _) =>
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.EndsWith("/gallery/folders", StringComparison.Ordinal) == true &&
                    request.RequestUri.Query.Contains("offset=0"), "Gallery request did not start with a read");
                return Task.FromResult(Json($$"""{"results":[{"folderid":"{{FirstWork}}","name":"First"}],"has_more":true,"next_offset":50}"""));
            }, (request, _) =>
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri?.Query.Contains("offset=50") == true, "Gallery request did not advance");
                return Task.FromResult(Json($$"""{"results":[{"folderid":"{{SecondWork}}","name":"Second"}],"has_more":false}"""));
            });
            using var http = new HttpClient(handler);
            var folders = await new DeviantArtClient(http, Session).GalleriesAsync(CancellationToken.None);
            Check(folders.Select(folder => folder.Id).SequenceEqual([FirstWork, SecondWork]) && handler.Calls == 3, "Gallery list was incomplete");
        });

        await run("DeviantArt queue preserves each confirmed work and never repeats an uncertain publish", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-da-");
            try
            {
                var files = new[] { Path.Combine(folder.FullName, "first.png"), Path.Combine(folder.FullName, "second.gif") };
                await File.WriteAllTextAsync(files[0], Path.GetFileName(files[0]));
                var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
                await File.WriteAllBytesAsync(files[1], gif);
                foreach (var loseSecond in new[] { false, true })
                {
                    var store = new Store(Path.Combine(folder.FullName, loseSecond ? "lost" : "complete"));
                    await store.InitializeAsync();
                    var draft = new Draft("Title", "Body #art", files[0], [files[1]], ContentLabel: "erotic");
                    var options = new AppOptions(false, UserId, "deviantart", DestinationId: "fixture", DeviantArtAiGenerated: false, DeviantArtGalleryId: SecondWork);
                    var now = DateTimeOffset.UtcNow;
                    var job = await new QueuePlanner(store).AddAsync(draft, options, UserId, now);
                    Task<HttpResponseMessage> Upload(HttpRequestMessage request, CancellationToken ct) =>
                        Task.FromResult(Json("""{"itemid":1234}"""));
                    var handler = new ScriptedHandler(User, Upload, async (request, ct) =>
                    {
                        var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                        Check(request.RequestUri?.AbsolutePath.EndsWith("/stash/publish", StringComparison.Ordinal) == true &&
                            fields["itemid"] == "1234" && fields["is_mature"] == "true" && fields["mature_level"] == "moderate" &&
                            fields["is_ai_generated"] == "false" && fields["noai"] == "true" && fields["tags[]"] == "art" && fields["galleryids[]"] == SecondWork, "Publish metadata was lost");
                        return Json($$"""{"deviationid":"{{FirstWork}}","url":"{{FirstLink}}"}""");
                    }, async (request, ct) =>
                    {
                        var first = await store.PublicationAsync(job.Id);
                        var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                        var file = parts["file"];
                        Check(request.RequestUri?.AbsolutePath.EndsWith("/stash/submit", StringComparison.Ordinal) == true &&
                            first?.Delivery.PublishedItems?.Single().Id == FirstWork &&
                            await parts["title"].ReadAsStringAsync(ct) == "Title (2/2)" && file.Headers.ContentType?.MediaType == "image/gif" &&
                            (await file.ReadAsByteArrayAsync(ct)).SequenceEqual(gif), "The first work or second GIF was not preserved");
                        return Json("""{"itemid":"5678"}""");
                    }, async (_, _) =>
                    {
                        var pending = await store.PublicationAsync(job.Id);
                        Check(pending?.Delivery is { State: DeliveryState.Sending, PublishedItems.Length: 1 },
                            "No checkpoint before the second publish");
                        if (loseSecond) throw new HttpRequestException(AccessToken);
                        return Json($$"""{"deviationid":"{{SecondWork}}","url":"https://www.deviantart.com/example/art/Second-124"}""");
                    });
                    using var http = new HttpClient(handler);
                    Task<IPublisher> Client(ScheduledPost queued) => Task.FromResult<IPublisher>(
                        new DeviantArtClient(http, Session, queued.Options.DeviantArtAiGenerated, queued.Options.DeviantArtNoAi, queued.Options.DeviantArtGalleryId));
                    var runner = new QueueRunner(store);
                    Check(await runner.RunNextAsync(now, Client, CancellationToken.None) && handler.Calls == 5,
                        "Queue did not publish the series");
                    var reopened = new Store(store.Folder);
                    await reopened.InitializeAsync();
                    await reopened.RecoverQueueAsync();
                    var post = await reopened.PublicationAsync(job.Id);
                    Check(post?.Delivery.State == (loseSecond ? DeliveryState.Unknown : DeliveryState.Sent) &&
                        post.Delivery.PublishedItems?.Length == (loseSecond ? 1 : 2) && post.Delivery.Link == FirstLink &&
                        !post.Delivery.Error.Contains(AccessToken) && !Store.CanRetryUnknownAfterVerification(post) &&
                        (await reopened.LibraryAsync()).Posts.Single().ExternalIds.Contains(FirstWork) &&
                        !await new QueueRunner(reopened).RunNextAsync(now, Client, CancellationToken.None) && handler.Calls == 5,
                        "Confirmed links were lost or uncertain work could be duplicated");
                }
            }
            finally { folder.Delete(true); }
        });
    }
}
