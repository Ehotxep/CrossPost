namespace CrossPost.Core;

public record DestinationProfile(string Id, string Name, AppOptions Options, string CredentialId, bool Enabled = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string SettingsSummary
    {
        get
        {
            var address = Options.Platform switch
            {
                "telegram" => Options.Chat + (Options.TelegramTopicId is int topic ? $" · тема {topic}" : ""),
                "discord" when !Options.Demo => "Канал " + Options.Chat,
                "vk" => "API · " + Options.Chat,
                "vk-browser" => "Браузер · " + Options.Chat,
                _ => ""
            };
            var png = Options.TelegramPngInDiscussion ? "PNG в обсуждение" : Options.SendTelegramPngOriginals ? "PNG в ответ" : "";
            return string.Join(" · ", new[] { address, DestinationRouting.RatingName(Options.RatingRule), png,
                Options.Spoiler ? "Спойлер" : "", !Enabled ? "Отключено" : "", Options.Demo ? "Требуется подключение" : "" }
                .Where(part => part.Length > 0));
        }
    }

    public override string ToString() => $"{PublishLimits.Name(Options.Platform)} · {Name} · {DestinationRouting.RatingName(Options.RatingRule)} · {DestinationRouting.Address(Options)}";
}
public static class DestinationRouting
{
    public static (string Platform, string Chat, int? Topic) Key(AppOptions options) =>
        (options.Platform == "vk-browser" ? "vk" : options.Platform, options.Chat, options.TelegramTopicId);

    public static void ValidateDraft(AppOptions options, Draft draft)
    {
        ValidateTopic(options);
        if (options.DeviantArtAccess is { } access)
        {
            access.Validate();
            if (options.Platform != "deviantart" || options.DeviantArtGalleryId.Length > 0)
                throw new InvalidOperationException("Для платной работы выберите основную галерею DeviantArt.");
        }
        draft.Validate(options.Platform);
        if (BooruClient.Supports(options.Platform))
            BooruClient.ValidateTags(options.Platform, options.BooruTags, draft);
        if (options.Platform == "joyreactor" && (BrowserDestination.Tags(options.BrowserTags).Length == 0 ||
            draft.ContentLabel != "sfw" && BrowserDestination.Tags(options.BrowserMatureTags).Length == 0))
            throw new InvalidOperationException("JoyReactor: укажите обязательные теги и теги 18+ для публикаций этого рейтинга.");
    }

    internal static void ValidateTopic(AppOptions options)
    {
        if (options.TelegramPngInDiscussion && (options.Platform != "telegram" || options.TelegramTopicId is not null || !options.SendTelegramPngOriginals))
            throw new InvalidOperationException("PNG в обсуждение можно отправлять только для канала Telegram.");
        if (options.TelegramTopicId is { } topic && (options.Platform != "telegram" || topic <= 0))
            throw new InvalidOperationException("Для темы Telegram укажите положительный числовой ID.");
    }

    public static string Address(AppOptions options)
    {
        var chat = options.Demo ? "ДЕМО" : options.Chat;
        return options.TelegramTopicId is { } topic ? $"{chat} · тема {topic}" : chat;
    }

    public static bool Accepts(string rule, string label)
    {
        if (label is not ("sfw" or "erotic" or "explicit")) throw new InvalidOperationException("Выберите рейтинг публикации.");
        return rule switch { "all" => true, "sfw" => label == "sfw", "nsfw" => label != "sfw", _ => throw new InvalidOperationException("Неизвестное правило рейтинга назначения.") };
    }
    public static bool Accepts(AppOptions options, string label) =>
        Accepts(options.RatingRule, label) && (options.Platform != "deviantart" || label != "explicit");

    public static string RatingName(string rule) => rule switch { "sfw" => "Только SFW", "nsfw" => "Только 18+", _ => "Любой рейтинг" };
    public static PublishTarget[] Select(IEnumerable<DestinationProfile> profiles, IEnumerable<string> selected, string label)
    {
        var ids = selected.ToHashSet(StringComparer.Ordinal);
        return profiles.Where(p => ids.Contains(p.Id) && p.Enabled && Accepts(p.Options, label))
            .Select(p => new PublishTarget(p.Options with { DestinationId = p.Id, DestinationName = p.Name }, p.Options.Demo ? "demo" : p.CredentialId)).ToArray();
    }
    public static DestinationProfile RequireForJob(ScheduledPost job, IEnumerable<DestinationProfile> profiles)
    {
        var profile = profiles.SingleOrDefault(p => p.Id == job.Options.DestinationId);
        if (profile is null || !profile.Enabled) throw new QueuePausedException("Назначение удалено или отключено. Проверьте задание.");
        if (profile.Options.Platform != job.Options.Platform || profile.Options.Chat != job.Options.Chat
            || profile.Options.TelegramTopicId != job.Options.TelegramTopicId
            || profile.CredentialId != job.BotId && !job.Options.Demo)
            throw new QueuePausedException("Настройки назначения изменились. Сохранённое задание не перенаправляется автоматически.");
        if (profile.Options.DeviantArtAccess != job.Options.DeviantArtAccess)
            throw new QueuePausedException("Параметры платного доступа изменились. Проверьте задание DeviantArt.");
        if (!Accepts(profile.Options, job.Draft.ContentLabel)) throw new QueuePausedException("Рейтинг поста больше не подходит назначению.");
        if (!job.Options.Demo && profile.Options.Demo) throw new QueuePausedException("Для назначения включён деморежим.");
        return profile;
    }
}
