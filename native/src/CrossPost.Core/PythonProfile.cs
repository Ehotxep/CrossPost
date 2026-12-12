using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace CrossPost.Core;

public record MigrationDestination(string Id, string Name, string RatingRule = "all",
    int? TelegramTopicId = null, bool SendTelegramPngOriginals = false, bool TelegramPngInDiscussion = false)
{
    public string TelegramLabel => $"{Name} · {Id}";
    public override string ToString() => Name;
}
public record MigrationItem(string Key, string Kind, string Name, Draft Draft, string[] Warnings,
    bool Ready = false, DateTimeOffset? Updated = null, DateTimeOffset? ScheduledAt = null, bool Incomplete = false)
{
    public override string ToString() => $"{Kind}: {Name}";
}
public record MigrationRecord(string Archive, string Source, MigrationItem[] Items, string[] Notes, bool HasSavedDraftMetadata = false,
    bool HasStableTemplateKeys = false, int SkippedAttachments = 0, int SkippedItems = 0)
{
    public string Summary()
    {
        int Count(string prefix) => Items.Count(i => i.Key.StartsWith(prefix, StringComparison.Ordinal));
        var attachments = Items.SelectMany(item => item.Draft.Images).Distinct().Count();
        return $"Текущих черновиков — {Count("current")}, сохранённых — {Count("saved_drafts:")}, шаблонов — {Count("template:")}.\n"
            + $"Заданий для проверки — {Count("scheduled:")}. В очередь ничего не добавлено.\n"
            + $"Скопировано уникальных вложений — {attachments}. Пропущено вложений — {SkippedAttachments}, записей — {SkippedItems}.";
    }
}
public record MigrationSettings(AppOptions Telegram, string TelegramToken, MigrationDestination[] Channels,
    DiscordOptions Discord, string[] Webhooks, MigrationDestination[] DiscordDestinations, BlueskyOptions Bluesky,
    MigrationDestination[] TelegramTopics, string[] TelegramNotes, int UnsupportedDiscordWebhooks, Dictionary<string, PublicationSignature> Signatures, PublicationHashtags? Hashtags);

