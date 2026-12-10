using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

public sealed record DeviantArtGallery(string Id, string Name);

public sealed class DeviantArtClient(HttpClient http, DeviantArtSession session, bool aiGenerated = true, bool noAi = true, string galleryId = "") : IPublisher
{
    public Task<DeviantArtSession> RefreshAsync(CancellationToken ct) =>
        DeviantArtApi.RefreshAsync(http, session, ct);

    public async Task<string> CheckAsync(CancellationToken ct)
    {
        var (id, name) = await DeviantArtApi.IdentityAsync(http, session.AccessToken, ct);
        if (id != session.UserId)
            throw new InvalidOperationException("Вход DeviantArt принадлежит другому аккаунту.");
        return name;
    }

    public async Task<DeviantArtGallery[]> GalleriesAsync(CancellationToken ct)
    {
        await CheckAsync(ct);
        var folders = new Dictionary<string, DeviantArtGallery>(StringComparer.Ordinal);
        var offset = 0;
        while (true)
        {
            var root = await DeviantArtApi.RequestAsync(http, HttpMethod.Get,
                DeviantArtApi.Api + "gallery/folders?limit=50&offset=" + offset.ToString(CultureInfo.InvariantCulture),
                null, session.AccessToken, "чтение папок галереи", false, ct);
            if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("DeviantArt вернул неполный список папок.");
            foreach (var item in results.EnumerateArray())
                if (Guid.TryParse(DeviantArtApi.String(item, "folderid"), out var id) &&
                    DeviantArtApi.String(item, "name") is { Length: > 0 } name)
                    folders.TryAdd(id.ToString("D"), new(id.ToString("D"), name));
            if (!root.TryGetProperty("has_more", out var more) || more.ValueKind != JsonValueKind.True) break;
            if (!root.TryGetProperty("next_offset", out var next) || next.ValueKind != JsonValueKind.Number ||
                !next.TryGetInt32(out var position) || position <= offset)
                throw new InvalidOperationException("DeviantArt вернул неверную страницу списка папок.");
            offset = position;
        }
        return folders.Values.ToArray();
    }

