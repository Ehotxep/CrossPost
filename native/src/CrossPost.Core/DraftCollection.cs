using System.Text.Json;
using System.Text.Json.Serialization;

namespace CrossPost.Core;

public sealed record EditorDraft(Draft Draft, string[] Platforms, string[] Destinations, Guid? SavedId = null)
{
    public bool SameContent(EditorDraft other) => Draft.SameContent(other.Draft)
        && Platforms.SequenceEqual(other.Platforms) && Destinations.ToHashSet().SetEquals(other.Destinations);

    [JsonIgnore]
    public bool HasContent => Draft.Images.Length > 0 || !string.IsNullOrWhiteSpace(Draft.Title)
        || !string.IsNullOrWhiteSpace(Draft.Text) || !string.IsNullOrWhiteSpace(Draft.EnglishTitle)
        || !string.IsNullOrWhiteSpace(Draft.EnglishText) || !string.IsNullOrWhiteSpace(Draft.Hashtags)
        || (Draft.PlatformTexts ?? []).Values.Any(text => !string.IsNullOrWhiteSpace(text.Title)
            || !string.IsNullOrWhiteSpace(text.Text) || !string.IsNullOrWhiteSpace(text.EnglishTitle)
            || !string.IsNullOrWhiteSpace(text.EnglishText));
}

public sealed record SavedDraft(string Name, bool Ready, DateTimeOffset Updated, EditorDraft Editor, string[]? ImportWarnings = null)
{
    public const int NameLimit = 120;
    [JsonIgnore]
    public Guid Id => Editor.SavedId ?? throw new InvalidOperationException("У черновика нет идентификатора.");

    public static string DefaultName(Draft draft, int maxLength = NameLimit)
    {
        var name = new[] { draft.Title, draft.EnglishTitle }.FirstOrDefault(title => !string.IsNullOrWhiteSpace(title));
        return name is null ? "Без названия" : LimitName(name, maxLength);
    }

    public static string LimitName(string name, int maxLength = NameLimit)
    {
        name = name.Trim();
        if (name.Length <= maxLength) return name;
        var length = char.IsHighSurrogate(name[maxLength - 1]) ? maxLength - 1 : maxLength;
        return name[..length].TrimEnd();
    }
}

public sealed partial class Store
{
    private const string SavedDraftPrefix = "saved-draft:";

    public async Task<EditorDraft> ReadEditorDraftAsync()
    {
        using var connection = await OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key,json FROM documents WHERE key IN ('draft','publish-targets','selected-destinations','active-saved-draft')";
        using var reader = await command.ExecuteReaderAsync();
        var draft = new Draft(); string[] platforms = ["telegram"], destinations = []; Guid? savedId = null;
        while (await reader.ReadAsync())
        {
            var json = reader.GetString(1);
            switch (reader.GetString(0))
            {
                case "draft": draft = JsonSerializer.Deserialize<Draft>(json) ?? new(); break;
                case "publish-targets": platforms = JsonSerializer.Deserialize<string[]>(json) ?? ["telegram"]; break;
                case "selected-destinations": destinations = JsonSerializer.Deserialize<string[]>(json) ?? []; break;
                case "active-saved-draft": savedId = JsonSerializer.Deserialize<Guid?>(json); break;
            }
        }
        return new(draft, platforms, destinations, savedId);
    }

    public Task<SavedDraft?> ReadSavedDraftAsync(Guid id) => ReadDocumentAsync<SavedDraft>(SavedDraftPrefix + id.ToString("N"));

    public async Task<SavedDraft[]> SavedDraftsAsync()
    {
        var drafts = await ReadDocumentsAsync<SavedDraft>(SavedDraftPrefix);
        return drafts.OrderByDescending(draft => draft.Updated).ThenBy(draft => draft.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public async Task SaveEditorDraftAsync(EditorDraft editor, SavedDraft? saved = null, Guid? delete = null)
    {
        if (saved is not null && (saved.Id != editor.SavedId || !saved.Editor.SameContent(editor)
                || saved.Name.Trim().Length is 0 or > SavedDraft.NameLimit))
            throw new InvalidOperationException("Проверьте название и содержимое сохраняемого черновика.");
        if (delete.HasValue && delete == editor.SavedId)
            throw new InvalidOperationException("Перед удалением закройте черновик в редакторе.");

        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        await WriteDocumentAsync(connection, transaction, "draft", editor.Draft);
        await WriteDocumentAsync(connection, transaction, "publish-targets", editor.Platforms);
        await WriteDocumentAsync(connection, transaction, "selected-destinations", editor.Destinations);
        await WriteDocumentAsync(connection, transaction, "active-saved-draft", editor.SavedId);
        if (saved is not null)
            await WriteDocumentAsync(connection, transaction, SavedDraftPrefix + saved.Id.ToString("N"), saved);
        if (delete is { } id)
            await DeleteDocumentAsync(connection, transaction, SavedDraftPrefix + id.ToString("N"));
        transaction.Commit();
    }
}
