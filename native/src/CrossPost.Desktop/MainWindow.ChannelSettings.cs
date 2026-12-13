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

    private void LoadSiteSettings(string site, string? selectedId = null)
    {
        var profiles = SiteProfiles(site).ToArray();
        DestinationPageTitle.Text = PublishLimits.Name(site);
        SettingsTelegramPanel.Visibility = TelegramAdvanced.Visibility = Visible(site == "telegram");
        SettingsDiscordPanel.Visibility = Visible(site == "discord");
        VkRoute.Visibility = Visible(site == "vk");
        if (site == "telegram")
        {
            TokenInput.Password = SecretVault.Load();
            BotDetails.IsExpanded = TokenInput.Password.Length == 0;
            BotDetails.Header = BotDetails.IsExpanded ? "Подключить бота" : "Токен сохранён · проверить или заменить";
        }
        var (section, add, save) = site switch
        {
            "telegram" => ("Каналы и группы", "Добавить канал или группу", "Сохранить канал"),
            "discord" => ("Вебхуки", "Добавить вебхук", "Сохранить вебхук"),
            "vk" => ("Сообщества", "Добавить сообщество", "Сохранить сообщество"),
            _ => ("Подключения", "Добавить подключение", "Сохранить подключение")
        };
        DestinationListTitle.Text = $"{section} · {profiles.Length}";
        DestinationListTitle.Visibility = Visible(profiles.Length > 0);
        AddDestinationButton.Content = "+ " + add;
        SaveDestinationButton.Content = save;
        DestinationSettingsList.Visibility = AddDestinationButton.Visibility = Visible(profiles.Length > 0);
        DestinationSettingsList.ItemsSource = profiles;
        ResetDestinationEditor();
        if (profiles.Length == 0) return;
        var selected = profiles.FirstOrDefault(p => p.Id == selectedId) ?? profiles[0];
        DestinationSettingsList.SelectedItem = selected;
        DestinationSettingsList.ScrollIntoView(selected);
    }

    private void NewDestination(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        StatusLabel.Text = "";
        ResetDestinationEditor();
        if (_destinationShortcut == "telegram") DestinationAddress.Focus();
        else DestinationName.Focus();
        DestinationForm.BringIntoView();
    }

    private string SavedBot()
    {
        var token = SecretVault.Load();
        if (token.Length == 0 || token != TokenInput.Password.Trim())
        {
            BotDetails.IsExpanded = true;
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
        BotDetails.Header = $"{name} · проверить или заменить";
        BotDetails.IsExpanded = false;
        StatusLabel.Text = $"Бот {name} сохранён. Добавьте канал или выберите его в списке.";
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
