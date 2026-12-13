namespace CrossPost.Core;

public sealed partial record Draft
{
    public Draft MoveImage(int from, int to)
    {
        var indices = Enumerable.Range(0, Images.Length).ToList();
        indices.RemoveAt(from);
        indices.Insert(to, from);
        return KeepImages(indices);
    }

    public Draft RemoveImage(int index) => KeepImages(Enumerable.Range(0, Images.Length).Where(position => position != index));

    public Draft AppendImages(IEnumerable<string> paths) => WithImages(Images.Select((path, index) => (path, AltFor(index), BooruTagsFor(index)))
        .Concat(paths.Select(path => (path, "", ""))));

    private Draft KeepImages(IEnumerable<int> indices)
    {
        var source = Images;
        return WithImages(indices.Select(index => (source[index], AltFor(index), BooruTagsFor(index))));
    }

    internal Draft WithImages(IEnumerable<(string Path, string Alt, string Tags)> attachments)
    {
        var items = attachments.ToArray();
        return (this with
        {
            ImagePath = items.Length == 0 ? null : items[0].Path,
            AdditionalImagePaths = items.Skip(1).Select(item => item.Path).ToArray(),
            AltTexts = items.Select(item => item.Alt).ToArray(),
            BooruImageTags = items.Select(item => item.Tags).ToArray()
        }).ReattachTags(this);
    }
    public Draft ReplaceImage(int index, string path, string alt = "", string booruTags = "")
    {
        var images = Images;
        if (index < 0 || index >= images.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (images.Where((_, position) => position != index).Contains(path, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Этот файл уже есть в черновике.");

        var descriptions = Enumerable.Range(0, images.Length).Select(AltFor).ToArray();
        images[index] = path;
        descriptions[index] = alt;
        var tags = Enumerable.Range(0, images.Length).Select(BooruTagsFor).ToArray();
        tags[index] = booruTags;
        return (this with { ImagePath = images[0], AdditionalImagePaths = images[1..], AltTexts = descriptions, BooruImageTags = tags }).ReattachTags(this);
    }

    public async Task CheckReplacementContentAsync(int index, string path, CancellationToken ct)
    {
        var additions = await AttachmentDuplicates.NewFilesAsync(Images.Where((_, position) => position != index), [path], ct);
        if (additions.Length == 0) throw new InvalidOperationException("Изображение с таким содержимым уже есть в черновике.");
    }
}

public sealed record AttachmentUndo(Draft Before, Draft After)
{
    public bool CanApply(Draft current) => current.Images.SequenceEqual(After.Images, StringComparer.OrdinalIgnoreCase);

    public Draft Apply(Draft current)
    {
        if (!CanApply(current)) throw new InvalidOperationException("Вложения изменились. Отмена больше недоступна.");
        var descriptions = current.Images.Select((path, index) => (path, index))
            .ToDictionary(item => item.path, item => (Alt: current.AltFor(item.index), Tags: current.BooruTagsFor(item.index)), StringComparer.OrdinalIgnoreCase);
        return current.WithImages(Before.Images.Select((path, index) =>
        {
            var item = descriptions.GetValueOrDefault(path, (Alt: Before.AltFor(index), Tags: Before.BooruTagsFor(index)));
            return (path, item.Alt, item.Tags);
        })).ReattachTags(current, Before);
    }
}
