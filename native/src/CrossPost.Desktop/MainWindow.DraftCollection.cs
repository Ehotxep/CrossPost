using System.IO;
using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private readonly SemaphoreSlim _draftLock = new(1, 1);
    private SavedDraft? _activeSavedDraft;

    private EditorDraft ReadEditorDraft() => new(CurrentDraft with { Signatures = null, HashtagSettings = null },
        SelectedPlatformNames(), _extraSelected.ToArray(), _activeSavedDraft?.Id);

    private async Task SaveDraftAsync()
    {
        await _draftLock.WaitAsync();
        try
        {
            await PersistEditorDraftAsync(ReadEditorDraft(), _activeSavedDraft);
        }
        finally { _draftLock.Release(); }
    }

    private async Task PersistEditorDraftAsync(EditorDraft editor, SavedDraft? active, Guid? delete = null)
    {
        var changed = active is not null && !active.Editor.SameContent(editor)
            ? active with { Editor = editor, Updated = DateTimeOffset.UtcNow } : null;
        await _store.SaveEditorDraftAsync(editor, changed, delete);
        _activeSavedDraft = changed ?? active;
    }

    private async Task SaveNamedDraftAsync(string name, bool ready, bool copy = false)
    {
        await _draftLock.WaitAsync();
        try
        {
            var editor = ReadEditorDraft();
            var id = copy ? Guid.NewGuid() : editor.SavedId ?? Guid.NewGuid();
            editor = editor with { SavedId = id };
            var saved = new SavedDraft(name, ready, DateTimeOffset.UtcNow, editor, _activeSavedDraft?.ImportWarnings);
            await _store.SaveEditorDraftAsync(editor, saved);
            _activeSavedDraft = saved;
            UpdateActiveDraftLabel();
        }
        finally { _draftLock.Release(); }
    }

    private Task KeepCurrentDraftAsync()
    {
        var editor = ReadEditorDraft();
        return editor.SavedId is null && editor.HasContent
            ? SaveNamedDraftAsync(SavedDraft.DefaultName(editor.Draft), ready: false)
            : SaveDraftAsync();
    }

    private void UpdateActiveDraftLabel()
    {
        ActiveDraftLabel.Text = _activeSavedDraft is { } saved
            ? $"{saved.Name} · {(saved.Ready ? "Готов" : "В работе")}"
            : "Черновик сохраняется автоматически";
        ActiveDraftLabel.Visibility = _activeSavedDraft == null ? Visibility.Collapsed : Visibility.Visible;
        ActiveDraftLabel.ToolTip = ActiveDraftLabel.Text;
    }

    private void LoadDraftDestinations(EditorDraft editor)
    {
        TargetTelegram.IsChecked = editor.Platforms.Contains("telegram");
        TargetDiscord.IsChecked = editor.Platforms.Contains("discord");
        TargetBluesky.IsChecked = editor.Platforms.Contains("bluesky");
        _extraSelected = editor.Destinations.ToHashSet();
        RefreshDestinations();
    }

    private async Task SwitchEditorDraftAsync(EditorDraft editor, SavedDraft? active = null, Guid? delete = null)
    {
        _draftTimer.Stop();
        var configuredPlatforms = await ConfiguredTextPlatformsAsync();
        var destinationIds = _destinations.Select(destination => destination.Id).ToHashSet();
        editor = editor with { Destinations = editor.Destinations.Where(destinationIds.Contains).ToArray() };
        await _draftLock.WaitAsync();
        try
        {
            await PersistEditorDraftAsync(editor, active, delete);
            var wasLoaded = _loaded;
            _loaded = false;
            try
            {
                var draft = editor.Draft;
                TitleInput.Text = draft.Title;
                BodyInput.Text = draft.Text;
                _images.Clear(); _images.AddRange(draft.Images);
                _alts.Clear(); _alts.AddRange(Enumerable.Range(0, _images.Count).Select(draft.AltFor));
                LoadBooruImageTags(draft);
                LoadDraftRating(draft);
                LoadDraftDestinations(editor);
                LoadDraftTexts(draft, configuredPlatforms);
                TranslationNotice.Text = "";
                ClearImageReplacement();
                ClearAttachmentUndo();
                RefreshImages();
                UpdateBlueskyControls();
                UpdateActiveDraftLabel();
            }
            finally { _loaded = wasLoaded; }
        }
        finally { _draftLock.Release(); }
        if (TagsView.Visibility == Visibility.Visible) ShowEditorText(this, new());
        ApplyMode(); UpdatePreview(); SwitchView(ComposeView);
    }

    private async void SaveDraftClick(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!_loaded || _busy) return;
        _draftTimer.Stop();
        await SaveDraftAsync();
        StatusLabel.Text = "Черновик сохранён.";
    });

    private async Task ChangeEditorDraftAsync(EditorDraft editor, SavedDraft? active = null)
    {
        _draftTimer.Stop();
        await KeepCurrentDraftAsync();
        await SwitchEditorDraftAsync(editor, active);
    }

    private async void NewDraft(object sender, RoutedEventArgs e) => await RunOperation(async _ =>
    {
        if (!_loaded) return;
        MainContent.IsEnabled = false;
        await ChangeEditorDraftAsync(new(new Draft(), [], []));
        StatusLabel.Text = "Открыт новый черновик. Существующие черновики доступны в коллекции.";
    });

    private async void ShowDraftCollection(object sender, RoutedEventArgs e) => await RunOperation(async _ =>
    {
        if (!_loaded) return;
        MainContent.IsEnabled = false;
        _draftTimer.Stop();
        await SaveDraftAsync();
        var window = new DraftCollectionWindow(CurrentDraft, _activeSavedDraft, await _store.SavedDraftsAsync()) { Owner = this };
        if (window.ShowDialog() != true) return;
        switch (window.Action)
        {
            case DraftCollectionAction.Save:
            case DraftCollectionAction.Copy:
                await SaveNamedDraftAsync(window.DraftName, window.DraftReady, window.Action == DraftCollectionAction.Copy);
                StatusLabel.Text = "Черновик сохранён в коллекцию.";
                break;
            case DraftCollectionAction.Open when window.SelectedDraft is { } opening:
                await ChangeEditorDraftAsync(opening.Editor, opening);
                if (opening.ImportWarnings is { Length: > 0 } warnings)
                    MessageBox.Show(this, string.Join("\n\n", warnings), "Черновик из Python", MessageBoxButton.OK, MessageBoxImage.Information);
                var missing = opening.Editor.Draft.Images.Count(path => !File.Exists(path));
                var removed = opening.Editor.Destinations.Except(_extraSelected).Count();
                StatusLabel.Text = "Черновик открыт."
                    + (missing > 0 ? $" Отсутствует файлов: {missing}." : "")
                    + (removed > 0 ? $" Удалённых назначений: {removed}." : "");
                break;
            case DraftCollectionAction.Delete when window.SelectedDraft is { } deleting:
                if (deleting.Id == _activeSavedDraft?.Id)
                    await SwitchEditorDraftAsync(new(new Draft(), [], []), delete: deleting.Id);
                else
                    await _store.SaveEditorDraftAsync(ReadEditorDraft(), delete: deleting.Id);
                StatusLabel.Text = "Черновик удалён из коллекции.";
                break;
        }
    });
}
