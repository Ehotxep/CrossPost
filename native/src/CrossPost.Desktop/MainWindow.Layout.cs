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
        SizeChanged += (_,_) => UpdateResponsiveLayout();
        TextCard.SizeChanged += (_,_) => UpdateResponsiveLayout();
        SelectSettingsCategory("general"); UpdateResponsiveLayout(); RefreshWorkerBadge();
    }
    // Two 272 px fields, a 24 px gap and 42 px of card borders and padding.
    private const double BilingualMinWidth = 610;
    private void UpdateResponsiveLayout()
    {
        if (MainContent is null || TextCard is null) return;
        var width=MainContent.ActualWidth;
        var sidebar = Math.Clamp(width * .28, 280, 360);
        SettingsRail.Width = width < 950 ? 192 : 230;
        TaggerBadge.Visibility = width < 890 ? Visibility.Collapsed : Visibility.Visible;
        PublicationColumn.Width = new(_studio ? Math.Clamp(width * .45, 337, 560) : sidebar); HistoryDetailsColumn.Width = new(sidebar);
        var narrow = TextCard.ActualWidth > 0 && TextCard.ActualWidth < BilingualMinWidth;
        var bilingual = SelectedTextLanguage != "ru" || _platformTexts.Values.Any(t => !t.Enabled && t.Language is "en" or "both")
            || EnglishTitleInput.Text.Length > 0 || EnglishBodyInput.Text.Length > 0;
        EnglishEditor.Visibility = RussianHeading.Visibility = bilingual ? Visibility.Visible : Visibility.Collapsed;
        EnglishColumn.Width = narrow || !bilingual ? new(0) : new(1,GridUnitType.Star);
        BilingualGap.Width = new(narrow || !bilingual ? 0 : 24);
        Grid.SetRow(EnglishEditor,narrow ? 1 : 0); Grid.SetColumn(EnglishEditor,narrow ? 0 : 2);
        Grid.SetColumnSpan(EnglishEditor,narrow ? 3 : 1); EnglishEditor.Margin = new(0,narrow ? 14 : 0,0,0);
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
        var rows = new[] { (TargetTelegram,TargetTelegramInfo,_options), (TargetDiscord,TargetDiscordInfo,_discord.PublishOptions), (TargetBluesky,TargetBlueskyInfo,_bluesky.PublishOptions) };
        var count = rows.Count(row=>row.Item1.IsChecked==true && DestinationRouting.Accepts(row.Item3.RatingRule, SelectedBlueskyLabel))
            + DestinationRouting.Select(_destinations, _extraSelected, SelectedBlueskyLabel).Length;
        var selected = rows.Count(row=>row.Item1.IsChecked==true) + _extraSelected.Count;
        SelectedDestinationCount.Text = _studio ? $"({count})" : count==0 ? "Не выбраны" : $"{count} " + (count % 100 is >= 11 and <= 14 ? "мест" : (count % 10) switch { 1 => "место", 2 or 3 or 4 => "места", _ => "мест" });
        foreach (var (_,label,options) in rows)
        {
            var destination = options.Demo ? "ДЕМО" : options.Chat.Length>0 ? options.Chat : "Не настроено";
            var language = CurrentDraft.LanguageFor(options.Platform);
            var compactLanguage = language switch { "both" => "RU+EN", "ru" => "RU", _ => "EN" };
            label.Text = destination+" · "+(_studio || language == "both" ? compactLanguage : Draft.LanguageName(language))
                + (DestinationRouting.Accepts(options.RatingRule, SelectedBlueskyLabel) ? "" : " · не подходит рейтингу");
            label.ToolTip = label.Text;
        }
        TargetSummary.Text = count==0 ? "Выберите, куда отправить пост." : "У каждого назначения будет свой результат в истории.";
        if (selected > count) TargetSummary.Text += $" Исключено по рейтингу или отключено: {selected-count}.";
        var modes = rows.Where(r => r.Item1.IsChecked == true && DestinationRouting.Accepts(r.Item3.RatingRule, SelectedBlueskyLabel)).Select(r => r.Item3.Demo)
            .Concat(DestinationRouting.Select(_destinations, _extraSelected, SelectedBlueskyLabel).Select(t => t.Options.Demo)).ToArray();
        StudioMode.Text = modes.Length == 0 ? "Нет получателей" : modes.All(d => d) ? "ДЕМО" :
            modes.All(d => !d) ? "Реальная отправка" : "Реальные + ДЕМО";
        StudioMode.Foreground = modes.Any(d => !d) ? Brushes.Orange : (Brush)FindResource("MutedBrush");
        StudioMode.ToolTip = TargetSummary.Text;
        SyncStudioTargets();
        ModeLabel.Text = CurrentPlatformLabel + " • " + (modes.Length == 0 ? "назначения не выбраны" : modes.All(d => d) ? "выбранные назначения: ДЕМО" : modes.All(d => !d) ? "реальная отправка" : "есть реальные отправки и ДЕМО");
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
            // File selection validates media independently of an unfinished translation.
            ValidateImages(candidate with { Title = "", Text = "", EnglishTitle = "", EnglishText = "", Language = "ru", PlatformTexts = null },
                allowPreparation: CurrentOptions.Platform == "bluesky");
            ct.ThrowIfCancellationRequested();
            await CommitImageDraftAsync(before, candidate, candidate.Images.Length - 1);
        }
        if (skipped > 0) StatusLabel.Text = $"Добавлено файлов: {paths.Length}. Пропущено дубликатов: {skipped}.";
    }
}
