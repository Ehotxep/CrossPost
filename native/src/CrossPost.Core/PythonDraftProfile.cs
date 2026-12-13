using System.Text.Json;

namespace CrossPost.Core;

public static partial class PythonProfile
{
    private static readonly string[] TextPlatforms =
        ["telegram", "discord", "bluesky", "vk", "reddit", "joyreactor", "x", "deviantart", "e6ai", "floofgens", "e621"];

    private static string LegacySite(JsonElement publish, JsonElement raw) =>
        Property(raw, "booru_posts").ValueKind != JsonValueKind.Object
            && Text(publish, "legacy_booru_site") is "floofgens" or "e621" ? Text(publish, "legacy_booru_site") : "e6ai";

    private static Draft ImportImageTags(Draft draft, JsonElement publish, JsonElement raw, List<string> ids)
    {
        var slots = Property(raw, "booru_posts");
        var legacy = LegacySite(publish, raw);
        var shared = new string[ids.Count];
        var edits = new Dictionary<string, ImageTags?[]>();
        string[] Read(string key, string uid)
        {
            var tags = slots.ValueKind == JsonValueKind.Object ? Property(Property(slots, key), "tags")
                : key == legacy ? Property(raw, "e6ai_tags") : default;
            return BooruClient.Tags("", string.Join(" ", Array(Property(tags, uid))
                .Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString())));
        }

        for (int i = 0; i < ids.Count; i++)
        {
            var sets = new[] { "e6ai", "e621", "floofgens" }.ToDictionary(
                Library.Platform, key => Read(key, ids[i]));
            var common = sets.Values.Aggregate((a,b) => a.Intersect(b).ToArray());
            shared[i] = string.Join(" ", common);
            foreach (var (site, names) in sets)
            {
                if (names.SequenceEqual(common)) continue;
                if (!edits.TryGetValue(site, out var rows)) edits[site] = rows = new ImageTags?[ids.Count];
                rows[i] = new(string.Join(" ", names));
            }
        }
        return draft with { BooruImageTags = shared.Any(t => t.Length > 0) ? shared : null,
            SiteTags = edits.Count > 0 ? edits : null };
    }

    // Python stores the final per-platform override after combining the language variants.
    // A combined override must not get the English text appended a second time.
    private static Dictionary<string, PlatformText> ReadPlatformTexts(JsonElement publish, JsonElement raw,
        JsonElement english, List<string> warnings, int excludedTargets)
    {
        var profile = Property(raw, "profile");
        var selected = Property(profile, "platforms");
        var legacySite = LegacySite(publish, raw);
        if (selected.ValueKind == JsonValueKind.Array)
        {
            var platforms = Array(selected).Where(p => p.ValueKind == JsonValueKind.String)
                .Select(p => p.GetString()!).Where(p => TextPlatforms.Contains(p))
                .Select(p => PublishLimits.Name(Library.Platform(p == "e6ai" ? legacySite : p))).Distinct().ToArray();
            warnings.Add(platforms.Length == 0 ? "В профиле Python нет распознанных площадок."
                : $"Площадки профиля Python — {string.Join(", ", platforms)}. Выберите назначения вручную.");
        }
        if (excludedTargets > 0)
            warnings.Add($"Исключений в Python — {excludedTargets}. При выборе назначений проверьте исключённые каналы.");
        bool Paid(string field) => Flag(Property(profile, "deviantart"), field, Flag(Property(publish, "deviantart"), field));
        if (Paid("subscriber_only") || Paid("premium_download"))
            warnings.Add("Платный доступ или ограничение для подписчиков DeviantArt не перенесены. Обычная публикация может открыть доступ всем.");
        var rules = new Dictionary<string, PlatformText>();
        var translated = Flag(Property(publish, "modules"), "translation");
        var hasEnglish = !string.IsNullOrWhiteSpace(Text(english, "title")) || !string.IsNullOrWhiteSpace(Text(english, "text"));
        foreach (var platform in TextPlatforms)
        {
            var key = platform == legacySite ? "e6ai" : platform;
            var custom = platform == "e6ai" && legacySite != "e6ai" ? default : Property(Property(raw, "platform_texts"), key);
            var configured = platform == "e6ai" && legacySite != "e6ai" ? "" : Text(Property(profile, "text_lang"), key);
            if (configured.Length == 0) configured = Text(Property(publish, "text_lang"), platform);
            var language = translated && hasEnglish && configured is "en" or "both" ? configured : "ru";
            var enabled = Flag(custom, "enabled") && Flag(Property(publish, "platform_texts_enabled"), platform);
            var hideTitle = platform is "telegram" or "discord" or "bluesky" or "vk" or "x"
                && !Flag(Property(profile, platform), "include_title", Flag(Property(publish, platform), "include_title", true));
            var initialized = custom.ValueKind == JsonValueKind.Object;
            if (platform is not ("telegram" or "discord" or "bluesky") && !initialized && !hideTitle && language == "ru") continue;

            string Field(string field)
            {
                if (field == "title" && hideTitle) return "";
                if ((enabled || !hideTitle) && Property(custom, field).ValueKind == JsonValueKind.String) return Text(custom, field);
                var main = Text(raw, field);
                var en = Text(english, field);
                return language switch
                {
                    "en" => en,
                    "both" => string.Join(field == "title" ? " / " : "\n\n",
                        new[] { main.Trim(), en.Trim() }.Where(s => s.Length > 0).Distinct()),
                    _ => main
                };
            }

            var title = Field("title");
            var body = Field("text");
            var active = enabled || hideTitle;
            if (language == "both" && active)
            {
                language = "ru";
                warnings.Add("Двуязычный вариант с отдельным текстом или скрытым заголовком сохранён одним текстом площадки.");
            }
            var rule = language == "en"
                ? new PlatformText(active, EnglishTitle: title, EnglishText: body, Language: language, Initialized: initialized || active)
                : new PlatformText(active, title, body, Language: language, Initialized: initialized || active);
            rules[Library.Platform(platform)] = rule;
            if (platform == "vk") rules["vk-browser"] = rule;
        }
        return rules;
    }
}
