using System.Net;
using System.Text;
using System.Text.Json;
using CrossPost.Core;

if (args is ["--browser-forms"])
{
    await BrowserFormChecks.RunAsync();
    return 0;
}

if (args is ["--python-profile", var profilePath])
{
    await MigrationChecks.CheckPythonProfileAsync(profilePath);
    return 0;
}

if (args is ["--managed-jtp" or "--compare-jtp", var jtpPath])
{
    try
    {
        if (args[0] == "--managed-jtp") await ManagedTaggerChecks.InstallAsync(jtpPath);
        else await ManagedTaggerChecks.CompareAsync(jtpPath);
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error);
        Console.WriteLine("::error::" + error.GetBaseException().Message.Split('\n')[0]);
        return 1;
    }
}

var failures = 0;
const string token = "123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
async Task Run(string name, Func<Task> test)
{
    try { await test(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures++; Console.Error.WriteLine("FAIL " + name + ": " + error); }
}
await Run("Album tag overrides, bulk paste, queue and remapping", () =>
{
    var draft = new Draft(ImagePath:"a.png", AdditionalImagePaths:["b.png","c.png"], BooruImageTags:["old","",""]);
    var edited = draft.EditTags("e621", 0, t => t.Add("old first"))
        .EditTags("e621", 0, t => t.Add("SKY, sky #red rating:e", true), onlyEmpty:true)
        .EditTags("e621", 1, t => t with { Reviewed = true });
    Check(!edited.SameContent(draft) && edited.TagsAt("e621",0).Text == "old first", "existing tags overwritten");
    Check(edited.TagsAt("e621",2).Text == "sky red" && edited.TagsAt("e621",1).Reviewed, "bulk tagging");
    Check(edited.ForPlatform("e621").BooruTagsFor(1) == "sky red" &&
        edited.ForPlatform("blep.art").BooruTagsFor(1) == "" && edited.ForPlatform("discord").SiteTags == null, "site isolation");
    var restored = JsonSerializer.Deserialize<Draft>(JsonSerializer.Serialize(edited))!;
    var moved = restored.MoveImage(1,0).RemoveImage(2);
    Check(restored.SameContent(edited) && moved.TagsAt("e621",0).Reviewed &&
        moved.TagsAt("e621",1).Text == "old first" && moved.ReplaceImage(0,"d.png").TagsAt("e621",0).Text == "", "file affinity");
    Check(draft.TagsAt("e621",1).Text == "", "source mutated");
    return Task.CompletedTask;
});

await Run("Per-file consent follows each selected site and its outgoing tags", () =>
{
    var draft = new Draft("Album", ImagePath: "a.png", AdditionalImagePaths: ["b.png"], Hashtags: "fox moon");
    var e621 = new AppOptions(Platform:"e621", BooruTags:"night forest");
    var blep = e621 with { Platform = "blep.art" };
    var floof = e621 with { Platform = "floofgens", RatingRule = "nsfw" };
    AppOptions[] selected = [new(), e621, blep, floof];
    Check(TagReview.For(draft, [new(), floof]).Length == 0, "ordinary or excluded destinations need review");
    var checks = TagReview.For(draft, selected);
    Check(checks.Length == 4 && checks.All(r => r.Valid && !r.Approved), "four tags bypassed consent");
    draft = checks[0].Confirm(draft, true);
    Check(TagReview.For(draft, selected).Count(r => r.Approved) == 1, "approval leaked across files or sites");
    foreach (var review in checks) draft = review.Confirm(draft, true);
    draft = JsonSerializer.Deserialize<Draft>(JsonSerializer.Serialize(draft))!.MoveImage(0, 1);
    Check(TagReview.For(draft, selected).All(r => r.Approved), "move or restore lost reviews");
    Check(TagReview.For(draft with { Hashtags = "fox lake" }, selected).All(r => !r.Approved), "common tags changed");
    Check(TagReview.For(draft, [e621 with { BooruTags = "night sunrise" }]).All(r => !r.Approved), "settings changed");
    Check(TagReview.For(draft, [e621, e621 with { BooruTags = "tree" }]).All(r => !r.Valid), "missing fourth tag");
    Check(TagReview.For(draft.EditTags("e621", 1, t => t.Add("eyes")), selected).Count(r => r.Approved) == 3,
        "editing one file affected other reviews");
    Check(TagReview.For(draft with { ContentLabel = "explicit" }, selected).Count(r => !r.Approved) == 2,
        "newly eligible site skipped");
    foreach (var platform in new[] { "vk", "vk-browser", "deviantart", "x", "reddit", "joyreactor" })
        Check(draft.ForPlatform(platform).Text == "#fox #moon", "missing common tags for " + platform);
    Check(draft.ForPlatform("e621").Text == "" && draft.ForPlatform("e621").Hashtags == "fox moon", "booru double tags");
    return Task.CompletedTask;
});

await Run("Tag catalogs check dates, aliases, partial downloads and atomic fallback", async () =>
{
    var dir = Directory.CreateTempSubdirectory();
    try
    {
        var catalog = new TagCatalog(dir.FullName, "floofgens");
        var now = DateTimeOffset.UtcNow;
        Check(!catalog.State().Due(0, now), "manual mode");
        Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> Index(int version) => (request, _) =>
        {
            Check(request.RequestUri!.AbsolutePath == "/db_exports.json", "unexpected discovery request");
            var manifest = new[] {"tags","tag_aliases","tag_implications"}.Select(name => new {
                name, url = "/" + name + ".csv.gz", updated_at = name == "tag_aliases" ? version : 1
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(manifest)) });
        };
        Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> Part(string name, string csv) => (request, _) =>
        {
            Check(request.RequestUri!.AbsolutePath == "/" + name + ".csv.gz", "wrong part");
            using var data = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(data, System.IO.Compression.CompressionMode.Compress, true))
                gzip.Write(Encoding.UTF8.GetBytes(csv));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data.ToArray()) });
        };
        const string header = "antecedent_name,consequent_name,status\n";
        var handler = new ScriptedHandler(Index(1), Part("tags","name,category\nsunset,2\nsky,0\n"),
            Part("tag_aliases",header+"evening,sunset,active\ndusk,sunset,deleted\n"),
            Part("tag_implications",header+"sunset,sky,active\n"), Index(1),
            Index(2), Part("tag_aliases",header+"eve,sunset,active\n"), Index(3), Part("tag_aliases","broken\n"));
        using var client = new HttpClient(handler);
        Check(await catalog.RefreshAsync(client,now,default), "initial install");
        var meta = catalog.State();
        Check(!meta.Due(7, now.AddDays(6)) && meta.Due(7,now.AddDays(7)), "date boundary");
        var lookup = catalog.Lookup(["evening","dusk"]);
        Check(lookup["evening"] is {Name:"sunset", Category:2, Implied:["sky"]} && lookup["dusk"].Name == "dusk" &&
            catalog.Search("su") is ["sunset"], "alias/category/implication");
        Check(!await catalog.RefreshAsync(client,now.AddDays(7),default) && handler.Calls == 5, "unchanged redownload");
        Check(await catalog.RefreshAsync(client,now.AddDays(14),default) && handler.Calls == 7, "incremental update");
        try { await catalog.RefreshAsync(client,now.AddDays(21),default); throw new Exception("bad update accepted"); }
        catch (InvalidDataException) { }
        Check(catalog.State().Updated == now.AddDays(14) && catalog.Lookup(["eve"])["eve"].Category == 2, "lost last valid snapshot");
    }
    finally { dir.Delete(true); }
});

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
await Run("adding files skips exact duplicates in the draft and selection without losing order or ALT", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var originals = await MakeImages(folder, 3);
        var firstCopy = Path.Combine(folder, "renamed first.png");
        var secondCopy = Path.Combine(folder, "renamed second.png");
        File.Copy(originals[0], firstCopy);
        File.Copy(originals[1], secondCopy);
        var draft = new Draft(ImagePath: originals[0], AltTexts: ["Existing ALT"]);
        var selected = new[] { firstCopy, originals[1], secondCopy, originals[1], originals[2] };
        var unique = await AttachmentDuplicates.NewFilesAsync(draft.Images, selected, CancellationToken.None);
        var updated = draft.AppendImages(unique);
        Check(unique.SequenceEqual(originals[1..]) && updated.Images.SequenceEqual(originals) && updated.AltFor(0) == "Existing ALT"
            && updated.AltFor(1).Length == 0, "Adding images lost a unique file, accepted a duplicate or moved an ALT");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("attachment undo restores deleted files and order while preserving newer draft text and ALT", () =>
{
    var before = new Draft("Original", ImagePath: "first.png", AdditionalImagePaths: ["second.png"], AltTexts: ["First ALT", "Second ALT"]);
    var removed = before.RemoveImage(0);
    var restored = new AttachmentUndo(before, removed).Apply(removed with { Title = "Edited", AltTexts = ["Updated second ALT"] });
    Check(restored.Title == "Edited" && restored.Images.SequenceEqual(before.Images)
        && restored.AltFor(0) == "First ALT" && restored.AltFor(1) == "Updated second ALT", "Undo discarded a newer draft edit or lost an attachment description");
    var moved = before.MoveImage(0, 1);
    var order = new AttachmentUndo(before, moved);
    Check(order.Apply(moved).SameContent(before) && !order.CanApply(moved with { AdditionalImagePaths = ["different.png"] }),
        "Undo failed to restore original order or could overwrite a newer set of files");
    var single = new Draft(ImagePath: "only.png", AltTexts: ["Only ALT"]);
    var empty = single.RemoveImage(0);
    Check(empty.Images.Length == 0 && new AttachmentUndo(single, empty).Apply(empty).SameContent(single), "Deleting the last attachment cannot be undone");
    return Task.CompletedTask;
});
await Run("replacing an attachment keeps other positions and ALT and detects identical content under another name", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var paths = await MakeImages(folder, 3);
        var old = new Draft("Caption", ImagePath: paths[0], AdditionalImagePaths: [paths[1]], AltTexts: ["First ALT", "Second ALT"]);
        var copy = Path.Combine(folder, "renamed.png");
        File.Copy(paths[1], copy);
        var rejected = false;
        try { await old.CheckReplacementContentAsync(0, copy, CancellationToken.None); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "Replacement accepted the bytes of a different attachment under a new name");
        await old.CheckReplacementContentAsync(0, paths[2], CancellationToken.None);
        var replaced = old.ReplaceImage(0, paths[2]);
        Check(replaced.Images.SequenceEqual([paths[2], paths[1]]) && replaced.AltFor(0) == "" && replaced.AltFor(1) == "Second ALT"
            && replaced.Title == old.Title && File.Exists(paths[0]), "Replacing an image changed another slot or reused stale ALT");
        Check(replaced.ReplaceImage(0, paths[0], old.AltFor(0)).SameContent(old), "Undo did not restore the original attachment and ALT");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("attachment insertion distinguishes adjacent and distant before/after slots", () =>
{
    Check(AttachmentOrder.Destination(0, 1, after: false) == 0 && AttachmentOrder.Destination(0, 1, after: true) == 1,
        "Dragging a thumbnail right cannot distinguish a no-op from moving one position");
    Check(AttachmentOrder.Destination(3, 0, after: false) == 0 && AttachmentOrder.Destination(3, 0, after: true) == 1
        && AttachmentOrder.Destination(1, 3, after: true) == 3 && AttachmentOrder.Destination(2, 2, after: true) == 2,
        "Dropping at an edge or on the same thumbnail calculated a wrong position");
    return Task.CompletedTask;
});
await Run("publication history search combines text, destination, outcome and local dates", () =>
{
    var zone = TimeZoneInfo.CreateCustomTimeZone("History +10", TimeSpan.FromHours(10), "History local", "History local");
    var created = new DateTimeOffset(2026, 12, 8, 19, 30, 0, TimeSpan.Zero);
    var day = new DateOnly(2026, 12, 9);
    var post = new Publication(Guid.NewGuid(), created, new("Исходная подпись"), false, "", new(DeliveryState.Unknown, "-100123"),
        "Новый текст", Platform: "telegram", Options: new(DestinationName: "Канал рисунков", Chat: "@drawings"));
    var filter = new PublicationHistoryFilter("  НОВЫЙ ", "telegram", DeliveryState.Unknown, day, day);
    Check(filter.Matches(post, zone) && (filter with { Query = "исходная" }).Matches(post, zone)
        && (filter with { Query = "рисунков" }).Matches(post, zone) && (filter with { Query = "@drawings" }).Matches(post, zone),
        "Search lost original text, edits, destination or local date");
    Check(!filter.Matches(post, TimeZoneInfo.Utc) && !(filter with { Platform = "discord" }).Matches(post, zone)
        && !(filter with { State = DeliveryState.Refused }).Matches(post, zone) && !(filter with { Query = "другое" }).Matches(post, zone)
        && !filter.Matches(post with { Created = created.AddDays(1) }, zone), "Search ignored one of the selected filters");
    return Task.CompletedTask;
});
await TranslationChecks.RunAsync(Run, Check);
await Run("similar publications rank available history and skip demo and refused posts", () =>
{
    Publication Post(string image, DeliveryState state = DeliveryState.Sent, bool demo = false) =>
        new(Guid.NewGuid(), DateTimeOffset.UtcNow, new(ImagePath: image), demo, "", new(state, ""), "");
    var history = new[] { Post("near"), Post("exact"), Post("missing"), Post("demo", demo: true), Post("refused", DeliveryState.Refused) };
    var result = SimilarPublications.Find(new(ImagePath: "draft"), history, path => path switch
    {
        "near" => 7UL, "draft" or "exact" => 0UL, "missing" => null,
        _ => throw new Exception("An excluded publication was inspected")
    }, CancellationToken.None);
    Check(result.DraftImages == 1 && result.HistoryImages == 2 && result.Matches.Select(row => row.Distance).SequenceEqual([0, 3]),
        "Similar publications did not preserve coverage or ordering");
    return Task.CompletedTask;
});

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
await Run("manual confirmation of Telegram originals closes the queue and preserves known message IDs", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var job = new ScheduledPost(Guid.NewGuid(), now, now, new("Published"), new(false, "-100777", SendTelegramPngOriginals: true), "123", QueueState.Partial);
        await store.InsertQueueAsync(job);
        var originals = new TelegramOriginalsDelivery(TelegramOriginalsState.Unknown, 2, [62]);
        var post = new Publication(job.Id, now, job.Draft, false, "123",
            new(DeliveryState.Partial, "-100777", EditMessageId: 61, MediaMessageId: 61,
                TelegramOriginals: originals, Error: "Lost response"), job.Draft.PlainText, Revision: 3, QueueId: job.Id, Options: job.Options);
        await store.SavePublicationAsync(post);
        Check(await store.ConfirmTelegramOriginalsAsync(post.Id, 2) is null, "A stale revision confirmed newer data");
        var confirmed = await store.ConfirmTelegramOriginalsAsync(post.Id, 3);
        Check(confirmed?.Delivery is { State: DeliveryState.Sent, MediaMessageId: 61, Error.Length: 0,
            TelegramOriginals: { State: TelegramOriginalsState.Sent, VerifiedByUser: true, Count: 2 } saved }
            && saved.MessageIds.SequenceEqual([62L]) && !Store.CanConfirmTelegramOriginals(confirmed)
            && (await store.QueueAsync()).Single().State == QueueState.Completed, "Confirmation fabricated IDs or left the queue incomplete");
        Check((await store.PublicationEventsAsync(post.Id)).Last().Message.Contains("Пользователь подтвердил")
            && await store.ConfirmTelegramOriginalsAsync(post.Id, 4) is null, "Confirmation was not journaled or could be repeated");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("verified PNG retry rejects stale checks and sends documents only to the original Telegram message", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var image = Path.Combine(folder, "original.png"); await File.WriteAllBytesAsync(image, [1, 2, 3]);
        var draft = new Draft("Post", ImagePath: image);
        var options = new AppOptions(false, "-100777", SendTelegramPngOriginals: true);
        var originals = new TelegramOriginalsDelivery(TelegramOriginalsState.Unknown, 1, []);
        var post = new Publication(Guid.NewGuid(), DateTimeOffset.UtcNow, draft, false, "123",
            new(DeliveryState.Partial, "-100777", EditMessageId: 61, MediaMessageId: 61, TelegramOriginals: originals), draft.PlainText,
            Revision: 2, Options: options);
        await store.SavePublicationAsync(post);
        string? endpoint = null, responseTarget = null;
        var handler = new ScriptedHandler(async (request, ct) =>
        {
            endpoint = request.RequestUri!.AbsolutePath;
            var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
            responseTarget = await parts["reply_parameters"].ReadAsStringAsync(ct);
            return Message(62);
        });
        using var http = new HttpClient(handler);
        var workflow = new Workflow(store);
        foreach (var attempt in new Func<Task<Publication>>[] {
            () => workflow.ResendTelegramOriginalsAsync(http, token, post.Id, CancellationToken.None),
            () => workflow.ResendTelegramOriginalsAfterVerificationAsync(http, token, post.Id, 1, CancellationToken.None) })
        {
            var blocked = false;
            try { await attempt(); } catch (InvalidOperationException) { blocked = true; }
            Check(blocked && handler.Calls == 0, "An unverified or stale retry made a network request");
        }
        Check(!Workflow.CanResendTelegramOriginalsAfterVerification(post with
            { Delivery = post.Delivery with { TelegramOriginals = originals with { MessageIds = [63] } } }), "Retry accepted an already confirmed PNG");
        var sent = await workflow.ResendTelegramOriginalsAfterVerificationAsync(http, token, post.Id, 2, CancellationToken.None);
        Check(sent.Delivery.State == DeliveryState.Sent && sent.Delivery.MediaMessageId == 61 && handler.Calls == 1
            && endpoint?.EndsWith("/sendDocument", StringComparison.Ordinal) == true && responseTarget?.Contains("\"message_id\":61") == true
            && (await store.PublicationEventsAsync(post.Id)).Any(item => item.Message.Contains("проверил ответы")),
            "Verified resend created a new post, lost its reply target or omitted the journal event");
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
await Run("send now promotes one saved job ahead of the backlog without interrupting the active send", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var planner = new QueuePlanner(store);
        var active = await planner.AddAsync(new("Active"), new(), "demo", now.AddMinutes(-3));
        var ordinary = await planner.AddAsync(new("Ordinary"), new(), "demo", now.AddMinutes(-2));
        var batch = await planner.AddBatchAsync(new("Scheduled"), [new(new(), "demo"), new(new(Platform: "discord"), "demo")], now.AddHours(1));
        var selected = batch[0]; var sibling = batch[1];
        var running = await store.ClaimDueAsync(now);
        Check(running?.Id == active.Id && await store.ChangeQueueAsync(selected.Id, QueueState.Paused), "Test queue was not prepared");
        Check(await store.RequestQueueSendNowAsync(selected.Id, now), "Paused job could not be promoted explicitly");
        Check(!await store.RequestQueueSendNowAsync(selected.Id, now.AddSeconds(1))
            && !await store.RequestQueueSendNowAsync(active.Id, now), "A repeated request or a running job was promoted");

        store = new Store(folder); await store.InitializeAsync();
        var queue = await store.QueueAsync();
        var promoted = queue.Single(job => job.Id == selected.Id);
        Check(queue.Count == 4 && promoted.SendNow && promoted.State == QueueState.Pending && promoted.Due == now
            && promoted.WorkId == selected.WorkId && promoted.Options == selected.Options && promoted.Draft.SameContent(selected.Draft)
            && queue.Single(job => job.Id == sibling.Id).Due == sibling.Due
            && queue.Single(job => job.Id == active.Id).State == QueueState.Running, "Priority was lost after reopening or changed a different job");
        await store.FinishQueueAsync(running! with { State = QueueState.Completed });
        var next = await store.ClaimDueAsync(now);
        Check(next?.Id == selected.Id && !next.SendNow, "Worker ignored the priority or failed to consume it");
        await store.FinishQueueAsync(next! with { State = QueueState.Completed });
        Check((await store.ClaimDueAsync(now))?.Id == ordinary.Id, "Ordinary job or future batch destination was lost");
        Check(!await store.RequestQueueSendNowAsync(selected.Id, now), "Completed job was promoted");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("pausing, moving or cancelling a queued job clears send-now priority", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var later = now.AddHours(2);
        foreach (var state in new[] { QueueState.Paused, QueueState.Pending, QueueState.Cancelled })
        {
            var job = await new QueuePlanner(store).AddAsync(new("Scheduled"), new(), "demo", now.AddHours(1));
            Check(await store.RequestQueueSendNowAsync(job.Id, now), "Pending job could not be promoted");
            Check(await store.ChangeQueueAsync(job.Id, state, state == QueueState.Pending ? later : null), "Could not change the promoted job");
            var changed = (await store.QueueAsync()).Single(row => row.Id == job.Id);
            Check(!changed.SendNow && changed.State == state && (state != QueueState.Pending || changed.Due == later)
                && await store.ClaimDueAsync(now) is null, "Queue change left a publish-now request active");
        }
    }
    finally { Directory.Delete(folder, true); }
});
await Run("editing queued text pauses the worker and changes only the saved target", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var due = now.AddHours(1);
        var image = (await MakeImages(folder, 1))[0];
        var jobs = await new QueuePlanner(store).AddBatchAsync(new("Original", ImagePath: image, AltTexts: ["ALT"]),
            [new(new(Platform: "discord"), "demo"), new(new(Platform: "bluesky"), "demo")], due);
        var edit = await store.BeginQueueTextEditAsync(jobs[0].Id) ?? throw new Exception("Pending job could not be edited");
        store = new Store(folder); await store.InitializeAsync();
        var dueJob = await store.ClaimDueAsync(due);
        Check(dueJob?.Id == jobs[1].Id && dueJob.Draft.Title == "Original" && await store.ClaimDueAsync(due) is null,
            "The worker claimed the edited job or changed another destination");
        var unexpected = false;
        try { await store.FinishQueueTextEditAsync(edit, new("Too long", new string('x', 2100)), now); }
        catch (InvalidOperationException) { unexpected = true; }
        Check(unexpected && (await store.QueueAsync()).Single(job => job.Id == jobs[0].Id).State == QueueState.Paused,
            "An invalid edit was saved or resumed the queue");

        var changed = await store.FinishQueueTextEditAsync(edit, new("New title", "New caption"), now);
        Check(changed is { State: QueueState.Pending, EditToken: null } && changed.Id == jobs[0].Id && changed.WorkId == jobs[0].WorkId
            && changed.Due == due && changed.Options == jobs[0].Options && changed.Draft.Images.SequenceEqual(jobs[0].Draft.Images)
            && changed.Draft.AltFor(0) == "ALT", "Editing the text changed task routing, schedule or attachments");
        var runner = new QueueRunner(store);
        Check(await runner.RunNextAsync(due, _ => Task.FromResult<IPublisher>(new DemoDiscord()), CancellationToken.None)
            && (await store.PublicationAsync(jobs[0].Id))?.EditText == "New title\n\nNew caption", "Worker did not use the edited snapshot");
        Check(await store.BeginQueueTextEditAsync(jobs[0].Id) is null && await store.BeginQueueTextEditAsync(jobs[1].Id) is null,
            "An already sent or running job could still be edited");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("cancelling an edit preserves text and never resumes a missed or changed job", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new("Before"), new(), "demo", now.AddMinutes(1));
        var edit = await store.BeginQueueTextEditAsync(job.Id) ?? throw new Exception("An edit could not start");
        var missed = await store.FinishQueueTextEditAsync(edit, null, now.AddMinutes(2));
        Check(missed is { State: QueueState.Paused, EditToken: null } && missed.Draft.Title == "Before"
            && await store.ClaimDueAsync(now.AddMinutes(2)) is null, "Cancelling an expired edit sent the original text");
        var stale = await store.BeginQueueTextEditAsync(job.Id) ?? throw new Exception("Paused job could not be edited");
        Check(await store.RequestQueueSendNowAsync(job.Id, now), "Paused job could not be promoted");
        Check(await store.FinishQueueTextEditAsync(stale, new("Stale", ""), now) is null
            && await store.BeginQueueTextEditAsync(job.Id) is null, "An editor overwrote an explicit send-now request");
        var claimed = await store.ClaimDueAsync(now);
        Check(claimed?.Draft.Title == "Before", "Stale edit changed the outbound text");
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
await Run("A slow destination does not expire siblings in the same active batch", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder);
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var planner = new QueuePlanner(store);
        await planner.AddBatchAsync(new("Batch"), [new(new(Chat: "a"), "demo"), new(new(Chat: "b"), "demo")], now);
        var runner = new QueueRunner(store);
        Task<IPublisher> Client(ScheduledPost job) => Task.FromResult<IPublisher>(new DemoTelegram());
        await runner.RunNextAsync(now, Client, default);
        await runner.RunNextAsync(now.AddMinutes(16), Client, default);
        Check((await store.QueueAsync()).All(job => job.State == QueueState.Completed), "Sibling expired");
        var later = now.AddHours(1);
        await planner.AddBatchAsync(new("Restart"), [new(new(Chat: "a"), "demo"), new(new(Chat: "b"), "demo")], later);
        await runner.RunNextAsync(later, Client, default);
        await new QueueRunner(store).RunNextAsync(later.AddMinutes(16), Client, default);
        Check((await store.QueueAsync()).Count(job => job.State == QueueState.Paused) == 1, "Restart bypassed overdue protection");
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
        var paused = (await store.QueueAsync()).Single();
        Check(paused.State == QueueState.Paused && (await store.HistoryAsync()).Count == 0, "Overdue job did not pause");
        var row = (await store.PublicationJournalAsync(true)).Items.Single();
        Check(row.Id == paused.Id && row.Delivery.Kind == "queue-Paused" && row.Delivery.Error == paused.Error, "Missing pause reason");
        await store.RequestQueueSendNowAsync(paused.Id, now);
        Check((await store.PublicationJournalAsync(true)).Items.Length == 0, "Stale queue problem remained after resume");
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
await Run("a stalled Telegram PNG request times out and stays unknown in the queue and journal after restart", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder);
        await store.InitializeAsync();
        var path = (await MakeImages(folder, 1))[0];
        var now = DateTimeOffset.UtcNow;
        var job = await new QueuePlanner(store).AddAsync(new("Stalled PNG", ImagePath: path),
            new(false, "@saved_target"), "123", now);
        var handler = new ScriptedHandler(async (request, ct) =>
        {
            Check(request.RequestUri?.AbsolutePath.EndsWith("/sendPhoto", StringComparison.Ordinal) == true,
                "Expected a Telegram photo upload");
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The stalled request should be cancelled by HttpClient");
        });
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(500) };
        var runner = new QueueRunner(store);
        Task<IPublisher> Client(ScheduledPost _) => Task.FromResult<IPublisher>(new TelegramClient(http, token));
        Check(await runner.RunNextAsync(now, Client, CancellationToken.None), "PNG job did not run");

        var reopened = new Store(folder);
        await reopened.InitializeAsync(recoverUnfinished: false);
        await reopened.RecoverQueueAsync();
        var queued = (await reopened.QueueAsync()).Single();
        var publication = (await reopened.PublicationJournalAsync(problemsOnly: true)).Items.Single();
        var events = await reopened.PublicationEventsAsync(job.Id);
        Check(queued.Id == job.Id && queued.State == QueueState.Unknown &&
            queued.Error?.Contains("не ответил за отведённое время", StringComparison.Ordinal) == true &&
            publication.Id == job.Id && publication.Delivery.State == DeliveryState.Unknown &&
            publication.Delivery.Error == queued.Error && events.Count == 2 &&
            events[^1].Message == "Результат отправки неизвестен. Проверьте площадку.",
            "Timeout diagnosis or unknown result lost on restart");
        Check(!await new QueueRunner(reopened).RunNextAsync(DateTimeOffset.UtcNow, Client, CancellationToken.None) &&
            handler.Calls == 1, "An uncertain PNG upload was automatically retried");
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
await TelegramTopicChecks.RunAsync(Run);
await DestinationChecks.RunAsync(Run);
await DiscordChecks.RunAsync(Run);
await MediaEditChecks.RunAsync(Run);
await ManagedTaggerChecks.RunAsync(Run);
await BrowserChecks.RunAsync(Run);
await BlueskyChecks.RunAsync(Run);
await RemainingChecks.RunAsync(Run);
await VkChecks.RunAsync(Run);
await DeviantArtChecks.RunAsync(Run);
await FloofgensChecks.RunAsync(Run);
await TelegramVideoChecks.RunAsync(Run);
await Run("public Bluesky metrics use saved post identity and keep absent counters unknown", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        const string did = "did:plc:abcdefghijklmnopqrstuvwx";
        const string uri = "at://" + did + "/app.bsky.feed.post/3abcd";
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var draft = new Draft("Bluesky post");
        await store.SavePublicationAsync(new(id, now, draft, false, did,
            new(DeliveryState.Sent, did, RemoteMessageId: uri), draft.PlainText, Platform: "bluesky"));
        var posts = Library.Representatives(await store.LibraryAsync());
        var handler = new ScriptedHandler((request, _) =>
        {
            Check(request.Method == HttpMethod.Get && request.RequestUri?.Host == "public.api.bsky.app"
                && request.RequestUri.Query == "?uris=" + Uri.EscapeDataString(uri) && request.Headers.Authorization is null,
                "Stats did not use the saved public AT URI or sent credentials");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { posts = new object[]
                {
                    new { uri = "at://" + did + "/app.bsky.feed.post/other", likeCount = 99 },
                    new { uri, likeCount = 0, repostCount = 4, quoteCount = 2 }
                } }))
            });
        });
        using var http = new HttpClient(handler);
        var samples = await new BlueskyMetrics(http).ReadAsync(posts, CancellationToken.None);
        await store.SaveBlueskyMetricsAsync(samples, now, CancellationToken.None);
        var data = await new Store(folder).LibraryAsync();
        Check(samples.Count == 1 && Library.Latest(data, id)?.Values is { Reactions: 0, Forwards: 6, Views: null, Replies: null }
            && Library.Totals(data).Single().Reactions == 0, "Bluesky sample did not persist or used fabricated counters");
    }
    finally { Directory.Delete(folder, true); }
});
await BatchChecks.RunAsync(Run);
await Run("hiding a combined calendar card survives restart and preserves history and totals", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var draft = new Draft("Calendar card");
        foreach (var id in ids)
            await store.SavePublicationAsync(new(id, now, draft, false, "bot", new(DeliveryState.Sent, "channel"), draft.PlainText));
        await store.GroupWorksAsync(ids[..2], split: false);
        var grouped = await store.LibraryAsync();
        var work = grouped.Posts.Single(post => post.Id == ids[0]).WorkId;
        var hidden = await store.HideCalendarWorkAsync(work);
        Check(hidden.ToHashSet().SetEquals(ids[..2]) && (await store.HideCalendarWorkAsync(work)).Length == 0,
            "Hiding a card did not cover every member or was not idempotent");

        store = new Store(folder); await store.InitializeAsync();
        var afterRestart = await store.LibraryAsync();
        Check(afterRestart.CalendarPosts.Single().Id == ids[2] && (await store.HistoryAsync()).Count == 3
            && Library.Totals(grouped).SequenceEqual(Library.Totals(afterRestart)), "Calendar visibility leaked into history or totals");

        await store.GroupWorksAsync([work], split: true);
        Check((await store.LibraryAsync()).CalendarPosts.Single().Id == ids[2], "Regrouping restored hidden posts");
        await store.RestoreCalendarPostsAsync(hidden);
        var restored = await store.LibraryAsync();
        Check(restored.CalendarPosts.Select(post => post.Id).ToHashSet().SetEquals(ids), "Undo did not restore the hidden posts after regrouping");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("manual retry keeps the refused attempt and sends only the saved failed destination", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var paths = await MakeImages(folder, 1);
        var options = new AppOptions(Demo: false, Chat: "@test_channel", TelegramTopicId: 77);
        var jobs = await new QueuePlanner(store).AddBatchAsync(new(Title: "Исходный", ImagePath: paths[0], EnglishTitle: "Saved caption", Language: "en"),
            [new(options, TelegramClient.BotId(token)), new(new(Platform: "discord"), "demo")], now);
        var telegram = jobs[0]; var discord = jobs[1];
        File.Delete(paths[0]);
        string? method = null, payload = null;
        var handler = new ScriptedHandler((_, _) => Task.FromResult(Refused()), async (request, ct) =>
        {
            method = request.RequestUri!.AbsolutePath;
            payload = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"result":{"message_id":123,"message_thread_id":77,"chat":{"id":-100777}}}""")
            };
        });
        using var http = new HttpClient(handler);
        var runner = new QueueRunner(store);
        Task<IPublisher> Client(ScheduledPost job) => Task.FromResult<IPublisher>(job.Options.Platform == "telegram"
            ? new TelegramClient(http, token, job.Options.TelegramTopicId) : new DemoDiscord());
        while (await runner.RunNextAsync(now, Client, CancellationToken.None)) { }
        Check((await store.PublicationAsync(telegram.Id))?.Delivery.State == DeliveryState.Refused
            && (await store.PublicationAsync(discord.Id))?.Delivery.State == DeliveryState.Sent, "Initial results missing");
        using var start = new ManualResetEventSlim(false);
        var requests = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            start.Wait();
            return await new Store(folder).RetryRefusedQueueAsync(telegram.Id, now);
        })).ToArray();
        start.Set();
        var retry = (await Task.WhenAll(requests)).OfType<ScheduledPost>().Single();
        Check(retry.Id != telegram.Id && retry.WorkId == telegram.WorkId && retry.Options == telegram.Options
            && retry.Draft.SameContent(telegram.Draft) && (await store.RetriedQueueIdsAsync()).SetEquals([telegram.Id]), "Retry duplicated or changed the original job");
        Check(await store.RetryRefusedQueueAsync(discord.Id, now) is null, "Successful destination was retried");
        Check(await runner.RunNextAsync(now, Client, CancellationToken.None) && !await runner.RunNextAsync(now, Client, CancellationToken.None), "Retry did not run exactly once");
        Check(method?.EndsWith("/sendPhoto", StringComparison.Ordinal) == true && payload is not null && payload.Contains("Saved caption")
            && payload.Contains("@test_channel") && payload.Contains("message_thread_id") && payload.Contains("77")
            && payload.Contains("image 0"), "Retry lost its saved content, topic or attachment");
        Check(handler.Calls == 2 && (await store.HistoryAsync()).Count == 3
            && (await store.PublicationAsync(telegram.Id))?.Delivery.State == DeliveryState.Refused
            && (await store.PublicationAsync(retry.Id))?.Delivery.State == DeliveryState.Sent, "Retry overwrote the previous attempt or repeated a successful destination");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("manual retry rejects unverified delivery and a refusal with a confirmation", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var draft = new Draft("Earlier post");
        foreach (var (state, recorded) in new[] { (QueueState.Unknown, DeliveryState.Unknown),
            (QueueState.Partial, DeliveryState.Partial), (QueueState.Refused, DeliveryState.Sent), (QueueState.Refused, DeliveryState.Refused) })
        {
            var id = Guid.NewGuid();
            await store.InsertQueueAsync(new(id, now, now, draft, new(), "demo", state));
            await store.SavePublicationAsync(new(id, now, draft, true, "demo", new(recorded, "", MediaMessageIds: [42]), draft.PlainText));
            Check(await store.RetryRefusedQueueAsync(id, now) is null, "Retry ignored a delivery confirmation or uncertainty");
        }
        Check((await store.QueueAsync()).Count == 4 && (await store.RetriedQueueIdsAsync()).Count == 0, "Rejected retry created a queue item");
        var blueskyId = Guid.NewGuid();
        await store.InsertQueueAsync(new(blueskyId, now, now, draft, new(Platform: "bluesky"), "demo", QueueState.Refused));
        await store.SavePublicationAsync(new(blueskyId, now, draft, true, "demo",
            new(DeliveryState.Refused, "", Link: "https://bsky.app/profile/example/post/reserved", RemoteMessageId: "at://example/reserved"),
            draft.PlainText, Platform: "bluesky"));
        Check(await store.RetryRefusedQueueAsync(blueskyId, now) is not null, "A reserved Bluesky URL was mistaken for a confirmed post");
    }
    finally { Directory.Delete(folder, true); }
});
await Run("verified retry preserves unknown history and refuses a confirmed delivery checkpoint", async () =>
{
    var folder = TemporaryFolder();
    try
    {
        var store = new Store(folder); await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var draft = new Draft("Check the channel first");
        var source = new ScheduledPost(Guid.NewGuid(), now, now, draft, new(), "demo", QueueState.Unknown);
        var checkpoint = source with { Id = Guid.NewGuid() };
        await store.InsertQueueBatchAsync([source, checkpoint]);
        foreach (var job in new[] { source, checkpoint })
        {
            var delivery = new Delivery(DeliveryState.Unknown, "channel", EditMessageId: job.Id == checkpoint.Id ? 42 : null);
            await store.SavePublicationAsync(new(job.Id, now, draft, true, "demo", delivery, draft.PlainText));
        }
        Check(await store.RetryRefusedQueueAsync(source.Id, now) is null
            && await store.RetryUnknownQueueAfterVerificationAsync(checkpoint.Id, now) is null,
            "Retry bypassed manual verification or resent a confirmed part");
        var retry = await store.RetryUnknownQueueAfterVerificationAsync(source.Id, now);
        Check(retry is { State: QueueState.Pending } && retry.Id != source.Id && retry.Draft.SameContent(draft)
            && await store.RetryUnknownQueueAfterVerificationAsync(source.Id, now) is null, "Verified retry was not queued exactly once");
        Check((await store.PublicationAsync(source.Id))?.Delivery.State == DeliveryState.Unknown
            && (await store.PublicationEventsAsync(source.Id)).Any(item => item.Message.Contains("проверил площадку")),
            "Verified retry lost the original uncertainty or its journal event");
    }
    finally { Directory.Delete(folder, true); }
});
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
