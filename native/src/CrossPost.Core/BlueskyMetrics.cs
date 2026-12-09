using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrossPost.Core;

public sealed class BlueskyMetrics(HttpClient http)
{
    private const string Endpoint = "https://public.api.bsky.app/xrpc/app.bsky.feed.getPosts";

    public static string? PostUri(LibraryPost post)
    {
        foreach (var id in post.ExternalIds)
        {
            var parts = id.Split('/');
            if (parts.Length == 5 && id.StartsWith("at://", StringComparison.Ordinal) && parts[3] == "app.bsky.feed.post"
                && BlueskyClient.IsDid(parts[2]) && IsRecordKey(parts[4])) return id;
        }
        var target = ProfileLink(post);
        return target is { } value && BlueskyClient.IsDid(value.Profile) ? AtUri(value.Profile, value.Key) : null;
    }

    private static (string Profile, string Key)? ProfileLink(LibraryPost post)
    {
        if (!Uri.TryCreate(post.Link, UriKind.Absolute, out var link) || link.Scheme != "https" ||
            link.Host != "bsky.app" || link.Port != 443 || link.UserInfo.Length != 0)
            return null;
        var path = link.AbsolutePath.Trim('/').Split('/');
        return path.Length == 4 && path[0] == "profile" && path[2] == "post" && IsRecordKey(path[3])
            ? (Uri.UnescapeDataString(path[1]), path[3]) : null;
    }

    private static bool IsHandle(string value) => value.Length <= 253 &&
        Regex.IsMatch(value, @"\A(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+[a-zA-Z][a-zA-Z0-9]{0,62}\z");

    private static string AtUri(string did, string key) => $"at://{did}/app.bsky.feed.post/{key}";

    public static bool CanRead(LibraryPost post) => post.Platform == "bluesky" &&
        (PostUri(post) is not null || ProfileLink(post) is { } link && IsHandle(link.Profile));

    private async Task<string?> ResolveHandleAsync(string handle, CancellationToken ct)
    {
        var url = "https://bsky.social/xrpc/com.atproto.identity.resolveHandle?handle=" + Uri.EscapeDataString(handle);
        try
        {
            using var response = await http.GetAsync(url, ct);
            if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Публичный API Bluesky вернул HTTP {(int)response.StatusCode} при поиске аккаунта.");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("did", out var did)
                || did.ValueKind != JsonValueKind.String || !BlueskyClient.IsDid(did.GetString()!))
                throw new JsonException();
            return did.GetString();
        }
        catch (HttpRequestException) { throw new InvalidOperationException("Не удалось определить аккаунт Bluesky."); }
        catch (JsonException) { throw new InvalidOperationException("Bluesky вернул неожиданный ответ при поиске аккаунта."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidOperationException("Ответ Bluesky о поиске аккаунта не пришёл за отведённое время."); }
    }

    private static bool IsRecordKey(string key) => key is not ("." or "..") && Regex.IsMatch(key, @"\A[A-Za-z0-9._:~-]{1,512}\z");

    public async Task<Dictionary<Guid, MetricValues>> ReadAsync(IEnumerable<LibraryPost> posts, CancellationToken ct)
    {
        var resolved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<(string Uri, Guid Id)>();
        foreach (var post in posts.Where(CanRead))
        {
            ct.ThrowIfCancellationRequested();
            var uri = PostUri(post);
            if (uri is null && ProfileLink(post) is { } link)
            {
                if (!resolved.TryGetValue(link.Profile, out var did))
                    resolved[link.Profile] = did = await ResolveHandleAsync(link.Profile, ct);
                if (did is not null) uri = AtUri(did, link.Key);
            }
            if (uri is not null) candidates.Add((uri, post.Id));
        }
        var targets = candidates.ToLookup(item => item.Uri, item => item.Id, StringComparer.Ordinal);
        var result = new Dictionary<Guid, MetricValues>();
        foreach (var batch in targets.Select(group => group.Key).Chunk(25))
        {
            var requested = batch.ToHashSet(StringComparer.Ordinal);
            var url = Endpoint + "?" + string.Join("&", batch.Select(uri => "uris=" + Uri.EscapeDataString(uri)));
            try
            {
                using var response = await http.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"Публичный API Bluesky вернул HTTP {(int)response.StatusCode}.");
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("posts", out var items) || items.ValueKind != JsonValueKind.Array)
                    throw new JsonException();
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("uri", out var uri)
                        || uri.ValueKind != JsonValueKind.String || !requested.Remove(uri.GetString()!)) continue;
                    var reposts = Count(item, "repostCount"); var quotes = Count(item, "quoteCount");
                    var forwards = reposts is { } repostCount && quotes is { } quoteCount && repostCount <= long.MaxValue - quoteCount
                        ? repostCount + quoteCount : (long?)null;
                    var values = new MetricValues(Reactions: Count(item, "likeCount"), Forwards: forwards, Replies: Count(item, "replyCount"));
                    if (values.HasData) foreach (var id in targets[uri.GetString()!]) result[id] = values;
                }
            }
            catch (HttpRequestException) { throw new InvalidOperationException("Не удалось прочитать счётчики Bluesky."); }
            catch (JsonException) { throw new InvalidOperationException("Bluesky вернул счётчики в неожиданном формате."); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new InvalidOperationException("Ответ Bluesky не пришёл за отведённое время."); }
        }
        return result;
    }

    private static long? Count(JsonElement item, string name) => item.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) && count >= 0 ? count : null;
}
