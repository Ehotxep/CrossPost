namespace CrossPost.Core;

public record PlatformText(bool Enabled = false, string Title = "", string Text = "", string EnglishTitle = "", string EnglishText = "", string Language = "inherit", bool Initialized = false);
public record PublicationSignature(bool Enabled = true, string Safe = "", string Mature = "", string EnglishSafe = "", string EnglishMature = "")
{
    public string For(string language, string rating)
    {
        if (!Enabled) return "";
        var english = language == "en" && (!string.IsNullOrWhiteSpace(EnglishSafe) || !string.IsNullOrWhiteSpace(EnglishMature));
        return (english ? (rating == "sfw" ? EnglishSafe : EnglishMature) : (rating == "sfw" ? Safe : Mature)).Trim();
    }
}

public sealed partial record Draft
{
    public string LanguageFor(string platform)
    {
        var language = PlatformTexts?.GetValueOrDefault(platform)?.Language;
        language = language is null or "inherit" ? Language : language;
        if (language is not ("ru" or "both" or "en")) throw new InvalidOperationException("Выберите язык публикации: русский, оба или English.");
        return language;
    }
    public static string LanguageName(string language) => language switch { "both" => "Русский + English", "en" => "English", _ => "Русский" };
    private static string Join(params string[] parts) => string.Join("\n\n", parts.Select(part => part.Trim()).Where(part => part.Length > 0));
    public Draft ForPlatform(string platform)
    {
        var language = LanguageFor(platform); var custom = PlatformTexts?.GetValueOrDefault(platform);
        var source = custom?.Enabled == true ? custom : new PlatformText(Title: Title, Text: Text, EnglishTitle: EnglishTitle, EnglishText: EnglishText);
        var ru = Join(source.Title, source.Text); var en = Join(source.EnglishTitle, source.EnglishText);
        if (language is "en" or "both" && en.Length == 0 && ru.Length > 0)
            throw new InvalidOperationException($"{PublishLimits.Name(platform)}: заполните английский текст или выберите русский язык.");
        if (language == "both" && ru.Length == 0 && en.Length > 0)
            throw new InvalidOperationException($"{PublishLimits.Name(platform)}: заполните русский текст или выберите English.");
        var title = language == "en" ? source.EnglishTitle : source.Title;
        var body = language switch { "en" => source.EnglishText, "both" => Join(source.Text, source.EnglishTitle, source.EnglishText), _ => source.Text };
        if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(body) || Images.Length > 0)
        {
            var signature = IncludeSignature ? Signatures?.GetValueOrDefault(platform)?.For(language, ContentLabel) ?? "" : "";
            if (HashtagSettings is not null || Hashtags is not null)
                body = (HashtagSettings ?? new()).Apply(platform, ContentLabel, Hashtags, title, body, signature);
            body = Join(body, signature);
        }
        return this with
        {
            Title = title.Trim(), Text = body.Trim(), EnglishTitle = "", EnglishText = "",
            PlatformTexts = null, Language = "ru", Signatures = null, Hashtags = BooruClient.Supports(platform) ? Hashtags : null, HashtagSettings = null, SiteTags = null,
            BooruImageTags = !BooruClient.Supports(platform) ? null : SiteTags?.ContainsKey(platform) == true
                ? Enumerable.Range(0, Images.Length).Select(i => TagsAt(platform, i).Text).ToArray() : BooruImageTags
        };
    }
    private bool SameTextVariants(Draft other) => IncludeSignature == other.IncludeSignature && Hashtags == other.Hashtags && EnglishTitle == other.EnglishTitle && EnglishText == other.EnglishText && Language == other.Language
        && (PlatformTexts ?? []).Count == (other.PlatformTexts ?? []).Count
        && (PlatformTexts ?? []).All(pair => other.PlatformTexts is { } rules && rules.TryGetValue(pair.Key, out var value) && pair.Value == value);
}
