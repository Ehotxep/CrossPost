using System.IO;
using System.Windows;
using CrossPost.Core;
using Microsoft.Win32;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async void PrepareVideo(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var draft = CurrentDraft;
        var current = draft.Images.FirstOrDefault(path => Draft.IsVideo(path) || Draft.IsGif(path));
        if (draft.Images.Length > 1 || draft.Images.Length == 1 && current is null)
            throw new InvalidOperationException("Для подготовки видео оставьте в черновике одно видео или GIF либо уберите вложения.");
        if (current is null)
        {
            var picker = new OpenFileDialog { Filter = "Видео и GIF|*.mp4;*.webm;*.mov;*.gif;*.mkv;*.avi" };
            if (picker.ShowDialog(this) != true) return;
            current = picker.FileName;
        }
        var platforms = SelectedTargets().Select(target => target.Options.Platform).Distinct().ToArray();
        if (platforms.Length == 0) platforms = [CurrentOptions.Platform];
        if (platforms.Any(platform => !Draft.SupportsVideo(platform, "video.mp4")))
            throw new InvalidOperationException("Снимите отметку с назначений, которые пока не принимают видео.");
        CloseVideoPreview();
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Подготавливаю копию MP4…";
        var folder = Path.Combine(App.DataFolder, "prepared-video", Guid.NewGuid().ToString("N"));
        var output = await LocalMediaTool.PrepareVideoAsync(current, folder, platforms, ct);
        ct.ThrowIfCancellationRequested();
        var updated = draft.Images.Length > 0 ? draft.ReplaceImage(0, output, draft.AltFor(0), draft.BooruTagsFor(0)) : draft.AppendImages([output]);
        await CommitImageDraftAsync(draft, updated, 0);
        if (draft.Images.Length > 0) RememberAttachmentUndo(draft, updated, "Вернуть исходный файл");
        StatusLabel.Text = $"Копия MP4 добавлена в черновик. Размер: {new FileInfo(output).Length:N0} байт.";
    });
}
