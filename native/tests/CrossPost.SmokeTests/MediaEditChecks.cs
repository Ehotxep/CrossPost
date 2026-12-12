using System.Net;
using System.Text.Json;
using CrossPost.Core;

internal static class MediaEditChecks
{
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("Published Telegram and Discord attachment edits preserve caption, order and uncertainty", async () =>
        {
            var root = Directory.CreateTempSubdirectory("crosspost-media-edit-");
            try
            {
                var first = Path.Combine(root.FullName, "first.jpg");
                var second = Path.Combine(root.FullName, "second.jpg");
                var replacement = Path.Combine(root.FullName, "replacement.jpg");
                await File.WriteAllTextAsync(first, "first");
                await File.WriteAllTextAsync(second, "second");
                await File.WriteAllTextAsync(replacement, "replacement bytes");
                var store = new Store(root.FullName);
                await store.InitializeAsync();
                foreach (var platform in new[] { "telegram", "discord" })
                foreach (var confirmed in new[] { true, false })
                {
                    var telegram = platform == "telegram";
                    var delivery = telegram ? new Delivery(DeliveryState.Sent, "-10042", 62, 62, "caption", MediaMessageIds: [62, 63])
                        : new Delivery(DeliveryState.Sent, "456", Kind: "discord", RemoteMessageId: "9001", AttachmentIds: ["11", "12"]);
                    var post = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, new(ImagePath: first, AdditionalImagePaths: [second]), false,
                        "123", delivery, "Caption <kept>", Platform: platform);
                    await store.SavePublicationAsync(post);
                    async Task<HttpResponseMessage> Replace(HttpRequestMessage request, CancellationToken ct)
                    {
                        var pending = await store.PublicationAsync(post.Id);
                        Check(pending?.PendingMediaPath is not null && pending.Draft.Images.SequenceEqual([first, second]), "Replacement was not durably recorded before request");
                        var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
                        var part = parts[telegram ? "replacement" : "files[0]"];
                        Check(await part.ReadAsStringAsync(ct) == "replacement bytes", "The replacement did not use the copied bytes");
                        if (telegram)
                        {
                            using var media = JsonDocument.Parse(await parts["media"].ReadAsStringAsync(ct));
                            Check(request.RequestUri!.AbsolutePath.EndsWith("/editMessageMedia") &&
                                await parts["message_id"].ReadAsStringAsync(ct) == "62" && media.RootElement.GetProperty("caption").GetString() == "Caption &lt;kept&gt;",
                                "Telegram edited the wrong message or lost the caption");
                        }
                        else
                        {
                            using var payload = JsonDocument.Parse(await parts["payload_json"].ReadAsStringAsync(ct));
                            var files = payload.RootElement.GetProperty("attachments");
                            Check(request.Method == HttpMethod.Patch && !payload.RootElement.TryGetProperty("content", out _) &&
                                files[0].GetProperty("id").GetInt32() == 0 && files[1].GetProperty("id").GetString() == "12", "Discord lost retained media or edited text");
                        }
                        if (!confirmed) throw new TaskCanceledException();
                        return telegram ? Json("""{"ok":true,"result":{"message_id":62,"chat":{"id":-10042},"photo":[{}]}}""")
                            : Json("""{"id":"9001","channel_id":"456","attachments":[{"id":"19"},{"id":"12"}]}""");
                    }
                    var handler = telegram ? new ScriptedHandler(Replace) : new ScriptedHandler(
                        (_, _) => Task.FromResult(Json("""{"id":"123","type":1,"channel_id":"456"}""")), Replace);
                    using var http = new HttpClient(handler);
                    IPublisher client = telegram ? new TelegramClient(http, "123:abcdefghijklmnopqrstuvwxyzAB")
                        : new DiscordClient(http, DiscordEndpoint.Parse("https://discord.com/api/webhooks/123/abcdefghijklmnopqrstuvwxyzAB"), "456");
                    var outcome = await new Workflow(store).ReplaceMediaAsync(client, post, 0, replacement, CancellationToken.None);
                    var reopened = new Store(root.FullName);
                    await reopened.InitializeAsync();
                    var saved = (await reopened.PublicationAsync(post.Id))!;
                    Check(saved.EditText == post.EditText && saved.Draft.Images[1] == second && outcome.Confirmed == confirmed,
                        "History lost the original caption or order");
                    if (confirmed)
                    {
                        Check(await File.ReadAllTextAsync(saved.Draft.Images[0]) == "replacement bytes" && saved.PendingMediaPath is null &&
                            (telegram || saved.Delivery.AttachmentIds!.SequenceEqual(["19", "12"])), "Confirmed file or remote ID was lost");
                    }
                    else
                    {
                        Check(outcome.Unknown && saved.Draft.Images[0] == first && File.Exists(saved.PendingMediaPath) && !Workflow.CanReplaceMedia(saved),
                            "Unconfirmed replacement changed the known file or became eligible for another attempt");
                        Check((await reopened.PublicationJournalAsync(problemsOnly: true)).Items.Any(item => item.Id == saved.Id) &&
                            (await reopened.PublicationEventsAsync(saved.Id)).Any(item => item.Message == saved.MediaEditState), "Attempt was missing from the journal");
                        Check(saved.PendingMediaIndex == 0, "Missing replacement position");
                        var copy = saved with { Id = Guid.NewGuid(), PendingMediaIndex = null };
                        await reopened.SavePublicationAsync(copy);
                        using var lookup = new HttpClient(new ScriptedHandler((request, _) =>
                        {
                            Check(request.Method == HttpMethod.Get, "Verification attempted another upload");
                            return Task.FromResult(Json("""{"id":"9001","channel_id":"456","attachments":[{"id":"20"},{"id":"12"}]}"""));
                        }));
                        var discord = telegram ? null : new DiscordClient(lookup, DiscordEndpoint.Parse("https://discord.com/api/webhooks/123/abcdefghijklmnopqrstuvwxyzAB"), "456");
                        await new Workflow(reopened).ConfirmMediaReplacedAsync(copy, 0, discord, CancellationToken.None);
                        var verified = (await reopened.PublicationAsync(copy.Id))!;
                        Check(verified.Draft.Images[0] == saved.PendingMediaPath && verified.Draft.Images[1] == second &&
                            Workflow.CanReplaceMedia(verified) && (telegram || verified.Delivery.AttachmentIds!.SequenceEqual(["20", "12"])),
                            "Verification lost replacement or remote IDs");
                        await new Workflow(reopened).ConfirmMediaUnchangedAsync(saved);
                        Check(Workflow.CanReplaceMedia(await reopened.PublicationAsync(saved.Id)), "Manual verification did not restore replacement");
                    }
                    Check(handler.Calls == (telegram ? 1 : 2), "Replacement was sent more than once");
                }
            }
            finally { root.Delete(true); }
        });

        await run("JTP output offers ranked, deduplicated tags for manual approval", () =>
        {
            var tags = Tagger.Parse("model logs\nCROSSPOST_TAGS=[[\"blue eyes\",0.9],[\"Fur\",0.8],[\"fur\",0.7]]\n");
            Check(tags.SequenceEqual(["blue_eyes", "fur"]), "Model suggestions lost their order or normalized labels");
            return Task.CompletedTask;
        });
    }
}
