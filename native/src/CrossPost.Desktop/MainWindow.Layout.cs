using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CrossPost.Core;

namespace CrossPost.Desktop;
public partial class MainWindow
{
    private readonly Dictionary<string,(DateTime Modified,long Length,BitmapSource Bitmap)> _thumbnails = new(StringComparer.OrdinalIgnoreCase);
    private void InitializePythonLayout()
    {
        PreviewKeyDown += PasteMedia;
        Gallery.Selected += SelectTagFile;
        Gallery.ExpandRequested += () => ExpandGallery(this, new());
        MainContent.SizeChanged += (_,_) => UpdateResponsiveLayout();
        SizeChanged += (_,_) => UpdateResponsiveLayout();
        TextCard.SizeChanged += (_,_) => UpdateResponsiveLayout();
        ComposeColumns.SizeChanged += (_, e) =>
        {
            var scale = Math.Max(1, _prefs.Font / 100d);
            BodyInput.Height = EnglishBodyInput.Height = Math.Clamp(e.NewSize.Height * .16, 78 * scale, 122 * scale);
        };
        SelectSettingsCategory("general"); UpdateResponsiveLayout(); RefreshWorkerBadge();
    }
    // Two 212 px fields, a 24 px gap and 42 px of card borders and padding.
    private const double BilingualMinWidth = 490;
    private void UpdateResponsiveLayout()
    {
        if (MainContent is null || TextCard is null) return;
        var width=MainContent.ActualWidth;
        var sidebar = Math.Clamp(width * .28, 280, 360);
        var scale = Math.Max(1, _prefs.Font / 100d);
        SettingsRail.Width = (width / scale < 950 ? 192 : 230) * scale;
        TaggerBadge.Visibility = !Feature("tagger") || width < 890 ? Visibility.Collapsed : Visibility.Visible;
        FitColumns(width, sidebar); HistoryDetailsColumn.Width = new(sidebar);
        var both = SelectedTextLanguage == "both";
        var stacked = both && TextCard.ActualWidth < BilingualMinWidth * scale;
        RussianEditor.Visibility = Visible(SelectedTextLanguage != "en");
        EnglishEditor.Visibility = Visible(SelectedTextLanguage != "ru");
        EnglishHeading.Visibility = RussianHeading.Visibility = Visible(both);
        EnglishColumn.Width = both && !stacked ? new(1, GridUnitType.Star) : new(0);
        BilingualGap.Width = new(both && !stacked ? 24 : 0);
        Grid.SetRow(EnglishEditor, stacked ? 1 : 0);
        Grid.SetColumn(EnglishEditor, both && !stacked ? 2 : 0);
        EnglishEditor.Margin = new(0, stacked ? 12 : 0, 0, 0);
    }
    private void ShowTextSettings(object sender,RoutedEventArgs e)
    => OpenSettingsSection(SettingsTextsNav, e);
    private void RefreshWorkerBadge()
    {
        if (WorkerTopText is null) return;
        var running = WorkerProcess.IsRunning;
        WorkerTopText.Text = running ? "Фоновая отправка" : "Отправка по требованию";
        WorkerTopLamp.Fill = (Brush)FindResource(running ? "GoodBrush" : "MutedBrush");
        WorkerTopButton.ToolTip = running ? "Очередь работает после закрытия окна. Нажмите, чтобы открыть её." : "Открыть очередь и управление фоновым процессом";
    }
    private void UpdateDestinationRows()
    {
        UpdateRecipientCards();
        var draft = CurrentDraft;
        var candidates = SelectedDestinationCandidates().ToArray();
        var recipients = candidates.Where(c => c.Matches(draft)).ToArray();
        DestinationLabel.Text = recipients.Length == 0 ? "Выберите получателей поста." :
            string.Join("  ·  ", recipients.Select(c => PublishLimits.Name(c.Options.Platform)).Distinct());
        var excluded = candidates.Length - recipients.Length;
        SelectedDestinationCount.Text = recipients.Length == 0 ? "Нет получателей" : $"Получатели · {recipients.Length}";
        if (excluded > 0) SelectedDestinationCount.Text += $"  ·  Пропусков {excluded}";
        RecipientShortcut.ToolTip = excluded > 0
            ? "Часть отмеченных получателей отключена или не подходит по рейтингу. Проверьте пост перед отправкой."
            : "Перейти к выбору получателей";
        SyncStudioTargets();
        ModeLabel.Text = CurrentPlatformLabel + " • " + (recipients.Length == 0 ? "получатели не выбраны" :
            recipients.All(c => c.Options.Demo) ? "тестовая отправка" : "реальная отправка");
    }
    private BitmapSource? ThumbnailFor(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || Draft.IsVideo(path)) return null;
            if (_thumbnails.TryGetValue(path,out var cached) && cached.Modified==file.LastWriteTimeUtc && cached.Length==file.Length) return cached.Bitmap;
            var image = new BitmapImage(); image.BeginInit(); image.CacheOption=BitmapCacheOption.OnLoad;
            image.DecodePixelWidth=256; image.UriSource=new Uri(file.FullName); image.EndInit(); image.Freeze();
            if (_thumbnails.Count >= 256) _thumbnails.Remove(_thumbnails.Keys.First());
            _thumbnails[path]=(file.LastWriteTimeUtc,file.Length,image); return image;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or FileFormatException) { return null; }
    }
    private void ImageFilesDragOver(object sender,DragEventArgs e)
    {
        e.Effects = !_busy && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: >0 } paths
            && paths.All(Draft.IsEditorMedia) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled=true;
    }
    private async void ImageFilesDrop(object sender,DragEventArgs e)
    {
        e.Handled=true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) await RunOperation(ct => AddImagePathsAsync(paths, ct));
    }
    private async Task AddImagePathsAsync(string[] additions, CancellationToken ct = default)
    {
        var before = CurrentDraft;
        var paths = await AttachmentDuplicates.NewFilesAsync(before.Images, additions, ct);
        var skipped = additions.Length - paths.Length;
        if (paths.Length > 0)
        {
            var candidate = before.AppendImages(paths);
            ValidateEditorMedia(candidate);
            ct.ThrowIfCancellationRequested();
            await CommitImageDraftAsync(before, candidate, candidate.Images.Length - 1);
        }
        if (skipped > 0) StatusLabel.Text = $"Добавлено файлов: {paths.Length}. Пропущено дубликатов: {skipped}.";
    }
}
