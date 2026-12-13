using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private string DestinationPlatformKey => _destinationShortcut == "vk" && VkRoute?.SelectedValue is "vk-browser"
        ? "vk-browser" : _destinationShortcut ?? "telegram";

    private void VkRouteChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_destinationShortcut == "vk") UpdateDestinationEditorVisibility();
    }

    private void ShowDestinations(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var sites = Platforms.Where(PlatformOn).OrderBy(Rank).ToArray();
        var selected = SelectedDestinationCandidates().Select(c => PlatformKey(c.Options.Platform)).Distinct().ToArray();
        SettingsSearch.Clear();
        SwitchView(SettingsView);
        SelectSettingsCategory(selected.Length == 1 ? selected[0] : sites.FirstOrDefault() ?? "modules");
    }

    private sealed record ChannelCard(string Id, string Title, string[] Labels, bool Enabled, bool NeedsSetup, string Details)
    {
        public string Status => !Enabled ? "Отключено" : NeedsSetup ? "Настроить" : "Включено";
        public string Action => $"Изменить · {Title} · {Status}";
    }

    private static bool NeedsConnection(DestinationProfile profile, string botId) =>
        profile.Options.Demo || profile.Options.Platform == "telegram" &&
        (botId.Length == 0 || profile.Id.Length > 0 && profile.CredentialId != botId);

    private static ChannelCard DescribeChannel(DestinationProfile profile, string botId)
    {
        var options = profile.Options;
        var telegram = options.Platform == "telegram";
        var title = profile.Name;
        if (string.IsNullOrWhiteSpace(title) || title == options.Chat && long.TryParse(title, out _))
        {
            var kind = telegram ? "Канал" : PublishLimits.Name(options.Platform);
            title = options.Chat.Length > 4 ? $"{kind} …{options.Chat[^4..]}" : kind;
        }
        var labels = new List<string> { DestinationRouting.RatingName(options.RatingRule) };
        if (options.Platform is "vk" or "vk-browser") labels.Add(options.Platform == "vk" ? "API" : "Браузер");
        if (options.TelegramTopicId is int topic && !title.EndsWith($"Тема {topic}", StringComparison.OrdinalIgnoreCase))
            labels.Add($"Тема {topic}");
        if (options.SendTelegramPngOriginals) labels.Add(options.TelegramPngInDiscussion ? "PNG в обсуждение" : "PNG в ответ");
        if (options.Spoiler) labels.Add("Спойлер");
        var setup = NeedsConnection(profile, botId);
        if (setup && !profile.Enabled) labels.Add("Нужно подключить");
        return new(profile.Id, title, labels.ToArray(), profile.Enabled, setup, profile.SettingsSummary);
    }

    private void LoadSiteSettings(string site)
    {
        var (code, color) = PlatformBadge(site);
        DestinationBadge.Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(color)!;
        DestinationCode.Text = code;
        DestinationPageTitle.Text = PublishLimits.Name(site);
        SettingsDiscordPanel.Visibility = Visible(site == "discord");
        VkRoute.Visibility = Visible(site == "vk");
        TelegramAdvanced.IsExpanded = false;
        if (site == "telegram") LoadBotSettings();
        ResetDestinationEditor();
        ShowChannelOverview(site);
    }

    private void LoadBotSettings()
    {
        TokenInput.Password = SecretVault.Load();
        var saved = TokenInput.Password.Length > 0;
        BotState.Text = saved ? "Токен сохранён · общий для всех каналов" : "Подключите одного бота для всех каналов";
        ManageBotButton.Visibility = Visible(saved);
        ManageBotButton.Content = "Управлять";
        BotDetails.Visibility = Visible(!saved);
    }

    private void ToggleBotSettings(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (BotDetails.IsVisible)
        {
            LoadBotSettings();
            if (DestinationForm.IsVisible) ShowChannelEditor(true);
        }
        else
        {
            BotDetails.Visibility = Visibility.Visible;
            ManageBotButton.Content = "Отмена";
            TokenInput.Focus();
        }
    }

    private void ShowChannelOverview(string site)
    {
        ShowChannelEditor(false);
        var botId = site == "telegram" ? TokenInput.Password.Split(':', 2)[0] : "";
        var cards = SiteProfiles(site).Select(profile => DescribeChannel(profile, botId)).ToArray();
        var (section, add, save) = site switch
        {
            "telegram" => ("Каналы и группы", "Добавить канал или группу", "Сохранить канал"),
            "discord" => ("Вебхуки", "Добавить вебхук", "Сохранить вебхук"),
            "vk" => ("Сообщества", "Добавить сообщество", "Сохранить сообщество"),
            _ => ("Подключения", "Добавить подключение", "Сохранить подключение")
        };
        DestinationListTitle.Text = cards.Length == 0 ? section : $"{section} · {cards.Length}";
        AddDestinationButton.ToolTip = add;
        System.Windows.Automation.AutomationProperties.SetName(AddDestinationButton, add);
        SaveDestinationButton.Content = save;
        DestinationSettingsList.ItemsSource = cards;
        DestinationEmpty.Visibility = Visible(cards.Length == 0);
        DestinationEmptyText.Text = site switch
        {
            "telegram" when botId == "" => "Сначала сохраните токен бота, затем добавьте канал.",
            "telegram" => "Добавьте канал, группу или тему форума.",
            "discord" => "Добавьте вебхук для первого канала Discord.",
            "vk" => "Добавьте сообщество через API или браузер.",
            _ => "Добавьте первое подключение."
        };
    }

    private void ChannelFieldsChanged(object sender, SizeChangedEventArgs e) => FitChannelFields();

    private void FitChannelFields()
    {
        // Keep both the address and the longest PNG choice legible as the user scales the font.
        var paired = _destinationShortcut == "telegram" && ChannelAddressFields.ActualWidth >= 480 * Math.Max(1, _prefs.Font / 100d);
        ChannelAddressFields.Columns = ChannelDeliveryFields.Columns = paired ? 2 : 1;
        ChannelNameField.Margin = ChannelRatingField.Margin = paired ? new Thickness(0, 0, 8, 0) : default;
        TelegramAddressField.Margin = TelegramMediaOptions.Margin = paired ? new Thickness(8, 0, 0, 0) : default;
    }

    private void ShowChannelEditor(bool editing)
    {
        var telegram = _destinationShortcut == "telegram";
        DestinationOverview.Visibility = Visible(!editing);
        DestinationForm.Visibility = Visible(editing);
        if (editing) FitChannelFields();
        TelegramAdvanced.Visibility = Visible(telegram && !editing);
        SettingsTelegramPanel.Visibility = Visible(telegram && (!editing || BotDetails.Visibility == Visibility.Visible));
        SettingsContentScroll.ScrollToTop();
    }

    private void NewDestination(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        StatusLabel.Text = "";
        ResetDestinationEditor();
        ShowChannelEditor(true);
        if (SettingsTelegramPanel.IsVisible) TokenInput.Focus();
        else if (_destinationShortcut == "telegram") DestinationAddress.Focus();
        else DestinationName.Focus();
    }

    private void CancelDestination(object sender, RoutedEventArgs e)
    {
        if (_busy || _destinationShortcut is not { } site) return;
        StatusLabel.Text = "";
        LoadSiteSettings(site);
        AddDestinationButton.Focus();
    }

    private void EditDestination(object sender, RoutedEventArgs e)
    {
        if (_busy || _destinationShortcut is not { } site || sender is not Button { DataContext: ChannelCard card }) return;
        var profile = SiteProfiles(site).FirstOrDefault(p => p.Id == card.Id);
        if (profile == null) return;
        LoadDestinationEditor(profile, card.NeedsSetup);
        ShowChannelEditor(true);
        if (SettingsTelegramPanel.IsVisible) TokenInput.Focus();
        else DestinationName.Focus();
    }

    private string SavedBot()
    {
        var token = SecretVault.Load();
        if (token.Length == 0 || token != TokenInput.Password.Trim())
        {
            SettingsTelegramPanel.Visibility = BotDetails.Visibility = Visibility.Visible;
            ManageBotButton.Content = "Отмена";
            SettingsContentScroll.ScrollToTop();
            TokenInput.Focus();
            throw new InvalidOperationException("Сначала нажмите «Проверить и сохранить бота».");
        }
        return token;
    }

    private async void SaveBot(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (App.SmokeTest) return;
        var token = TokenInput.Password.Trim();
        var id = TelegramClient.BotId(token);
        var previous = SecretVault.Load();
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Проверяю бота…";
        var name = await new TelegramClient(_http, token).CheckAsync(ct);
        if (previous.Length > 0 && !previous.StartsWith(id + ":", StringComparison.Ordinal))
        {
            if ((await _store.QueueAsync()).Any(j => j.Options.Platform == "telegram" && j.State == QueueState.Running))
                throw new InvalidOperationException("Дождитесь завершения отправки в Telegram перед заменой бота.");
            if (MessageBox.Show(this, $"Заменить бота на {name} для всех каналов? Задания прежнего бота будут приостановлены. Проверьте права и сохраните каналы заново.",
                "Замена бота", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                TokenInput.Password = previous;
                StatusLabel.Text = "Бот не изменён.";
                return;
            }
        }
        ct.ThrowIfCancellationRequested();
        SecretVault.Save(token);
        LoadBotSettings();
        BotState.Text = $"{name} · общий для всех каналов";
        AccessResult.Visibility = Visibility.Collapsed;
        if (DestinationForm.IsVisible)
        {
            ShowChannelEditor(true);
            StatusLabel.Text = $"Бот {name} сохранён. Проверьте права и сохраните канал.";
        }
        else
        {
            ShowChannelOverview("telegram");
            StatusLabel.Text = $"Бот {name} сохранён. Добавьте канал или выберите его в списке.";
        }
    });

    private async Task SaveExistingChannelAsync(DestinationProfile profile, string secret, DiscordWebhookInfo? webhook)
    {
        await WorkerProcess.RequireCompatibleIfRunningAsync("Перезапустите фоновую отправку перед изменением канала.");
        if (profile.Options.Platform == "telegram")
        {
            var options = profile.Options with { DestinationName = profile.Name, Disabled = !profile.Enabled };
            await _store.SaveDocumentAsync("options", options);
            _options = options;
        }
        else
        {
            var discord = new DiscordOptions(profile.Options.Demo, profile.CredentialId, profile.Options.Chat,
                webhook?.GuildId ?? _discord.GuildId, profile.Name, profile.Options.Spoiler, profile.Options.SuppressEmbeds,
                profile.Options.RatingRule, !profile.Enabled);
            await MigrationSettingsCommit.ApplyAsync(_store, new() { ["discord-options"] = discord }, new() { ["discord"] = secret });
            _discord = discord;
        }
    }

    private async Task RemoveExistingChannelAsync(string site)
    {
        if (site == "telegram")
        {
            await _store.SaveDocumentAsync("options", new AppOptions());
            _options = new();
            TargetTelegram.IsChecked = false;
        }
        else
        {
            await MigrationSettingsCommit.ApplyAsync(_store, new() { ["discord-options"] = new DiscordOptions() }, new() { ["discord"] = "" });
            _discord = new();
            TargetDiscord.IsChecked = false;
        }
    }
}