public static partial class PythonProfile
{
    private static JsonElement Property(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;
    private static string Text(JsonElement value, string key) => Property(value, key) is var item && item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ValueKind == JsonValueKind.Number ? item.GetRawText() : "";
    private static bool Flag(JsonElement value, string key, bool fallback = false) => Property(value, key) is var item && item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : fallback;
    private static JsonElement[] Array(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [];
    private static async Task<JsonElement> JsonAsync(EncryptedProfileArchive archive, string path, CancellationToken ct)
    {
        if (!archive.Files.Any(f => f.Path == path)) return default;
        using var document = JsonDocument.Parse(await archive.ReadAsync(path, ct: ct));
        return document.RootElement.Clone();
    }
    private static string DestinationRating(JsonElement value) => Text(value, "rating") switch { "sfw" => "sfw", "nsfw" => "nsfw", _ => "all" };
    public static async Task<TelegramMtSettings> ReadMtSettingsAsync(EncryptedProfileArchive archive, CancellationToken ct = default)
    {
        var keys = await JsonAsync(archive, "telegram.json", ct);
        var hash = Text(keys, "api_hash").Trim();
        if (!int.TryParse(Text(keys, "api_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id <= 0 || hash.Length != 32 || !hash.All(Uri.IsHexDigit))
            throw new InvalidOperationException("В копии нет корректных API ID и API hash Telegram.");
        return new(id, hash, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Guid.NewGuid().ToString("N"), false);
    }

    public static async Task<(TranslationOptions Options, string Key)> ReadTranslationMigrationAsync(EncryptedProfileArchive archive,
        CancellationToken ct = default)
    {
        var settings = Property(await JsonAsync(archive, "publish.json", ct), "translate");
        if (settings.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("В копии Python нет настроек сервиса перевода.");

        var defaults = new TranslationOptions();
        var address = Text(settings, "base").Trim();
        var model = Text(settings, "model").Trim();
        var options = new TranslationOptions(address.Length > 0 ? address : defaults.Address,
            model.Length > 0 ? model : defaults.Model, Text(settings, "style")).Normalize();
        var key = Text(settings, "api_key").Trim();
        TranslationClient.ValidateKey(key);
        return (options, key);
    }

    public static async Task<MigrationSettings> SettingsAsync(EncryptedProfileArchive archive, CancellationToken ct = default)
    {
        var settings = await JsonAsync(archive, "publish.json", ct);
        var telegram = Property(settings, "telegram"); var discord = Property(settings, "discord"); var bluesky = Property(settings, "bluesky");
        var (channels, topics, notes) = ReadTelegramDestinations(telegram);
        var hooks = Array(Property(discord, "webhooks"));
        var urls = new List<string>();
        var destinations = new List<MigrationDestination>();
        var usedWebhooks = new HashSet<string>();
        var unsupportedWebhooks = 0;
        foreach (var hook in hooks)
        {
            var url = Text(hook, "url");
            DiscordEndpoint endpoint;
            try { endpoint = DiscordEndpoint.Parse(url); }
            catch (InvalidOperationException) { unsupportedWebhooks++; continue; }
            if (!usedWebhooks.Add(endpoint.Id)) continue;
            var name = Text(hook, "name").Trim();
            var token = url.Trim().TrimEnd('/').Split('/')[^1];
            if (name.Length == 0 || name.Contains(token, StringComparison.Ordinal))
                name = endpoint.ToString();
            urls.Add(url);
            destinations.Add(new(endpoint.Id, name, DestinationRating(hook)));
        }
        var signatureSettings = Property(settings, "signatures");
        var signatures = new Dictionary<string, PublicationSignature>();
        foreach (var platform in new[] { "telegram", "discord", "bluesky" })
        {
            var rule = Property(Property(signatureSettings, "platforms"), platform);
            var enabled = Property(Property(signatureSettings, "use"), platform);
            if (rule.ValueKind != JsonValueKind.Object && enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
            var english = Property(rule, "en");
            signatures[platform] = new(enabled.ValueKind != JsonValueKind.False, Text(rule, "sfw"),
                Text(rule, "nsfw"), Text(english, "sfw"), Text(english, "nsfw"));
        }
        var hashtagSettings = Property(settings, "hashtags");
        var ratingTags = Property(hashtagSettings, "rating_tags");
        var tagPlatforms = Property(hashtagSettings, "use");
        string RatingTag(string key, string fallback) => Property(ratingTags, key).ValueKind == JsonValueKind.Undefined
            ? fallback : Text(ratingTags, key);
        var hashtags = hashtagSettings.ValueKind == JsonValueKind.Object
            ? new PublicationHashtags(Flag(hashtagSettings, "enabled", true), Text(hashtagSettings, "position") == "end",
                ReadHashtags(Property(hashtagSettings, "constant")) ?? "", RatingTag("sfw", "sfw"),
                RatingTag("erotic", "nsfw"), RatingTag("explicit", "nsfw"), Flag(tagPlatforms, "telegram", true), Flag(tagPlatforms, "discord", true),
                Flag(tagPlatforms, "bluesky", true))
            : null;
        // Python OAuth/JWT sessions are preserved in the archive, never treated as app passwords.
        return new(new(Demo: true, Spoiler: Flag(telegram, "spoiler_nsfw", true)), Text(telegram, "bot_token"), channels,
            new(Demo: true, Spoiler: Flag(discord, "blur_nsfw", true), SuppressEmbeds: Flag(discord, "no_previews", true)),
            urls.ToArray(), destinations.ToArray(), new(Demo: true, Handle: Text(bluesky, "handle"),
                Languages: Array(Property(bluesky, "langs")).Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!).Where(BlueskyClient.IsLanguageTag).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray()), topics, notes, unsupportedWebhooks, signatures, hashtags);
    }
    private static string? ReadHashtags(JsonElement items) => items.ValueKind == JsonValueKind.Array
        ? string.Join(" ", items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => PublicationHashtags.NormalizeTag(item.GetString() ?? "")).Where(tag => tag.Length > 0))
        : null;

    private static string TelegramAddress(string value)
    {
        var address = value.Trim();
        var link = Regex.Match(address, @"^(?:https?://)?t\.me/(?:c/([0-9]+)|([A-Za-z][A-Za-z0-9_]{3,}))(?=[/?#]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (link.Success) address = link.Groups[1].Success ? link.Groups[1].Value : "@" + link.Groups[2].Value;
        if (Regex.IsMatch(address, @"^-?[1-9][0-9]*$"))
        {
            var chatId = address.StartsWith('-') ? address : "-100" + address;
            return long.TryParse(chatId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ? chatId : "";
        }
        return Regex.IsMatch(address, @"^@?[A-Za-z][A-Za-z0-9_]{3,}$") ? "@" + address.TrimStart('@') : "";
    }

    private static (MigrationDestination[] Channels, MigrationDestination[] Topics, string[] Notes) ReadTelegramDestinations(JsonElement telegram)
    {
        var channels = new List<MigrationDestination>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notes = new HashSet<string>();
        foreach (var channel in Array(Property(telegram, "channels")))
        {
            var address = TelegramAddress(Text(channel, "id"));
            var rating = Text(channel, "rating");
            if (address.Length == 0 || rating is not ("" or "all" or "sfw" or "nsfw"))
            {
                notes.Add("Каналы Telegram с неизвестным адресом или правилом рейтинга оставлены в копии.");
                continue;
            }
            if (!seen.Add(address))
            {
                notes.Add("Повторяющиеся адреса Telegram представлены первой записью. Проверьте их правила перед отправкой.");
                continue;
            }

            var title = Text(channel, "title").Trim();
            var mode = Text(channel, "originals");
            if (mode.Length == 0) mode = Text(telegram, "originals");
            var discussion = mode.Equals("comments", StringComparison.OrdinalIgnoreCase);
            var name = title.Length > 0 ? title : address;
            channels.Add(new(address, name, DestinationRating(channel),
                SendTelegramPngOriginals: discussion || mode.Equals("reply", StringComparison.OrdinalIgnoreCase),
                TelegramPngInDiscussion: discussion));
        }

        var group = Property(telegram, "group");
        var groupAddress = TelegramAddress(Text(group, "id"));
        var groupName = Text(group, "title").Trim();
        if (groupName.Length == 0) groupName = groupAddress;
        var topics = new List<MigrationDestination>();
        if (groupAddress.Length > 0)
        {
            foreach (var rating in new[] { "sfw", "nsfw" })
            {
                if (!int.TryParse(Text(group, rating + "_topic"), NumberStyles.None, CultureInfo.InvariantCulture, out var topic)
                    || topic <= 0) continue;
                var title = Text(group, rating + "_topic_title").Trim();
                if (title.Length == 0) title = $"Тема {topic}";
                var duplicate = topics.FindIndex(item => item.TelegramTopicId == topic);
                if (duplicate >= 0)
                    topics[duplicate] = topics[duplicate] with { RatingRule = "all" };
                else
                    topics.Add(new(groupAddress, $"{groupName} · {title}", rating, TelegramTopicId: topic));
            }
            if (topics.Count > 0)
                notes.Add("Темы пересылки добавляются как выключенные назначения. Включите тему, чтобы выбирать её для пересылки из истории.");
            else
                notes.Add("Группа Telegram без сохранённого ID темы оставлена в копии.");
        }
        if (Text(telegram, "transport") == "mtproto")
            notes.Add("Параметры MTProto переносятся отдельно. Для статистики нужен новый вход.");
        return (channels.ToArray(), topics.ToArray(), notes.ToArray());
    }

    public static (AppOptions Primary, DestinationProfile[] Additional) PlanTelegramMigration(
        MigrationSettings settings, MigrationDestination? mainChannel, IEnumerable<DestinationProfile> existing)
    {
        if (settings.Channels.Length > 0 && (mainChannel is null || !settings.Channels.Contains(mainChannel)))
            throw new InvalidOperationException("Выберите основной канал Telegram.");
        if (settings.Channels.Length == 0 && settings.TelegramTopics.Length == 0)
            throw new InvalidOperationException("В Python-профиле нет поддерживаемых назначений Telegram.");

        var credential = TelegramClient.BotId(settings.TelegramToken);
        static (string Chat, int? Topic) Address(string chat, int? topic) => (chat.ToUpperInvariant(), topic);
        var additional = existing.ToList();
        var used = additional.Where(profile => profile.Options.Platform == "telegram")
            .Select(profile => Address(profile.Options.Chat, profile.Options.TelegramTopicId)).ToHashSet();
        var primary = settings.Telegram;
        if (mainChannel is not null)
        {
            if (!used.Add(Address(mainChannel.Id, null)))
                throw new InvalidOperationException("Этот канал уже есть в дополнительных назначениях. Выберите другой основной канал.");
            primary = primary with { Chat = mainChannel.Id, RatingRule = mainChannel.RatingRule,
                SendTelegramPngOriginals = mainChannel.SendTelegramPngOriginals, TelegramPngInDiscussion = mainChannel.TelegramPngInDiscussion };
        }

        foreach (var destination in settings.Channels.Where(channel => channel != mainChannel).Concat(settings.TelegramTopics))
        {
            if (!used.Add(Address(destination.Id, destination.TelegramTopicId))) continue;
            var id = Guid.NewGuid().ToString("N");
            var options = settings.Telegram with { DestinationId = id, Chat = destination.Id, RatingRule = destination.RatingRule,
                TelegramTopicId = destination.TelegramTopicId, SendTelegramPngOriginals = destination.SendTelegramPngOriginals,
                TelegramPngInDiscussion = destination.TelegramPngInDiscussion };
            additional.Add(new(id, destination.Name, options, credential, Enabled: destination.TelegramTopicId is null));
        }
        return (primary, additional.ToArray());
    }

    public static (DiscordOptions Primary, DestinationProfile[] Additional, Dictionary<string, string> Secrets)
        PlanDiscordMigration(MigrationSettings settings, MigrationDestination? mainWebhook, IEnumerable<DestinationProfile> existing)
    {
        var index = System.Array.IndexOf(settings.DiscordDestinations, mainWebhook);
        if (index < 0 || mainWebhook is null) throw new InvalidOperationException("Выберите основной webhook Discord.");

        var additional = existing.ToList();
        var used = additional.Where(profile => profile.Options.Platform == "discord")
            .Select(profile => profile.CredentialId).ToHashSet(StringComparer.Ordinal);
        if (!used.Add(mainWebhook.Id))
            throw new InvalidOperationException("Этот webhook уже есть в дополнительных назначениях. Выберите другой основной webhook.");
        var primary = settings.Discord with { WebhookId = mainWebhook.Id, Name = mainWebhook.Name, RatingRule = mainWebhook.RatingRule };
        var secrets = new Dictionary<string, string> { ["discord"] = settings.Webhooks[index] };

        foreach (var (destination, url) in settings.DiscordDestinations.Zip(settings.Webhooks))
        {
            if (!used.Add(destination.Id)) continue;
            var id = Guid.NewGuid().ToString("N");
            var options = settings.Discord.PublishOptions with
            {
                Chat = "demo-" + id, DestinationId = id, RatingRule = destination.RatingRule
            };
            additional.Add(new(id, destination.Name, options, destination.Id));
            secrets["destination:" + id] = url;
        }
        return (primary, additional.ToArray(), secrets);
    }

    public static async Task<MigrationRecord> PrepareAsync(EncryptedProfileArchive archive, string source, string mediaFolder, CancellationToken ct = default)
    {
        var items = new List<MigrationItem>(); var notes = new List<string>();
        var skippedAttachments = 0;
        var skippedItems = 0;
        async Task<JsonElement> Section(string path)
        {
            try
            {
                var section = await JsonAsync(archive, path, ct);
                if (section.ValueKind is JsonValueKind.Object or JsonValueKind.Undefined) return section;
            }
            catch (JsonException) { }
            notes.Add($"Не удалось прочитать {path}. Этот раздел остался в защищённой копии.");
            return default;
        }
        var publish = await Section("publish.json");
        var ui = await Section("ui.json");
        var uploads = archive.Files.Where(file => file.Path.StartsWith("uploads/", StringComparison.Ordinal))
            .Select(file => file.Path.Split('/')).Where(parts => parts.Length == 3).ToLookup(parts => parts[1], parts => parts[2]);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var media = new Dictionary<string, string?>(StringComparer.Ordinal);
        var digests = archive.Files.Where(f => f.Path.EndsWith(".sha256", StringComparison.Ordinal)).ToDictionary(f => f.Path);
        async Task<bool> MatchesDigest(string uid, string target)
        {
            if (!digests.TryGetValue($"uploads/{uid}.sha256", out var digest)) return true;
            if (digest.Length > 128) return false;
            var expected = Encoding.ASCII.GetString(await archive.ReadAsync(digest.Path, 128, ct)).Trim();
            using var input = File.OpenRead(target);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
            return actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        async Task Add(string key, string kind, string name, JsonElement raw, bool ready = false, DateTimeOffset? updated = null, int excludedTargets = 0, DateTimeOffset? scheduledAt = null)
        {
            ct.ThrowIfCancellationRequested();
            if (raw.ValueKind != JsonValueKind.Object || !keys.Add(key)) { skippedItems++; return; }
            var skippedBefore = skippedAttachments;
            var warnings = new List<string>(); var images = new List<string>(); var alts = new List<string>();
            var tags = new List<string>();
            var files = Property(raw, "files");
            if (files.ValueKind is not (JsonValueKind.Array or JsonValueKind.Undefined or JsonValueKind.Null))
            {
                warnings.Add("Список вложений не распознан.");
                skippedAttachments++;
            }
            foreach (var file in Array(files))
            {
                var uid = file.ValueKind == JsonValueKind.String ? file.GetString() ?? "" : Text(file, "id");
                if (uid.Length != 16 || !uid.All(char.IsAsciiHexDigit)) { skippedAttachments++; warnings.Add("Не распознан идентификатор вложения."); continue; }
                var candidates = uploads[uid].Take(2).ToArray();
                if (candidates.Length != 1) { skippedAttachments++; warnings.Add("Исходное вложение отсутствует или неоднозначно: " + uid); continue; }
                var relative = $"uploads/{uid}/{candidates[0]}";
                var extension = Path.GetExtension(relative).ToLowerInvariant();
                if (!Draft.IsEditorMedia(relative)) { skippedAttachments++; warnings.Add("Формат сохранён в копии. Редактор принимает JPEG, PNG, GIF, MP4 и WebM."); continue; }
                if (!media.TryGetValue(uid, out var target))
                {
                    target = Path.Combine(mediaFolder, uid + extension);
                    await archive.CopyAsync(relative, target, ct);
                    bool matches;
                    try { matches = await MatchesDigest(uid, target); }
                    catch { File.Delete(target); throw; }
                    if (!matches) { File.Delete(target); target = null; }
                    media[uid] = target;
                }
                if (target is null)
                {
                    skippedAttachments++;
                    warnings.Add("Контрольная сумма вложения не совпала с данными Python. Файл оставлен в копии — " + uid);
                    continue;
                }
                if (images.Contains(target)) continue;
                images.Add(target);
                alts.Add(Text(Property(raw, "alts"), uid));
                tags.Add(ReadSharedTags(raw, uid, warnings));
            }
            var english = Property(Property(raw, "variants"), "en");
            var platformTexts = ReadPlatformTexts(publish, raw, english, warnings,
                Math.Max(excludedTargets, Array(Property(raw, "exclude")).Length));
            var label = Text(raw, "rating") switch { "erotic" or "q" or "questionable" => "erotic", "explicit" or "e" or "nsfw" => "explicit", _ => "sfw" };
            warnings.Add("Перед отправкой проверьте подпись, ссылки, теги, язык и площадки. Правила отправки Python не включаются автоматически.");
            if (kind == "Архив расписания")
                warnings.Add("Задание уже могло быть отправлено. Проверьте историю и площадку перед повтором. В рабочую очередь оно не добавлено.");
            if (kind == "Расписание")
                warnings.Add("Задание на паузе для проверки. В рабочую очередь не добавлено. Назначьте время заново после проверки.");
            var draft = new Draft(Text(raw, "title"), Text(raw, "text"), images.FirstOrDefault(), images.Skip(1).ToArray(), alts.ToArray(), label,
                Text(english, "title"), Text(english, "text"), PlatformTexts: platformTexts,
                IncludeSignature: Flag(raw, "signature", true), Hashtags: ReadHashtags(Property(raw, "hashtags")),
                BooruImageTags: tags.Any(tag => tag.Length > 0) ? tags.ToArray() : null);
            items.Add(new(key, kind, string.IsNullOrWhiteSpace(name) ? draft.Title is { Length: > 0 } title ? title : "Без названия" : name, draft, warnings.Distinct().ToArray(), ready, updated, scheduledAt, skippedBefore != skippedAttachments));
        }
        var current = Property(ui, "draft");
        if (current.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) await Add("current", "Текущий черновик", "", current);
        var templates = await Section("templates.json");
        if (templates.ValueKind == JsonValueKind.Object && Property(templates, "items").ValueKind != JsonValueKind.Array)
            notes.Add("Список шаблонов не распознан. Исходный файл доступен в защищённой копии.");
        foreach (var template in Array(Property(templates, "items")))
        {
            var id = Text(template, "id");
            var key = id.Length == 0 ? $"template:legacy:{Library.Key(template.GetRawText()):N}" : "template:" + id;
            var draft = Property(template, "draft");
            var updated = DateTimeOffset.TryParse(Text(template, "updated"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
                out var timestamp) ? timestamp : (DateTimeOffset?)null;
            await Add(key, "Шаблон", Text(template, "name"), draft.ValueKind == JsonValueKind.Undefined ? template : draft,
                updated: updated, excludedTargets: Array(Property(template, "excluded_targets")).Length);
        }
        if (archive.Files.Any(f => f.Path == "posts.db"))
        {
            try
            {
                await WithDatabaseAsync(archive, async connection =>
                {
                    foreach (var (table, kind) in new[] { ("saved_drafts", "Черновик"), ("scheduled", "Расписание") })
                    {
                        using var schema = connection.CreateCommand(); schema.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name"; schema.Parameters.AddWithValue("$name", table);
                        if (Convert.ToInt32(await schema.ExecuteScalarAsync(ct)) == 0) continue;
                        using var command = connection.CreateCommand(); command.CommandText = "SELECT * FROM " + table;
                        using var reader = await command.ExecuteReaderAsync(ct);
                        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToHashSet();
                        if (!columns.Contains("draft") || !columns.Contains("id")) { notes.Add("Неизвестная структура " + kind + "; данные доступны в защищённой копии."); continue; }
                        while (await reader.ReadAsync(ct))
                        {
                            try
                            {
                                using var json = JsonDocument.Parse(reader["draft"].ToString() ?? "{}");
                                var name = columns.Contains("name") ? reader["name"].ToString() ?? "" : Text(json.RootElement, "title");
                                var itemKind = kind;
                                DateTimeOffset? scheduledAt = null;
                                if (table == "scheduled")
                                {
                                    var state = columns.Contains("state") ? reader["state"].ToString() ?? "" : "неизвестно";
                                    var due = columns.Contains("run_at") ? reader["run_at"].ToString() ?? "" : "";
                                    name += " · " + due + " · " + state;
                                    if (state is not ("pending" or "missed")) itemKind = "Архив расписания";
                                    else if (DateTimeOffset.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
                                        scheduledAt = time.ToUniversalTime();
                                }
                                var ready = table == "saved_drafts" && columns.Contains("status") && reader["status"].ToString() == "ready";
                                var updated = table == "saved_drafts" && columns.Contains("updated")
                                    && DateTimeOffset.TryParse(reader["updated"].ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                                        ? date : (DateTimeOffset?)null;
                                await Add(table + ":" + reader["id"], itemKind, name, json.RootElement, ready, updated, scheduledAt: scheduledAt);
                            }
                            catch (JsonException) { skippedItems++; }
                        }
                    }
                    return true;
                }, ct);
            }
            catch (Exception error) when (error is SqliteException { SqliteErrorCode: 11 or 26 } or InvalidDataException)
            {
                notes.Add("База posts.db повреждена. Проверьте исходную базу перед переносом черновиков и истории.");
            }
        }
        if (skippedItems > 0) notes.Add("Повреждённые записи и повторные идентификаторы остались в защищённой копии.");
        notes.Add("Исходная папка целиком сохранена в зашифрованной копии. Ключ доступен только текущему пользователю Windows на этом ПК.");
        notes.Add("API-ключи остальных площадок, сессии, правила теггера и неизвестные настройки сохранены в копии. Они ещё не активируются в C#; браузерные сессии могут потребовать повторного входа.");
        notes.Add("Внешние папки моделей и экспортов за пределами выбранного профиля не копируются. Настройки старой папки приложения при необходимости перенесите отдельно.");
        return new(archive.Folder, source, items.ToArray(), notes.ToArray(), HasSavedDraftMetadata: true, HasStableTemplateKeys: true, SkippedAttachments: skippedAttachments, SkippedItems: skippedItems);
    }
}
