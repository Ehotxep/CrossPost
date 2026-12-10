using System.Net;
using System.Security.Cryptography;
using System.Text;
using CrossPost.Core;

internal static class FloofgensChecks
{
    private const string Username = "example_artist";
    private const string Key = "fixture-key";
    private const string ConfiguredTags = "female blue_hair artist_(name)";

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void CheckRequest(HttpRequestMessage request, HttpMethod method, string path, string host = "floofgens.net")
    {
        Check(request.RequestUri is { Scheme: "https" } uri && uri.Host == host && uri.AbsolutePath == path &&
            request.Method == method && request.Headers.Authorization is { Scheme: "Basic", Parameter: { } credential } &&
            credential == Convert.ToBase64String(Encoding.UTF8.GetBytes(Username + ":" + Key)) &&
            request.Headers.UserAgent.ToString().StartsWith("CrossPostNative/", StringComparison.Ordinal),
            "Floofgens used the wrong host, method or account");
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        foreach (var (platform, host) in new[] { ("floofgens", "floofgens.net"), ("blep.art", "blep.art"), ("e621", "e621.net") })
        await run($"{platform} freezes original bytes and tags, confirms one timed-out upload by MD5 and links the next post", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-floofgens-");
            try
            {
                var first = Path.Combine(folder.FullName, "first.png");
                var second = Path.Combine(folder.FullName, "second.jpg");
                const string image = "first original";
                await File.WriteAllTextAsync(first, image);
                await File.WriteAllTextAsync(second, "second original");
                var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(image))).ToLowerInvariant();
                var store = new Store(Path.Combine(folder.FullName, "data"));
                await store.InitializeAsync();
                var options = new AppOptions(false, Username, platform, DestinationId: "fixture", BooruTags: ConfiguredTags, BooruUseLinkedSources: true);
                var draft = new Draft("Title", "Description", first, [second], ContentLabel: "erotic", Hashtags: "#green_eyes rating:e blue_hair", BooruImageTags: ["first_only", "second_only"]);
                var now = DateTimeOffset.UtcNow;
                var job = await new QueuePlanner(store).AddAsync(draft, options, Username, now);
                const string sourceLink = "https://bsky.app/profile/example.test/post/123";
                foreach (var (destination, url, state, demo) in new[]
                {
                    ("bluesky", sourceLink + "?tracking=1", DeliveryState.Sent, false),
                    ("vk", "https://vk.com/wall-1_2", DeliveryState.Unknown, false),
                    ("vk", "https://vk.com/wall-1_3", DeliveryState.Sent, true),
                    ("telegram", "https://t.me/c/1234/56", DeliveryState.Sent, false),
                    ("discord", "https://discord.com/channels/1/2/3", DeliveryState.Sent, false),
                    (platform, $"https://{host}/posts/78", DeliveryState.Sent, false)
                })
                {
                    var postId = Guid.NewGuid();
                    await store.SavePublicationAsync(new(postId, now, new("Source"), demo, "source",
                        new(state, "source", Link: url), "Source", Platform: destination, WorkId: job.WorkId));
                }
                var sources = await store.ReadBooruSourcesAsync(job.WorkId!.Value, platform);
                Check(sources.SequenceEqual([sourceLink]), "Linked source collection included an unconfirmed, private, demo or same-site link");
                await File.WriteAllTextAsync(first, "changed");
                var handler = new ScriptedHandler(async (request, ct) =>
                {
                    CheckRequest(request, HttpMethod.Post, "/uploads.json", host);
                    var fields = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                    Check(await fields["upload[tag_string]"].ReadAsStringAsync(ct) == "female blue_hair artist_(name) green_eyes first_only" &&
                        await fields["upload[source]"].ReadAsStringAsync(ct) == sourceLink &&
                        await fields["upload[rating]"].ReadAsStringAsync(ct) == "q" &&
                        await fields["upload[description]"].ReadAsStringAsync(ct) == "Title\n\nDescription" &&
                        fields["upload[file]"].Headers.ContentDisposition?.FileName?.Trim('"') == "first.png" &&
                        await fields["upload[file]"].ReadAsStringAsync(ct) == image && !fields.ContainsKey("upload[parent_id]"),
                        "Floofgens changed payload after queueing");
                    throw new TaskCanceledException("simulated timeout");
                }, (request, _) =>
                {
                    CheckRequest(request, HttpMethod.Get, "/posts.json", host);
                    Check(Uri.UnescapeDataString(request.RequestUri!.Query) == "?tags=md5:" + digest + "&limit=2",
                        "Floofgens searched for a different file");
                    return Task.FromResult(Json($$$"""
                        {"posts":[{"id":99,"file":{"md5":"wrong"},"flags":{"deleted":false}},
                        {"id":123,"file":{"md5":"{{{digest}}}"},"flags":{"deleted":false}}]}
                        """));
                }, async (request, ct) =>
                {
                    CheckRequest(request, HttpMethod.Post, "/uploads.json", host);
                    var pending = await store.PublicationAsync(job.Id);
                    var multipart = (MultipartFormDataContent)request.Content!;
                    var parent = multipart.Single(part => part.Headers.ContentDisposition!.Name!.Trim('"') == "upload[parent_id]");
                    var tags = multipart.Single(part => part.Headers.ContentDisposition!.Name!.Trim('"') == "upload[tag_string]");
                    Check(await tags.ReadAsStringAsync(ct) == "female blue_hair artist_(name) green_eyes second_only" &&
                        pending?.Delivery is { State: DeliveryState.Sending, PublishedItems.Length: 1 } &&
                        pending.Delivery.Link == $"https://{host}/posts/123" &&
                        await parent.ReadAsStringAsync(ct) == "123", "Floofgens did not checkpoint and use the recovered parent");
                    return Json("""{"success":true,"post_id":124}""");
                });
                using var http = new HttpClient(handler);
                var runner = new QueueRunner(store);
                Task<IPublisher> Client(ScheduledPost row) => Task.FromResult<IPublisher>(new BooruClient(http, row.Options.Platform, row.Options.Chat, Key, row.Options.BooruTags, sources));
                Check(await runner.RunNextAsync(now, Client, CancellationToken.None), "Floofgens job did not run");
                var sent = await store.PublicationAsync(job.Id);
                Check(sent?.Delivery is { State: DeliveryState.Sent, PublishedItems: { Length: 2 } items } && handler.Calls == 3 &&
                    items.Select(item => item.Id).SequenceEqual(["123", "124"]) &&
                    (await store.PublicationEventsAsync(job.Id)).Any(evt => evt.Message.Contains("MD5")) &&
                    (await store.LibraryAsync()).Posts.Single(post => post.NativeId == job.Id).ExternalIds.Contains("124"), "Recovered series or its journal was lost");
            }
            finally { folder.Delete(true); }
        });

        await run("Booru tags move with files and undo restores removed tags", () =>
        {
            var draft = new Draft(ImagePath: "first.png", AdditionalImagePaths: ["second.png"], BooruImageTags: ["first_tag", "second_tag"]);
            var moved = draft.MoveImage(0, 1);
            var dropped = moved.RemoveImage(0);
            var restored = new AttachmentUndo(moved, dropped).Apply(dropped);
            Check(restored.Images.SequenceEqual(["second.png", "first.png"]) && restored.BooruTagsFor(0) == "second_tag" &&
                restored.BooruTagsFor(1) == "first_tag" && draft.ReplaceImage(0, "new.png").BooruTagsFor(0) == "",
                "Tags did not stay with their images");
            return Task.CompletedTask;
        });

        await run("floofgens leaves a missing or deleted hash match unknown across restart without repeating the POST", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-floofgens-unknown-");
            try
            {
                var path = Path.Combine(folder.FullName, "original.png");
                await File.WriteAllTextAsync(path, "original");
                var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("original"))).ToLowerInvariant();
                var store = new Store(Path.Combine(folder.FullName, "data"));
                await store.InitializeAsync();
                var now = DateTimeOffset.UtcNow;
                var options = new AppOptions(false, Username, "floofgens", DestinationId: "fixture", BooruTags: ConfiguredTags + " green_eyes");
                var job = await new QueuePlanner(store).AddAsync(new("Post", ImagePath: path), options, Username, now);
                var handler = new ScriptedHandler((_, _) => throw new HttpRequestException(Key), (_, _) => Task.FromResult(Json($$$"""
                    {"posts":[{"id":9,"file":{"md5":"{{{digest}}}"},"flags":{"deleted":true}},{"id":8,"file":{"md5":"wrong"},"flags":{"deleted":false}}]}
                    """)));
                using var http = new HttpClient(handler);
                Task<IPublisher> Client(ScheduledPost row) => Task.FromResult<IPublisher>(new BooruClient(http, "floofgens", Username, Key, row.Options.BooruTags));
                await new QueueRunner(store).RunNextAsync(now, Client, CancellationToken.None);
                var reopened = new Store(store.Folder);
                await reopened.InitializeAsync();
                await reopened.RecoverQueueAsync();
                var saved = await reopened.PublicationAsync(job.Id);
                Check(saved?.Delivery is { State: DeliveryState.Unknown, Link: null } &&
                    !saved.Delivery.Error.Contains(Key) && (await reopened.QueueAsync()).Single().State == QueueState.Unknown &&
                    !await new QueueRunner(reopened).RunNextAsync(now, Client, CancellationToken.None) && handler.Calls == 2,
                    "A deleted or unrelated match led to a false confirmation or automatic repeat");
            }
            finally { folder.Delete(true); }
        });
    }
}
