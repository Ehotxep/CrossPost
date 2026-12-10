namespace CrossPost.Core;

public static class PublishLimits
{
    public const int TelegramText = 4096;
    internal const int TelegramCaption = 1024;
    public const int DiscordText = 2000;
    public const long TelegramVideo = 50_000_000;
    public const long TelegramImage = 10L * 1024 * 1024;
    public const long DiscordImage = 20L * 1024 * 1024;
    // Reserve room for JSON and multipart headers below Discord's 25 MiB request ceiling.
    public const long DiscordFiles = 24L * 1024 * 1024;
    public const long DiscordRequest = 25L * 1024 * 1024;
    public const long BlueskyImage = 2_000_000;
    public const long BlueskyVideo = 100L * 1024 * 1024;
    public const long VkVideo = 50L * 1024 * 1024;
    public static long Video(string platform) => platform switch
    {
        "telegram" => TelegramVideo,
        "discord" => DiscordImage,
        "bluesky" => BlueskyVideo,
        "vk" or "vk-browser" => VkVideo,
        _ => 30L * 1024 * 1024
    };
    public static int Text(string platform) => platform switch { "discord" => DiscordText, "bluesky" => 300, "x" => 280, "reddit" => 40_000, _ => TelegramText };
    public static int Count(string text, string platform) => platform switch
    {
        "bluesky" => System.Globalization.StringInfo.ParseCombiningCharacters(text).Length,
        "x" => BrowserDestination.XLength(text),
        _ => text.Length
    };
    public static string Name(string platform) => platform switch { "discord" => "Discord", "bluesky" => "Bluesky", "vk" => "ВКонтакте", "vk-browser" => "ВКонтакте (браузер)",
        "reddit" => "Reddit", "joyreactor" => "JoyReactor", "x" => "X", "deviantart" => "DeviantArt", "floofgens" => "floofgens.net", "blep.art" => "blep.art", "e621" => "e621", _ => "Telegram" };
}
