using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private DiscordOptions _discord = new();
    private AppOptions CurrentOptions => PlatformPicker?.SelectedIndex switch { 1 => _discord.PublishOptions, 2 => _bluesky.PublishOptions with { ContentLabel = SelectedBlueskyLabel }, _ => _options };
    private string CurrentPlatformLabel => PublishLimits.Name(CurrentOptions.Platform);
    private string CurrentCredentialId => CurrentOptions.Platform switch { "discord" => DiscordEndpoint.Parse(SecretVault.Load("discord")).Id, "bluesky" => _bluesky.Did, _ => TelegramClient.BotId(SecretVault.Load()) };
    private static bool CanEdit(Publication? publication) => publication?.Platform is ("telegram" or "discord" or "vk") && publication.PendingMediaPath is null && publication.Delivery.Kind != "telegram-forward" && (publication.Delivery.EditMessageId is not null || publication.Delivery.RemoteMessageId is not null);
    private async Task InitializeDiscordAsync()
    {
        _discord = await _store.ReadDocumentAsync<DiscordOptions>("discord-options") ?? new();
        if (App.SmokeTest) _discord = _discord with { Demo = true };
    }
    private void PlatformChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        ImportedTextPicker.SelectedIndex = 0;
        LoadPlatformTextEditor(); ApplyMode(); UpdatePreview(); UpdateBlueskyControls();
    }
    private async void CheckDiscord(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (App.SmokeTest) { StatusLabel.Text = "ДЕМО Discord: сетевые запросы отключены."; return; }
        var endpoint = DiscordEndpoint.Parse(DestinationSecret.Password.Trim());
        var info = await new DiscordClient(_http, endpoint, "").InspectAsync(ct);
        StatusLabel.Text = $"Вебхук доступен · {info.Name} · канал {info.ChannelId}. Сообщения не отправлялись.";
    });
}
