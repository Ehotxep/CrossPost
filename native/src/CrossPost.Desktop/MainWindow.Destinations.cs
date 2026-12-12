using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public record DestinationChoice(DestinationProfile Profile, bool Selected, bool Eligible)
{
    public string Label => Profile.ToString() + (Eligible ? "" : " · не подходит рейтингу / отключено");
}
public partial class MainWindow
{
    private DestinationProfile[] _destinations = [];
    private HashSet<string> _extraSelected = [];
    private bool _refreshingDestinations;
    private string? _editingDestination;
    private static string RatingRule(ComboBox box) => box.SelectedIndex switch { 1 => "sfw", 2 => "nsfw", _ => "all" };
    private static int RatingIndex(string rule) => rule switch { "sfw" => 1, "nsfw" => 2, _ => 0 };
    private async Task InitializeDestinationsAsync()
    {
        _destinations = await _store.ReadDocumentAsync<DestinationProfile[]>("destinations") ?? [];
        _extraSelected = (await _store.ReadDocumentAsync<string[]>("selected-destinations") ?? []).ToHashSet();
        PrimaryTelegramRating.SelectedIndex = RatingIndex(_options.RatingRule); PrimaryDiscordRating.SelectedIndex = RatingIndex(_discord.RatingRule);
        RefreshDestinations(); ResetDestinationEditor();
    }
    private void RefreshDestinations()
    {
        if (ExtraDestinations is null) return;
        _refreshingDestinations = true;
        try
        {
            ExtraDestinations.ItemsSource = _destinations.Select(p => new DestinationChoice(p, _extraSelected.Contains(p.Id), p.Enabled && DestinationRouting.Accepts(p.Options, SelectedBlueskyLabel))).ToArray();
            DestinationSettingsList.ItemsSource = _destinations;
            ExtraDestinationHeading.Visibility = _destinations.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _refreshingDestinations = false; }
    }
    private void ExtraDestinationChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshingDestinations || !_loaded || sender is not CheckBox { DataContext: DestinationChoice choice } box) return;
        if (!ExtraDestinations.Items.Cast<DestinationChoice>().Any(item => ReferenceEquals(item, choice))) return;
        if ((box.IsChecked == true) == _extraSelected.Contains(choice.Profile.Id)) return;
        if (box.IsChecked == true) _extraSelected.Add(choice.Profile.Id); else _extraSelected.Remove(choice.Profile.Id);
        PlatformPicker.SelectedIndex = choice.Profile.Options.Platform == "discord" ? 1 : 0;
        RenderTargetSummary(); _draftTimer.Stop(); _draftTimer.Start();
    }
    private void ShowDestinations(object sender, RoutedEventArgs e) { SelectSettingsCategory("destinations"); SwitchView(SettingsView); }
    private void NewDestination(object sender, RoutedEventArgs e) { if (!_busy) ResetDestinationEditor(); }
    private string DestinationPlatformKey => DestinationPlatform.SelectedIndex switch { 1 => "discord", 2 => "vk", 3 => "deviantart", 4 => "floofgens", 5 => "blep.art", 6 => "e621", 7 => "vk-browser", 8 => "reddit", 9 => "joyreactor", 10 => "x", _ => "telegram" };
    private void ResetDestinationEditor()
    {
        _editingDestination = null; DestinationSettingsList.SelectedItem = null; DestinationName.Clear(); DestinationAddress.Clear(); DestinationTopic.Clear(); DestinationVkGroup.Clear(); DestinationSecret.Clear();
        LoadDeviantArtDestination(null);
        LoadVkIdDestination(null);
        LoadBrowserDestination(null);
        DestinationBooruUser.Clear(); DestinationBooruTags.Clear(); DestinationBooruSources.IsChecked = false;
        DestinationPlatform.SelectedIndex = 0; DestinationDemo.IsChecked = DestinationEnabled.IsChecked = true;
        DestinationPngOriginals.IsChecked = DestinationPngDiscussion.IsChecked = DestinationTelegramSpoiler.IsChecked = false;
        DestinationSpoiler.IsChecked = false; DestinationEmbeds.IsChecked = true; DestinationRating.SelectedIndex = 0;
        DestinationEditorHeading.Text = "Новое назначение"; UpdateDestinationEditorVisibility();
    }
    private void DestinationPlatformChanged(object sender, SelectionChangedEventArgs e) => UpdateDestinationEditorVisibility();
    private void UpdateDestinationEditorVisibility()
    {
        if (DestinationDiscordOptions is null || DestinationE621Rules is null || DestinationVkOAuthPanel is null || DestinationBrowserStatus is null) return;
        var platform = DestinationPlatformKey;
        DestinationSecretPanel.Visibility = platform == "telegram" || BrowserDestination.Supports(platform) || platform == "vk" && DestinationVkOAuth.IsChecked == true
            ? Visibility.Collapsed : Visibility.Visible;
        DestinationVkOAuthPanel.Visibility = platform == "vk" && DestinationVkOAuth.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
        DestinationSecretLabel.Text = platform switch { "vk" => "Пользовательский токен ВКонтакте", "deviantart" => "Client Secret DeviantArt", "floofgens" or "blep.art" or "e621" => "API-ключ " + PublishLimits.Name(platform), _ => "Webhook Discord — секретная ссылка" };
        DestinationTelegramPanel.Visibility = platform == "telegram" ? Visibility.Visible : Visibility.Collapsed;
        DestinationDiscordOptions.Visibility = platform == "discord" ? Visibility.Visible : Visibility.Collapsed;
        DestinationVkPanel.Visibility = platform == "vk" ? Visibility.Visible : Visibility.Collapsed;
        DestinationDeviantArtPanel.Visibility = platform == "deviantart" ? Visibility.Visible : Visibility.Collapsed;
        DestinationBooruPanel.Visibility = BooruClient.Supports(platform) ? Visibility.Visible : Visibility.Collapsed;
        DestinationE621Rules.Visibility = platform == "e621" ? Visibility.Visible : Visibility.Collapsed;
        UpdateBrowserDestination();
    }
    private void DestinationSettingsSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_busy || DestinationSettingsList.SelectedItem is not DestinationProfile profile) return;
        _editingDestination = profile.Id; DestinationEditorHeading.Text = "Изменить назначение";
        DestinationName.Text = profile.Name; DestinationPlatform.SelectedIndex = profile.Options.Platform switch { "discord" => 1, "vk" => 2, "deviantart" => 3, "floofgens" => 4, "blep.art" => 5, "e621" => 6, "vk-browser" => 7, "reddit" => 8, "joyreactor" => 9, "x" => 10, _ => 0 };
        LoadBrowserDestination(profile);
        DestinationBooruUser.Text = BooruClient.Supports(profile.Options.Platform) ? profile.Options.Chat : "";
        DestinationBooruTags.Text = profile.Options.BooruTags;
        DestinationBooruSources.IsChecked = profile.Options.BooruUseLinkedSources;
        DestinationVkGroup.Text = profile.Options.Platform == "vk" ? profile.Options.Chat : "";
        DestinationAddress.Text = profile.Options.Platform == "telegram" ? profile.Options.Chat : "";
        DestinationTopic.Text = profile.Options.TelegramTopicId?.ToString(CultureInfo.InvariantCulture) ?? "";
        DestinationPngOriginals.IsChecked = profile.Options.SendTelegramPngOriginals;
        DestinationPngDiscussion.IsChecked = profile.Options.TelegramPngInDiscussion;
        DestinationTelegramSpoiler.IsChecked = profile.Options.Platform == "telegram" && profile.Options.Spoiler;
        DestinationSecret.Password = profile.Options.Platform is "discord" or "vk" or "floofgens" or "blep.art" or "e621" ? SecretVault.LoadDestination(profile.Id) : "";
        LoadDeviantArtDestination(profile.Options.Platform == "deviantart" ? profile : null);
        LoadVkIdDestination(profile.Options.Platform == "vk" ? profile : null);
        DestinationDemo.IsChecked = profile.Options.Demo; DestinationEnabled.IsChecked = profile.Enabled;
        DestinationSpoiler.IsChecked = profile.Options.Spoiler; DestinationEmbeds.IsChecked = profile.Options.SuppressEmbeds;
        DestinationRating.SelectedIndex = RatingIndex(profile.Options.RatingRule); UpdateDestinationEditorVisibility();
    }
    private int? ReadDestinationTopic()
    {
        var topic = DestinationTopic.Text.Trim();
        if (topic.Length == 0) return null;
        if (!int.TryParse(topic, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
            throw new InvalidOperationException("Укажите положительный числовой ID темы Telegram или оставьте поле пустым.");
        return value;
    }

    private async void CheckAdditionalTelegramDestination(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (DestinationDemo.IsChecked != false)
        {
            StatusLabel.Text = "ДЕМО: проверку Telegram можно запустить после отключения деморежима в форме.";
            return;
        }
        await ShowTelegramAccessAsync(DestinationAddress.Text.Trim(), SecretVault.Load(), ReadDestinationTopic(), ct);
    });

    private async void SaveDestination(object sender, RoutedEventArgs e) => await RunOperation(SaveDestinationAsync);
    private async Task SaveDestinationAsync(CancellationToken ct)
    {
        var id = _editingDestination ?? Guid.NewGuid().ToString("N");
        if ((await _store.QueueAsync()).Any(j => j.Options.DestinationId == id && j.State == QueueState.Running)) throw new InvalidOperationException("Назначение сейчас отправляет пост. Дождитесь завершения перед изменением.");
        var name = DestinationName.Text.Trim(); if (name.Length is 0 or > 100) throw new InvalidOperationException("Введите название назначения до 100 символов.");
        var platform = DestinationPlatformKey;
        using var credentialLock = SecretVault.LockDestination(id);
        var demo = DestinationDemo.IsChecked != false; var rating = RatingRule(DestinationRating);
        var chat = DestinationAddress.Text.Trim(); var credential = ""; var secret = DestinationSecret.Password.Trim();
        DeviantArtAccess? paid = null;
        int? topicId = null;
        if (platform == "telegram")
        {
            topicId = ReadDestinationTopic();
            if (demo && chat.Length == 0) chat = "demo-" + id;
            else if (!Regex.IsMatch(chat, @"^(?:@[A-Za-z][A-Za-z0-9_]{3,}|-?[1-9]\d{0,30})$")) throw new InvalidOperationException("Укажите @имя или числовой ID канала или группы Telegram.");
            if (!demo) credential = TelegramClient.BotId(SecretVault.Load());
        }
        else if (BrowserDestination.Supports(platform))
        {
            chat = BrowserDestination.Target(platform, DestinationBrowserTarget.Text);
            credential = BrowserProfileFor(platform, chat) ?? "";
            if (!demo && credential.Length == 0)
                throw new InvalidOperationException("Войдите в отдельном браузере для этого назначения.");
            if (platform == "x") rating = "sfw";
            await WorkerProcess.RequireCompatibleIfRunningAsync();
        }
        else if (platform == "vk")
        {
            chat = VkClient.NormalizeGroup(DestinationVkGroup.Text);
            if (DestinationVkOAuth.IsChecked == true)
            {
                var session = await ReadVkIdDestinationAsync(id, demo, ct);
                if (session is not null)
                {
                    credential = demo ? session.UserId :
                        await new VkClient(_http, session.AccessToken, chat, session.UserId.Length > 0 ? session.UserId : null).InspectAsync(ct);
                    secret = System.Text.Json.JsonSerializer.Serialize(session with { UserId = credential });
                }
                else secret = "";
            }
            else if (!demo) credential = await new VkClient(_http, secret, chat).InspectAsync(ct);
            await WorkerProcess.RequireCompatibleIfRunningAsync();
        }
        else if (BooruClient.Supports(platform))
        {
            chat = BooruClient.NormalizeUsername(DestinationBooruUser.Text);
            if (!demo) credential = await new BooruClient(_http, platform, chat, secret, "").CheckAsync(ct);
            await WorkerProcess.RequireCompatibleIfRunningAsync();
        }
        else if (platform == "deviantart")
        {
            var session = await ReadDeviantArtDestinationAsync(id, demo, secret, ct);
            paid = ReadPaidAccess(session?.Username ?? "");
            chat = session?.UserId ?? "demo-" + id;
            credential = session?.UserId ?? "";
            secret = session is null ? "" : System.Text.Json.JsonSerializer.Serialize(session);
            await WorkerProcess.RequireCompatibleIfRunningAsync();
        }
        else if (secret.Length > 0)
        {
            var endpoint = DiscordEndpoint.Parse(secret); credential = endpoint.Id;
            if (!demo) chat = (await new DiscordClient(_http, endpoint, "").InspectAsync(ct)).ChannelId;
            else chat = "demo-" + id;
        }
        else if (!demo) throw new InvalidOperationException("Укажите webhook Discord.");
        else chat = "demo-" + id;
        var previous = _destinations.FirstOrDefault(profile => profile.Id == id);
        var gallery = platform == "deviantart" && previous?.Options.Chat == chat
            ? (DeviantArtGalleryPicker.SelectedItem as DeviantArtGallery)?.Id ?? "" : "";
        var spoiler = platform == "telegram" ? DestinationTelegramSpoiler.IsChecked == true : DestinationSpoiler.IsChecked == true;
        var options = new AppOptions(demo, chat, platform, spoiler, DestinationEmbeds.IsChecked != false, DestinationId: id, RatingRule: rating, TelegramTopicId: topicId,
            SendTelegramPngOriginals: platform == "telegram" && (DestinationPngOriginals.IsChecked == true || DestinationPngDiscussion.IsChecked == true),
            TelegramPngInDiscussion: platform == "telegram" && DestinationPngDiscussion.IsChecked == true,
            DeviantArtAccess: paid,
            DeviantArtAiGenerated: DeviantArtAiGenerated.IsChecked == true, DeviantArtNoAi: DeviantArtNoAi.IsChecked == true,
            BooruTags: BooruClient.Supports(platform) ? string.Join(" ", BooruClient.Tags(DestinationBooruTags.Text, null)) : "", DeviantArtGalleryId: gallery,
            BooruUseLinkedSources: BooruClient.Supports(platform) && DestinationBooruSources.IsChecked == true,
            BrowserFlair: platform == "reddit" ? DestinationRedditFlair.Text.Trim() : "",
            BrowserTags: platform == "joyreactor" ? string.Join(", ", BrowserDestination.Tags(DestinationJoyTags.Text)) : "",
            BrowserMatureTags: platform == "joyreactor" ? string.Join(", ", BrowserDestination.Tags(DestinationJoyMatureTags.Text)) : "");
        if (paid != null && gallery.Length > 0) throw new InvalidOperationException("Для платного доступа выберите основную галерею DeviantArt.");
        if (options.TelegramPngInDiscussion && options.TelegramTopicId is not null)
            throw new InvalidOperationException("Обсуждение PNG доступно для канала. Для темы форума выберите ответ на пост.");
        if (_destinations.Any(p => p.Id != id && p.Options.Platform == platform && p.Options.Chat == chat && p.Options.TelegramTopicId == topicId && p.Options.Demo == demo)) throw new InvalidOperationException("Такое назначение уже есть в списке.");
        if (!demo && ((platform == "telegram" && !_options.Demo && _options.Chat == chat && _options.TelegramTopicId == topicId) || (platform == "discord" && !_discord.Demo && _discord.ChannelId == chat))) throw new InvalidOperationException("Это назначение уже используется как основное подключение.");
        if (_destinations.FirstOrDefault(p => p.Id == id)?.Options.TelegramTopicId != topicId)
            await WorkerProcess.RequireCompatibleIfRunningAsync();
        var profile = new DestinationProfile(id, name, options, credential, DestinationEnabled.IsChecked != false);
        var updated = _destinations.Where(p => p.Id != id).Append(profile).ToArray();
        ct.ThrowIfCancellationRequested(); MainContent.IsEnabled = false;
        await MigrationSettingsCommit.ApplyAsync(_store, new() { ["destinations"] = updated },
            new() { ["destination:" + id] = platform is "discord" or "vk" or "deviantart" or "floofgens" or "blep.art" or "e621" ? secret : "" });
        _destinations = updated; RefreshDestinations(); ResetDestinationEditor(); RenderTargetSummary();
        StatusLabel.Text = "Назначение сохранено. Сообщения не публиковались.";
    }
    private async void DeleteDestination(object sender, RoutedEventArgs e)
    {
        if (_busy || _editingDestination is not { } id) return;
        if (MessageBox.Show(this, "Удалить назначение и его сохранённые данные подключения? Редактирование старых сообщений через это назначение станет недоступно. Чтобы сохранить его, вместо удаления снимите флажок «Назначение включено».", "Удаление назначения", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await RunOperation(async _ =>
        {
            if ((await _store.QueueAsync()).Any(j => j.Options.DestinationId == id && j.State is QueueState.Pending or QueueState.Paused or QueueState.Running)) throw new InvalidOperationException("Сначала завершите или отмените задания этого назначения.");
            MainContent.IsEnabled = false;
            var updated = _destinations.Where(p => p.Id != id).ToArray();
            using var credentialLock = SecretVault.LockDestination(id);
            await _store.SaveDocumentAsync("destinations", updated); SecretVault.DeleteDestination(id);
            _destinations = updated; _extraSelected.Remove(id); await SaveDraftAsync();
            RefreshDestinations(); ResetDestinationEditor(); RenderTargetSummary(); StatusLabel.Text = "Назначение удалено.";
        });
    }
}
