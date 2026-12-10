using System.IO;
using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private void PlayVideoPreview(object sender, RoutedEventArgs e)
    {
        if (ImageList.SelectedItem is not ImageRow row || !Draft.IsMp4(row.Path) || !File.Exists(row.Path)) return;
        VideoPreview.Source = new Uri(Path.GetFullPath(row.Path));
        VideoPreview.Play();
    }

    private void StopVideoPreview(object sender, RoutedEventArgs e) => CloseVideoPreview();

    private void CollapseMediaPreview(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.Source, MediaPreviewExpander)) CloseVideoPreview();
    }

    private void VideoPreviewVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) CloseVideoPreview();
    }

    private void VideoPreviewFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (VideoPreview.Source is null) return;
        CloseVideoPreview();
        StatusLabel.Text = "Windows не смог воспроизвести выбранный MP4.";
    }

    private void CloseVideoPreview()
    {
        if (VideoPreview?.Source is null) return;
        VideoPreview.Close();
        VideoPreview.Source = null;
    }

    private async Task RunVideoPreviewSmokeAsync()
    {
        var before = CurrentDraft;
        await CommitImageDraftAsync(before, before with { ImagePath = null, AdditionalImagePaths = [], AltTexts = [], BooruImageTags = [] }, -1);
        var clip = Path.Combine(App.DataFolder, "telegram-preview.mp4");
        // One generated black H.264 frame in a local MP4 container.
        await File.WriteAllBytesAsync(clip, Convert.FromBase64String("""
            AAAAIGZ0eXBpc29tAAACAGlzb21pc28yYXZjMW1wNDEAAAMUbW9vdgAAAGxtdmhkAAAAAAAAAAAAAAAAAAAD6AAAAMgAAQAAAQAA
            AAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAA
            Aj90cmFrAAAAXHRraGQAAAADAAAAAAAAAAAAAAABAAAAAAAAAMgAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAA
            AAAAAAAAAAAAAABAAAAAABAAAAAQAAAAAAAkZWR0cwAAABxlbHN0AAAAAAAAAAEAAADIAAAAAAABAAAAAAG3bWRpYQAAACBtZGhk
            AAAAAAAAAAAAAAAAAAAoAAAACABVxAAAAAAALWhkbHIAAAAAAAAAAHZpZGUAAAAAAAAAAAAAAABWaWRlb0hhbmRsZXIAAAABYm1p
            bmYAAAAUdm1oZAAAAAEAAAAAAAAAAAAAACRkaW5mAAAAHGRyZWYAAAAAAAAAAQAAAAx1cmwgAAAAAQAAASJzdGJsAAAAvnN0c2QA
            AAAAAAAAAQAAAK5hdmMxAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAABAAEABIAAAASAAAAAAAAAABFUxhdmM2MS4xOS4xMDEgbGli
            eDI2NAAAAAAAAAAAAAAAGP//AAAANGF2Y0MBZAAK/+EAF2dkAAqs2V7ARAAAAwAEAAADACg8SJZYAQAGaOvjyyLA/fj4AAAAABBw
            YXNwAAAAAQAAAAEAAAAUYnRydAAAAAAAAAL4AAAAAAAAABhzdHRzAAAAAAAAAAEAAAABAAAIAAAAABxzdHNjAAAAAAAAAAEAAAAB
            AAAAAQAAAAEAAAAUc3RzegAAAAAAAAATAAAAAQAAABRzdGNvAAAAAAAAAAEAAANEAAAAYXVkdGEAAABZbWV0YQAAAAAAAAAhaGRs
            cgAAAAAAAAAAbWRpcmFwcGwAAAAAAAAAAAAAAAAsaWxzdAAAACSpdG9vAAAAHGRhdGEAAAABAAAAAExhdmY2MS43LjEwMwAAAAhm
            cmVlAAAAG21kYXQAAAAPZYiEAD///vdonwKbXmG5
            """));
        await AddImagePathsAsync([clip]);
        if (CurrentDraft.Images.Single() != clip || VideoPreviewPanel.Visibility != Visibility.Visible || PreviewImage.Source is not null)
            throw new InvalidOperationException("MP4 did not reach the WPF video preview");
        var preview = PublicationPreview.Build(CurrentDraft, new());
        if (preview.Error is not null || !preview.Media.Contains("Видео MP4"))
            throw new InvalidOperationException("MP4 did not reach Telegram publication preview");
        var queued = await new QueuePlanner(_store).AddAsync(CurrentDraft, new(), "demo", DateTimeOffset.UtcNow.AddSeconds(25));
        await _store.SaveDocumentAsync("telegram-video-smoke-id", queued.Id);
        await CommitImageDraftAsync(CurrentDraft, before, 0);
    }
}
