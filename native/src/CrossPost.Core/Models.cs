using System.Buffers.Binary;
using System.Net;
using System.Text.Json.Serialization;

namespace CrossPost.Core;

public sealed partial record Draft(string Title = "", string Text = "", string? ImagePath = null, string[]? AdditionalImagePaths = null, string[]? AltTexts = null, string ContentLabel = "sfw", string EnglishTitle = "", string EnglishText = "", string Language = "ru", Dictionary<string, PlatformText>? PlatformTexts = null,
    bool IncludeSignature = true, Dictionary<string, PublicationSignature>? Signatures = null,
    string? Hashtags = null, PublicationHashtags? HashtagSettings = null, string[]? BooruImageTags = null)
{
    // Keep ImagePath for compatibility with the first prototype's saved documents.
    [JsonIgnore]
    public string[] Images => (ImagePath is null ? Array.Empty<string>() : new[] { ImagePath })
        .Concat(AdditionalImagePaths ?? []).ToArray();
    public static bool IsPng(string path) => Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase);
    public static bool IsGif(string path) => Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase);

    public static bool IsMp4(string path) => Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
    public static bool IsWebM(string path) => Path.GetExtension(path).Equals(".webm", StringComparison.OrdinalIgnoreCase);
    public static bool IsVideo(string path) => IsMp4(path) || IsWebM(path);
    public static bool SupportsVideo(string platform, string path) =>
        platform == "discord" || BooruClient.Supports(platform) || platform is ("telegram" or "bluesky" or "vk" or "vk-browser") && IsMp4(path);
    public static bool IsEditorMedia(string path) => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".mp4" or ".webm";

    private static bool IsMp4Brand(ReadOnlySpan<byte> brand) =>
        brand.SequenceEqual("isom"u8) || brand.SequenceEqual("avc1"u8) || brand.SequenceEqual("M4V "u8) ||
        brand.StartsWith("mp4"u8) || brand.StartsWith("iso"u8);

    private static void ValidateMp4(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[16];
        if (stream.ReadAtLeast(header, header.Length, false) == header.Length && header[4..8].SequenceEqual("ftyp"u8))
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length >= header.Length && length <= stream.Length && length <= 1024 && length % 4 == 0)
            {
                if (IsMp4Brand(header[8..12])) return;
                Span<byte> brand = stackalloc byte[4];
                for (var position = header.Length; position < length; position += brand.Length)
                {
                    stream.ReadExactly(brand);
                    if (IsMp4Brand(brand)) return;
                }
            }
        }
        throw new InvalidOperationException("У файла нет распознаваемого заголовка MP4.");
    }

    internal static string MediaMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        _ => "image/jpeg"
    };

    private static void ValidateGif(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[6];
        if (stream.ReadAtLeast(signature, signature.Length, false) != signature.Length ||
            !(signature.SequenceEqual("GIF87a"u8) || signature.SequenceEqual("GIF89a"u8)))
            throw new InvalidOperationException("Файл с расширением GIF не содержит заголовок GIF.");
    }
    public bool SameContent(Draft other) => Title == other.Title && Text == other.Text
        && Images.SequenceEqual(other.Images, StringComparer.OrdinalIgnoreCase) && Enumerable.Range(0, Images.Length).All(index => AltFor(index) == other.AltFor(index)) && Enumerable.Range(0, Images.Length).All(index => BooruTagsFor(index) == other.BooruTagsFor(index))
        && SameTags(other) && ContentLabel == other.ContentLabel && SameTextVariants(other);
    public string AltFor(int index) => AltTexts is { } descriptions && index >= 0 && index < descriptions.Length ? descriptions[index] ?? "" : "";
    public string BooruTagsFor(int index) => BooruImageTags is { } tags && index >= 0 && index < tags.Length ? tags[index] ?? "" : "";
    public string PlainText => string.Join("\n\n", new[] { Title.Trim(), Text.Trim() }.Where(x => x.Length > 0));
    public string Html => WebUtility.HtmlEncode(PlainText);
    public void Validate(string platform = "telegram", bool allowImagePreparation = false)
    {
        var booru = BooruClient.Supports(platform);
        var browser = BrowserDestination.Supports(platform);
        if (platform is not ("telegram" or "discord" or "bluesky" or "vk" or "deviantart") && !booru && !browser) throw new InvalidOperationException("Эта площадка ещё не поддерживается.");
        if (platform == "deviantart" && (Images.Length == 0 || ContentLabel == "explicit"))
            throw new InvalidOperationException(Images.Length == 0 ? "Для DeviantArt добавьте изображение." : "DeviantArt не принимает откровенный контент.");
        if (booru && Images.Length == 0)
            throw new InvalidOperationException($"Для {PublishLimits.Name(platform)} добавьте изображение или видео.");
        var video = Images.FirstOrDefault(IsVideo);
        if (video is not null)
        {
            if (Images.Length != 1)
                throw new InvalidOperationException("Для видео оставьте в публикации один файл без других вложений.");
            if (!SupportsVideo(platform, video))
                throw new InvalidOperationException($"{PublishLimits.Name(platform)}: отправка {Path.GetExtension(video)[1..].ToUpperInvariant()} пока недоступна.");
        }
        var textLimit = PublishLimits.Text(platform);
        var actual = ForPlatform(platform);
        if (browser) BrowserDestination.ValidateMedia(platform, actual);
        var content = platform == "bluesky" ? BlueskyText.Build(actual.PlainText).Text : actual.PlainText;
        var imageLimit = platform == "bluesky" ? (allowImagePreparation ? PublishLimits.DiscordImage : PublishLimits.BlueskyImage)
            : platform == "discord" ? PublishLimits.DiscordImage : (platform == "deviantart" || booru) ? 30L * 1024 * 1024 : PublishLimits.TelegramImage;
        if (string.IsNullOrWhiteSpace(actual.PlainText) && Images.Length == 0)
            throw new InvalidOperationException("Добавьте текст или изображение.");
        if (PublishLimits.Count(content, platform) > textLimit)
            throw new InvalidOperationException($"{PublishLimits.Name(platform)}: текст должен содержать не более {textLimit} символов. Сократите текст перед отправкой.");
        if (platform == "bluesky" && System.Text.Encoding.UTF8.GetByteCount(content) > 3000)
            throw new InvalidOperationException("Bluesky: текст превышает лимит 3000 байт UTF-8, даже если графем не больше 300.");
        var maxImages = platform == "bluesky" ? 4 : 10;
        if (Images.Length > maxImages) throw new InvalidOperationException($"{PublishLimits.Name(platform)}: до {maxImages} изображений в одном посте.");
        if (platform == "bluesky" && video is not null && AltFor(0).Length > 1000)
            throw new InvalidOperationException("Bluesky: описание видео должно быть не длиннее 1000 символов.");
        if (platform == "bluesky" && video is null && (AltTexts ?? []).Any(alt => PublishLimits.Count(alt ?? "", "bluesky") > 2000))
            throw new InvalidOperationException("Bluesky: описание изображения должно быть не длиннее 2000 графем.");
        if (Images.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Images.Length)
            throw new InvalidOperationException("Одно изображение добавлено несколько раз.");
        long totalBytes = 0;
        foreach (var path in Images)
        {
            if (!File.Exists(path)) throw new InvalidOperationException("Выбранное вложение не найдено.");
            if (!IsEditorMedia(path))
                throw new InvalidOperationException("Редактор поддерживает JPEG, PNG, GIF, MP4 и WebM.");
            var size = new FileInfo(path).Length;
            if (video is not null)
            {
                var limit = PublishLimits.Video(platform);
                if (size > limit)
                    throw new InvalidOperationException(platform == "telegram" ? "Telegram: видео MP4 должно быть не больше 50 МБ."
                        : $"{PublishLimits.Name(platform)}: видео должно быть не больше {limit / 1024 / 1024} MiB.");
                if (IsMp4(path)) ValidateMp4(path);
                else ValidateWebM(path);
                continue;
            }
            if (IsGif(path))
            {
                if (platform is not ("deviantart" or "vk-browser") && !booru)
                    throw new InvalidOperationException($"{PublishLimits.Name(platform)}: отправка GIF пока недоступна. Выберите поддерживаемое назначение.");
                ValidateGif(path);
            }
            if (size > imageLimit)
                throw new InvalidOperationException(platform == "bluesky" ? "Bluesky: подготовьте копии изображений до 2 000 000 байт кнопкой в редакторе." : $"Изображение должно быть не больше {imageLimit / 1024 / 1024} MiB для выбранной площадки.");
            totalBytes += size;
        }
        if (platform == "discord" && totalBytes > PublishLimits.DiscordFiles)
            throw new InvalidOperationException("Discord: суммарный размер файлов должен быть не больше 24 MiB. Уменьшите изображения или число вложений.");
    }
}
public enum DeliveryState { Sending, Sent, Refused, Partial, Unknown }
public enum TelegramOriginalsState { Pending, Sent, Refused, Unknown }
public record TelegramOriginalsDelivery(TelegramOriginalsState State, int Count, long[] MessageIds, bool VerifiedByUser = false, string? ReplyChatId = null, long? ReplyMessageId = null);

