using System.IO;
using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private void PlayVideoPreview(object sender, RoutedEventArgs e)
    {
        if (ImageList.SelectedItem is not ImageRow row || !Draft.IsVideo(row.Path) || !File.Exists(row.Path)) return;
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
        StatusLabel.Text = "Воспроизведение этого видео недоступно в Windows.";
    }

    private void CloseVideoPreview()
    {
        if (VideoPreview?.Source is null) return;
        VideoPreview.Close();
        VideoPreview.Source = null;
    }

    private async Task<(Draft Telegram, Draft Discord)> RunVideoPreviewSmokeAsync()
    {
        var before = CurrentDraft;
        await CommitImageDraftAsync(before, before with { ImagePath = null, AdditionalImagePaths = [], AltTexts = [], BooruImageTags = [], SiteTags = null }, -1);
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
        var video = CurrentDraft;
        var preview = PublicationPreview.Build(video, new());
        if (preview.Error is not null || !preview.Media.Contains("Видео MP4"))
            throw new InvalidOperationException("MP4 did not reach Telegram publication preview");
        var webm = Path.Combine(App.DataFolder, "discord-preview.webm");
        // One generated black VP9 frame in a WebM container.
        await File.WriteAllBytesAsync(webm, Convert.FromBase64String("""
            GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQJChYECGFOAZwEAAAAAAAHoEU2bdLpNu4tTq4QVSalmU6yBoU27i1OrhBZU
            rmtTrIHWTbuMU6uEElTDZ1OsggEjTbuMU6uEHFO7a1OsggHS7AEAAAAAAABZAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA
            AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmsCrXsYMPQkBNgIxM
            YXZmNjEuNy4xMDNXQYxMYXZmNjEuNy4xMDNEiYhAaQAAAAAAABZUrmvIrgEAAAAAAAA/14EBc8WIzyMeVS21z4OcgQAitZyDdW5k
            iIEAhoVWX1ZQOYOBASPjg4QL68IA4JCwgRC6gRCagQJVsIRVuYEBElTDZ0B/c3OfY8CAZ8iZRaOHRU5DT0RFUkSHjExhdmY2MS43
            LjEwM3Nz2mPAi2PFiM8jHlUttc+DZ8ilRaOHRU5DT0RFUkSHmExhdmM2MS4xOS4xMDEgbGlidnB4LXZwOWfIoUWjiERVUkFUSU9O
            RIeTMDA6MDA6MDAuMjAwMDAwMDAwAB9DtnWl54EAo6CBAACAgkmDQgAA8AD2ADgkHBhKAAAwYAAAEL///UiMABxTu2uRu4+zgQC3
            iveBAfGCAajwgQM=
            """));
        await ReplaceImageAtAsync(0, webm, CancellationToken.None);
        var discordVideo = CurrentDraft;
        if (discordVideo.Images.Single() != webm || VideoPreviewPanel.Visibility != Visibility.Visible || PreviewImage.Source is not null)
            throw new InvalidOperationException("WebM did not reach the WPF video preview");
        var discordPreview = PublicationPreview.Build(discordVideo, new(Platform: "discord"));
        if (discordPreview.Error is not null || !discordPreview.Media.Contains("Видео WebM"))
            throw new InvalidOperationException("WebM did not reach Discord publication preview");
        await CommitImageDraftAsync(discordVideo, before, 0);
        return (video, discordVideo);
    }
}
