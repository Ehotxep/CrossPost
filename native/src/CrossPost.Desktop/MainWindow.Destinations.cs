using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public record DestinationChoice(DestinationProfile Profile, bool Selected, bool Eligible)
{
    public string Title => $"{PublishLimits.Name(Profile.Options.Platform)} · {Profile.Name}";
    public string Detail => !Profile.Enabled ? "Отключено" : !Eligible ? "Не подходит рейтингу" :
        DestinationRouting.RatingName(Profile.Options.RatingRule) +
        (Profile.Options.TelegramTopicId is int topic ? $" · тема {topic}" : "");
    public string Label => Title + " · " + Detail;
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
        RefreshDestinations();
        if (_destinationShortcut is { } site) LoadSiteSettings(site);
    }
    private void RefreshDestinations()
    {
        if (ExtraDestinations is null) return;
        _refreshingDestinations = true;
        try
        {
            ExtraDestinations.ItemsSource = _destinations.Where(p => PlatformOn(p.Options.Platform) && (App.SmokeTest || !p.Options.Demo))
                .OrderBy(p => Rank(p.Options.Platform)).Select(p => new DestinationChoice(p, _extraSelected.Contains(p.Id), p.Enabled && DestinationRouting.Accepts(p.Options, SelectedBlueskyLabel))).ToArray();
        }
        finally { _refreshingDestinations = false; }
        RefreshSettingsConnections();
    }
    private void ExtraDestinationChanged(object sender, RoutedEventArgs e)
    {
        if (_refreshingDestinations || !_loaded || sender is not CheckBox { DataContext: DestinationChoice choice } box) return;
        if (!ExtraDestinations.Items.Cast<DestinationChoice>().Any(item => ReferenceEquals(item, choice))) return;
        if ((box.IsChecked == true) == _extraSelected.Contains(choice.Profile.Id)) return;
        if (box.IsChecked == true) _extraSelected.Add(choice.Profile.Id); else _extraSelected.Remove(choice.Profile.Id);
        if (box.IsChecked == true)
        {
            if (choice.Profile.Options.Platform is "telegram" or "discord")
                PlatformPicker.SelectedIndex = choice.Profile.Options.Platform == "discord" ? 1 : 0;
            StudioPicker.SelectedItem = StudioPicker.Items.OfType<StudioTarget>()
                .FirstOrDefault(t => t.Options.DestinationId == choice.Profile.Id);
        }
        RenderTargetSummary(); _draftTimer.Stop(); _draftTimer.Start();
    }
    private void ResetDestinationEditor()
    {
        _editingDestination = null; DestinationSettingsList.SelectedItem = null; DestinationName.Clear(); DestinationAddress.Clear(); DestinationTopic.Clear(); DestinationVkGroup.Clear(); DestinationSecret.Clear();
        LoadDeviantArtDestination(null);
        LoadVkIdDestination(null);
        LoadBrowserDestination(null);
        DestinationBooruUser.Clear(); DestinationBooruTags.Clear(); DestinationBooruSources.IsChecked = false;
        TopicDetails.IsExpanded = false;
        VkRoute.IsEnabled = true;
        VkRoute.SelectedIndex = 0;
        DestinationEnabled.IsChecked = true;
        DeleteDestinationButton.Visibility = ReconnectHint.Visibility = Visibility.Collapsed;
        DestinationPngOriginals.IsChecked = DestinationPngDiscussion.IsChecked = DestinationTelegramSpoiler.IsChecked = false;
        DestinationSpoiler.IsChecked = false; DestinationEmbeds.IsChecked = true; DestinationRating.SelectedIndex = 0;
        DestinationEditorHeading.Text = _destinationShortcut switch
        {
            "telegram" => "Новый канал или группа", "discord" => "Новый вебхук", "vk" => "Новое сообщество", _ => "Новое подключение"
        };
        UpdateDestinationEditorVisibility();
    }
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
        if (DestinationSettingsList.SelectedItem is not DestinationProfile profile ||
            _destinationShortcut != PlatformKey(profile.Options.Platform)) return;
        _editingDestination = profile.Id;
        StatusLabel.Text = "";
        DestinationEditorHeading.Text = $"Настройки · {profile.Name}";
        TopicDetails.IsExpanded = profile.Options.TelegramTopicId.HasValue;
        DestinationName.Text = profile.Name;
        VkRoute.IsEnabled = false;
        VkRoute.SelectedValue = profile.Options.Platform == "vk-browser" ? "vk-browser" : "vk";
        DeleteDestinationButton.Visibility = Visibility.Visible;
        ReconnectHint.Visibility = Visible(profile.Options.Demo);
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
        DestinationEnabled.IsChecked = profile.Enabled;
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
        if (App.SmokeTest) return;
        MainContent.IsEnabled = false;
        await ShowTelegramAccessAsync(DestinationSettings.TelegramChat(DestinationAddress.Text), SavedBot(), ReadDestinationTopic(), ct);
    });

    private async void SaveDestination(object sender, RoutedEventArgs e) => await RunOperation(SaveDestinationAsync);
    private async Task SaveDestinationAsync(CancellationToken ct)
    {
        var platform = DestinationPlatformKey;
        var site = PlatformKey(platform);
        if (site != _destinationShortcut || !PlatformOn(site)) throw new InvalidOperationException("Откройте настройки площадки.");
        var id = _editingDestination ?? Guid.NewGuid().ToString("N");
        var previous = SiteProfiles(site).FirstOrDefault(profile => profile.Id == id);
        if (_editingDestination != null && previous?.Options.Platform != platform)
            throw new InvalidOperationException("Подключение изменилось. Откройте его заново.");
        if (_busy) MainContent.IsEnabled = false;
        if ((await _store.QueueAsync()).Any(j => j.Options.Platform == platform && j.Options.DestinationId == id && j.State == QueueState.Running))
            throw new InvalidOperationException("Дождитесь завершения отправки перед изменением подключения.");
        var name = DestinationName.Text.Trim();
        if (name.Length > 100) throw new InvalidOperationException("Название должно быть не длиннее 100 символов.");
        using var credentialLock = id.Length > 0 ? SecretVault.LockDestination(id) : null;
        DiscordWebhookInfo? webhook = null;
        var demo = App.SmokeTest; var rating = RatingRule(DestinationRating);
        var chat = DestinationAddress.Text.Trim(); var credential = ""; var secret = DestinationSecret.Password.Trim();
        DeviantArtAccess? paid = null;
        int? topicId = null;
        if (platform == "telegram")
        {
            topicId = ReadDestinationTopic();
            if (demo && chat.Length == 0) chat = "demo-" + id;
            else chat = DestinationSettings.TelegramChat(chat);
            if (!demo) credential = TelegramClient.BotId(SavedBot());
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
            if (!demo)
            {
                webhook = await new DiscordClient(_http, endpoint, "").InspectAsync(ct);
                chat = webhook.ChannelId;
            }
            else chat = "demo-" + id;
        }
        else if (!demo) throw new InvalidOperationException("Укажите webhook Discord.");
        else chat = "demo-" + id;
        if (name.Length == 0) name = webhook?.Name ?? (chat.Length is > 0 and <= 100 ? chat : PublishLimits.Name(platform));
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
        if (SiteProfiles(site).Any(p => p.Id != id && DestinationSettings.SameChannel(p.Options, options) && p.Options.Demo == demo))
            throw new InvalidOperationException("Канал уже есть в списке. Выберите его, чтобы изменить настройки.");
        if (previous?.Options.TelegramTopicId != topicId)
            await WorkerProcess.RequireCompatibleIfRunningAsync();
        var profile = new DestinationProfile(id, name, options, credential, DestinationEnabled.IsChecked != false);
        ct.ThrowIfCancellationRequested();
        if (id.Length == 0) await SaveExistingChannelAsync(profile, secret, webhook);
        else
        {
            var updated = previous == null ? [.. _destinations, profile] :
                _destinations.Select(p => p.Id == id ? profile : p).ToArray();
            await MigrationSettingsCommit.ApplyAsync(_store, new() { ["destinations"] = updated },
                new() { ["destination:" + id] = platform is "discord" or "vk" or "deviantart" or "floofgens" or "blep.art" or "e621" ? secret : "" });
            _destinations = updated;
        }
        RefreshDestinations();
        LoadSiteSettings(site, id);
        SettingsContentScroll.ScrollToTop();
        RenderTargetSummary();
        StatusLabel.Text = $"Сохранено · {name}. Сообщения не публиковались.";
    }
    private async void DeleteDestination(object sender, RoutedEventArgs e)
    {
        if (_busy || _editingDestination is not { } id) return;
        var site = _destinationShortcut!;
        var platform = DestinationPlatformKey;
        var profile = SiteProfiles(site).Single(p => p.Id == id);
        var keep = platform == "telegram" ? " Бот останется подключённым." : "";
        if (MessageBox.Show(this, $"Удалить «{profile.Name}»?{keep} Редактирование старых постов может стать недоступным. Чтобы сохранить подключение, снимите флажок «Доступно для публикации».",
            "Удалить подключение", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunOperation(async _ =>
        {
            MainContent.IsEnabled = false;
            if ((await _store.QueueAsync()).Any(j => j.Options.Platform == platform && j.Options.DestinationId == id &&
                j.State is QueueState.Pending or QueueState.Paused or QueueState.Running))
                throw new InvalidOperationException("Сначала завершите или отмените задания этого канала.");
            if (id.Length == 0) await RemoveExistingChannelAsync(site);
            else
            {
                var updated = _destinations.Where(p => p.Id != id).ToArray();
                using var credentialLock = SecretVault.LockDestination(id);
                await MigrationSettingsCommit.ApplyAsync(_store, new() { ["destinations"] = updated }, new() { ["destination:" + id] = "" });
                _destinations = updated;
                _extraSelected.Remove(id);
            }
            RefreshDestinations();
            LoadSiteSettings(site);
            SettingsContentScroll.ScrollToTop();
            RenderTargetSummary();
            await SaveDraftAsync();
            StatusLabel.Text = "Подключение удалено." + keep;
        });
    }
}