public record PublishedItem(string Id, string Link);

public record Delivery(DeliveryState State, string ChatId, long? EditMessageId = null,
    long? MediaMessageId = null, string Kind = "text", string Error = "", string? Link = null,
    long[]? MediaMessageIds = null, string? RemoteMessageId = null, string[]? AttachmentIds = null, string? SentText = null, string? ContentId = null, TelegramOriginalsDelivery? TelegramOriginals = null, PublishedItem[]? PublishedItems = null, string Progress = "")
{
    [JsonIgnore]
    public long[] AllMediaMessageIds => MediaMessageIds ?? (MediaMessageId is { } id ? [id] : []);

    internal Delivery Interrupted(string error) => TelegramOriginals is { State: TelegramOriginalsState.Pending } originals
        ? this with { State = DeliveryState.Partial, TelegramOriginals = originals with { State = TelegramOriginalsState.Unknown },
            Error = "Пост опубликован. Отправка PNG прервана. Проверьте ответы к посту." }
        : this with { State = DeliveryState.Unknown, Error = error };
}
public record Publication(Guid Id, DateTimeOffset Created, Draft Draft, bool Demo,
    string BotId, Delivery Delivery, string EditText, int Revision = 1, string EditState = "", Guid? QueueId = null, string Platform = "telegram", AppOptions? Options = null, Guid? WorkId = null,
    string MediaEditState = "", string? PendingMediaPath = null, int? PendingMediaIndex = null);
