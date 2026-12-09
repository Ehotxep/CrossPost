using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async Task RunDraftCollectionSmokeAsync()
    {
        var original = ReadEditorDraft();
        await ChangeEditorDraftAsync(new(new Draft(), [], []));
        var originalSaved = (await _store.SavedDraftsAsync()).Single();
        if (!originalSaved.Editor.SameContent(original) || _images.Count != 0 || SelectedPlatformNames().Length != 0)
            throw new InvalidOperationException("Starting a new draft lost the current work or carried its media and destinations over");

        EnglishTitleInput.Text = "Second draft";
        TargetBluesky.IsChecked = true;
        await SaveNamedDraftAsync("Ready for Bluesky", ready: true);
        var second = _activeSavedDraft!;
        EnglishBodyInput.Text = "Autosaved text";
        await ChangeEditorDraftAsync(originalSaved.Editor, originalSaved);
        if (!ReadEditorDraft().SameContent(original) || PreviewImage.Source is null || _activeSavedDraft?.Id != originalSaved.Id)
            throw new InvalidOperationException("Opening a saved draft did not restore its controls and media");
        var persisted = await _store.ReadSavedDraftAsync(second.Id);
        if (persisted?.Ready != true || persisted.Editor.Draft.EnglishText != "Autosaved text" || !persisted.Editor.Platforms.SequenceEqual(["bluesky"]))
            throw new InvalidOperationException("The previous draft's last edit or destination was lost while switching");

        var collection = new DraftCollectionWindow(CurrentDraft, _activeSavedDraft, await _store.SavedDraftsAsync()) { Owner = this, ShowActivated = false };
        try { collection.Show(); collection.UpdateLayout(); }
        finally { collection.Close(); }

        await SaveNamedDraftAsync("Album copy", ready: false, copy: true);
        var copy = _activeSavedDraft!;
        TitleInput.Text = "Changed the copy";
        await SaveDraftAsync();
        var untouched = await _store.ReadSavedDraftAsync(originalSaved.Id);
        if (copy.Id == originalSaved.Id || untouched is null || !untouched.Editor.SameContent(original))
            throw new InvalidOperationException("Saving a copy overwrote the original draft");

        App.TraceSmoke("publication template applied to a saved draft");
        var beforeTemplate = ReadEditorDraft();
        var templateDraft = beforeTemplate with
        {
            Draft = beforeTemplate.Draft with { Title = "Template title", EnglishTitle = "Template English", ContentLabel = "erotic", Hashtags = "#art" },
            Platforms = ["discord"], Destinations = ["deleted-destination"]
        };
        var template = await _store.SavePublicationTemplateAsync("Album template", templateDraft);
        var templates = new PublicationTemplatesWindow(CurrentDraft, await _store.PublicationTemplatesAsync()) { Owner = this, ShowActivated = false };
        try { templates.Show(); templates.UpdateLayout(); }
        finally { templates.Close(); }
        await ApplyPublicationTemplateAsync(template);
        var applied = await _store.ReadSavedDraftAsync(copy.Id);
        if (applied is null || applied.Editor.Draft.Title != "Template title" || ManualHashtags.IsChecked != true
            || EnglishTitleInput.Text != "Template English" || SelectedBlueskyLabel != "erotic" || _activeSavedDraft?.Id != copy.Id
            || !_images.SequenceEqual(beforeTemplate.Draft.Images) || !_alts.SequenceEqual(beforeTemplate.Draft.AltTexts!)
            || !SelectedPlatformNames().SequenceEqual(["discord"]) || _extraSelected.Count != 0)
            throw new InvalidOperationException("Applying a template lost the active draft, media or supported destinations");
        await _store.DeletePublicationTemplateAsync(template.Id);

        await SwitchEditorDraftAsync(original, delete: copy.Id);
        await _store.SaveEditorDraftAsync(original, delete: originalSaved.Id);
        await _store.SaveEditorDraftAsync(original, delete: second.Id);
    }
}
