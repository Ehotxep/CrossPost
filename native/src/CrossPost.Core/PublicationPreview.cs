namespace CrossPost.Core;

public sealed record PublicationPreview(string Language, string Text, int TextCount, int TextLimit, int ImageCount,
    string Media, string? Error)
{
    public static PublicationPreview Build(Draft draft, AppOptions options) => Render(draft, options, validate: true);

    // Live typing must not open or inspect media files. Full validation remains in Build and enqueue.
    public static PublicationPreview ForEditor(Draft draft, AppOptions options) => Render(draft, options, validate: false);

    private static PublicationPreview Render(Draft draft, AppOptions options, bool validate)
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
            if (platform is "reddit" or "joyreactor" or "x") media = "Браузерная отправка подготовленных копий JPEG.";
            if (platform == "reddit" && options.BrowserFlair.Length > 0) media += " Flair: " + options.BrowserFlair + ".";
            if (platform == "joyreactor") media += " Теги: " + options.BrowserTags +
                (draft.ContentLabel != "sfw" ? ", " + options.BrowserMatureTags : "");
            var video = images.FirstOrDefault(Draft.IsVideo);
            if (video is not null && Draft.SupportsVideo(platform, video))
                media = $"Видео {(Draft.IsMp4(video) ? "MP4" : "WebM")} без перекодирования.";
            if (platform == "telegram" && images.Length > 0 && rendered.PlainText.Length > PublishLimits.TelegramCaption)
                media = ($"Длинный текст будет отправлен отдельным сообщением перед {(video is not null ? "видео" : "фото")}. " + media).TrimEnd();

            var gifs = images.Count(Draft.IsGif);
            if (gifs > 0 && (platform == "deviantart" || BooruClient.Supports(platform)))
                media = $"GIF без перекодирования: {gifs}.";
            if (options.DeviantArtAccess is { } access)
                media += (access.Price == "" ? "" : $" Платное скачивание · {access.Price} USD.") +
                    (access.Tiers == "" ? "" : " Подписчики · " + string.Join(", ", access.Names));
            string? error = null;
            try
            {
                if (validate) DestinationRouting.ValidateDraft(options, rendered);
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