public record AppOptions(bool Demo = true, string Chat = "", string Platform = "telegram", bool Spoiler = false, bool SuppressEmbeds = true, string ContentLabel = "sfw", string TextLanguage = "ru", string DestinationId = "", string RatingRule = "all", string DestinationName = "", int? TelegramTopicId = null, bool SendTelegramPngOriginals = false, bool TelegramPngInDiscussion = false, string[]? BlueskyLanguages = null, bool DeviantArtAiGenerated = true, bool DeviantArtNoAi = true, [property: JsonPropertyName("FloofgensTags")] string BooruTags = "", string DeviantArtGalleryId = "", bool BooruUseLinkedSources = false,
    string BrowserFlair = "", string BrowserTags = "", string BrowserMatureTags = "", DeviantArtAccess? DeviantArtAccess = null, bool Disabled = false);
public record BlueskyOptions(bool Demo = true, string Handle = "", string Did = "", string Pds = "", string ContentLabel = "sfw", string[]? Languages = null)
{
    public AppOptions PublishOptions => new(Demo, Did, "bluesky", ContentLabel: ContentLabel, BlueskyLanguages: Languages);
}
public record DiscordOptions(bool Demo = true, string WebhookId = "", string ChannelId = "", string GuildId = "", string Name = "Discord",
    bool Spoiler = false, bool SuppressEmbeds = true, string RatingRule = "all", bool Disabled = false)
{
    public AppOptions PublishOptions => new(Demo, ChannelId, "discord", Spoiler, SuppressEmbeds, RatingRule: RatingRule, DestinationName: Name == "Discord" ? "" : Name, Disabled: Disabled);
}
public record EditResult(bool Confirmed, bool Unknown = false, string Error = "", string[]? AttachmentIds = null);

public interface IPublisher
{
    Task<string> CheckAsync(CancellationToken cancellationToken);
    Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken cancellationToken,
        Func<Delivery, Task>? checkpoint = null);
    Task<EditResult> EditAsync(Publication publication, string text, CancellationToken cancellationToken);
    Task<EditResult> ReplaceMediaAsync(Publication publication, int index, string path, CancellationToken cancellationToken) =>
        Task.FromResult(new EditResult(false, Error: "Площадка не поддерживает замену файла."));
}
