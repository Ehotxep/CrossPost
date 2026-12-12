using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CrossPost.Core;

public sealed partial class Store
{
    public Task<(int Added, int Existing)> ImportPythonDraftsAsync(MigrationRecord profile, CancellationToken ct = default) =>
        ImportPythonItemsAsync(profile, "saved_drafts:", "python-saved-draft", SavedDraftPrefix, (item, id, updated) =>
        {
            var draft = item.Draft with { Signatures = null, HashtagSettings = null };
            return new SavedDraft(MigrationName(item, SavedDraft.NameLimit), item.Ready, updated, new(draft, [], [], id), item.Warnings);
        }, ct);

    public Task<(int Added, int Existing)> ImportPythonTemplatesAsync(MigrationRecord profile, CancellationToken ct = default) =>
        ImportPythonItemsAsync(profile, "template:", "python-template", PublicationTemplatePrefix, (item, id, updated) =>
            new PublicationTemplate(id, MigrationName(item, PublicationTemplate.NameLimit), updated,
                PublicationTemplate.TemplateContent(item.Draft), [], [], ImportedFromPython: true, ImportWarnings: item.Warnings), ct);

    private static string MigrationName(MigrationItem item, int limit) => string.IsNullOrWhiteSpace(item.Name)
        ? SavedDraft.DefaultName(item.Draft, limit) : SavedDraft.LimitName(item.Name, limit);

    private async Task<(int Added, int Existing)> ImportPythonItemsAsync<T>(MigrationRecord profile, string itemPrefix,
        string identityPrefix, string documentPrefix, Func<MigrationItem, Guid, DateTimeOffset, T> convert, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.Source));
        if (OperatingSystem.IsWindows()) source = source.ToUpperInvariant();
        var items = profile.Items.Where(item => item.Key.StartsWith(itemPrefix, StringComparison.Ordinal)).ToArray();
        if (items.Length == 0) return (0, 0);

        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO documents(key,json) VALUES($key,$json) ON CONFLICT(key) DO NOTHING";
        var keyParameter = command.Parameters.Add("$key", SqliteType.Text);
        var jsonParameter = command.Parameters.Add("$json", SqliteType.Text);
        var added = 0;
        var importedAt = DateTimeOffset.UtcNow;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var id = Library.Key($"{identityPrefix}|{source}|{item.Key}");
            keyParameter.Value = documentPrefix + id.ToString("N");
            jsonParameter.Value = JsonSerializer.Serialize(convert(item, id, item.Updated ?? importedAt));
            added += await command.ExecuteNonQueryAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return (added, items.Length - added);
    }
}
