namespace CrossPost.Core;

public sealed record PublicationPreview(string Language, string Text, int TextCount, int TextLimit, int ImageCount,
    string Media, string? Error)
{
    public static PublicationPreview Build(Draft draft, AppOptions options)
    {
        try
        {
            var platform = options.Platform;
            var language = draft.LanguageFor(platform);
            var rendered = draft.ForPlatform(platform);
            var content = platform == "bluesky" ? BlueskyText.Build(rendered.PlainText).Text : rendered.PlainText;
            var images = rendered.Images;
            var originals = options.SendTelegramPngOriginals && platform == "telegram" ? images.Count(Draft.IsPng) : 0;
            var media = originals > 0 ? $"PNG {(options.TelegramPngInDiscussion ? "в обсуждении" : "ответом на пост")}: {originals}." : "";
            if (platform == "telegram" && images.Length > 0 && rendered.PlainText.Length > PublishLimits.TelegramCaption)
                media = ("Длинный текст будет отправлен отдельным сообщением перед фото. " + media).TrimEnd();

            string? error = null;
            try
            {
                DestinationRouting.ValidateTopic(options);
                rendered.Validate(platform);
            }
            catch (Exception failure) when (failure is InvalidOperationException or IOException or UnauthorizedAccessException)
            { error = failure.Message; }

            return new(Draft.LanguageName(language), content, PublishLimits.Count(content, platform), PublishLimits.Text(platform),
                images.Length, media, error);
        }
        catch (InvalidOperationException error)
        {
            return new("", "", 0, PublishLimits.Text(options.Platform), draft.Images.Length, "", error.Message);
        }
    }
}
