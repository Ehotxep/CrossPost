namespace CrossPost.Core;

public sealed record PublicationTemplate(Guid Id, string Name, DateTimeOffset Updated,
    Draft Content, string[] Platforms, string[] Destinations, bool ImportedFromPython = false, string[]? ImportWarnings = null)
{
    public const int NameLimit = 80;

    internal static Draft TemplateContent(Draft draft) => draft with
    {
        ImagePath = null,
        AdditionalImagePaths = null,
        AltTexts = null,
        BooruImageTags = null, SiteTags = null,
        PlatformTexts = draft.PlatformTexts is null ? null : new(draft.PlatformTexts),
        Signatures = null,
        HashtagSettings = null
    };

    public EditorDraft Apply(EditorDraft editor) => editor with
    {
        Draft = TemplateContent(Content) with
        {
            ImagePath = editor.Draft.ImagePath,
            AdditionalImagePaths = editor.Draft.AdditionalImagePaths,
            AltTexts = editor.Draft.AltTexts,
            BooruImageTags = editor.Draft.BooruImageTags, SiteTags = editor.Draft.SiteTags
        },
        Platforms = [.. Platforms],
        Destinations = [.. Destinations]
    };
}

public sealed partial class Store
{
    private const string PublicationTemplatePrefix = "publication-template:";

    public async Task<PublicationTemplate> SavePublicationTemplateAsync(string name, EditorDraft editor)
    {
        name = name.Trim();
        if (name.Length is 0 or > PublicationTemplate.NameLimit)
            throw new InvalidOperationException($"Введите название шаблона до {PublicationTemplate.NameLimit} символов.");
        var template = new PublicationTemplate(Guid.NewGuid(), name, DateTimeOffset.UtcNow,
            PublicationTemplate.TemplateContent(editor.Draft), [.. editor.Platforms], [.. editor.Destinations]);
        await SaveDocumentAsync(PublicationTemplatePrefix + template.Id.ToString("N"), template);
        return template;
    }

    public async Task<PublicationTemplate[]> PublicationTemplatesAsync()
    {
        var templates = await ReadDocumentsAsync<PublicationTemplate>(PublicationTemplatePrefix);
        return templates.OrderByDescending(template => template.Updated).ThenBy(template => template.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public async Task DeletePublicationTemplateAsync(Guid id)
    {
        using var connection = await OpenAsync();
        await DeleteDocumentAsync(connection, null, PublicationTemplatePrefix + id.ToString("N"));
    }
}
