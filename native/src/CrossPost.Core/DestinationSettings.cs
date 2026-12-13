using System.Text.RegularExpressions;

namespace CrossPost.Core;

public static class DestinationSettings
{
    // Preserve the empty destination ID used by existing drafts, history and queued jobs.
    public static IEnumerable<DestinationProfile> ForSite(string site, AppOptions telegram, DiscordOptions discord,
        IEnumerable<DestinationProfile> profiles)
    {
        if (site == "telegram" && telegram.Chat.Length > 0)
            yield return new("", telegram.DestinationName.Length > 0 ? telegram.DestinationName : telegram.Chat,
                telegram, "", !telegram.Disabled);
        if (site == "discord" && (discord.ChannelId.Length > 0 || discord.WebhookId.Length > 0))
            yield return new("", discord.Name, discord.PublishOptions, discord.WebhookId, !discord.Disabled);
        foreach (var profile in profiles)
            if (Matches(profile.Options.Platform, site)) yield return profile;
    }

    public static bool Matches(string platform, string site) =>
        platform == site || (site == "vk" && platform == "vk-browser");

    public static bool SameChannel(AppOptions a, AppOptions b) =>
        a.Platform == b.Platform && a.TelegramTopicId == b.TelegramTopicId &&
        a.Chat.Equals(b.Chat, a.Platform == "telegram" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static string TelegramChat(string input)
    {
        var chat = input.Trim();
        var link = Regex.Match(chat, @"^(?:https?://)?t\.me/(?:c/([1-9][0-9]*)|([a-z][a-z0-9_]{3,31}))(?:/[0-9]+){0,2}/?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (link.Success)
            chat = link.Groups[1].Success ? "-100" + link.Groups[1].Value : "@" + link.Groups[2].Value;
        if (Regex.IsMatch(chat, @"^@[a-zA-Z][a-zA-Z0-9_]{3,31}$") ||
            Regex.IsMatch(chat, @"^-?[1-9][0-9]*$") && long.TryParse(chat, out _)) return chat;
        throw new InvalidOperationException("Укажите @имя, ссылку t.me на канал или числовой ID группы. Ссылка-приглашение не подходит.");
    }

    public static void CheckExistingJob(ScheduledPost job, AppOptions current)
    {
        if (current.Disabled || !SameChannel(job.Options, current))
            throw new QueuePausedException("Канал изменён или отключён. Проверьте задание перед отправкой.");
    }
}
