using CrossPost.Core;

internal static class BrowserChecks
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("Native browser profiles stay bound to one site and reject foreign editor origins", () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-browser-profiles-");
            try
            {
                var id = Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(Path.Combine(BrowserPublisher.Profile(folder.FullName, id), "browser_profiles", "reddit"));
                Check(BrowserPublisher.HasProfile(folder.FullName, id, "reddit") &&
                    !BrowserPublisher.HasProfile(folder.FullName, id, "x") &&
                    !BrowserPublisher.HasProfile(folder.FullName, "../", "reddit"), "Browser profile identity mismatch");
                Directory.CreateDirectory(Path.Combine(BrowserPublisher.Profile(folder.FullName, id), "browser_profiles", "vk"));
                Check(BrowserPublisher.HasProfile(folder.FullName, id, "vk-browser") &&
                    NativeBrowser.Address("vk-browser", "-42") == "https://vk.com/club42", "Legacy VK profile or group lost");
                var request = new BrowserRequest("publish", "reddit", "art", "", "", [], "", false, []);
                Check(NativeBrowser.IsEditor("https://reddit.com/r/Art/submit/?type=images", request) &&
                    !NativeBrowser.IsEditor("https://user@www.reddit.com/r/art/submit", request) &&
                    !NativeBrowser.IsEditor("https://www.reddit.com:9443/r/art/submit", request) &&
                    !NativeBrowser.IsEditor("https://www.reddit.com/r/other/submit", request) &&
                    !NativeBrowser.IsEditor("http://www.reddit.com/r/art/submit", request), "Unexpected Reddit editor accepted");
            }
            finally { folder.Delete(true); }
            return Task.CompletedTask;
        });
        await run("Browser targets preserve frozen inputs and require a durable submission checkpoint and matching URL", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-browser-smoke-");
            try
            {
                var store = new Store(folder.FullName);
                await store.InitializeAsync();
                foreach (var (platform, target, url, expected) in new[]
                {
                    ("vk-browser", "42", "https://vk.com/wall-42_10", DeliveryState.Sent),
                    ("reddit", "art", "https://www.reddit.com/r/art/comments/abc123/fixture/", DeliveryState.Sent),
                    ("joyreactor", "joyreactor.cc", "https://joyreactor.cc/post/12345", DeliveryState.Sent),
                    ("x", "x.com", "https://x.com/example/status/123456", DeliveryState.Sent),
                    ("vk-browser", "42", "https://vk.com/wall-43_10", DeliveryState.Unknown),
                    ("reddit", "art", "https://www.reddit.com/r/other/comments/abc123/fixture/", DeliveryState.Unknown),
                    ("x", "x.com", "https://x.com.example.test/example/status/123456", DeliveryState.Unknown),
                    ("joyreactor", "joyreactor.cc", "", DeliveryState.Unknown)
                })
                {
                    var image = Path.Combine(folder.FullName, "fixture.png");
                    await File.WriteAllTextAsync(image, "fixture bytes");
                    var now = DateTimeOffset.UtcNow;
                    var profile = Guid.NewGuid().ToString("N");
                    var options = new AppOptions(false, target, platform, DestinationId: "fixture", BrowserFlair: "Art", BrowserTags: "ai art, art");
                    var job = await new QueuePlanner(store).AddAsync(new Draft("Title", "Body", image), options, profile, now);
                    File.Delete(image);
                    var calls = 0;
                    Task<IPublisher> Client(ScheduledPost row) => Task.FromResult<IPublisher>(new BrowserPublisher(row.Options, async (request, checkpoint, ct) =>
                    {
                        calls++;
                        Check(request is { Title: "Title", Text: "Body", Flair: "Art" } && request.Platform == platform && request.Target == target &&
                            request.Tags.SequenceEqual(["ai art", "art"]) && await File.ReadAllTextAsync(request.Files.Single(), ct) == "fixture bytes",
                            "Browser request lost queued settings or media");
                        await checkpoint();
                        var events = await store.PublicationEventsAsync(job.Id);
                        Check(events.Last().Message.Contains("Ожидаю подтверждение"), "Browser did not persist checkpoint before confirming submission");
                        return new("sent", url);
                    }));
                    var runner = new QueueRunner(store);
                    Check(await runner.RunNextAsync(now, Client, CancellationToken.None), "Browser job did not run");
                    var reopened = new Store(folder.FullName);
                    await reopened.InitializeAsync();
                    await reopened.RecoverQueueAsync();
                    var saved = await reopened.PublicationAsync(job.Id);
                    Check(saved?.Delivery.State == expected && saved.Delivery.Link == (expected == DeliveryState.Sent ? url : null),
                        "Browser accepted an unrelated link or failed to save a confirmed post");
                    Check(!await new QueueRunner(reopened).RunNextAsync(now, Client, CancellationToken.None) && calls == 1,
                        "Browser job was resent after restart");
                }
            }
            finally { folder.Delete(true); }
        });
        await run("Browser review refuses missing target requirements and uses the same VK destination across transports", async () =>
        {
            var folder = Directory.CreateTempSubdirectory("crosspost-browser-validation-");
            try
            {
                var file = Path.Combine(folder.FullName, "fixture.jpg");
                await File.WriteAllTextAsync(file, "fixture");
                var draft = new Draft("Title", "Body", file);
                Check(PublicationPreview.Build(draft with { Title = "" }, new(Platform: "reddit")).Error is not null &&
                    PublicationPreview.Build(draft with { ContentLabel = "erotic" }, new(Platform: "x")).Error is not null &&
                    PublicationPreview.Build(draft, new(Platform: "joyreactor")).Error is not null &&
                    BrowserDestination.XLength("猫 https://example.com/long") == 26, "Browser target restrictions were omitted");
                var api = new AppOptions(Chat: "42", Platform: "vk", DestinationId: "api");
                Check(DestinationRouting.Key(api) == DestinationRouting.Key(api with { Platform = "vk-browser", DestinationId = "browser" }),
                    "Both VK transports could send duplicates to the same group");
            }
            finally { folder.Delete(true); }
        });
    }
}
