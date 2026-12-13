namespace CrossPost.Core;

// Review the actual outgoing set, including common, configured and automatic tags.
// A changed set or a new destination requires fresh consent, even in a saved draft.
public sealed record TagReview(string Site, int Index, string[] Labels, bool Valid, string Snapshot, bool Approved)
{
    public static TagReview[] For(Draft draft, IEnumerable<AppOptions> destinations)
    {
        var result = new List<TagReview>();
        foreach (var group in destinations.Where(o => BooruClient.Supports(o.Platform) &&
            DestinationRouting.Accepts(o, draft.ContentLabel)).GroupBy(o => o.Platform))
        {
            var site = group.Key;
            for (var index = 0; index < draft.Images.Length; index++)
            {
                var sets = group.Select(o => BooruClient.FileTags(site, o.BooruTags, draft, index)).ToArray();
                var valid = sets.All(tags => tags.Length >= 4);
                var labels = sets.Select(tags => string.Join(' ', tags)).ToArray();
                var snapshot = System.Text.Json.JsonSerializer.Serialize(group.Select((o,i) =>
                    new { o.DestinationId, o.Chat, Tags = labels[i] }).OrderBy(x => x.DestinationId, StringComparer.Ordinal));
                var tags = draft.TagsAt(site, index);
                result.Add(new(site, index, labels, valid, snapshot,
                    valid && tags.Reviewed && tags.ReviewSnapshot == snapshot));
            }
        }
        return result.ToArray();
    }

    public Draft Confirm(Draft draft, bool confirmed) => draft.EditTags(Site, Index, tags =>
        tags with { Reviewed = confirmed && Valid, ReviewSnapshot = confirmed && Valid ? Snapshot : null });
}
