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
        if (!Uri.TryCreate(post.Link, UriKind.Absolute, out var link) || link.Scheme != "https" || link.Host != "bsky.app" || link.UserInfo.Length != 0)
            return null;
        var path = link.AbsolutePath.Trim('/').Split('/');
        if (path.Length != 4 || path[0] != "profile" || path[2] != "post" || !IsRecordKey(path[3])) return null;
        var did = Uri.UnescapeDataString(path[1]);
        return BlueskyClient.IsDid(did) ? $"at://{did}/app.bsky.feed.post/{path[3]}" : null;
    }

    private static bool IsRecordKey(string key) => key is not ("." or "..") && Regex.IsMatch(key, @"\A[A-Za-z0-9._:~-]{1,512}\z");

    public async Task<Dictionary<Guid, MetricValues>> ReadAsync(IEnumerable<LibraryPost> posts, CancellationToken ct)
    {
        var targets = posts.Select(post => (Post: post, Uri: PostUri(post))).Where(item => item.Uri is not null)
            .ToLookup(item => item.Uri!, item => item.Post.Id, StringComparer.Ordinal);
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
