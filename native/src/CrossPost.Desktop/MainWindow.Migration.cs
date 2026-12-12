using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;
using Microsoft.Win32;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private MigrationRecord? _migration;
    private static readonly byte[] MigrationEntropy = Encoding.UTF8.GetBytes("CrossPost.Native.PythonProfile.v1");
    private static byte[] WrapMigrationKey(byte[] key) => ProtectedData.Protect(key, MigrationEntropy, DataProtectionScope.CurrentUser);
    private static byte[] UnwrapMigrationKey(byte[] key) => ProtectedData.Unprotect(key, MigrationEntropy, DataProtectionScope.CurrentUser);
    private async Task InitializeMigrationAsync()
    {
        MigrationSource.Text = Environment.GetEnvironmentVariable("CROSSPOST_DATA") is { Length: > 0 } configured
            ? configured : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Crosspost");
        _migration = await _store.ReadDocumentAsync<MigrationRecord>("python-migration");
        if (_migration is not null) await ShowMigrationAsync();
    }
    private void ChooseMigrationSource(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var picker = new OpenFolderDialog { Title = "Папка данных Python-версии CrossPost" };
        if (picker.ShowDialog(this) == true) { MigrationSource.Text = picker.FolderName; MigrationPythonClosed.IsChecked = false; }
    }
    private async void ImportPythonProfile(object sender, RoutedEventArgs e) => await RunOperation(CreateMigrationAsync);
    private async Task CreateMigrationAsync(CancellationToken ct)
    {
        if (MigrationPythonClosed.IsChecked != true) throw new InvalidOperationException("Сначала закройте Python-версию, её очередь и браузеры; подтвердите это флажком.");
        var source = Path.GetFullPath(MigrationSource.Text);
        var nativeRoot = Path.GetFullPath(App.DataFolder);
        bool Contains(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase) || a.StartsWith(Path.TrimEndingDirectorySeparator(b) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (Contains(source, nativeRoot) || Contains(nativeRoot, source)) throw new InvalidOperationException("Выберите отдельную папку Python-версии.");
        if (!new[] { "publish.json", "ui.json", "templates.json", "posts.db" }.Any(name => File.Exists(Path.Combine(source, name))))
            throw new InvalidOperationException("Не найдены данные CrossPost. Нужна папка данных, а не папка исходного кода.");
        await SaveDraftAsync(); _draftTimer.Stop();
        MainContent.IsEnabled = false;
        var batch = Path.Combine(App.DataFolder, "python-migrations", Guid.NewGuid().ToString("N"));
        var progress = new Progress<string>(text => StatusLabel.Text = text);
        var record = await Task.Run(async () =>
        {
            var locks = new List<FileStream>();
            try
            {
                foreach (var name in new[] { "app.lock", "worker.lock" })
                {
                    var path = Path.Combine(source, name);
                    if (File.Exists(path))
                    {
                        try { locks.Add(new(path, FileMode.Open, FileAccess.Read, FileShare.Read)); }
                        catch (IOException) { throw new IOException("Python-версия или её очередь ещё работает. Закройте её перед импортом."); }
                    }
                }
                Directory.CreateDirectory(batch);
                using var archive = await EncryptedProfileArchive.CreateAsync(source, Path.Combine(batch, "archive"), WrapMigrationKey, ct, progress);
                try { return await PythonProfile.PrepareAsync(archive, source, Path.Combine(batch, "media"), ct); }
                catch (System.Text.Json.JsonException)
                { return new MigrationRecord(archive.Folder, source, [], ["Формат одного из JSON-файлов не распознан. Исходники сохранены; доступно восстановление файлов из копии."]); }
            }
            finally { foreach (var file in locks) file.Dispose(); }
        }, ct);
        // A failed/cancelled analysis leaves the protected source copy recoverable, never an active queue.
        await _store.SaveDocumentAsync("python-migration", record); _migration = record;
        await ShowMigrationAsync();
        StatusLabel.Text = "Копия профиля создана. Выберите настройки для переноса и проверьте черновики.";
    }
    private async Task ShowMigrationAsync()
    {
        if (_migration is null) return;
        MigrationItems.ItemsSource = _migration.Items;
        MigrationSummary.Text = _migration.Summary() + "\n" + string.Join("\n", _migration.Notes);
        MigrationTelegram.IsChecked = MigrationDiscord.IsChecked = MigrationBluesky.IsChecked = false;
        MigrationMt.IsChecked = MigrationSignatures.IsChecked = MigrationHashtags.IsChecked = MigrationTranslation.IsChecked = MigrationReplace.IsChecked = false;
        MigrationChannels.ItemsSource = MigrationWebhooks.ItemsSource = null;
        MigrationSignatures.IsEnabled = MigrationHashtags.IsEnabled = false;
        try
        {
            using var archive = await EncryptedProfileArchive.OpenAsync(_migration.Archive, UnwrapMigrationKey);
            var settings = await PythonProfile.SettingsAsync(archive);
            MigrationChannels.ItemsSource = settings.Channels; MigrationWebhooks.ItemsSource = settings.DiscordDestinations;
            MigrationChannels.SelectedIndex = settings.Channels.Length == 1 ? 0 : -1;
            MigrationWebhooks.SelectedIndex = settings.DiscordDestinations.Length == 1 ? 0 : -1;
            if (settings.Channels.Length > 0 || settings.TelegramTopics.Length > 0)
                MigrationSummary.Text += $"\nTelegram: каналов {settings.Channels.Length}, тем {settings.TelegramTopics.Length}.";
            if (settings.TelegramNotes.Length > 0) MigrationSummary.Text += "\n" + string.Join("\n", settings.TelegramNotes);
            if (settings.DiscordDestinations.Length > 0)
                MigrationSummary.Text += $"\nDiscord: webhook для переноса — {settings.DiscordDestinations.Length}.";
            MigrationSignatures.IsEnabled = settings.Signatures.Count > 0;
            MigrationHashtags.IsEnabled = settings.Hashtags is not null;
            if (settings.UnsupportedDiscordWebhooks > 0)
                MigrationSummary.Text += $"\nСсылок Discord, которые не удалось распознать: {settings.UnsupportedDiscordWebhooks}. Они сохранены в защищённой копии.";
        }
        catch (System.Text.Json.JsonException)
        { MigrationSummary.Text += "\nНастройки подключений не удалось прочитать. Остальные разделы доступны отдельно."; }
        catch (Exception error) when (error is IOException or CryptographicException)
        { MigrationSummary.Text += "\nКопия недоступна для чтения. Настройки не изменены; выберите исходную папку и повторите перенос."; }
    }
    private async void ApplyMigrationSettings(object sender, RoutedEventArgs e) => await RunOperation(ApplyMigrationSettingsAsync);
    private async Task ApplyMigrationSettingsAsync(CancellationToken ct)
    {
        if (_migration is null) throw new InvalidOperationException("Сначала создайте копию Python-профиля.");
        var mt = MigrationMt.IsChecked == true;
        var connections = MigrationTelegram.IsChecked == true || MigrationDiscord.IsChecked == true || MigrationBluesky.IsChecked == true;
        var translation = MigrationTranslation.IsChecked == true;
        if (!connections && !mt && MigrationSignatures.IsChecked != true && MigrationHashtags.IsChecked != true && !translation)
            throw new InvalidOperationException("Выберите настройки для переноса.");
        if ((connections || mt) && (WorkerProcess.IsRunning || (await _store.QueueAsync()).Any(j => j.State is QueueState.Pending or QueueState.Running or QueueState.Paused)))
            throw new InvalidOperationException("Перед заменой подключений остановите нативную очередь и завершите или отмените её незавершённые задания.");
        using var archive = await EncryptedProfileArchive.OpenAsync(_migration.Archive, UnwrapMigrationKey, ct);
        var settings = await PythonProfile.SettingsAsync(archive, ct);
        var documents = new Dictionary<string, object>(); var secrets = new Dictionary<string, string>();
        var replace = MigrationReplace.IsChecked == true;
        var destinations = _destinations;
        if (MigrationTelegram.IsChecked == true)
        {
            if (!replace && (_options.Chat.Length > 0 || SecretVault.Exists("telegram")))
                throw new InvalidOperationException("Telegram уже настроен. Для замены установите флажок разрешения.");
            var (primary, additional) = PythonProfile.PlanTelegramMigration(settings,
                MigrationChannels.SelectedItem as MigrationDestination, destinations);
            documents["options"] = primary;
            destinations = additional;
            secrets["telegram"] = settings.TelegramToken;
        }
        if (MigrationDiscord.IsChecked == true)
        {
            if (!replace && (_discord.WebhookId.Length > 0 || SecretVault.Exists("discord")))
                throw new InvalidOperationException("Discord уже настроен. Для замены установите флажок разрешения.");
            var (primary, additional, webhooks) = PythonProfile.PlanDiscordMigration(settings,
                MigrationWebhooks.SelectedItem as MigrationDestination, destinations);
            documents["discord-options"] = primary;
            destinations = additional;
            foreach (var (key, url) in webhooks) secrets[key] = url;
        }
        if (!ReferenceEquals(destinations, _destinations)) documents["destinations"] = destinations;
        if (MigrationBluesky.IsChecked == true)
        {
            if (!replace && (_bluesky.Handle.Length > 0 || SecretVault.Exists("bluesky"))) throw new InvalidOperationException("Bluesky уже настроен. Для замены установите флажок разрешения.");
            documents["bluesky-options"] = settings.Bluesky; secrets["bluesky"] = "";
        }
        if (MigrationSignatures.IsChecked == true)
        {
            var signatures = new Dictionary<string, PublicationSignature>(_publicationSignatures);
            foreach (var (platform, signature) in settings.Signatures) signatures[platform] = signature;
            documents["publication-signatures"] = signatures;
        }

        if (MigrationHashtags.IsChecked == true && settings.Hashtags is { } hashtags)
            documents["publication-hashtags"] = hashtags;

        if (mt)
        {
            if (!replace && SecretVault.Exists("mtproto"))
                throw new InvalidOperationException("MTProto уже настроен. Замена потребует нового входа для статистики.");
            var configuration = await PythonProfile.ReadMtSettingsAsync(archive, ct);
            secrets["mtproto"] = System.Text.Json.JsonSerializer.Serialize(configuration);
        }
        if (translation)
        {
            if (!replace && (SecretVault.Exists(TranslationSecret) || await _store.ReadDocumentAsync<TranslationOptions>(TranslationSettingsKey) is not null))
                throw new InvalidOperationException("Перевод уже настроен. Для замены установите флажок разрешения.");
            var (options, key) = await PythonProfile.ReadTranslationMigrationAsync(archive, ct);
            if (key.Length == 0) key = LoadTranslationKey(options);
            documents[TranslationSettingsKey] = options;
            secrets[TranslationSecret] = EncodeTranslationCredential(options, key);
        }

        ct.ThrowIfCancellationRequested();
        MainContent.IsEnabled = false;
        await _store.BackupAsync("before-python-settings");
        if (connections)
        {
            // Do not retain previously selected targets after the credentials have changed.
            documents["publish-targets"] = Array.Empty<string>();
            documents["selected-destinations"] = Array.Empty<string>();
        }
        await MigrationSettingsCommit.ApplyAsync(_store, documents, secrets);
        if (connections)
        {
            _options = await _store.ReadDocumentAsync<AppOptions>("options") ?? new();
            await InitializeDestinationsAsync();
            DemoInput.IsChecked = _options.Demo; ChatInput.Text = _options.Chat;
            PrimaryTelegramSpoiler.IsChecked = _options.Spoiler;
            PrimaryTelegramPngOriginals.IsChecked = _options.SendTelegramPngOriginals; PrimaryTelegramPngDiscussion.IsChecked = _options.TelegramPngInDiscussion; TokenInput.Password = SecretVault.Load();
            await InitializeDiscordAsync(); await InitializeBlueskyAsync(CurrentDraft);
            TargetTelegram.IsChecked = TargetDiscord.IsChecked = TargetBluesky.IsChecked = false;
            _extraSelected.Clear(); RefreshDestinations();
        }
        if (MigrationSignatures.IsChecked == true) await InitializeSignaturesAsync();
        if (MigrationHashtags.IsChecked == true) await InitializeHashtagsAsync();
        if (translation)
        {
            TranslationKey.Clear();
            ClearTranslationKey.IsChecked = false;
            await InitializeTranslationAsync();
        }
        if (mt) LoadExtraSettings();
        ApplyMode(); UpdatePreview();
        MigrationMt.IsChecked = MigrationSignatures.IsChecked = MigrationHashtags.IsChecked = MigrationTranslation.IsChecked = false;
        MigrationReplace.IsChecked = false;
        StatusLabel.Text = mt && !connections ? "Параметры MTProto перенесены. Для статистики войдите заново." : connections
            ? "Выбранные подключения перенесены в деморежиме. Проверьте их перед реальной отправкой."
            : "Настройки текста перенесены. Уже запланированные публикации сохраняют прежний текст.";
    }
    private async void ImportMigrationJob(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_migration is not { } record || MigrationItems.SelectedItem is not MigrationItem { ScheduledAt: { } due, Incomplete: false } item)
            throw new InvalidOperationException("Выберите задание расписания с датой и всеми вложениями. Для старых копий повторите разбор архива.");
        var choices = SelectedDestinationCandidates(all: true).Where(c => c.Matches(item.Draft)).ToArray();
        if (choices.Length == 0) throw new InvalidOperationException("Нет подходящих назначений для этого рейтинга.");
        var panel = new StackPanel { Margin = new Thickness(16) };
        var window = new Window { Title = "Расписание Python", Owner = this, Content = panel,
            Width = 490, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = $"{item.Draft.Title} · {due.ToLocalTime():g}\n{string.Join("\n", item.Warnings)}\n"
                + "Выберите одно назначение. Перед запуском отключите задание в Python и проверьте содержимое в очереди." });
        var destinations = new ComboBox { ItemsSource = choices.Select(c =>
            DestinationHeading(c.Options) + (c.Options.Demo ? " (демо)" : "")).ToArray(), Margin = new Thickness(0, 12, 0, 12) };
        panel.Children.Add(destinations);
        var confirm = new Button { Content = "Добавить на паузе", IsEnabled = false };
        destinations.SelectionChanged += (_, _) => confirm.IsEnabled = destinations.SelectedIndex >= 0;
        confirm.Click += (_, _) => window.DialogResult = true;
        panel.Children.Add(confirm);
        if (window.ShowDialog() != true) return;
        await new QueuePlanner(_store).ImportPausedAsync(record, item, choices[destinations.SelectedIndex].Resolve(), ct);
        await LoadQueueAsync();
        StatusLabel.Text = "Задание на паузе. Исходное расписание Python не изменилось.";
    });

    private async void OpenMigrationDraft(object sender, RoutedEventArgs e)
    {
        if (_busy || MigrationItems.SelectedItem is not MigrationItem item) return;
        var explanation = string.Join("\n\n", item.Warnings.Append("Открыть выбранную запись? Текущий черновик будет сохранён."));
        if (MessageBox.Show(this, explanation, "Проверка перенесённого черновика", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await RunOperation(async _ =>
        {
            MainContent.IsEnabled = false;
            await ChangeEditorDraftAsync(new(item.Draft, [], []));
            StatusLabel.Text = "Черновик открыт для проверки. Выберите площадки и проверьте предпросмотр.";
        });
    }
    private async void ImportMigrationDrafts(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_migration is not { } profile) throw new InvalidOperationException("Сначала создайте или откройте защищённую копию профиля.");
        MainContent.IsEnabled = false;
        if (!profile.HasSavedDraftMetadata && profile.Items.Any(item => item.Key.StartsWith("saved_drafts:", StringComparison.Ordinal)))
        {
            StatusLabel.Text = "Читаю статусы черновиков из защищённой копии…";
            profile = await RefreshPreparedMigrationAsync(profile.Archive, ct);
        }
        var result = await Task.Run(() => _store.ImportPythonDraftsAsync(profile, ct), ct);
        StatusLabel.Text = result == (0, 0) ? "В копии нет сохранённых черновиков."
            : $"Добавлено в коллекцию: {result.Added}. Уже перенесено: {result.Existing}.";
    });

    private async void ImportMigrationTemplates(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_migration is not { } profile) throw new InvalidOperationException("Сначала создайте или откройте защищённую копию профиля.");
        MainContent.IsEnabled = false;
        if (!profile.HasStableTemplateKeys && profile.Items.Any(item => item.Key.StartsWith("template:", StringComparison.Ordinal)))
        {
            StatusLabel.Text = "Читаю шаблоны из защищённой копии…";
            profile = await RefreshPreparedMigrationAsync(profile.Archive, ct);
        }
        var result = await Task.Run(() => _store.ImportPythonTemplatesAsync(profile, ct), ct);
        StatusLabel.Text = result == (0, 0) ? "В копии нет шаблонов публикации."
            : $"Добавлено шаблонов: {result.Added}. Уже перенесено: {result.Existing}.";
    });

    private async Task<MigrationRecord> RefreshPreparedMigrationAsync(string archiveFolder, CancellationToken ct)
    {
        using var archive = await EncryptedProfileArchive.OpenAsync(archiveFolder, UnwrapMigrationKey, ct);
        var media = Path.Combine(App.DataFolder, "python-migrations", Guid.NewGuid().ToString("N"), "media");
        var record = await Task.Run(() => PythonProfile.PrepareAsync(archive, archive.Source, media, ct), ct);
        await _store.SaveDocumentAsync("python-migration", record);
        _migration = record;
        MigrationItems.ItemsSource = record.Items;
        return record;
    }

    private async void ImportMigrationHistory(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_migration is null) throw new InvalidOperationException("Сначала создайте копию профиля.");
        MainContent.IsEnabled = false;
        var migration = _migration;
        var progress = new Progress<string>(text => StatusLabel.Text = text);
        var report = await Task.Run(async () =>
        {
            using var archive = await EncryptedProfileArchive.OpenAsync(migration.Archive, UnwrapMigrationKey, ct);
            return await PythonProfile.ImportHistoryAsync(archive, _store, ct, progress);
        }, ct);
        await LoadLibraryAsync();
        MigrationSummary.Text += $"\nИстория: добавлено публикаций {report.Publications}, замеров {report.Measurements}. Повторный импорт не создаёт дубликатов.\n"
            + string.Join("\n", report.Notes);
        StatusLabel.Text = "История и статистика перенесены. Исходная база остаётся в защищённой копии.";
    });
    private async void OpenMigrationArchive(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var picker = new OpenFolderDialog { Title = "Выберите папку archive с key.dpapi и manifest.bin" };
        if (picker.ShowDialog(this) != true) return;
        await RunOperation(async ct =>
        {
            MainContent.IsEnabled = false;
            using var archive = await EncryptedProfileArchive.OpenAsync(picker.FolderName, UnwrapMigrationKey, ct);
            var media = Path.Combine(App.DataFolder, "python-migrations", Guid.NewGuid().ToString("N"), "media");
            MigrationRecord record;
            try { record = await Task.Run(() => PythonProfile.PrepareAsync(archive, archive.Source, media, ct), ct); }
            catch (System.Text.Json.JsonException)
            { record = new(archive.Folder, archive.Source, [], ["Формат настроек не распознан. Копия доступна для восстановления исходных файлов."]); }
            await _store.SaveDocumentAsync("python-migration", record); _migration = record;
            await ShowMigrationAsync(); StatusLabel.Text = "Защищённая копия открыта.";
        });
    }
    private async void VerifyMigrationArchive(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_migration is not { } migration) throw new InvalidOperationException("Сначала создайте или откройте защищённую копию.");
        MainContent.IsEnabled = false;
        var progress = new Progress<string>(text => StatusLabel.Text = text);
        using var archive = await EncryptedProfileArchive.OpenAsync(migration.Archive, UnwrapMigrationKey, ct);
        await Task.Run(() => archive.VerifyAsync(ct, progress), ct);
        StatusLabel.Text = $"Целостность защищённой копии подтверждена. Проверено файлов — {archive.Files.Length}.";
    });

    private async void RestoreMigrationArchive(object sender, RoutedEventArgs e)
    {
        if (_busy || _migration is null) return;
        var picker = new OpenFolderDialog { Title = "Выберите родительскую папку для восстановления исходных файлов" };
        if (picker.ShowDialog(this) != true) return;
        var target = Path.Combine(picker.FolderName, "CrossPost-Python-recovered-" + Guid.NewGuid().ToString("N"));
        if (MessageBox.Show(this, "Будут восстановлены все исходные файлы, в том числе API-ключи и сессии, в папку:\n" + target + "\n\nПродолжить?", "Восстановление профиля", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await RunOperation(async ct =>
        {
            MainContent.IsEnabled = false;
            using var archive = await EncryptedProfileArchive.OpenAsync(_migration.Archive, UnwrapMigrationKey, ct);
            await Task.Run(() => archive.RestoreAsync(target, ct), ct);
            StatusLabel.Text = "Исходные файлы восстановлены в " + target;
        });
    }
}
