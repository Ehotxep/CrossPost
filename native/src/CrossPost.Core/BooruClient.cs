using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

public sealed class BooruClient(HttpClient http, string platform, string username, string key, string configuredTags, string[]? sources = null) : IPublisher
{
    public static bool Supports(string? platform) => platform is "floofgens" or "blep.art" or "e621";

    public static string HostFor(string platform) => platform switch
    {
        "floofgens" => "floofgens.net",
        "blep.art" => "blep.art",
        "e621" => "e621.net",
        _ => throw new InvalidOperationException("Неизвестная площадка для загрузки.")
    };

    public static bool IsPostLink(Uri uri) => uri.Scheme == "https" && uri.Port == 443 && uri.UserInfo.Length == 0 &&
        uri.Host is ("floofgens.net" or "blep.art" or "e621.net") && PositivePostId(uri.AbsolutePath) is not null;

    private string Host => HostFor(platform);
    private string Site => "https://" + Host;
    private string Name => PublishLimits.Name(platform);
    public static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(2);

    public static string NormalizeUsername(string value)
    {
        var name = value.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(name, @"\A[a-z0-9_-]{1,64}\z"))
            throw new InvalidOperationException("Укажите имя аккаунта без пробелов.");
        return name;
    }

    public static string[] Tags(string configured, string? manual) =>
        Regex.Split(configured + " " + manual, @"[\s,;]+")
            .Select(tag => tag.TrimStart('#').ToLowerInvariant())
            .Where(tag => tag.Length > 0 && !tag.StartsWith("rating:", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();

    internal static void ValidateTags(string platform, string configured, Draft draft)
    {
        for (var index = 0; index < draft.Images.Length; index++)
            if (FileTags(platform, configured, draft, index).Length < 4)
                throw new InvalidOperationException($"{PublishLimits.Name(platform)}: для файла {index + 1} нужно минимум четыре разных тега.");
    }

    public static string[] FileTags(string platform, string configured, Draft draft, int index)
    {
        var path = draft.Images[index];
        var animated = Draft.IsGif(path) || Draft.IsVideo(path);
        return Tags(configured, draft.Hashtags + " " + draft.TagsAt(platform, index).Text + (animated ? " animated" : ""));
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var name = NormalizeUsername(username);
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsWhiteSpace))
            throw new InvalidOperationException($"Укажите API-ключ {Name}.");
        var request = new HttpRequestMessage(method, Site + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(name + ":" + key)));
        request.Headers.UserAgent.ParseAdd($"CrossPostNative/1.0 (by {name} on {Host})");
        return request;
    }

    public async Task<string> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var request = Request(HttpMethod.Get, "/favorites.json?limit=1");
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"{Name}: проверка подключения вернула HTTP {(int)response.StatusCode}.");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array && Property(root, "posts").ValueKind != JsonValueKind.Array &&
                Property(root, "favorites").ValueKind != JsonValueKind.Array)
                throw new JsonException();
            return NormalizeUsername(username);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException ||
            error is OperationCanceledException && !ct.IsCancellationRequested)
        { throw new InvalidOperationException($"{Name} не подтвердил доступ к API."); }
    }

    public async Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct, Func<Delivery, Task>? checkpoint = null)
    {
        draft = draft.ForPlatform(platform);
        draft.Validate(platform);
        if (chat != NormalizeUsername(username)) throw new InvalidOperationException($"Аккаунт {Name} не совпадает с назначением.");
        ValidateTags(platform, configuredTags, draft);
        var rating = draft.ContentLabel switch { "sfw" => "s", "erotic" => "q", "explicit" => "e", _ => throw new InvalidOperationException("Выберите рейтинг.") };
        var pending = new Delivery(DeliveryState.Sending, chat, Kind: platform);
        var posts = new List<PublishedItem>();
        var found = 0;
        var paths = draft.Images;
        for (var index = 0; index < paths.Length; index++)
        {
            var tags = FileTags(platform, configuredTags, draft, index);
            var note = $"Файл {index + 1} из {paths.Length}";
            FileStream file;
            try { file = File.OpenRead(paths[index]); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { return Rejected(pending, note + ". Не удалось открыть файл."); }
            await using (file)
            {
                string digest;
                try
                {
                    // The API identifies file bytes by MD5. Hash and upload the same open file.
                    digest = Convert.ToHexString(await MD5.HashDataAsync(file, ct)).ToLowerInvariant();
                    file.Position = 0;
                    ct.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                { return Rejected(pending, note + ". Загрузка отменена до отправки."); }
                catch (IOException) { return Rejected(pending, note + ". Не удалось прочитать файл."); }

                if (checkpoint is not null) await checkpoint(pending with { State = DeliveryState.Sending, Progress = note + ". Загружаю оригинал…" });
                if (ct.IsCancellationRequested) return Rejected(pending, note + ". Загрузка отменена до отправки.");
                var result = await UploadAsync(file, paths[index], tags, rating, draft.PlainText, posts.FirstOrDefault()?.Id, ct);
                if (result.Id is null && !result.Unknown) return Rejected(pending, note + ". " + result.Message);
                var id = result.Id;
                if (id is null && !ct.IsCancellationRequested)
                {
                    if (checkpoint is not null) await checkpoint(pending with { State = DeliveryState.Sending, Progress = note + ". Проверяю файл по MD5…" });
                    id = await FindAsync(digest, ct);
                }
                if (id is null)
                    return pending with { State = DeliveryState.Unknown,
                        Error = note + ". " + result.Message + " Публикация не подтверждена. Проверьте площадку перед повтором." };
                if (result.Existing || result.Unknown) found++;
                posts.Add(new(id, Site + "/posts/" + id));
                pending = pending with
                {
                    State = index + 1 == paths.Length ? DeliveryState.Sent : DeliveryState.Partial,
                    Link = posts[0].Link, RemoteMessageId = posts[0].Id, PublishedItems = posts.ToArray(),
                    Error = found > 0 ? $"Найдено уже существующих или подтверждённых по MD5 файлов: {found}. Проверьте их теги и связи." : ""
                };
                if (checkpoint is not null) await checkpoint(pending);
            }
        }
        return pending;
    }

    private static Delivery Rejected(Delivery previous, string message) =>
        previous with { State = previous.PublishedItems is { Length: > 0 } ? DeliveryState.Partial : DeliveryState.Refused, Error = message };

    private async Task<(string? Id, bool Unknown, bool Existing, string Message)> UploadAsync(
        Stream file, string path, string[] tags, string rating, string description, string? parent, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(UploadTimeout);
        try
        {
            using var request = Request(HttpMethod.Post, "/uploads.json");
            using var body = new MultipartFormDataContent();
            body.Add(new StringContent(string.Join(" ", tags)), "upload[tag_string]");
            body.Add(new StringContent(rating), "upload[rating]");
            if (sources is { Length: > 0 }) body.Add(new StringContent(string.Join("\n", sources)), "upload[source]");
            if (description.Length > 0) body.Add(new StringContent(description), "upload[description]");
            if (parent is not null) body.Add(new StringContent(parent), "upload[parent_id]");
            var attachment = new StreamContent(file);
            attachment.Headers.ContentType = new MediaTypeHeaderValue(Draft.MediaMimeType(path));
            body.Add(attachment, "upload[file]", Path.GetFileName(path));
            request.Content = body;

            using var response = await http.SendAsync(request, timeout.Token);
            var status = response.StatusCode;
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return (null, false, false, $"{Name} отклонил загрузку (HTTP {(int)status}).");
            var validationFailure = status is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or
                HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity;
            var raw = await response.Content.ReadAsStringAsync(timeout.Token);
            JsonElement post;
            try
            {
                using var document = JsonDocument.Parse(raw);
                post = document.RootElement.Clone();
            }
            catch (JsonException) when (validationFailure)
            { return (null, false, false, $"{Name} отклонил загрузку (HTTP {(int)status})."); }
            var id = Id(Property(post, "post_id"));
            if (response.IsSuccessStatusCode && Property(post, "success").ValueKind == JsonValueKind.True && id is not null)
                return (id, false, false, "");
            if ((int)status is >= 200 and < 500 && Property(post, "reason") is { ValueKind: JsonValueKind.String } reason &&
                reason.GetString() == "duplicate")
            {
                id ??= LocationId(Property(post, "location"));
                return (id, id is null, true, "Сайт сообщил о дубликате без подтверждённого ID поста.");
            }
            var rejected = validationFailure || response.IsSuccessStatusCode && Property(post, "success").ValueKind == JsonValueKind.False;
            return (null, !rejected, false, rejected ? $"{Name} отклонил загрузку. Проверьте формат и теги файла."
                : $"{Name} не подтвердил загрузку (HTTP {(int)status}).");
        }
        catch (OperationCanceledException)
        { return (null, true, false, ct.IsCancellationRequested ? "Отмена во время отправки." : "Сервер не ответил за отведённое время."); }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
        { return (null, true, false, "Ответ сервера не получен или не распознан."); }
        catch (InvalidOperationException error) when (string.IsNullOrWhiteSpace(key) || key.Any(char.IsWhiteSpace))
        { return (null, false, false, error.Message); }
    }

    private async Task<string?> FindAsync(string digest, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var request = Request(HttpMethod.Get, "/posts.json?tags=md5%3A" + digest + "&limit=2");
            using var response = await http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object) root = Property(root, "posts");
            if (root.ValueKind != JsonValueKind.Array) return null;
            var ids = root.EnumerateArray().Where(post => Property(Property(post, "flags"), "deleted").ValueKind == JsonValueKind.False &&
                    Property(Property(post, "file"), "md5") is { ValueKind: JsonValueKind.String } md5 &&
                    string.Equals(md5.GetString(), digest, StringComparison.OrdinalIgnoreCase))
                .Select(post => Id(Property(post, "id"))).OfType<string>().Distinct().Take(2).ToArray();
            return ids.Length == 1 ? ids[0] : null;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException) { return null; }
    }

    private static JsonElement Property(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    private static string? Id(JsonElement value) => value.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
        long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
        ? id.ToString(CultureInfo.InvariantCulture) : null;

    private string? LocationId(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || !Uri.TryCreate(new Uri(Site), value.GetString(), out var uri) ||
            uri.Scheme != "https" || uri.Host != Host || uri.Port != 443 || uri.UserInfo.Length != 0)
            return null;
        return PositivePostId(uri.AbsolutePath);
    }

    private static string? PositivePostId(string path)
    {
        var match = Regex.Match(path, @"\A/posts/([1-9][0-9]{0,18})/?\z");
        return match.Success ? match.Groups[1].Value : null;
    }

    public Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct) =>
        Task.FromResult(new EditResult(false, Error: "Редактирование записей этой площадки пока недоступно."));
}

public sealed class DemoBooru(string platform) : IPublisher
{
    public Task<string> CheckAsync(CancellationToken ct) => Task.FromResult("ДЕМО " + PublishLimits.Name(platform));
    public Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct, Func<Delivery, Task>? checkpoint = null)
    {
        ct.ThrowIfCancellationRequested();
        draft.Validate(platform);
        return Task.FromResult(new Delivery(DeliveryState.Sent, chat, Kind: platform, RemoteMessageId: Guid.NewGuid().ToString("N")));
    }
    public Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct) =>
        Task.FromResult(new EditResult(false, Error: "Редактирование записей этой площадки пока недоступно."));
}
