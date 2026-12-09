using System.Security.Cryptography;
using System.Text;

namespace CrossPost.Core;

public record LibraryPost(Guid Id, Guid WorkId, string Platform, string Target, string[] ExternalIds,
    DateTimeOffset? Published, string Title, string Text, DeliveryState State, string Link = "",
    bool Excluded = false, Guid? NativeId = null, string Source = "", string OriginalJson = "");
public record MetricValues(long? Views = null, long? Reactions = null, long? Forwards = null,
    long? Replies = null, long? Reach = null, long? Bookmarks = null)
{
    public bool HasData => new[] { Views, Reactions, Forwards, Replies, Reach, Bookmarks }.Any(value => value.HasValue);
}
public record MetricSample(Guid Id, Guid PostId, DateTimeOffset? Observed, MetricValues Values, string Source, DateTimeOffset Recorded = default);
public sealed class LibraryData(IReadOnlyList<LibraryPost> posts, IReadOnlyList<MetricSample> metrics, IReadOnlySet<Guid> manualWorks,
    IReadOnlySet<Guid>? hiddenCalendarPosts = null)
{
    public IReadOnlyList<LibraryPost> Posts { get; } = posts;
    public IReadOnlyList<MetricSample> Metrics { get; } = metrics;
    public IReadOnlySet<Guid> ManualWorks { get; } = manualWorks;
    public IEnumerable<LibraryPost> CalendarPosts => Posts.Where(post => hiddenCalendarPosts?.Contains(post.Id) != true);
    public IReadOnlyDictionary<Guid, MetricSample> LatestMetrics { get; } = metrics.GroupBy(sample => sample.PostId)
        .ToDictionary(group => group.Key, group => group.OrderByDescending(sample => sample.Observed)
            .ThenByDescending(sample => sample.Recorded).ThenByDescending(sample => sample.Id).First());
}
public record PlatformTotals(string Platform, string Target, int Publications, long? Views, long? Reactions, int WithViews, int WithReactions,
    long? Forwards = null, long? Replies = null, int WithForwards = 0, int WithReplies = 0);
public record ImportReport(Guid BatchId, string Snapshot, string Backup, int Publications, int Measurements, int ArchivedSchedules, string[] Notes);

public static class Library
{
    public static Guid Key(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
    public static string Platform(string value) => value.ToLowerInvariant() switch
    { "bsky" => "bluesky", "da" => "deviantart", "e6ai" => "blep.art", _ => value.ToLowerInvariant() };
    public static MetricSample? Latest(LibraryData data, Guid postId) => data.LatestMetrics.GetValueOrDefault(postId);
    // Only successful publications count. A later failed attempt does not replace a live post.
    public static LibraryPost[] Representatives(LibraryData data) => Representatives(data.Posts);
    public static LibraryPost[] Representatives(IEnumerable<LibraryPost> posts) => posts
        .Where(post => post.State == DeliveryState.Sent && !post.Excluded && !post.Platform.StartsWith("demo.", StringComparison.Ordinal))
        .GroupBy(post => (post.WorkId, post.Platform, post.Target))
        .Select(group => group.OrderByDescending(post => post.Published).ThenByDescending(post => post.Id).First()).ToArray();
    public static PlatformTotals[] Totals(LibraryData data) => Representatives(data)
        .GroupBy(post => (post.Platform, post.Target)).Select(group =>
        {
            var metrics = group.Select(post => Latest(data, post.Id)?.Values).ToArray();
            (long? Total, int Count) Sum(Func<MetricValues, long?> select)
            {
                var known = metrics.OfType<MetricValues>().Select(select).OfType<long>().ToArray();
                return (known.Length == 0 ? null : known.Sum(), known.Length);
            }
            var views = Sum(value => value.Views);
            var reactions = Sum(value => value.Reactions);
            var forwards = Sum(value => value.Forwards);
            var replies = Sum(value => value.Replies);
            return new PlatformTotals(group.Key.Platform, group.Key.Target, group.Count(),
                views.Total, reactions.Total, views.Count, reactions.Count,
                forwards.Total, replies.Total, forwards.Count, replies.Count);
        }).OrderBy(row => row.Platform).ThenBy(row => row.Target).ToArray();
}
