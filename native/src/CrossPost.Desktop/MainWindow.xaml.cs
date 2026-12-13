using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CrossPost.Core;
using Microsoft.Win32;

namespace CrossPost.Desktop;

public record HistoryRow(Publication Record)
{
    public string CreatedText => Record.Created.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string Title => Record.EditText.Split('\n')[0] is { Length: > 0 } title ? title : "Изображение";
    public string Mode => (Record.Demo ? "ДЕМО • " : "") + PublishLimits.Name(Record.Platform)
        + (Record.Options?.DestinationName is { Length: > 0 } name ? " • " + name : "")
        + (Record.Options?.TelegramTopicId is { } topic ? $" • тема {topic}" : "");
    public bool QueueOnly => Record.Delivery.Kind.StartsWith("queue-", StringComparison.Ordinal);
    public string Status => Record.Delivery.Kind switch
    {
        "queue-Paused" => "Приостановлено",
        "queue-Cancelled" => "Отменено",
        _ => DeliveryStatus
    };
    private string DeliveryStatus => Record.Delivery.State switch
    {
        DeliveryState.Sent => "Отправлено", DeliveryState.Refused => "Не отправлено",
        DeliveryState.Partial => "Отправлено частично", DeliveryState.Unknown => "Результат неизвестен", _ => "Отправляется"
    };
}
public sealed class ImageRow(string path, BitmapSource? thumbnail = null) : INotifyPropertyChanged
{
    public string Path { get; } = path;
    public BitmapSource? Thumbnail { get; } = thumbnail;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string? Progress { get; private set; }

    public void SetProgress(string? value)
    {
        if (Progress == value) return;
        Progress = value;
        PropertyChanged?.Invoke(this, new(nameof(Progress)));
    }

