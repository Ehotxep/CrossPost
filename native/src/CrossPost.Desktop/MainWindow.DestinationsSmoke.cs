using System.IO;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private void OpenChannelCard(string id)
    {
        UpdateLayout();
        var card = DesignChildren<Button>(DestinationSettingsList)
            .Single(b => b.DataContext is ChannelCard item && item.Id == id);
        if (!card.IsVisible) throw new InvalidOperationException("The channel cannot be selected from the overview");
        card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UpdateLayout();
        if (_editingDestination != id || DestinationOverview.IsVisible || !DestinationForm.IsVisible || !SaveDestinationButton.IsVisible)
            throw new InvalidOperationException("Channel card did not open its own settings");
    }

    private async Task RunDestinationsSmokeAsync()
    {
        SelectSettingsCategory("telegram"); SwitchView(SettingsView);
        if (!SettingsDestinationsPanel.IsVisible) throw new InvalidOperationException("Destination navigation failed");
        NewDestination(this, new()); DestinationName.Text = "Telegram SFW"; DestinationAddress.Text = "-100111"; DestinationRating.SelectedIndex = 1;
        await SaveDestinationAsync(CancellationToken.None);
        NewDestination(this, new()); DestinationName.Text = "Telegram 18+"; DestinationAddress.Text = "-100222"; DestinationTopic.Text = "77"; DestinationPngMode.SelectedIndex = 1; DestinationRating.SelectedIndex = 2;
        await SaveDestinationAsync(CancellationToken.None);
        SelectSettingsCategory("discord"); NewDestination(this, new()); DestinationName.Text = "Discord Art";
        const string secret = "https://discord.com/api/webhooks/123456789/abcdefghijklmnopqrstuvwxyz123456789";
        DestinationSecret.Password = secret;
        await SaveDestinationAsync(CancellationToken.None);
        var discord = _destinations.Single(p => p.Options.Platform == "discord");
        if (SecretVault.LoadDestination(discord.Id) != secret || SecretVault.Load("discord").Length != 0)
            throw new InvalidOperationException("Webhook destination secret leaked into the primary connection");
        SelectSettingsCategory("vk"); NewDestination(this, new()); DestinationName.Text = "VK Art";
        DestinationVkGroup.Text = "-42";
        const string vkToken = "vk1.a.isolated-test-token";
        DestinationSecret.Password = vkToken;
        await SaveDestinationAsync(CancellationToken.None);
        var vk = _destinations.Single(p => p.Options.Platform == "vk");
        if (SecretVault.LoadDestination(vk.Id) != vkToken || vk.Options.Chat != "42")
            throw new InvalidOperationException("VK destination did not normalize its group or protect the token");
        OpenChannelCard(vk.Id);
        DestinationVkOAuth.IsChecked = true;
        UpdateDestinationEditorVisibility();
        if (!DestinationVkOAuthPanel.IsVisible || DestinationSecretPanel.IsVisible)
            throw new InvalidOperationException("VK ID controls are not available in the VK destination");
        DestinationVkOAuth.IsChecked = false;
        SelectSettingsCategory("deviantart"); NewDestination(this, new()); DestinationName.Text = "DeviantArt demo";
        DeviantArtAiGenerated.IsChecked = false;
        await SaveDestinationAsync(CancellationToken.None);
        var deviantArt = _destinations.Single(p => p.Options.Platform == "deviantart");
        if (SecretVault.LoadDestination(deviantArt.Id).Length != 0 || deviantArt.Options.DeviantArtAiGenerated)
            throw new InvalidOperationException("DeviantArt did not preserve demo mode or its AI setting");
        SelectSettingsCategory("floofgens"); NewDestination(this, new()); DestinationName.Text = "floofgens demo";
        DestinationBooruUser.Text = "Example_Artist"; DestinationBooruTags.Text = "tag_one tag_two tag_three";
        DestinationBooruSources.IsChecked = true;
        const string floofgensKey = "floofgens-fixture-key";
        DestinationSecret.Password = floofgensKey;
        await SaveDestinationAsync(CancellationToken.None);
        var floofgens = _destinations.Single(p => p.Options.Platform == "floofgens");
        if (floofgens.Options.Chat != "example_artist" || SecretVault.LoadDestination(floofgens.Id) != floofgensKey)
            throw new InvalidOperationException("floofgens destination did not save credentials separately");
        foreach (var platform in new[] { "blep.art", "e621" })
        {
            SelectSettingsCategory(platform); NewDestination(this, new()); DestinationName.Text = platform + " demo";
            DestinationBooruUser.Text = "Example_Artist"; DestinationBooruTags.Text = "first second third";
            DestinationSecret.Password = platform + "-fixture-key";
            await SaveDestinationAsync(CancellationToken.None);
            var profile = _destinations.Single(p => p.Options.Platform == platform);
            if (SecretVault.LoadDestination(profile.Id) != platform + "-fixture-key")
                throw new InvalidOperationException("Booru destination key was stored under the wrong site");
        }
        // Re-read settings to verify they survive a fresh window; secrets never go into documents.
        await InitializeDestinationsAsync();
        if (_destinations.Length != 8 || MainTargets.Children.OfType<System.Windows.Controls.CheckBox>().Count(b => b.Tag is DestinationProfile) != 8) throw new InvalidOperationException("Saved destinations lost");
        SelectSettingsCategory("telegram");
        if (DestinationSettingsList.Items.Count != 2 || DestinationSecret.Password.Length != 0 ||
            !SettingsTelegramPanel.IsVisible || DestinationDiscordOptions.IsVisible)
            throw new InvalidOperationException("Telegram shows settings from another service");
        OpenChannelCard(_destinations.Single(p => p.Options.Chat == "-100222").Id);
        if (DestinationTopic.Text != "77" || DestinationPngMode.SelectedIndex != 1) throw new InvalidOperationException("Saved topic is missing from the destination editor");
        var json = System.Text.Json.JsonSerializer.Serialize(_destinations);
        if (json.Contains("abcdefghijklmnopqrstuvwxyz") || json.Contains(vkToken) || json.Contains(floofgensKey)) throw new InvalidOperationException("Webhook secret present in settings JSON");
        foreach (var profile in _destinations.Where(p => !BooruClient.Supports(p.Options.Platform))) _extraSelected.Add(profile.Id);
        TargetTelegram.IsChecked = TargetDiscord.IsChecked = TargetBluesky.IsChecked = false;
        BlueskyRating.SelectedIndex = 2; RefreshDestinations();
        var targets = SelectedTargets();
        if (targets.Length != 3 || targets.Any(t => t.Options.Chat == "-100111" || t.Options.Platform == "deviantart")) throw new InvalidOperationException("Rating filter selected a wrong channel");
        var jobs = await new QueuePlanner(_store).AddBatchAsync(CurrentDraft, targets, DateTimeOffset.UtcNow.AddSeconds(20));
        if (jobs.Single(j => j.Options.Platform == "telegram").Options.TelegramTopicId != 77)
            throw new InvalidOperationException("Queued Telegram destination lost its topic");
        await _store.SaveDocumentAsync("destination-worker-smoke-ids", jobs.Select(j => j.Id).ToArray());
        BlueskyRating.SelectedIndex = 0; RefreshDestinations();
        var safeTargets = SelectedTargets();
        if (safeTargets.Length != 4 || safeTargets.Any(t => t.Options.Chat == "-100222"))
            throw new InvalidOperationException("SFW filter selected adult channel");
        var daTarget = safeTargets.Single(t => t.Options.Platform == "deviantart");
        var daJob = await new QueuePlanner(_store).AddAsync(CurrentDraft, daTarget.Options, daTarget.CredentialId, DateTimeOffset.UtcNow.AddSeconds(20));
        await _store.SaveDocumentAsync("deviantart-worker-smoke-id", daJob.Id);
        _extraSelected.Add(floofgens.Id);
        var floofgensTarget = SelectedTargets().Single(t => t.Options.Platform == "floofgens");
        ImageList.SelectedIndex = 0;
        UpdateBooruImageTagInput();
        if (BooruTagPanel.Visibility != System.Windows.Visibility.Visible)
            throw new InvalidOperationException("Per-image booru tags are unavailable");
        BooruImageTagsInput.Text = "file_tag";
        var beforeGif = CurrentDraft;
        var gif = Path.Combine(App.DataFolder, "stage-five-preview.gif");
        await File.WriteAllBytesAsync(gif, Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7"));
        await AddImagePathsAsync([gif]);
        if (CurrentDraft.Images.Last() != gif || GifPreviewLabel.Visibility != System.Windows.Visibility.Visible ||
            PreviewImage.Source is null || ImageList.SelectedItem is not ImageRow { Thumbnail: not null })
            throw new InvalidOperationException("GIF could not be added and previewed in the WPF editor");
        var floofgensDraft = CurrentDraft with { Hashtags = "tag_four" };
        if (!floofgensDraft.Images.Select((_, index) => floofgensDraft.BooruTagsFor(index)).Contains("file_tag"))
            throw new InvalidOperationException("Per-image booru tags were not saved in the draft");
        if (PublicationPreview.Build(floofgensDraft, floofgensTarget.Options).Error is not null)
            throw new InvalidOperationException("floofgens preview rejected the combined draft and destination tags");
        var floofgensJob = await new QueuePlanner(_store).AddAsync(floofgensDraft, floofgensTarget.Options, floofgensTarget.CredentialId, DateTimeOffset.UtcNow.AddSeconds(20));
        await _store.SaveDocumentAsync("floofgens-worker-smoke-id", floofgensJob.Id);
        foreach (var profile in _destinations.Where(p => p.Options.Platform is "blep.art" or "e621"))
        {
            var job = await new QueuePlanner(_store).AddAsync(floofgensDraft, profile.Options, "demo", DateTimeOffset.UtcNow.AddSeconds(20));
            await _store.SaveDocumentAsync(profile.Options.Platform + "-worker-smoke-id", job.Id);
        }
        await CommitImageDraftAsync(CurrentDraft, beforeGif, 0);
        BooruImageTagsInput.Text = "";
        var originalProfiles = _destinations;
        _destinations = _destinations.Select(p => p.Id == discord.Id ? p with { Options = p.Options with { Demo = false } } : p).ToArray();
        RenderTargetSummary();
        if (!ModeLabel.Text.Contains("реал")) throw new InvalidOperationException("A real additional destination was labelled as demo");
        _destinations = originalProfiles; RenderTargetSummary();
        MainContent.IsEnabled = true; await CaptureWindowAsync("10-destination-settings");
        _extraSelected.Clear(); RefreshDestinations(); ResetDestinationEditor(); TargetTelegram.IsChecked = true;
        await SaveDraftAsync(); ApplyMode(); SwitchView(ComposeView); SelectSettingsCategory("general");
        File.WriteAllText(Path.Combine(App.DataFolder, "destinations-smoke-ready.txt"), "Multiple destinations, ratings, DPAPI and persistence checked");
    }
}