    public async Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct, Func<Delivery, Task>? checkpoint = null)
    {
        draft = draft.ForPlatform("deviantart");
        draft.Validate("deviantart");
        if (chat != session.UserId) throw new InvalidOperationException("Аккаунт DeviantArt не совпадает с назначением.");

        var pending = new Delivery(DeliveryState.Sending, chat, Kind: "deviantart");
        var confirmed = new List<PublishedItem>();
        try { await CheckAsync(ct); }
        catch (InvalidOperationException error) { return pending with { State = DeliveryState.Refused, Error = error.Message }; }

        var tags = Regex.Matches(draft.Text, @"(?<![\w#])#([\p{L}\p{N}_-]+)").Select(match => match.Groups[1].Value.Replace('-', '_'))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToArray();
        var paths = draft.Images;
        for (var index = 0; index < paths.Length; index++)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var title = WorkTitle(draft.Title, index, paths.Length);
                var stash = await UploadAsync(paths[index], title, draft.Text, tags, ct);
                ct.ThrowIfCancellationRequested();
                if (checkpoint is not null)
                    await checkpoint(pending with { State = DeliveryState.Sending, Error = "" });
                var work = await PublishAsync(stash, draft.ContentLabel == "erotic", tags, ct);
                if (confirmed.Any(item => item.Id == work.Id))
                    throw new DeviantArtApi.Failure("DeviantArt вернул повторяющийся ID работы. Проверьте галерею.", true);
                confirmed.Add(work);
            }
            catch (DeviantArtApi.Failure error)
            {
                var state = error.Unknown ? DeliveryState.Unknown : confirmed.Count > 0 ? DeliveryState.Partial : DeliveryState.Refused;
                return pending with { State = state, Error = Outcome(index, paths.Length, error.Message, error.Unknown) };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                return pending with { State = confirmed.Count > 0 ? DeliveryState.Partial : DeliveryState.Refused,
                    Error = Outcome(index, paths.Length, "Отправка отменена или не удалось прочитать файл.", false) };
            }

            pending = pending with
            {
                State = confirmed.Count == paths.Length ? DeliveryState.Sent : DeliveryState.Partial,
                Link = confirmed[0].Link, RemoteMessageId = confirmed[0].Id, PublishedItems = confirmed.ToArray(),
                Error = confirmed.Count < paths.Length ? $"Подтверждено работ DeviantArt: {confirmed.Count} из {paths.Length}." : ""
            };
            if (checkpoint is not null) await checkpoint(pending);
        }
        return pending;
    }

    private static string Outcome(int index, int count, string message, bool unknown) =>
        $"Работа {index + 1} из {count}. {message}" + (unknown ? " Проверьте галерею и Sta.sh перед повтором." : "");

    private static string WorkTitle(string title, int index, int count)
    {
        var baseTitle = string.IsNullOrWhiteSpace(title) ? "Untitled" : title.Trim();
        var suffix = count > 1 ? $" ({index + 1}/{count})" : "";
        var trimmed = string.Concat(baseTitle.EnumerateRunes().Take(50 - suffix.Length));
        return trimmed + suffix;
    }

    private static KeyValuePair<string, string>[] TagFields(string[] tags) => tags.Select(tag => KeyValuePair.Create("tags[]", tag)).ToArray();

    private async Task<string> UploadAsync(string path, string title, string text, string[] tags, CancellationToken ct)
    {
        using var body = new MultipartFormDataContent();
        foreach (var (key, value) in TagFields(tags).Concat([
            new("title", title), new("artist_comments", text), new("is_ai_generated", Flag(aiGenerated)), new("noai", Flag(noAi))
        ])) body.Add(new StringContent(value), key);
        var file = new StreamContent(File.OpenRead(path));
        file.Headers.ContentType = new MediaTypeHeaderValue(Draft.IsPng(path) ? "image/png" : "image/jpeg");
        body.Add(file, "file", Path.GetFileName(path));
        var result = await DeviantArtApi.RequestAsync(http, HttpMethod.Post, DeviantArtApi.Api + "stash/submit",
            body, session.AccessToken, "загрузка в Sta.sh", false, ct);
        if (!result.TryGetProperty("itemid", out var id) ||
            !long.TryParse(id.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0)
            throw new DeviantArtApi.Failure("DeviantArt не подтвердил загрузку в Sta.sh. Работа не публиковалась.", false);
        return itemId.ToString(CultureInfo.InvariantCulture);
    }

    private async Task<PublishedItem> PublishAsync(string item, bool mature, string[] tags, CancellationToken ct)
    {
        var fields = new List<KeyValuePair<string, string>>(TagFields(tags))
        {
            new("itemid", item), new("is_mature", Flag(mature)), new("agree_submission", "true"), new("agree_tos", "true"),
            new("allow_comments", "true"), new("allow_free_download", "false"), new("feature", "true"),
            new("is_ai_generated", Flag(aiGenerated)), new("noai", Flag(noAi))
        };
        if (galleryId.Length > 0) fields.Add(new("galleryids[]", galleryId));
        if (mature)
        {
            fields.Add(new("mature_level", "moderate"));
            fields.Add(new("mature_classification[]", "nudity"));
        }
        using var body = new FormUrlEncodedContent(fields);
        var result = await DeviantArtApi.RequestAsync(http, HttpMethod.Post, DeviantArtApi.Api + "stash/publish",
            body, session.AccessToken, "публикация", true, ct);
        if (!Guid.TryParse(DeviantArtApi.String(result, "deviationid"), out var id) ||
            !Uri.TryCreate(DeviantArtApi.String(result, "url"), UriKind.Absolute, out var link) || !IsWorkLink(link))
            throw new DeviantArtApi.Failure("DeviantArt не вернул подтверждённые ID и ссылку работы.", true);
        return new(id.ToString("D"), link.AbsoluteUri);
    }

    public static bool IsWorkLink(Uri link) => link.Scheme == "https" && link.Port == 443 && link.UserInfo.Length == 0 &&
        (link.Host == "deviantart.com" || link.Host.EndsWith(".deviantart.com", StringComparison.Ordinal));
    private static string Flag(bool value) => value ? "true" : "false";
    public Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct) =>
        Task.FromResult(new EditResult(false, Error: "Редактирование работ DeviantArt пока недоступно."));
}

public sealed class DemoDeviantArt : IPublisher
{
    public Task<string> CheckAsync(CancellationToken ct) => Task.FromResult("ДЕМО DeviantArt");
    public Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct, Func<Delivery, Task>? checkpoint = null)
    {
        ct.ThrowIfCancellationRequested();
        draft.Validate("deviantart");
        return Task.FromResult(new Delivery(DeliveryState.Sent, chat, Kind: "deviantart", RemoteMessageId: Guid.NewGuid().ToString("D")));
    }
    public Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct) =>
        Task.FromResult(new EditResult(false, Error: "Редактирование работ DeviantArt пока недоступно."));
}
