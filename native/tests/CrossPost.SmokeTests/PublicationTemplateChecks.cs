using CrossPost.Core;

internal static class PublicationTemplateChecks
{
    public static async Task RunAsync(Func<string, Func<Task>, Task> run, Action<bool, string> check)
    {
        await run("publication templates round-trip without media and apply without changing active draft identity", async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "crosspost-native-template-" + Guid.NewGuid());
            try
            {
                var store = new Store(folder);
                await store.InitializeAsync();
                var source = new EditorDraft(new("Лиса", "Описание", "source.png", ["other.png"], ["Unused ALT"],
                    "explicit", "Fox", "Description", "both", new() { ["discord"] = new(true, Text: "Discord", Language: "ru") },
                    IncludeSignature: false, Signatures: new() { ["telegram"] = new(Safe: "Old global signature") },
                    Hashtags: "#Лиса", HashtagSettings: new(Constant: "#OldGlobalTags")), ["telegram", "discord"], ["first"]);
                var active = new EditorDraft(new("Другой пост", ImagePath: "existing.jpg", AdditionalImagePaths: ["second.jpg"],
                    AltTexts: ["First ALT", "Second ALT"]), ["bluesky"], ["second"], Guid.NewGuid());
                var activeRecord = new SavedDraft("В редакторе", true, DateTimeOffset.UtcNow, active);
                await store.SaveEditorDraftAsync(active, activeRecord);
                var created = await store.SavePublicationTemplateAsync("  Лиса RU + EN  ", source);

                store = new Store(folder);
                var loaded = (await store.PublicationTemplatesAsync()).Single();
                check(loaded.Id == created.Id && loaded.Name == "Лиса RU + EN" && loaded.Content.Images.Length == 0
                    && loaded.Content.AltTexts is null && loaded.Content.Signatures is null && loaded.Content.HashtagSettings is null,
                    "Template persisted source attachments, ALT or shared settings");
                var unchanged = await store.ReadEditorDraftAsync();
                check(unchanged.SavedId == active.SavedId && unchanged.SameContent(active), "Saving a template replaced the working draft");

                var applied = loaded.Apply(unchanged);
                check(applied.SavedId == active.SavedId && applied.Draft.Images.SequenceEqual(active.Draft.Images)
                    && applied.Draft.AltTexts!.SequenceEqual(active.Draft.AltTexts!) && applied.Destinations.SequenceEqual(source.Destinations)
                    && applied.Platforms.SequenceEqual(source.Platforms), "Applying the template changed the editor's identity or media");
                check(applied.Draft.Title == source.Draft.Title && applied.Draft.EnglishText == source.Draft.EnglishText
                    && applied.Draft.Language == "both" && applied.Draft.ContentLabel == "explicit" && !applied.Draft.IncludeSignature
                    && applied.Draft.Hashtags == "#Лиса" && applied.Draft.PlatformTexts!["discord"] == source.Draft.PlatformTexts!["discord"],
                    "Template lost publication text or parameters");
                await store.SaveEditorDraftAsync(applied, activeRecord with { Editor = applied });
                await store.DeletePublicationTemplateAsync(loaded.Id);
                var saved = await store.ReadSavedDraftAsync(activeRecord.Id);
                check((await store.PublicationTemplatesAsync()).Length == 0 && saved is not null && saved.Editor.SameContent(applied)
                    && (await store.ReadEditorDraftAsync()).SameContent(applied) && (await store.QueueAsync()).Count == 0,
                    "Deleting the template modified the applied draft or applying it started a publication");
            }
            finally { Directory.Delete(folder, true); }
        });
    }
}
