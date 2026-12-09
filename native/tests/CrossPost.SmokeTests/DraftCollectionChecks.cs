using CrossPost.Core;
using Microsoft.Data.Sqlite;

internal static class DraftCollectionChecks
{
    public static async Task RunAsync(Func<string, Func<Task>, Task> run, Action<bool, string> check)
    {
        await run("saved drafts keep independent editor content and destinations across restarts and deletion", async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "crosspost-draft-collection-" + Guid.NewGuid());
            try
            {
                var store = new Store(folder);
                await store.InitializeAsync();
                var linkedImage = Path.Combine(folder, "original.png");
                await File.WriteAllBytesAsync(linkedImage, [1, 2, 3]);
                var draft = new Draft("Первый", "Описание", linkedImage, AltTexts: ["Лиса"], ContentLabel: "erotic",
                    EnglishTitle: "Fox", EnglishText: "Description", Language: "both",
                    PlatformTexts: new() { ["bluesky"] = new(true, EnglishTitle: "Bluesky fox", Language: "en") },
                    IncludeSignature: false, Hashtags: "#Лиса");
                await store.SaveDocumentAsync("draft", draft);
                await store.SaveDocumentAsync("publish-targets", new[] { "bluesky" });
                await store.SaveDocumentAsync("selected-destinations", new[] { "first-destination" });

                var original = await store.ReadEditorDraftAsync();
                check(original.Draft.SameContent(draft) && original.Platforms.SequenceEqual(["bluesky"])
                    && original.Destinations.SequenceEqual(["first-destination"]) && original.SavedId is null,
                    "The unnamed legacy draft or its destinations were lost");
                var first = new SavedDraft("Первый", false, DateTimeOffset.UtcNow.AddMinutes(-1), original with { SavedId = Guid.NewGuid() });
                await store.SaveEditorDraftAsync(first.Editor, first);
                var second = first with { Name = "Копия", Ready = true, Updated = DateTimeOffset.UtcNow,
                    Editor = new(new Draft("Второй"), ["discord"], ["second-destination"], Guid.NewGuid()) };
                await store.SaveEditorDraftAsync(second.Editor, second);

                store = new Store(folder);
                var collection = await store.SavedDraftsAsync();
                var working = await store.ReadEditorDraftAsync();
                check(collection.Select(item => item.Id).SequenceEqual([second.Id, first.Id]) && collection[0].Ready && !collection[1].Ready
                    && working.SavedId == second.Id && working.SameContent(second.Editor), "Saved or active draft was lost on restart");

                await store.SaveEditorDraftAsync(first.Editor);
                var updated = first with { Editor = first.Editor with { Draft = draft with { EnglishText = "Edited English text" } } };
                await store.SaveEditorDraftAsync(updated.Editor, updated);
                await store.SaveEditorDraftAsync(updated.Editor, delete: second.Id);
                var surviving = (await store.SavedDraftsAsync()).Single();
                check(surviving.Id == first.Id && surviving.Editor.SameContent(updated.Editor) &&
                    (await store.ReadEditorDraftAsync()).SameContent(surviving.Editor), "Editing or deleting a separate draft modified the active draft");
                var empty = new EditorDraft(new(), [], []);
                await store.SaveEditorDraftAsync(empty, delete: surviving.Id);
                check((await store.SavedDraftsAsync()).Length == 0 && (await store.ReadEditorDraftAsync()).SavedId is null
                    && File.Exists(linkedImage), "Deleting the active draft left an association or removed original media");
                check(new EditorDraft(new Draft(PlatformTexts: new() { ["discord"] = new(Text: "Platform only") }), [], []).HasContent,
                    "Text written only for a platform would be discarded when switching drafts");
            }
            finally { Directory.Delete(folder, true); }
        });

        await run("a failed collection write rolls back working draft, destinations and active draft ID", async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "crosspost-draft-write-" + Guid.NewGuid());
            try
            {
                var store = new Store(folder);
                await store.InitializeAsync();
                var original = new EditorDraft(new("Исходный"), ["telegram"], []);
                await store.SaveEditorDraftAsync(original);
                using (var connection = new SqliteConnection($"Data Source={Path.Combine(folder, "prototype.db")};Pooling=False"))
                {
                    await connection.OpenAsync();
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        CREATE TRIGGER fail_saved_draft BEFORE INSERT ON documents WHEN NEW.key GLOB 'saved-draft:*'
                        BEGIN SELECT RAISE(ABORT, 'test write failure'); END;
                        """;
                    await command.ExecuteNonQueryAsync();
                }
                var editor = new EditorDraft(new("Другой"), ["discord"], ["destination"], Guid.NewGuid());
                var refused = false;
                try { await store.SaveEditorDraftAsync(editor, new("Другой", true, DateTimeOffset.UtcNow, editor)); }
                catch (SqliteException) { refused = true; }
                var current = await store.ReadEditorDraftAsync();
                check(refused && current.SavedId is null && current.SameContent(original) && (await store.SavedDraftsAsync()).Length == 0,
                    "An interrupted save partially changed the editor state");
            }
            finally { Directory.Delete(folder, true); }
        });
    }
}
