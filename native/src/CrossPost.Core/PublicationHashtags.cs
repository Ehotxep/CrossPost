using System.Text;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

public sealed record PublicationHashtags(bool Enabled = true, bool AtEnd = false, string Constant = "",
    string Safe = "", string Erotic = "", string Explicit = "", bool Telegram = true, bool Discord = true, bool Bluesky = true)
{
    internal static string NormalizeTag(string value)
    {
        var tag = Regex.Replace(value.Trim().Normalize(NormalizationForm.FormC), @"_\([^)]*\)$", "");
        return Regex.Replace(tag, @"[^\w]+", "_").Trim('_').ToLowerInvariant();
    }

    internal string Apply(string platform, string rating, string? manual, string title, string body, string signature)
    {
        if (!Enabled || !(platform switch { "telegram" => Telegram, "discord" => Discord, "bluesky" => Bluesky,
            "vk" or "vk-browser" or "x" or "reddit" or "joyreactor" or "deviantart" => manual != null,
            _ => false }))
            return body;

        var ratingTag = rating switch { "sfw" => Safe, "erotic" => Erotic, "explicit" => Explicit, _ => "" };
        var configured = manual ?? $"{ratingTag} {Constant}";
        if (string.IsNullOrWhiteSpace(configured)) return body;

        var written = Regex.Replace($"{title}\n{body}\n{signature}", @"https?://[^\s<>]+", "");
        var existing = Regex.Matches(written, @"(?<![\w#])#(\w+)")
            .Select(match => match.Groups[1].Value.Normalize(NormalizationForm.FormC))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tags = Regex.Split(configured, @"[\s,;]+").Select(NormalizeTag)
            .Where(tag => tag.Length > 0 && existing.Add(tag)).ToArray();
        if (tags.Length == 0) return body;
        if (platform == "bluesky" && tags.Any(tag => PublishLimits.Count(tag, "bluesky") > 64 || Encoding.UTF8.GetByteCount(tag) > 640))
            throw new InvalidOperationException("Bluesky: хэштег должен содержать не более 64 графем и 640 байт UTF-8.");

        var line = string.Join(" ", tags.Select(tag => "#" + tag));
        if (string.IsNullOrWhiteSpace(body)) return line;
        return AtEnd ? $"{body.Trim()}\n\n{line}" : $"{line}\n{body.Trim()}";
    }
}