    public string Label => System.IO.Path.GetFileName(Path);
}
public partial class MainWindow : Window
{
    private readonly Store _store = new(App.DataFolder);
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(90) };
    private readonly DispatcherTimer _draftTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private AppOptions _options = new();
    private readonly List<string> _images = [];
    private bool _loaded, _busy, _closing, _closeAuthorized;
    private CancellationTokenSource? _operation;
    private Publication? _selected;
    public ObservableCollection<HistoryRow> History { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_,_) => NativeWindowTheme.Apply(this);
        DataContext = this;
        Title = "CrossPost";
        SwitchView(ComposeView);
        InitializeQueueUi();
        InitializePythonLayout();
        var queueTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        queueTimer.Tick += async (_, _) =>
        {
            if (!_loaded) return;
            await Guard(async () =>
            {
                RefreshWorkerBadge();
                if (QueueView.IsVisible) await LoadQueueAsync();
                if (SettingsJournalPanel.IsVisible && JournalList.Items.OfType<HistoryRow>()
                    .Any(row => row.Record.Delivery.State == DeliveryState.Sending))
                    await LoadPublicationJournalAsync(_journalOffset);
            });
        };
        queueTimer.Start();
        Closed += (_, _) => { queueTimer.Stop(); _http.Dispose(); };
        _draftTimer.Tick += async (_, _) => { _draftTimer.Stop(); await Guard(SaveDraftAsync); };
        Loaded += async (_, _) =>
        {
            if (!App.SmokeTest)
            {
                try { await InitializeAsync(); await InitializeUpdatesAsync(); }
                catch (Exception error)
                {
                    StatusLabel.Text = error.Message;
                    if (App.UpdateLaunch) Application.Current.Shutdown(1);
                }
                return;
            }
            var exit = 0;
            try
            {
                App.TraceSmoke("initialize");
                await InitializeAsync();
                App.TraceSmoke("appearance and contrast");
                await RunAppearanceSmokeAsync();
                App.TraceSmoke("send route transitions");
                await RunSendRouteSmokeAsync();
                App.TraceSmoke("telegram demo");
                await RunSmokeChecksAsync();
                await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
                App.TraceSmoke("window ready");
                await File.WriteAllTextAsync(Path.Combine(App.DataFolder, "smoke-ready.txt"), "WPF initialized; demo album, reordering, persistence and editing checked");
            }
            catch (Exception error)
            {
                exit = 1;
                await File.AppendAllTextAsync(Path.Combine(App.DataFolder, "error.log"), error + Environment.NewLine);
            }
            if (exit == 0)
            {
                // Exercise the real close handler with edits that the debounce timer has not saved.
                EnglishTitleInput.Text = "Unsaved English title at close";
                EnglishBodyInput.Text = "Final edits must survive one close request";
                File.WriteAllText(Path.Combine(App.DataFolder,"close-smoke-expected.json"),System.Text.Json.JsonSerializer.Serialize(CurrentDraft));
                Closed += (_,_) => File.WriteAllText(Path.Combine(App.DataFolder,"close-smoke-ready.txt"),"Closed after one external Close call");
                App.TraceSmoke("single close request with pending draft edits");
                Close();
                return;
            }
            Closing -= OnClosing;
            Application.Current.Shutdown(exit);
        };
        Closing += OnClosing;
    }
    private Draft CurrentDraft => new(TitleInput.Text, BodyInput.Text, _images.FirstOrDefault(), _images.Skip(1).ToArray(), _alts.ToArray(), SelectedBlueskyLabel, EnglishTitleInput.Text, EnglishBodyInput.Text, SelectedTextLanguage, new(_platformTexts), AddSignature.IsChecked == true, new(_publicationSignatures),
        Hashtags: ManualHashtags.IsChecked == true ? DraftHashtags.Text : null, HashtagSettings: _hashtagSettings, BooruImageTags: _booruImageTags.ToArray()) { SiteTags = _siteTags };
    private async Task RunSmokeChecksAsync()
    {
        // Executed only with --smoke-test and an explicitly isolated data directory.
        var paths = new[] { Path.Combine(App.DataFolder, "first.png"), Path.Combine(App.DataFolder, "second.png") };
        foreach (var (path, index) in paths.Select((path, index) => (path, index)))
        {
            var pixels = new byte[16];
            pixels[6] = (byte)(index * 255);
            pixels[7] = 255;
            var bitmap = BitmapSource.Create(2, 2, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 8);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path); encoder.Save(stream);
        }
        App.TraceSmoke("packaged JTP decoder and inference providers");
        using (var image = SkiaSharp.SKBitmap.Decode(paths[0]))
        {
            var providers = Microsoft.ML.OnnxRuntime.OrtEnv.Instance().GetAvailableProviders();
            if (image is not { Width: 2, Height: 2 } || !providers.Contains("CPUExecutionProvider") ||
                !providers.Contains("DmlExecutionProvider", StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("JTP runtime missing in the Windows package");
        }
        TitleInput.Text = "Демо-альбом"; BodyInput.Text = "Проверка окна без публикации";
        _images.Clear(); _alts.Clear(); await AddImagePathsAsync(paths); ImageList.SelectedIndex=0;
        if (ImageList.Items.Cast<ImageRow>().Any(row=>row.Thumbnail is null)) throw new InvalidOperationException("Media gallery thumbnails failed");
        ValidateImages(CurrentDraft);
        _alts[0] = "First image ALT";
        _alts[1] = "Second image ALT";
        await MoveImageToAsync(0, AttachmentOrder.Destination(0, 1, after: true));
        if (CurrentDraft.Images[0] != paths[1] || CurrentDraft.AltFor(0) != "Second image ALT"
            || CurrentDraft.AltFor(1) != "First image ALT" || PreviewImage.Source is null)
            throw new InvalidOperationException("WPF album ordering or preview failed");
        var restored = await _store.ReadDocumentAsync<Draft>("draft");
        if (restored is null || !restored.SameContent(CurrentDraft))
            throw new InvalidOperationException("WPF draft persistence failed");
        var (telegramVideo, discordVideo) = await RunVideoPreviewSmokeAsync();
        var workflow = new Workflow(_store);
        var sent = await workflow.SendAsync(new DemoTelegram(), "demo", new(), CurrentDraft, CancellationToken.None);
        await LoadHistoryAsync(); HistoryList.SelectedItem = History.Single(row => row.Record.Id == sent.Id);
        if (!EditButton.IsEnabled || _selected?.Delivery.AllMediaMessageIds.Length != 2)
            throw new InvalidOperationException("WPF album history selection failed");
        var edited = await workflow.EditAsync(new DemoTelegram(), sent, "Изменённая подпись", CancellationToken.None);
        if (!edited.Result.Confirmed) throw new InvalidOperationException("WPF demo edit failed");
        App.TraceSmoke("history filters and opening a hidden result");
        SwitchView(HistoryView);
        HistoryQuery.Text = "Изменённая подпись";
        ApplyHistoryFilters();
        await LoadHistoryAsync();
        if (HistoryList.Items.Cast<HistoryRow>().Single().Record.Id != sent.Id)
            throw new InvalidOperationException("History did not filter the edited publication");
        HistoryQuery.Text = "no matching publication";
        ApplyHistoryFilters();
        if (HistoryList.Items.Count != 0 || !await OpenHistoryRecordAsync(sent.Id) || _selected?.Id != sent.Id || HistoryQuery.Text.Length != 0)
            throw new InvalidOperationException("Opening an existing publication did not clear the filter hiding it");
        var replacement = Path.Combine(App.DataFolder, "history-replacement.png");
        File.Copy(paths[0], replacement);
        var mediaEdit = await workflow.ReplaceMediaAsync(new DemoTelegram(), _selected, 1, replacement, CancellationToken.None);
        await LoadHistoryAsync();
        if (!mediaEdit.Confirmed || !ReplacePublishedButton.IsEnabled || _selected?.Draft.Images[1] == paths[0] ||
            Path.GetFileName(_selected?.Draft.Images[1]) != "history-replacement.png" || _selected?.EditText != "Изменённая подпись")
            throw new InvalidOperationException("WPF could not save and display a confirmed media replacement");
        App.TraceSmoke("draft collection and editor switching");
        await RunDraftCollectionSmokeAsync();
        SwitchView(HistoryView); UpdateLayout(); SwitchView(SettingsView); UpdateLayout(); SwitchView(QueueView); UpdateLayout(); SwitchView(ComposeView);
        App.TraceSmoke("publication journal");
        SwitchView(SettingsView); SelectSettingsCategory("journal");
        await LoadPublicationJournalAsync(0);
        if (!SettingsJournalPanel.IsVisible || JournalList.Items.Cast<HistoryRow>().All(row => row.Record.Id != sent.Id))
            throw new InvalidOperationException("Publication journal is missing the finished demo post");
        SwitchView(ComposeView); SelectSettingsCategory("general");
        App.TraceSmoke("Python profile migration and DPAPI recovery");
        await RunMigrationSmokeAsync();
        App.TraceSmoke("multiple destinations and rating rules");
        await RunDestinationsSmokeAsync();
        App.TraceSmoke("discord scenario");
        await RunDiscordSmokeAsync();
        App.TraceSmoke("bluesky media and queue scenario");
        await RunBlueskySmokeAsync();
        App.TraceSmoke("library scenario");
        await RunLibrarySmokeAsync();
        App.TraceSmoke("Python design reference and calendar interactions");
        await RunPythonDesignSmokeAsync();
        await CapturePopulatedViewsAsync();
        App.TraceSmoke("translation settings and editor persistence");
        await RunTranslationSmokeAsync();
        App.TraceSmoke("bilingual and custom text controls");
        await RunTextSmokeAsync();
        App.TraceSmoke("schedule linked batch after window exit");
        TargetTelegram.IsChecked = TargetDiscord.IsChecked = TargetBluesky.IsChecked = true;
        await EnqueueTargetsAsync(DateTimeOffset.UtcNow.AddSeconds(20), false);
        var batchWorkId = SelectedJob?.WorkId ?? throw new InvalidOperationException("Linked smoke batch was not selected");
        var batch = (await _store.QueueAsync()).Where(job => job.WorkId == batchWorkId).Select(job => job.Id).ToArray();
        if (batch.Length != 3) throw new InvalidOperationException("Linked smoke batch did not contain three destinations");
        await _store.SaveDocumentAsync("batch-worker-smoke-ids", batch);
        TargetDiscord.IsChecked = TargetBluesky.IsChecked = false;
        await RestoreTextSmokeAsync();
        App.TraceSmoke("schedule Telegram after window exit");
        var planner = new QueuePlanner(_store);
        var due = DateTimeOffset.UtcNow.AddSeconds(20);
        var queued = await planner.AddAsync(CurrentDraft, new(), "demo", due);
        await _store.SaveDocumentAsync("worker-smoke-id", queued.Id);
        var telegramVideoJob = await planner.AddAsync(telegramVideo, new(), "demo", due);
        await _store.SaveDocumentAsync("telegram-video-smoke-id", telegramVideoJob.Id);
        var discordVideoJob = await planner.AddAsync(discordVideo, new(Platform: "discord"), "demo", due);
        await _store.SaveDocumentAsync("discord-video-smoke-id", discordVideoJob.Id);
        App.TraceSmoke("schedule Booru video after window exit");
        var booruTargets = _destinations.Where(profile => BooruClient.Supports(profile.Options.Platform))
            .Select(profile => new PublishTarget(profile.Options, "demo")).ToArray();
        var booruVideo = discordVideo with { BooruImageTags = ["video_tag"] };
        if (booruTargets.Length != 3 || booruTargets.Any(target => PublicationPreview.Build(booruVideo, target.Options) is not { Error: null }))
            throw new InvalidOperationException("WebM was not offered for all three Booru destinations");
        var booruVideoJobs = await planner.AddBatchAsync(booruVideo, booruTargets, due);
        await _store.SaveDocumentAsync("booru-video-smoke-ids", booruVideoJobs.Select(job => job.Id).ToArray());
        var vk = _destinations.Single(profile => profile.Options.Platform == "vk");
        var otherVideo = telegramVideo with { AltTexts = ["Video ALT"] };
        var otherVideoJobs = await planner.AddBatchAsync(otherVideo,
            [new(new(Chat: DemoBluesky.Did, Platform: "bluesky"), "demo"), new(vk.Options, "demo")], due);
        await _store.SaveDocumentAsync("bluesky-vk-video-smoke-ids", otherVideoJobs.Select(job => job.Id).ToArray());
        await RunBrowserDestinationSmokeAsync(paths[0]);
        WorkerProcess.Start();
        for (var attempt = 0; attempt < 100 && !WorkerProcess.IsRunning; attempt++) await Task.Delay(100);
        if (!WorkerProcess.IsRunning) throw new InvalidOperationException("Background worker failed to start");
        _draftTimer.Stop();
    }
    private async Task InitializeAsync()
    {
        await _store.InitializeAsync();
        MigrationSettingsCommit.CleanTemporaryDatabases();
        await MigrationSettingsCommit.RecoverAsync(_store);
        _options = await _store.ReadDocumentAsync<AppOptions>("options") ?? new();
        if (App.SmokeTest) _options = _options with { Demo = true };
        var editor = await _store.ReadEditorDraftAsync();
        var draft = editor.Draft;
        TitleInput.Text = draft.Title; BodyInput.Text = draft.Text; _images.AddRange(draft.Images);
        _alts.AddRange(Enumerable.Range(0, draft.Images.Length).Select(draft.AltFor));
        LoadBooruImageTags(draft);
        RefreshImages();
        ChatInput.Text = _options.Chat;
        PrimaryTelegramSpoiler.IsChecked = _options.Spoiler;
        PrimaryTelegramPngOriginals.IsChecked = _options.SendTelegramPngOriginals; PrimaryTelegramPngDiscussion.IsChecked = _options.TelegramPngInDiscussion;
        TokenInput.Password = SecretVault.Load();
        await InitializeDiscordAsync();
        await InitializeBlueskyAsync(draft);
        await InitializeTextsAsync(draft);
        await InitializeTranslationAsync();
        DisplayTaggerState(await _store.ReadDocumentAsync<TaggerSettings>(TaggerSettingsKey));
        await InitializeSignaturesAsync();
        await InitializeHashtagsAsync();
        await InitializeMigrationAsync();
        await InitializeDestinationsAsync();
        LoadDraftDestinations(editor);
        _activeSavedDraft = editor.SavedId is { } id ? await _store.ReadSavedDraftAsync(id) : null;
        UpdateActiveDraftLabel();
        await LoadPreferencesAsync();
        await LoadComposerLayoutAsync();
        _loaded = true;
        ApplyModules();
        UpdatePreview(); ApplyMode();
        LoadExtraSettings();
        await LoadHistoryAsync();
        await LoadQueueAsync();
        if (Feature("worker") && !App.SmokeTest && !App.UpdateLaunch && (await _store.QueueAsync()).Any(job => job.State is QueueState.Pending or QueueState.Running)) await WorkerProcess.EnsureStartedAsync();
        StatusLabel.Text = "Готово. Черновик сохраняется автоматически.";
    }
    private async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { StatusLabel.Text = error.Message; }
    }
    private void ApplyMode()
    {
        RefreshSettingsConnections();
        var options = CurrentOptions;
        RenderTargetSummary();


        DestinationLabel.Text = options.Demo ? "Требуется настройка подключения" : "Основное подключение: " + options.Chat;
    }
    private void UpdatePreview()
    {
        UpdateResponsiveLayout();
        UpdateStudioPreview();
        RefreshTagCount();
        PreviewHeading.Text = "Предпросмотр текста " + PublishLimits.Name(_variantPlatform);
        var source = CurrentDraft;
        try
        {
            var draft = source.ForPlatform(_variantPlatform);
            var content = _variantPlatform == "bluesky" ? BlueskyText.Build(draft.PlainText).Text : draft.PlainText;
            PreviewText.Text = content.Length > 0 ? content : "Без текста";
            var overLimit = PublishLimits.Count(content, _variantPlatform) > PublishLimits.Text(_variantPlatform)
                || (_variantPlatform == "bluesky" && System.Text.Encoding.UTF8.GetByteCount(content) > 3000);
            CountLabel.Foreground = overLimit ? System.Windows.Media.Brushes.Salmon : System.Windows.Media.Brushes.LightSlateGray;
            CountLabel.Text = $"{PublishLimits.Count(content, _variantPlatform)} / {PublishLimits.Text(_variantPlatform)} символов • {Draft.LanguageName(source.LanguageFor(_variantPlatform))}" + (overLimit ? " • Превышен лимит текста" : "") +
                (_variantPlatform == "telegram" && _images.Count > 0 && draft.PlainText.Length > 1024
                    ? $" • Текст уйдёт отдельным сообщением перед {(_images.Any(Draft.IsVideo) ? "видео" : "фото")}" : "");
        }
        catch (InvalidOperationException error) { CountLabel.Foreground = System.Windows.Media.Brushes.Salmon; PreviewText.Text = "Текст для этой площадки ещё не готов."; CountLabel.Text = error.Message; }
        var gifs = _images.Count(Draft.IsGif);
        var video = _images.FirstOrDefault(Draft.IsVideo);
        ImageLabel.Text = video is not null ? $"Видео {(Draft.IsMp4(video) ? "MP4" : "WebM")}" : gifs > 0 ? $"Файлов: {_images.Count} · GIF: {gifs}" : $"Файлы · {_images.Count} / 10";
    }
    private void RefreshImages(int selection = 0)
    {
        if (_lastImageReplacement is { } last && !_images.Contains(last.NewPath)) ClearImageReplacement();
        if (_attachmentUndo is { } undo && !undo.CanApply(CurrentDraft)) ClearAttachmentUndo();
        while (_alts.Count < _images.Count) _alts.Add("");
        if (_alts.Count > _images.Count) _alts.RemoveRange(_images.Count, _alts.Count - _images.Count);
        while (_booruImageTags.Count < _images.Count) _booruImageTags.Add("");
        if (_booruImageTags.Count > _images.Count) _booruImageTags.RemoveRange(_images.Count, _booruImageTags.Count - _images.Count);
        ImageList.Visibility = _images.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateMediaLayout();
        FileDropButton.Visibility = _images.Count==0 ? Visibility.Visible : Visibility.Collapsed;
        MediaManageBar.Visibility = _images.Count==0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var key in _thumbnails.Keys.Where(key=>!_images.Contains(key,StringComparer.OrdinalIgnoreCase)).ToArray()) _thumbnails.Remove(key);
        ImageList.ItemsSource = _images.Select(path => new ImageRow(path,ThumbnailFor(path))).ToArray();
        ImageList.SelectedIndex = _images.Count == 0 ? -1 : Math.Clamp(selection, 0, _images.Count - 1);
        if (_images.Count == 0 && TagsView.Visibility == Visibility.Visible) ShowEditorText(this, new());
        if (_images.Count == 0) UpdateImagePreview();
        RefreshTagCount();
    }

    private Image PreviewImage => Gallery.Picture;

    private void ExpandGallery(object sender, RoutedEventArgs e)
    {
        if (!_busy && FileIndex >= 0 && PreviewImage.Source != null)
            Gallery.ShowAlbum(this, _images.ToArray(), FileIndex, SelectTagFile);
    }

    private void ImageSelected(object sender, SelectionChangedEventArgs e)
    {
        UpdateImagePreview();
        UpdateStudioMedia();
        UpdateAltInput();
        UpdateBooruImageTagInput();
        if (ImageList.SelectedItem is not ImageRow row) return;
        ImageList.ScrollIntoView(row);
        TagEntry.Clear();
        if (TagsView.Visibility == Visibility.Visible) RenderTags();
    }

    private void UpdateImagePreview()
    {
        if (Gallery is null) return;
        CloseVideoPreview();
        var index = ImageList.SelectedIndex;
        RemoveImageButton.IsEnabled = ReplaceImageButton.IsEnabled = index >= 0;
        MoveImageUpButton.IsEnabled = index > 0;
        MoveImageDownButton.IsEnabled = index >= 0 && index < _images.Count - 1;
        var path = (ImageList.SelectedItem as ImageRow)?.Path ?? "";
        VideoPreviewPanel.Visibility = Visible(Draft.IsVideo(path));
        GifPreviewLabel.Visibility = Visible(Draft.IsGif(path));
        var source = path.Length == 0 ? null : AlbumViewer.LoadImage(path, 2560);
        Gallery.Display(path, source, index, _images.Count);
        PreviewImage.Visibility = Visible(source != null);
    }

    private static void ValidateEditorMedia(Draft draft)
    {
        // Check the file container and editor limits only. Individual recipients are checked before queueing.
        var media = new Draft(ImagePath: draft.ImagePath, AdditionalImagePaths: draft.AdditionalImagePaths);
        media.Validate(media.Images.Any(Draft.IsMp4) ? "bluesky" : "floofgens");
        ValidateDimensions(media, false);
    }

    private void DraftChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded) return;
        UpdatePreview(); _draftTimer.Stop(); _draftTimer.Start();
    }
    private static void ValidateImages(Draft candidate, string platform = "telegram")
    {
        candidate.Validate(platform);
        ValidateDimensions(candidate, platform == "telegram");
    }

    private static void ValidateDimensions(Draft candidate, bool telegram)
    {
        foreach (var path in candidate.Images.Where(path => !Draft.IsVideo(path)))
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            if (telegram && (frame.PixelWidth + frame.PixelHeight > 10000 || (double)Math.Max(frame.PixelWidth, frame.PixelHeight) / Math.Min(frame.PixelWidth, frame.PixelHeight) > 20))
                throw new InvalidOperationException("Telegram: сумма сторон не больше 10000 пикселей, соотношение сторон не больше 20.");
        }
    }
    private async void PickImage(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var picker = new OpenFileDialog { Filter = EditorMediaFilter, Multiselect = true };
        if (picker.ShowDialog(this) != true) return;
        await RunOperation(ct => AddImagePathsAsync(picker.FileNames, ct));
    }

    private async void RemoveImage(object sender, RoutedEventArgs e) => await RunOperation(async _ =>
    {
        var index = ImageList.SelectedIndex;
        if (index < 0) return;
        MainContent.IsEnabled = false;
        var before = CurrentDraft;
        var after = before.RemoveImage(index);
        await CommitImageDraftAsync(before, after, index);
        RememberAttachmentUndo(before, after, "Вернуть удалённое изображение");
        StatusLabel.Text = "Изображение убрано из черновика.";
    });
    private Task MoveImage(int offset) => MoveImageToAsync(ImageList.SelectedIndex, ImageList.SelectedIndex + offset);
    private async void MoveImageUp(object sender, RoutedEventArgs e) => await RunOperation(_ => MoveImage(-1));
    private async void MoveImageDown(object sender, RoutedEventArgs e) => await RunOperation(_ => MoveImage(1));
    private void ShowCompose(object sender, RoutedEventArgs e)
    {
        SwitchView(ComposeView);
        if (Feature("crosspost")) ShowEditorText(sender, e);
    }
    private async void ShowHistory(object sender, RoutedEventArgs e)
    { SwitchView(HistoryView); await Guard(LoadHistoryAsync); }
    private void ShowSettings(object sender, RoutedEventArgs e)
    {
        SettingsSearch.Clear();
        SwitchView(SettingsView);
        SelectSettingsCategory(sender == UpdateNotice || !PlatformOn("telegram") ? "general" : "telegram");
    }
    private void SwitchView(UIElement view)
    {
        if (view == ComposeView) view = ComposeScreen;
        if (view == ComposeScreen && !Feature("crosspost"))
        {
            view = SettingsView;
            SettingsSearch.Clear();
            SelectSettingsCategory("modules");
            StatusLabel.Text = "Чтобы открыть редактор, включите «Редактор и отправка».";
        }
        if (view != ComposeScreen && _focus) SetFocusMode(false);
        ComposeScreen.Visibility = view == ComposeScreen ? Visibility.Visible : Visibility.Collapsed;
        HistoryView.Visibility = view == HistoryView ? Visibility.Visible : Visibility.Collapsed;
        LibraryView.Visibility = view == LibraryView ? Visibility.Visible : Visibility.Collapsed;
        LibraryStatsView.Visibility = view == LibraryStatsView ? Visibility.Visible : Visibility.Collapsed;
        QueueView.Visibility = view == QueueView ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = view == SettingsView ? Visibility.Visible : Visibility.Collapsed;
        ComposeActions.Visibility = view == ComposeScreen ? Visibility.Visible : Visibility.Collapsed;
        var active = view==QueueView || view==HistoryView ? LibraryView : view;
        foreach (var (button, target) in new[] { (NavCompose,(UIElement)ComposeScreen), (NavLibrary,LibraryView), (NavStats,LibraryStatsView), (NavSettings,SettingsView) })
            button.Style = (Style)FindResource(active == target ? "SelectedNavigationStyle" : "NavigationStyle");
    }
    private async void SaveSettings(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await Guard(async () =>
        {
            var options = new AppOptions(App.SmokeTest, ChatInput.Text.Trim(), Spoiler: PrimaryTelegramSpoiler.IsChecked == true,
                RatingRule: RatingRule(PrimaryTelegramRating), SendTelegramPngOriginals: PrimaryTelegramPngOriginals.IsChecked == true || PrimaryTelegramPngDiscussion.IsChecked == true,
                TelegramPngInDiscussion: PrimaryTelegramPngDiscussion.IsChecked == true);
            if (!options.Demo)
            {
                TelegramClient.BotId(TokenInput.Password.Trim());
                if (string.IsNullOrWhiteSpace(options.Chat)) throw new InvalidOperationException("Укажите канал Telegram.");
            }
            SecretVault.Save(TokenInput.Password.Trim());
            await _store.SaveDocumentAsync("options", options);
            _options = options; ApplyMode(); StatusLabel.Text = "Настройки сохранены.";
        });
    }
    private IPublisher Client(bool demo, string platform = "telegram", string? channel = null, string? contentLabel = null, string destinationId = "") => platform == "bluesky"
        ? demo ? new DemoBluesky() : new BlueskyClient(_http, _bluesky.Handle, SecretVault.Load("bluesky"), channel ?? _bluesky.Did, contentLabel ?? SelectedBlueskyLabel, _bluesky.Languages, BlueskyMedia.ImageSize)
        : platform == "discord"
        ? demo ? new DemoDiscord() : new DiscordClient(_http, DiscordEndpoint.Parse(SecretVault.LoadDestination(destinationId)), channel ?? _discord.ChannelId, _discord.Spoiler, _discord.SuppressEmbeds)
        : demo ? new DemoTelegram() : new TelegramClient(_http, SecretVault.Load(), mt: MtProfile.Bot());
    private async Task RunOperation(Func<CancellationToken, Task> action)
    {
        if (_busy) return;
        _busy = true; _operation = new CancellationTokenSource();
        ComposeActions.IsEnabled = false;
        SendButton.IsEnabled = EditButton.IsEnabled = ResendPngButton.IsEnabled = ConfirmPngButton.IsEnabled = false;
        BusyBar.Visibility = CancelButton.Visibility = Visibility.Visible;
        try { await action(_operation.Token); }
        catch (OperationCanceledException) { StatusLabel.Text = "Операция отменена."; }
        catch (Exception error) { StatusLabel.Text = error.Message; }
        finally
        {
            if (!_closing) MainContent.IsEnabled = true;
            _busy = false; _operation.Dispose(); _operation = null;
            ComposeActions.IsEnabled = true; RefreshTagCount();
            EditButton.IsEnabled = CanEdit(_selected);
            RefreshReplacePublishedButton();
            UpdateResendPngButton();
            BusyBar.Visibility = CancelButton.Visibility = Visibility.Collapsed;
        }
    }
    private async void CheckBot(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_options.Demo && !App.SmokeTest) throw new InvalidOperationException("Сохраните подключение Telegram перед проверкой.");
        StatusLabel.Text = _options.Demo ? "Проверка демонстрационного режима…" : "Проверка Telegram…";
        StatusLabel.Text = "Бот доступен: " + await Client(_options.Demo).CheckAsync(ct);
    });
    private async void CheckPrimaryTelegramDestination(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (App.SmokeTest)
        {
            StatusLabel.Text = "ДЕМО: проверку Telegram можно запустить после отключения деморежима в форме.";
            return;
        }
        await ShowTelegramAccessAsync(ChatInput.Text.Trim(), TokenInput.Password.Trim(), null, ct);
    });

    private async Task ShowTelegramAccessAsync(string chat, string token, int? topic, CancellationToken ct)
    {
        StatusLabel.Text = "Проверяю права бота в Telegram…";
        var access = await new TelegramClient(_http, token, topic).CheckDestinationAsync(chat, ct);
        static string Permission(bool? value) => value switch { true => "разрешено", false => "запрещено", _ => "не подтверждено" };
        StatusLabel.Text = $"{access.Name} · текст: {Permission(access.CanSendText)} · фото: {Permission(access.CanSendPhotos)} · документы: {Permission(access.CanSendDocuments)}."
            + (topic.HasValue ? $" Существование темы {topic} проверяется при отправке." : "");
    }

    private async void SendPost(object sender, RoutedEventArgs e) => await EnqueueTargetsAsync(DateTimeOffset.UtcNow, true);
    private async Task LoadHistoryAsync()
    {
        var selectedId = _selected?.Id;
        History.Clear();
        foreach (var publication in await _store.HistoryAsync()) History.Add(new(publication));
        if (selectedId is not null) HistoryList.SelectedItem = History.FirstOrDefault(row => row.Record.Id == selectedId);
    }
    private async void RefreshHistory(object sender, RoutedEventArgs e) => await Guard(LoadHistoryAsync);
    private void HistorySelected(object sender, SelectionChangedEventArgs e)
    {
        _selected = (HistoryList.SelectedItem as HistoryRow)?.Record;
        EditInput.Text = _selected?.EditText ?? "";
        EditInput.IsReadOnly = _selected?.Platform is "bluesky" or "deviantart" ||
            (_selected is not null && BrowserDestination.Supports(_selected.Platform)) || BooruClient.Supports(_selected?.Platform) || _selected?.Delivery.Kind == "telegram-forward";
        UpdateTelegramForwardTargets();
        PublishedWorkLinks.ItemsSource = _selected?.Delivery.PublishedItems;
        PublishedWorkLinks.SelectedIndex = 0;
        PublishedWorksPanel.Visibility = _selected?.Delivery.PublishedItems?.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        EditButton.IsEnabled = !_busy && CanEdit(_selected);
        RefreshReplacePublishedButton();
        UpdateResendPngButton();
        var originals = _selected?.Delivery.TelegramOriginals;
        var originalsSummary = originals?.State switch
        {
            TelegramOriginalsState.Pending => "\nPNG: ожидают отправки",
            TelegramOriginalsState.Sent when originals.VerifiedByUser => $"\nPNG: все {originals.Count} подтверждены вручную",
            TelegramOriginalsState.Sent => $"\nPNG: отправлено {originals.MessageIds.Length} из {originals.Count}",
            TelegramOriginalsState.Refused => "\nPNG: не отправлены",
            TelegramOriginalsState.Unknown => _selected?.Options?.TelegramPngInDiscussion == true
                ? "\nPNG: проверьте обсуждение поста" : "\nPNG: проверьте ответы к посту",
            _ => ""
        };
        HistoryDetails.Text = _selected is null ? "Выберите запись." :
            $"{new HistoryRow(_selected).Mode} • {_selected.Delivery.ChatId} • {new HistoryRow(_selected).Status}\nВложений: {((_selected.Platform == "deviantart" || BooruClient.Supports(_selected.Platform)) ? _selected.Delivery.PublishedItems?.Length ?? 0 : _selected.Platform is "discord" or "bluesky" or "vk" ? _selected.Delivery.AttachmentIds?.Length ?? 0 : _selected.Delivery.AllMediaMessageIds.Length)} • ID сообщения: {_selected.Delivery.RemoteMessageId ?? _selected.Delivery.EditMessageId?.ToString()}\n{_selected.Delivery.Error}\n{_selected.EditState}\nЯзык: {Draft.LanguageName(_selected.Options?.TextLanguage ?? "ru")}" + originalsSummary + (_selected.Platform == "bluesky" ? "\nBluesky не поддерживает редактирование опубликованного поста." : "");
        if (!string.IsNullOrWhiteSpace(_selected?.MediaEditState)) HistoryDetails.Text += "\n" + _selected.MediaEditState;
    }
    private async void EditPost(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_selected is not { } selected) return;
        if (!selected.Demo && MessageBox.Show("Изменить это сообщение в " + PublishLimits.Name(selected.Platform) + "?", "Редактирование", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        StatusLabel.Text = selected.Demo ? "Демонстрационное изменение…" : "Сохраняю на площадке…";
        var id = selected.Options?.DestinationId ?? "";
        IPublisher editor;
        if (selected.Platform == "vk" && !selected.Demo)
        {
            if (!_destinations.Any(p => p.Id == id && p.Enabled && !p.Options.Demo && p.Options.Platform == "vk" &&
                p.Options.Chat == selected.Delivery.ChatId && p.CredentialId == selected.BotId))
                throw new InvalidOperationException("Включите исходное назначение ВКонтакте.");
            editor = await WorkerProcess.VkConnectionAsync(_http, id, selected.Delivery.ChatId, selected.BotId, ct);
        }
        else editor = selected.Platform == "vk" ? new DemoVk() : Client(selected.Demo, selected.Platform, selected.Delivery.ChatId, destinationId: id);
        var updated = await new Workflow(_store).EditAsync(editor, selected, EditInput.Text, ct);
        await LoadHistoryAsync();
        StatusLabel.Text = updated.Result.Confirmed ? (selected.Demo ? "ДЕМО: изменение сохранено." : "Изменение сохранено на площадке.") : updated.Result.Error;
    });
    private void UpdateResendPngButton()
    {
        var needsVerification = Workflow.CanResendTelegramOriginalsAfterVerification(_selected);
        var available = needsVerification || Workflow.CanResendTelegramOriginals(_selected);
        ResendPngButton.Content = needsVerification ? "Дослать PNG после проверки…" : "Дослать PNG";
        ResendPngButton.IsEnabled = !_busy && available;
        ResendPngButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        var canConfirm = Store.CanConfirmTelegramOriginals(_selected);
        ConfirmPngButton.IsEnabled = !_busy && canConfirm;
        ConfirmPngButton.Visibility = canConfirm ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void ConfirmTelegramPng(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_selected is not { } post || !Store.CanConfirmTelegramOriginals(post)) return;
        var count = post.Delivery.TelegramOriginals!.Count;
        var location = post.Options?.TelegramPngInDiscussion == true ? "в обсуждении поста" : "в ответах к посту";
        if (MessageBox.Show(this, $"Вы нашли все PNG-оригиналы ({count}) {location}? CrossPost отметит досылку как завершённую.",
                "Подтвердить PNG", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        ct.ThrowIfCancellationRequested();
        var confirmed = await _store.ConfirmTelegramOriginalsAsync(post.Id, post.Revision);
        LoadExtraSettings();
        await LoadHistoryAsync();
        await LoadQueueAsync();
        StatusLabel.Text = confirmed is null ? "Запись изменилась. Проверьте её в истории." : "Наличие PNG подтверждено вручную.";
    });
    private async void ResendTelegramPng(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_selected is not { } post) return;
        var needsVerification = Workflow.CanResendTelegramOriginalsAfterVerification(post);
        if (!needsVerification && !Workflow.CanResendTelegramOriginals(post)) return;
        var options = post.Options!;
        var enabled = options.DestinationId.Length == 0 ? !_options.Demo :
            _destinations.Any(profile => profile.Id == options.DestinationId && profile.Enabled && !profile.Options.Demo);
        if (!enabled)
            throw new InvalidOperationException("Включите реальную отправку для исходного назначения Telegram.");

        var address = DestinationRouting.Address(options with { Chat = post.Delivery.TelegramOriginals?.ReplyChatId ?? post.Delivery.ChatId });
        var location = options.TelegramPngInDiscussion ? "в обсуждении поста" : "в ответах к посту";
        var destination = options.TelegramPngInDiscussion ? "в обсуждение сохранённого поста" : "ответом на сохранённое сообщение Telegram";
        var prompt = needsVerification
            ? $"{address}\n\nВы открыли сохранённый пост и убедились, что ни один PNG-оригинал не появился {location}? Если оригиналы уже есть, досылка может их продублировать."
            : $"Отправить PNG {destination}?\n{address}";
        if (MessageBox.Show(this, prompt, "Дослать PNG", MessageBoxButton.YesNo,
            needsVerification ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var workflow = new Workflow(_store, MtProfile.Bot());
        var token = SecretVault.Load();
        var updated = needsVerification ? await workflow.ResendTelegramOriginalsAfterVerificationAsync(_http, token, post.Id, post.Revision, ct)
            : await workflow.ResendTelegramOriginalsAsync(_http, token, post.Id, ct);
        await LoadHistoryAsync();
        StatusLabel.Text = updated.Delivery.TelegramOriginals?.State == TelegramOriginalsState.Sent
            ? $"PNG досланы {destination}." : updated.Delivery.Error;
    });

    private void CancelOperation(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void OpenPost(object sender, RoutedEventArgs e)
    {
        var link = (PublishedWorkLinks.SelectedItem as PublishedItem)?.Link ?? _selected?.Delivery.Link;
        if (link is not null && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == "https" && (uri.Host == "t.me" || uri.Host == "discord.com" || uri.Host == "bsky.app" || uri.Host == "vk.com" || BooruClient.IsPostLink(uri) || DeviantArtClient.IsWorkLink(uri)))
            Process.Start(new ProcessStartInfo(link) { UseShellExecute = true });
    }
    private void OpenData(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo(App.DataFolder) { UseShellExecute = true });
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeAuthorized) return;
        e.Cancel = true;
        if (_closing) return;
        if (_busy)
        { MessageBox.Show("Дождитесь завершения операции или отмените её. Отмена отправки может оставить неизвестный результат."); return; }
        _closing = true;
        var enabledBeforeClose = IsEnabled;
        StatusLabel.Text = "Сохраняю черновик перед закрытием…";
        IsEnabled = false;
        try
        {
            _draftTimer.Stop();
            if (_loaded) { await FlushPreferencesAsync(); await SaveDraftAsync(); }
            // SQLite's async methods may complete synchronously. Close must run only
            // after the original Closing event has unwound, even in that case.
            await Dispatcher.InvokeAsync(() => { _closeAuthorized = true; Close(); }, DispatcherPriority.Normal);
        }
        catch (Exception error)
        {
            _closeAuthorized = false; _closing = false; IsEnabled = enabledBeforeClose;
            StatusLabel.Text = "Не удалось сохранить черновик. Окно оставлено открытым: " + error.Message;
        }
    }
}
