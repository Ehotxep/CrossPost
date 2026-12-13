namespace CrossPost.Core;

public sealed record ImageTags(string Text, bool Reviewed = false, string Generated = "")
{
    public string? ReviewSnapshot { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string[] Names => BooruClient.Tags("", Text);
    public ImageTags Add(string input, bool suggested = false)
    {
        var existing = Names;
        var added = BooruClient.Tags("", input).Except(existing).ToArray();
        if (added.Length == 0) return this;
        return new(string.Join(' ', existing.Concat(added)), false,
            suggested ? string.Join(' ', BooruClient.Tags(Generated, string.Join(' ', added))) : Generated);
    }

    public ImageTags Remove(string name) => new(string.Join(' ', Names.Where(n => n != name)), false,
        string.Join(' ', BooruClient.Tags("", Generated).Where(n => n != name)));
}

public sealed partial record Draft
{
    // A missing override inherits legacy per-image tags. An explicit empty override stays empty.
    public Dictionary<string, ImageTags?[]>? SiteTags { get; init; }

    public ImageTags TagsAt(string site, int index) =>
        SiteTags?.GetValueOrDefault(site)?.ElementAtOrDefault(index) ?? new(BooruTagsFor(index));

    public Draft EditTags(string site, int index, Func<ImageTags, ImageTags> edit, bool onlyEmpty = false)
    {
        if (!BooruClient.Supports(site) || index < 0 || index >= Images.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        var data = new Dictionary<string, ImageTags?[]>(SiteTags ?? []);
        var rows = new ImageTags?[Images.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            rows[i] = data.GetValueOrDefault(site)?.ElementAtOrDefault(i);
            var before = TagsAt(site, i);
            if (onlyEmpty ? before.Names.Length > 0 : i != index) continue;
            var after = edit(before);
            if (after != before) rows[i] = after;
        }
        data[site] = rows;
        return this with { SiteTags = data };
    }

    public Draft ReattachTags(Draft original, Draft? fallback = null)
    {
        var sites = (original.SiteTags?.Keys.AsEnumerable() ?? []).Union(fallback?.SiteTags?.Keys.AsEnumerable() ?? []);
        var data = new Dictionary<string, ImageTags?[]>();
        foreach (var site in sites)
        {
            var rows = Images.Select(path =>
            {
                var index = Array.FindIndex(original.Images, p => StringComparer.OrdinalIgnoreCase.Equals(p, path));
                if (index >= 0) return original.SiteTags?.GetValueOrDefault(site)?.ElementAtOrDefault(index);
                if (fallback is null) return null;
                var old = Array.FindIndex(fallback.Images, p => StringComparer.OrdinalIgnoreCase.Equals(p, path));
                return fallback.SiteTags?.GetValueOrDefault(site)?.ElementAtOrDefault(old);
            }).ToArray();
            if (rows.Any(r => r != null)) data[site] = rows;
        }
        return this with { SiteTags = data.Count > 0 ? data : null };
    }

    public bool SameTags(Draft other) => (SiteTags?.Keys.AsEnumerable() ?? [])
        .Union(other.SiteTags?.Keys.AsEnumerable() ?? [])
        .All(site => Enumerable.Range(0, Images.Length).All(i => TagsAt(site, i) == other.TagsAt(site, i)));
}
