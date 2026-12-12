using System.Text;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

public static class BrowserDestination
{
    public static bool Supports(string platform) => platform is "vk-browser" or "reddit" or "joyreactor" or "x";
    internal static string ProfileSite(string platform) => platform == "vk-browser" ? "vk" : platform;

    public static string Target(string platform, string input) => platform switch
    {
        "vk-browser" => VkClient.NormalizeGroup(input),
        "reddit" => Community(input),
        "joyreactor" => "joyreactor.cc",
        "x" => "x.com",
        _ => throw new InvalidOperationException("Неизвестная браузерная площадка.")
    };

    private static string Community(string input)
    {
        var name = input.Trim().ToLowerInvariant();
        if (name.StartsWith("r/", StringComparison.Ordinal)) name = name[2..];
        if (name is "constructor" or "prototype" or "__proto__" || !Regex.IsMatch(name, @"\A[a-z0-9_]{3,21}\z"))
            throw new InvalidOperationException("Укажите имя сообщества Reddit, например r/Art.");
        return name;
    }

    public static string[] Tags(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static int XLength(string text)
    {
        var pieces = Regex.Split(text, @"(https?://[^\s<>]+)");
        var count = 0;
        for (var index = 0; index < pieces.Length; index++)
        {
            if (index % 2 == 1) { count += 23; continue; }
            foreach (var character in pieces[index].EnumerateRunes())
                count += character.Value is <= 0x10ff or (>= 0x2000 and <= 0x200d) or (>= 0x2010 and <= 0x201f) or (>= 0x2032 and <= 0x2037) ? 1 : 2;
        }
        return count;
    }

    internal static void ValidateMedia(string platform, Draft draft)
    {
        var files = draft.Images;
        var limit = platform switch { "joyreactor" => 1, "x" => 4, _ => 10 };
        if (files.Length > limit || (platform != "vk-browser" && files.Length == 0))
            throw new InvalidOperationException($"{PublishLimits.Name(platform)}: нужно {(platform == "vk-browser" ? "до " : "от 1 до ")}{limit} изображений.");
        if (platform == "reddit" && draft.Title.Length is 0 or > 300)
            throw new InvalidOperationException("Reddit: заголовок должен содержать от 1 до 300 символов.");
        if (platform == "x" && (draft.ContentLabel != "sfw" || string.IsNullOrWhiteSpace(draft.PlainText)))
            throw new InvalidOperationException("X: нужен текст, поддерживаются только SFW-публикации.");
        if (platform == "vk-browser" && files.Any(Draft.IsGif) && files.Length != 1)
            throw new InvalidOperationException("ВКонтакте: GIF отправляется отдельным вложением.");
    }

    internal static string? ConfirmedLink(string platform, string target, string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Port != 443 || uri.UserInfo.Length != 0) return null;
        var path = uri.AbsolutePath;
        var valid = platform switch
        {
            "vk-browser" => uri.Host is ("vk.com" or "vk.ru") && Regex.IsMatch(path, @"\A/wall-" + Regex.Escape(target) + @"_[1-9]\d*/?\z"),
            "reddit" => uri.Host is ("www.reddit.com" or "reddit.com") && Regex.IsMatch(path, @"\A/r/" + Regex.Escape(target) + @"/comments/[a-z0-9]+(?:/[^/]*)?/?\z", RegexOptions.IgnoreCase),
            "joyreactor" => uri.Host == "joyreactor.cc" && Regex.IsMatch(path, @"\A/post/[1-9]\d*/?\z"),
            "x" => uri.Host == "x.com" && Regex.IsMatch(path, @"\A/[A-Za-z0-9_]{1,15}/status/[1-9]\d*/?\z"),
            _ => false
        };
        return valid ? uri.GetLeftPart(UriPartial.Path) : null;
    }
}
