using System.Text.RegularExpressions;
using System.Text.Json;

namespace CrossPost.Core;

public sealed partial class Store
{
    public async Task<string[]> ReadBooruSourcesAsync(Guid workId, string destination)
    {
        var links = new HashSet<string>(StringComparer.Ordinal);
        using var connection = await OpenAsync();
        using var query = connection.CreateCommand();
        query.CommandText = """
            SELECT json FROM publications WHERE json_extract(json,'$.WorkId')=$work
            ORDER BY created,id
            """;
        query.Parameters.AddWithValue("$work", workId.ToString());
        using var reader = await query.ExecuteReaderAsync();
        while (links.Count < 10 && await reader.ReadAsync())
        {
            if (JsonSerializer.Deserialize<Publication>(reader.GetString(0)) is not { Demo: false, Delivery.State: DeliveryState.Sent } post ||
                post.Platform == destination)
                continue;
            var urls = post.Delivery.PublishedItems?.Select(item => item.Link) ?? [post.Delivery.Link];
            foreach (var link in urls)
            {
                if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && IsPublicSource(uri, post.Platform))
                    links.Add(uri.GetLeftPart(UriPartial.Path));
                if (links.Count == 10) break;
            }
        }
        return links.ToArray();
    }

    private static bool IsPublicSource(Uri uri, string platform)
    {
        if (uri.Scheme != "https" || uri.Port != 443 || uri.UserInfo.Length != 0) return false;
        return platform switch
        {
            "telegram" => uri.Host == "t.me" && !uri.AbsolutePath.StartsWith("/joinchat/", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(uri.AbsolutePath, @"\A/[A-Za-z][A-Za-z0-9_]{3,}/[0-9]+/?\z"),
            "vk" => uri.Host == "vk.com" && Regex.IsMatch(uri.AbsolutePath, @"\A/wall-?[0-9]+_[0-9]+/?\z"),
            "bluesky" => uri.Host == "bsky.app" && Regex.IsMatch(uri.AbsolutePath, @"\A/profile/[^/]+/post/[^/]+/?\z"),
            "deviantart" => DeviantArtClient.IsWorkLink(uri) && uri.AbsolutePath.Contains("/art/", StringComparison.Ordinal),
            _ => BooruClient.Supports(platform) && uri.Host == BooruClient.HostFor(platform) && BooruClient.IsPostLink(uri)
        };
    }
}
