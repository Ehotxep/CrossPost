using System.IO;
using System.Windows;
using CrossPost.Core;
using Microsoft.Win32;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private const string EditorMediaFilter = "Медиа|*.jpg;*.jpeg;*.png;*.gif;*.mp4;*.webm";
    private sealed record ImageReplacement(string OldPath, string NewPath, string OldAlt, string OldTags, Draft Original);
    private ImageReplacement? _lastImageReplacement;

    private async void ReplaceImage(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var index = ImageList.SelectedIndex;
        if (index < 0) return;
        CloseVideoPreview();
        var picker = new OpenFileDialog { Title = "Заменить выбранное вложение", Filter = EditorMediaFilter };
        if (picker.ShowDialog(this) != true) return;
        MainContent.IsEnabled = false;
        await ReplaceImageAtAsync(index, picker.FileName, ct);
    });

    private async Task ReplaceImageAtAsync(int index, string path, CancellationToken ct)
    {
        var draft = CurrentDraft;
        var oldPath = draft.Images[index];
        if (StringComparer.OrdinalIgnoreCase.Equals(oldPath, path)) return;
        var updated = draft.ReplaceImage(index, path);
        var media = updated.Images.Any(Draft.IsVideo)
            ? new Draft(ImagePath: updated.ImagePath, AdditionalImagePaths: updated.AdditionalImagePaths)
            : new Draft(ImagePath: path);
        ValidateImages(media, allowPreparation: CurrentOptions.Platform == "bluesky");
        await draft.CheckReplacementContentAsync(index, path, ct);
        ct.ThrowIfCancellationRequested();
        await CommitImageDraftAsync(draft, updated, index);
        _lastImageReplacement = new(oldPath, path, draft.AltFor(index), draft.BooruTagsFor(index), draft);
        UndoImageReplacementButton.Visibility = Visibility.Visible;
        StatusLabel.Text = "Изображение заменено.";
    }

    private async void UndoImageReplacement(object sender, RoutedEventArgs e) => await RunOperation(async _ =>
    {
        if (_lastImageReplacement is not { } last) return;
        var index = _images.IndexOf(last.NewPath);
        if (index < 0) { ClearImageReplacement(); return; }
        if (!File.Exists(last.OldPath)) throw new InvalidOperationException("Предыдущее изображение недоступно по исходному пути.");
        MainContent.IsEnabled = false;
        var draft = CurrentDraft;
        await CommitImageDraftAsync(draft, draft.ReplaceImage(index, last.OldPath, last.OldAlt, last.OldTags).ReattachTags(draft, last.Original), index);
        ClearImageReplacement();
        StatusLabel.Text = "Предыдущее изображение возвращено.";
    });

    private async Task CommitImageDraftAsync(Draft before, Draft draft, int index)
    {
        await _draftLock.WaitAsync();
        try
        {
            var editor = ReadEditorDraft();
            if (!editor.Draft.SameTags(before) || !editor.Draft.Images.SequenceEqual(before.Images, StringComparer.OrdinalIgnoreCase)
                || !Enumerable.Range(0, before.Images.Length).All(position => editor.Draft.AltFor(position) == before.AltFor(position) &&
                    editor.Draft.BooruTagsFor(position) == before.BooruTagsFor(position)))
                throw new InvalidOperationException("Вложения изменились. Повторите действие.");
            var updated = editor.Draft with { ImagePath = draft.ImagePath, AdditionalImagePaths = draft.AdditionalImagePaths, AltTexts = draft.AltTexts, BooruImageTags = draft.BooruImageTags, SiteTags = draft.SiteTags };
            await PersistEditorDraftAsync(editor with { Draft = updated }, _activeSavedDraft);
            _images.Clear(); _images.AddRange(draft.Images);
            _alts.Clear(); _alts.AddRange(draft.AltTexts!);
            LoadBooruImageTags(draft);
            RefreshImages(index);
            if (ImageList.SelectedItem is { } selected) ImageList.ScrollIntoView(selected);
            UpdatePreview();
        }
        finally { _draftLock.Release(); }
    }

    private void ClearImageReplacement()
    {
        _lastImageReplacement = null;
        UndoImageReplacementButton.Visibility = Visibility.Collapsed;
    }
}
