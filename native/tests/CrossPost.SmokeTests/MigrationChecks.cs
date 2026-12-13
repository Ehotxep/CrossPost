using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrossPost.Core;
using Microsoft.Data.Sqlite;

internal static class MigrationChecks
{
    private static void Check(bool result, string message) { if (!result) throw new Exception(message); }
    private static string Root() { var path = Path.Combine(Path.GetTempPath(), "crosspost-migration-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
    private static async Task Fails(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) when (error is IOException or CryptographicException or OperationCanceledException or InvalidOperationException) { return; }
        throw new Exception("Unsafe migration was accepted");
    }
    // Test wrapper only. Production uses current-user Windows DPAPI, exercised by the WPF smoke test.
    private static byte[] Wrap(byte[] key) => key.ToArray();
    public static async Task CheckPythonProfileAsync(string source)
    {
        var root = Root();
        try
        {
            var store = new Store(Path.Combine(root, "native"));
            await store.InitializeAsync();
            for (var pass = 0; pass < 2; pass++)
            {
                var folder = Path.Combine(root, $"archive-{pass}");
                using (await EncryptedProfileArchive.CreateAsync(source, folder, Wrap)) { }
                using var archive = await EncryptedProfileArchive.OpenAsync(folder, Wrap);
                await archive.VerifyAsync();
                var record = await PythonProfile.PrepareAsync(archive, archive.Source, Path.Combine(root, $"media-{pass}"));
                Check(record.Items.Length == 9 && record.SkippedItems == 0 && record.SkippedAttachments == 0, "Inventory mismatch");
                Check(record.Items.Count(i => i.Kind == "Архив расписания") == 4 && record.Items.Count(i => i.Kind == "Расписание") == 2,
                    "Unexpected schedule classification");
                Check(!JsonSerializer.Serialize(record).Contains("fixture-private-field"), "Unknown private settings escaped the archive");
                Check(await store.ImportPythonDraftsAsync(record) == (1 - pass, pass), "Draft reimport mismatch");
                Check(await store.ImportPythonTemplatesAsync(record) == (1 - pass, pass), "Template reimport mismatch");
                var saved = (await store.SavedDraftsAsync()).Single();
                var draft = saved.Editor.Draft;
                Check(saved.Ready && saved.Editor.Platforms.Length == 0 && saved.Editor.Destinations.Length == 0
                    && draft.Images.Length == 2 && draft.AltFor(0) == "Первый" && draft.AltFor(1) == "Второй", "Lost order, ALT or status");
                foreach (var path in draft.Images)
                {
                    var uid = Path.GetFileNameWithoutExtension(path);
                    Check(File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Directory.GetFiles(Path.Combine(source, "uploads", uid)).Single())),
                        "Copied attachment does not match its source");
                }
                Check(draft.ForPlatform("vk").Title == "VK title" && draft.ForPlatform("vk-browser").Text == "English"
                    && draft.ForPlatform("reddit").Text == "Combined", "Platform override lost or repeated");
                var template = (await store.PublicationTemplatesAsync()).Single();
                Check(template.ImportWarnings!.Any(w => w.Contains("Исключений")) && template.Platforms.Length == 0
                    && template.Destinations.Length == 0 && template.Content.Images.Length == 0, "Unsafe template migration");
                var report = await PythonProfile.ImportHistoryAsync(archive, store);
                var library = await store.LibraryAsync();
                var album = library.Posts.Single();
                Check(report.Publications == 1 - pass && report.Measurements == 2 * (1 - pass) && report.ArchivedSchedules == 6
                    && album.ExternalIds.SequenceEqual(["42", "43"]) && album.Target == "-100777"
                    && album.Published == DateTimeOffset.Parse("2026-01-02T03:04:05Z")
                    && library.Metrics.Count == 2 && library.LatestMetrics[album.Id].Values.Views == 100, "History/album/measurement mismatch");
                Check((await store.QueueAsync()).Count == 0 && (await store.HistoryAsync()).Count == 0, "Import started a job");
                Check(!Directory.EnumerateDirectories(folder).Any(), "Unencrypted database staging retained");
                var restored = Path.Combine(root, $"restored-{pass}");
                await archive.RestoreAsync(restored);
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    Check(File.ReadAllBytes(file).SequenceEqual(File.ReadAllBytes(Path.Combine(restored, Path.GetRelativePath(source, file)))),
                        "Restored file differs from Python original");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("profile archive streams large/empty files; encrypted names and data round-trip without touching source", async () =>
        {
            var root = Root();
            try
            {
                var source = Path.Combine(root, "python"); Directory.CreateDirectory(Path.Combine(source, "unknown"));
                var secret = Encoding.UTF8.GetBytes("unknown-api-secret-for-migration");
                await File.WriteAllBytesAsync(Path.Combine(source, "publish.json"), secret);
                await File.WriteAllBytesAsync(Path.Combine(source, "unknown", "large.bin"), RandomNumberGenerator.GetBytes(2_200_000));
                await File.WriteAllTextAsync(Path.Combine(source, "empty"), "");
                var before = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(p => p, p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));
                var archivePath = Path.Combine(root, "archive");
                using (var archive = await EncryptedProfileArchive.CreateAsync(source, archivePath, Wrap)) Check(archive.Files.Length == 3, "Files missing");
                foreach (var file in Directory.GetFiles(archivePath)) Check(!Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)).Contains(Encoding.UTF8.GetString(secret)), "Plaintext secret leaked");
                Check(!Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(archivePath, "manifest.bin"))).Contains("publish.json"), "Manifest paths leaked");
                using var reopened = await EncryptedProfileArchive.OpenAsync(archivePath, Wrap);
                await reopened.VerifyAsync();
                await Fails(() => reopened.RestoreAsync(Path.Combine(source, "nested")));
                await Fails(() => reopened.RestoreAsync(Path.Combine(archivePath, "nested")));
                Check(reopened.Source == source, "Stable source identity missing");
                var restored = Path.Combine(root, "recovered"); await reopened.RestoreAsync(restored);
                foreach (var (file, hash) in before)
                {
                    Check(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) == hash, "Source changed");
                    var restoredHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(restored, Path.GetRelativePath(source, file)))));
                    Check(restoredHash == hash, "Restored data changed");
                }
                await Fails(() => reopened.RestoreAsync(restored));
            }
            finally { Directory.Delete(root, true); }
        });
        await run("profile archive rejects altered headers, ciphertext, swapped files and truncation; failed restore is removed", async () =>
        {
            var root = Root();
            try
            {
                var source = Path.Combine(root, "python"); Directory.CreateDirectory(source);
                await File.WriteAllTextAsync(Path.Combine(source, "a"), "secret-a"); await File.WriteAllTextAsync(Path.Combine(source, "b"), "secret-b");
                using var archive = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "archive"), Wrap);
                var path = Path.Combine(archive.Folder, archive.Files[0].Id + ".bin"); var original = await File.ReadAllBytesAsync(path);
                foreach (var modified in new[] { original[..^1], original.Select((b, i) => i == 9 ? (byte)(b ^ 1) : b).ToArray(), original.Select((b, i) => i == 0 ? (byte)0xff : b).ToArray(), await File.ReadAllBytesAsync(Path.Combine(archive.Folder, archive.Files[1].Id + ".bin")) })
                {
                    await File.WriteAllBytesAsync(path, modified);
                    await Fails(async () => { await archive.ReadAsync("a"); });
                    await Fails(() => archive.VerifyAsync());
                    var destination = Path.Combine(root, "failed");
                    await Fails(() => archive.RestoreAsync(destination)); Check(!Directory.Exists(destination), "Partial plaintext restore left behind");
                }
            }
            finally { Directory.Delete(root, true); }
        });
        await run("profile import rejects overlap, symlinks, cancellation and a profile changed during capture", async () =>
        {
            var root = Root();
            try
            {
                var source = Path.Combine(root, "python"); Directory.CreateDirectory(source); await File.WriteAllTextAsync(Path.Combine(source, "ui.json"), "{}");
                await Fails(async () => { using var bad = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(source, "archive"), Wrap); });
                using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
                await Fails(async () => { using var bad = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "cancelled"), Wrap, cancellation.Token); });
                await Fails(async () => { using var bad = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "changed"), key => { File.WriteAllText(Path.Combine(source, "new-file"), "changed"); return key.ToArray(); }); });
                Check(!Directory.Exists(Path.Combine(root, "changed")), "Invalid archive retained");
                if (!OperatingSystem.IsWindows())
                {
                    File.CreateSymbolicLink(Path.Combine(source, "linked"), Path.Combine(source, "ui.json"));
                    await Fails(async () => { using var bad = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "linked-archive"), Wrap); });
                }
            }
            finally { Directory.Delete(root, true); }
        });
        await run("Python profile imports account choices, bilingual drafts, templates, ALT and owned media; schedules remain review-only", async () =>
        {
            var root = Root();
            try
            {
                var source = Path.Combine(root, "python"); Directory.CreateDirectory(Path.Combine(source, "uploads", "0123456789abcdef"));
                await File.WriteAllBytesAsync(Path.Combine(source, "uploads", "0123456789abcdef", "original.png"), [1, 2, 3]);
                await File.WriteAllTextAsync(Path.Combine(source, "publish.json"), """
                    {"modules":{"translation":true},"telegram":{"bot_token":"123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","transport":"mtproto","spoiler_nsfw":true,"channels":[{"id":"https://t.me/c/1/42","title":"One","rating":"sfw","originals":"reply"},{"id":2,"title":"Two","rating":"nsfw","originals":"comments"},{"id":"@third","title":"Three","originals":"none"},{"id":"@bad","rating":"unknown"}],"group":{"id":"-100777","title":"Forum","sfw_topic":17,"nsfw_topic":"18","nsfw_topic_title":"Adult"}},"discord":{"webhooks":[{"url":"https://discord.com/api/webhooks/123/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":"Art"},{"url":"https://discordapp.com/api/webhooks/456/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"Other","rating":"nsfw"},{"url":"https://discord.com/api/webhooks/456/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","name":"Duplicate"},{"url":"https://example.invalid/private-webhook","name":"Unsupported"}]},"bluesky":{"handle":"test.bsky.social","langs":["ru","en","bad_tag","pt-BR"]}, "hashtags":{"position":"end","constant":["fox","красная-лиса"],"rating_tags":{"sfw":"sfw","erotic":"nsfw","explicit":"explicit"},"use":{"discord":false}},"signatures":{"use":{"discord":false},"platforms":{"telegram":{"sfw":"Подпись","en":{"nsfw":"English 18+"}},"discord":{"sfw":"Disabled"}}},"text_lang":{"discord":"en"},"platform_texts_enabled":{"telegram":true,"discord":true},"unknown":{"api_key":"unknown-secret"}}
                    """);
                const string draft = """{"title":"Русское название","text":"Текст","rating":"explicit","signature":false,"hashtags":["Loona_(helluva_boss)","Красная-лиса"],"variants":{"en":{"title":"English","text":"Body"}},"platform_texts":{"telegram":{"enabled":true,"title":"Telegram","text":"Custom"},"discord":{"enabled":true,"title":"Custom English","text":"Custom body"}},"files":["0123456789abcdef","fedcba9876543210"],"alts":{"0123456789abcdef":"Accessible description"}}""";
                await File.WriteAllTextAsync(Path.Combine(source, "ui.json"), "{\"draft\":" + draft + "}");
                var templateDraft = draft.Insert(1, "\"profile\":{\"text_lang\":{\"bluesky\":\"en\"}},");
                await File.WriteAllTextAsync(Path.Combine(source, "templates.json"),
                    "{\"items\":[{\"id\":\"0123456789abcdef\",\"name\":\"Template\",\"updated\":\"2026-11-04T02:00:00+00:00\",\"draft\":" + templateDraft + "}]}");
                using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(source, "posts.db"), Pooling = false }.ToString()))
                {
                    await db.OpenAsync(); using var command = db.CreateCommand();
                    command.CommandText = "CREATE TABLE saved_drafts(id INTEGER,name TEXT,draft TEXT,status TEXT,updated TEXT); CREATE TABLE scheduled(id INTEGER,draft TEXT,state TEXT,run_at TEXT); INSERT INTO saved_drafts VALUES(1,'Saved',$draft,'ready','2026-11-03T02:00:00+00:00'); INSERT INTO scheduled VALUES(1,$draft,'pending','2026-12-03T12:00:00+03:00');";
                    command.Parameters.AddWithValue("$draft", draft); await command.ExecuteNonQueryAsync();
                }
                using var archive = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "archive"), Wrap);
                var settings = await PythonProfile.SettingsAsync(archive);
                Check(settings.Channels.Length == 3 && settings.Channels[0].RatingRule == "sfw" &&
                    settings.TelegramToken == "123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" && settings.Telegram.Demo &&
                    settings.Discord.Demo && settings.Bluesky.Demo, "Settings lost or real mode enabled");
                var existing = new DestinationProfile("native", "Edited in Native",
                    new(false, "@THIRD", RatingRule: "sfw", DestinationId: "native"), "987");
                Check(settings.Bluesky.Languages?.SequenceEqual(["ru", "en", "pt-BR"]) == true, "Bluesky language tags were not imported");
                var (primary, additional) = PythonProfile.PlanTelegramMigration(settings, settings.Channels[0], [existing]);
                Check(primary.Demo && primary.Chat == "-1001" && primary.RatingRule == "sfw" && primary.SendTelegramPngOriginals,
                    "Primary channel normalization, rating or PNG reply mode was lost");
                Check(additional.Count(profile => profile.Id == existing.Id && profile == existing) == 1,
                    "An existing native destination was replaced or duplicated");
                var second = additional.Single(profile => profile.Options.Chat == "-1002");
                Check(second.Options.Demo && second.Options.RatingRule == "nsfw" && second.Options.SendTelegramPngOriginals && second.Options.TelegramPngInDiscussion &&
                    second.CredentialId == "123", "PNG comments were converted to replies or the channel changed");
                var topics = additional.Where(profile => profile.Options.TelegramTopicId is not null).ToArray();
                Check(topics.Length == 2 && topics.All(profile => !profile.Enabled && profile.Options.Demo &&
                    profile.Options.Chat == "-100777" && !profile.Options.SendTelegramPngOriginals) &&
                    topics.Single(profile => profile.Options.TelegramTopicId == 17).Options.RatingRule == "sfw" &&
                    topics.Single(profile => profile.Options.TelegramTopicId == 18).Options.RatingRule == "nsfw",
                    "Forum topics were dropped or activated as direct posts");
                Check(PythonProfile.PlanTelegramMigration(settings, settings.Channels[0], additional).Additional.SequenceEqual(additional),
                    "Reimport duplicated destinations or changed IDs");
                Check(settings.TelegramNotes.Any(note => note.Contains("MTProto")) &&
                    settings.TelegramNotes.Any(note => note.Contains("пересылки из истории")), "Telegram transport or forwarding import details were lost");
                var topicsOnly = PythonProfile.PlanTelegramMigration(settings with { Channels = [] }, null, []);
                Check(topicsOnly.Primary.Chat == "" && topicsOnly.Additional.All(profile => profile.Options.TelegramTopicId is not null),
                    "An import containing only topics enabled sending to the root group");
                Check(settings.DiscordDestinations.Length == 2 && settings.UnsupportedDiscordWebhooks == 1 &&
                    settings.DiscordDestinations[0].Name == "Art", "Webhook validation or deduplication failed");
                Check(settings.Signatures["telegram"].Safe == "Подпись" &&
                    settings.Signatures["telegram"].EnglishMature == "English 18+" &&
                    !settings.Signatures["discord"].Enabled, "Python signature modes were lost");
                Check(settings.Hashtags is { AtEnd: true, Discord: false, Constant: "fox красная_лиса", Explicit: "explicit" },
                    "Python hashtag settings were lost");
                var discord = PythonProfile.PlanDiscordMigration(settings, settings.DiscordDestinations[0], additional);
                var extraWebhook = discord.Additional.Single(profile => profile.Options.Platform == "discord");
                Check(discord.Primary is { Demo: true, WebhookId: "123", ChannelId: "" } &&
                    extraWebhook.Options is { Demo: true, RatingRule: "nsfw" } && extraWebhook.CredentialId == "456",
                    "Imported Discord endpoints were activated or lost their rating");
                Check(discord.Additional.Where(profile => profile.Options.Platform == "telegram").SequenceEqual(additional),
                    "Discord import replaced Telegram migration");
                Check(discord.Secrets.Count == 2 && discord.Secrets["destination:" + extraWebhook.Id] == settings.Webhooks[1] &&
                    !JsonSerializer.Serialize(discord.Additional).Contains("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"), "Webhook secret escaped its vault mapping");
                var repeated = PythonProfile.PlanDiscordMigration(settings, settings.DiscordDestinations[0], discord.Additional);
                Check(repeated.Additional.SequenceEqual(discord.Additional) && repeated.Secrets.Count == 1, "Reimport replaced an existing webhook");
                var record = await PythonProfile.PrepareAsync(archive, source, Path.Combine(root, "media"));
                Check(record.Items.Length == 4 && record.Items.Single(i => i.Kind == "Шаблон").Draft.Title == "Русское название", "Draft/template import incomplete");
                var current = record.Items.Single(i => i.Key == "current");
                Check(!current.Draft.IncludeSignature && current.Draft.Hashtags == "loona красная_лиса",
                    "Per-draft signature opt-out or selected hashtags were lost");
                Check(current.Draft.Images.Length == 1 && File.Exists(current.Draft.Images[0]) && !current.Draft.Images[0].StartsWith(source), "Media not owned by native app");
                Check(current.Draft.AltFor(0) == "Accessible description" && current.Draft.EnglishTitle == "English" && current.Draft.ContentLabel == "explicit", "Text/ALT/rating lost");
                Check(current.Draft.ForPlatform("telegram").Title == "Telegram" && current.Draft.LanguageFor("discord") == "en" && current.Draft.ForPlatform("discord").Title == "Custom English", "Per-platform texts lost");
                var scheduled = record.Items.Single(i => i.Kind == "Расписание");
                Check(scheduled.Incomplete && scheduled.ScheduledAt == new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero),
                    "Imported schedule lost missing attachment or time zone");
                Check(current.Warnings.Any(w => w.Contains("отсутствует")) && record.Items.Single(i => i.Kind == "Расписание").Warnings.Any(w => w.Contains("паузе")), "Review warnings missing");
                var json = JsonSerializer.Serialize(record); Check(!json.Contains("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa") && !json.Contains("private-token") && !json.Contains("private-webhook") && !json.Contains("unknown-secret"), "Secrets leaked into SQLite document");
                var store = new Store(Path.Combine(root, "native")); await store.InitializeAsync(); await store.SaveDocumentAsync("python-migration", record);
                Check((await store.QueueAsync()).Count == 0 && (await store.HistoryAsync()).Count == 0, "Import activated scheduled posts");
                var editor = new EditorDraft(new Draft("Текущая работа"), ["telegram"], []);
                await store.SaveEditorDraftAsync(editor);
                Check(await store.ImportPythonDraftsAsync(record) == (1, 0), "Named draft was not imported on its own");
                var imported = (await store.SavedDraftsAsync()).Single();
                Check(imported.Ready && imported.Name == "Saved" && imported.Updated == DateTimeOffset.Parse("2026-11-03T02:00:00+00:00")
                    && imported.Editor.Draft.SameContent(current.Draft) && imported.Editor.Platforms.Length == 0
                    && imported.Editor.Destinations.Length == 0 && imported.ImportWarnings!.Any(w => w.Contains("отсутствует")),
                    "Imported draft lost metadata, content, warnings or enabled destinations");
                Check((await store.ReadEditorDraftAsync()).SameContent(editor) && (await store.QueueAsync()).Count == 0, "Import changed the open draft or activated the queue");
                await store.SaveEditorDraftAsync(imported.Editor, imported with { Name = "Изменено в C#" });
                store = new Store(Path.Combine(root, "native"));
                Check(await store.ImportPythonDraftsAsync(record with { Archive = Path.Combine(root, "another-copy") }) == (0, 1)
                    && (await store.SavedDraftsAsync()).Single().Name == "Изменено в C#", "Reimport duplicated a draft or overwrote a local edit");
                var item = record.Items.Single(row => row.Key == "template:0123456789abcdef");
                Check(record.HasStableTemplateKeys && item.Draft.ForPlatform("bluesky").Title == "English"
                    && await store.ImportPythonTemplatesAsync(record) == (1, 0), "Template ID, language override or import was lost");
                var template = (await store.PublicationTemplatesAsync()).Single();
                var preview = template.Apply(new(new Draft(ImagePath: "keep.png", AltTexts: ["Keep ALT"]), ["discord"], []));
                Check(template.ImportedFromPython && template.Content.Images.Length == 0 && template.Content.AltTexts is null
                    && template.Updated == DateTimeOffset.Parse("2026-11-04T02:00:00+00:00") && template.Platforms.Length == 0
                    && preview.Draft.Images.SequenceEqual(["keep.png"]) && preview.Draft.AltFor(0) == "Keep ALT", "Imported template copied attachments, lost its date or selected a destination");
                var reordered = record.Items.Reverse().Select(row => row.Key == item.Key ? row with { Name = "Another template name" } : row).ToArray();
                Check(await store.ImportPythonTemplatesAsync(record with { Items = reordered }) == (0, 1)
                    && (await store.PublicationTemplatesAsync()).Single().Name == "Template", "Template import depended on order or overwrote an existing template");
                Check(!Directory.GetDirectories(archive.Folder, "reading-*").Any(), "Plaintext database staging retained");
            }
            finally { Directory.Delete(root, true); }
        });
        await run("migration isolates corrupt sections, detects changed media and preserves ALT and shared tags", async () =>
        {
            var root = Root();
            try
            {
                var source = Path.Combine(root, "source");
                foreach (var uid in new[] { "1111111111111111", "2222222222222222" })
                {
                    var dir = Directory.CreateDirectory(Path.Combine(source, "uploads", uid));
                    await File.WriteAllTextAsync(Path.Combine(dir.FullName, "file.png"), uid);
                }
                await File.WriteAllTextAsync(Path.Combine(source, "uploads", "1111111111111111.sha256"), new string('0', 64));
                await File.WriteAllTextAsync(Path.Combine(source, "ui.json"), """
                    {"draft":{"title":"Valid","files":["1111111111111111","2222222222222222"],"alts":{"2222222222222222":"Keep ALT"},
                    "booru_posts":{"e6ai":{"tags":{"2222222222222222":["common","only_here"]}},
                    "e621":{"tags":{"2222222222222222":["common"]}},"floofgens":{"tags":{"2222222222222222":["common"]}}}}}
                    """);
                await File.WriteAllTextAsync(Path.Combine(source, "templates.json"), "{");
                await File.WriteAllTextAsync(Path.Combine(source, "posts.db"), "not SQLite");
                using var archive = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "archive"), Wrap);
                var media = Path.Combine(root, "media");
                var profile = await PythonProfile.PrepareAsync(archive, source, media);
                var item = profile.Items.Single();
                Check(item.Draft.Title == "Valid" && item.Draft.Images.Length == 1 && item.Draft.AltFor(0) == "Keep ALT"
                    && item.Draft.BooruTagsFor(0) == "common" && Directory.GetFiles(media).Length == 1, "Corrupt attachment displaced ALT or tags");
                Check(item.Draft.TagsAt("blep.art", 0).Text == "common only_here" &&
                    item.Draft.TagsAt("e621", 0).Text == "common" && item.Draft.TagsAt("floofgens", 0).Text == "common",
                    "Imported attachment lost or shared private tags");
                Check(profile.SkippedAttachments == 1 && item.Warnings.Any(w => w.Contains("Контрольная сумма"))
                    && profile.Notes.Any(n => n.Contains("templates.json")) && profile.Notes.Any(n => n.Contains("posts.db")),
                    "Incomplete migration was not reported");
                Check(!Directory.EnumerateDirectories(archive.Folder).Any(), "Database retained after failure");
                await archive.VerifyAsync();
            }
            finally { Directory.Delete(root, true); }
        });
        await run("draft profiles override global languages without enabling targets or exposing excluded credentials", async () =>
        {
            var root = Root();
            try
            {
                var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
                await File.WriteAllTextAsync(Path.Combine(source, "publish.json"), """
                    {"modules":{"translation":true},"text_lang":{"vk":"main","x":"en"},"platform_texts_enabled":{"e621":true},
                    "legacy_booru_site":"e621"}
                    """);
                await File.WriteAllTextAsync(Path.Combine(source, "ui.json"), """
                    {"draft":{"title":"Название","text":"Основной","variants":{"en":{"title":"Title","text":"Body"}},
                    "profile":{"platforms":["vk","bad-private-value"],"vk":{"include_title":false},"text_lang":{"vk":"en"},
                    "deviantart":{"subscriber_only":true}},"exclude":["hidden-secret"],
                    "platform_texts":{"e6ai":{"enabled":true,"text":"Site text"}}}}
                    """);
                await File.WriteAllTextAsync(Path.Combine(source, "templates.json"), """
                    {"items":[{"id":"same","draft":{"text":"first"}},{"id":"same","draft":{"text":"second"}},null]}
                    """);
                using var archive = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "archive"), Wrap);
                var profile = await PythonProfile.PrepareAsync(archive, source, Path.Combine(root, "media"));
                var item = profile.Items.Single(i => i.Key == "current");
                Check(item.Draft.ForPlatform("vk").PlainText == "Body" && item.Draft.ForPlatform("x").Title == "Title"
                    && item.Draft.ForPlatform("e621").Text == "Site text" && item.Draft.ForPlatform("blep.art").Text == "Основной",
                    "Title settings, language or legacy Booru alias lost");
                Check(item.Warnings.Any(w => w.Contains("DeviantArt")) && item.Warnings.Any(w => w.Contains("ВКонтакте"))
                    && !string.Join(" ", item.Warnings).Contains("bad-private-value") && !JsonSerializer.Serialize(profile).Contains("hidden-secret"),
                    "Unsafe profile review hints");
                Check(profile.SkippedItems == 2 && profile.Items.Single(i => i.Kind == "Шаблон").Draft.Text == "first",
                    "Duplicate template silently replaced its original");
            }
            finally { Directory.Delete(root, true); }
        });
        await run("translation migration reads a compatible endpoint, style and key from an encrypted Python profile", async () =>
        {
            var root = Root();
            try
            {
                var source = Path.Combine(root, "python"); Directory.CreateDirectory(source);
                var path = Path.Combine(source, "publish.json");
                await File.WriteAllTextAsync(path, """{"translate":{"base":"http://127.0.0.1:11434/v1/chat/completions/","model":"translator","style":"Кратко","api_key":"sample-key"}}""");
                await File.WriteAllTextAsync(Path.Combine(source, "telegram.json"), """{"api_id":125,"api_hash":"0123456789abcdef0123456789abcdef","user_id":456}""");
                using var archive = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "translation"), Wrap);
                var mt = await PythonProfile.ReadMtSettingsAsync(archive);
                Check(mt.ApiId == 125 && !mt.Originals && mt.UserId == 0 && mt.Key.Length == 64 && !mt.ToString().Contains(mt.ApiHash),
                    "MTProto import reused a session or enabled the transport");
                var (options, key) = await PythonProfile.ReadTranslationMigrationAsync(archive);
                Check(options.Address == "http://127.0.0.1:11434/v1" && options.Model == "translator" && options.Style == "Кратко"
                    && key == "sample-key" && !JsonSerializer.Serialize(options).Contains(key), "Translation migration mixed its key into public settings or lost a field");

                await File.WriteAllTextAsync(path, """{"translate":{"base":"http://remote.example.test/v1","api_key":"sample-key"}}""");
                using var invalid = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(root, "rejected"), Wrap);
                await Fails(() => PythonProfile.ReadTranslationMigrationAsync(invalid));
                await PythonProfile.SettingsAsync(invalid);
            }
            finally { Directory.Delete(root, true); }
        });
        await run("migration settings transaction rolls back documents and credentials together", async () =>
        {
            var root = Root();
            try
            {
                var store = new Store(root); await store.InitializeAsync(); await store.SaveDocumentAsync("options", new AppOptions(Chat: "old"));
                var secret = "old-secret";
                await Fails(() => store.SaveMigrationSettingsAsync(new() { ["options"] = new AppOptions(Chat: "new") },
                    () => { secret = "new-secret"; throw new IOException("Interrupted vault write"); }, () => secret = "old-secret"));
                Check((await store.ReadDocumentAsync<AppOptions>("options"))?.Chat == "old" && secret == "old-secret", "Partial settings migration committed");
                await store.SaveMigrationSettingsAsync(new() { ["options"] = new AppOptions(Chat: "new") }, () => secret = "new-secret", () => secret = "old-secret");
                Check((await store.ReadDocumentAsync<AppOptions>("options")) is { Chat: "new", Demo: true } && secret == "new-secret", "Valid settings migration failed");
            }
            finally { Directory.Delete(root, true); }
        });
        await run("encrypted-profile history import is idempotent across temporary paths and retains no raw database or JSON", async () =>
        {
            var root = Root();
            try
            {
                var native = new Store(Path.Combine(root, "native")); await native.InitializeAsync();
                var source = Path.Combine(root, "source.db");
                using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Pooling = false }.ToString()))
                {
                    await db.OpenAsync(); using var command = db.CreateCommand(); command.CommandText = """
                        CREATE TABLE posts(id INTEGER PRIMARY KEY,platform TEXT,chat_id TEXT,msg_id INTEGER,date_utc TEXT,text TEXT,private_extra TEXT);
                        INSERT INTO posts VALUES(1,'telegram','-100777',42,'2026-11-01T00:00:00Z','Title','should-stay-only-in-encrypted-copy');
                        """; await command.ExecuteNonQueryAsync();
                }
                for (var index = 0; index < 2; index++)
                {
                    var copy = Path.Combine(root, "staged-" + index + ".db"); File.Copy(source, copy);
                    var report = await new LegacyImporter(native).ImportAsync(copy, sourceIdentity: source, retainSource: false);
                    Check(report.Publications == (index == 0 ? 1 : 0) && report.Snapshot == "", "Stable identity or protected import report wrong");
                }
                var library = await native.LibraryAsync(); Check(library.Posts.Single().OriginalJson == "", "Raw source JSON leaked");
                Check(!Directory.GetDirectories(Path.Combine(native.Folder, "imports")).Any(), "Raw snapshot retained");
            }
            finally { Directory.Delete(root, true); }
        });
    }
}
