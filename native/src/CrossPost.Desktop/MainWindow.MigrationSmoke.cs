using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async Task RunMigrationSmokeAsync()
    {
        var source = Path.Combine(Path.GetTempPath(), "crosspost-python-ui-" + Guid.NewGuid().ToString("N"));
        var credentials = SecretVault.Capture(["telegram", "discord", "bluesky"]);
        var originalTelegram = _options; var originalDiscord = _discord; var originalBluesky = _bluesky;
        var originalDestinations = _destinations;
        var originalSelection = _extraSelected.ToArray();
        var originalSignatures = _publicationSignatures;
        var originalHashtags = _hashtagSettings;
        Directory.CreateDirectory(Path.Combine(source, "uploads", "0123456789abcdef"));
        try
        {
            File.Copy(Path.Combine(App.DataFolder, "first.png"), Path.Combine(source, "uploads", "0123456789abcdef", "original.png"));
            await File.WriteAllTextAsync(Path.Combine(source, "publish.json"), """
                {"telegram":{"bot_token":"123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","channels":[{"id":"-100123","title":"Галерея","originals":"reply"},{"id":"-100124","title":"Вечерний канал","rating":"nsfw"}],"group":{"id":"-100777","title":"Обсуждения","sfw_topic":17}},"discord":{"webhooks":[{"name":"Imported art","url":"https://discord.com/api/webhooks/123456789/abcdefghijklmnopqrstuvwxyz123456789"},{"name":"Imported second","url":"https://discord.com/api/webhooks/987654321/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","rating":"nsfw"}]},"bluesky":{"handle":"imported.bsky.social"},"hashtags":{"constant":["Лиса"],"position":"end","use":{"discord":false}},"signatures":{"platforms":{"telegram":{"sfw":"Импортированная подпись"}}},"platform_texts_enabled":{"vk":true},"unknown_key":"archive-secret"}
                """);
            await File.WriteAllTextAsync(Path.Combine(source, "ui.json"), """
                {"draft":{"title":"Из Python","text":"Проверка переноса","files":["0123456789abcdef"],"platform_texts":{"vk":{"enabled":true,"text":"VK override"}},"variants":{"en":{"title":"Imported","text":"English body"}}}}
                """);
            SelectSettingsCategory("migration"); SwitchView(SettingsView);
            if (!SettingsMigrationPanel.IsVisible || SettingsGeneralPanel.IsVisible) throw new InvalidOperationException("Migration settings navigation failed");
            MigrationSource.Text = source; MigrationPythonClosed.IsChecked = true;
            await CreateMigrationAsync(CancellationToken.None);
            if (_migration?.Items.Length != 1 || MigrationItems.Items.Count != 1 || MigrationChannels.Items.Count != 2 || MigrationChannels.SelectedIndex != -1 || MigrationWebhooks.Items.Count != 2 || MigrationWebhooks.SelectedIndex != -1)
                throw new InvalidOperationException("Migration inventory or account selection failed");
            using (var archive = await EncryptedProfileArchive.OpenAsync(_migration.Archive, UnwrapMigrationKey))
            {
                await archive.VerifyAsync();
                var settings = await PythonProfile.SettingsAsync(archive);
                if (settings.TelegramToken != "123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa") throw new InvalidOperationException("DPAPI archive did not recover API token");
                var refused = false;
                try { ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(archive.Folder, "key.dpapi")), [1, 2, 3], DataProtectionScope.CurrentUser); }
                catch (CryptographicException) { refused = true; }
                if (!refused) throw new InvalidOperationException("Wrong DPAPI archive context accepted");
            }
            var originalText = CurrentDraft;
            var configured = await ConfiguredTextPlatformsAsync();
            try
            {
                LoadDraftTexts(_migration.Items.Single().Draft, configured);
                ImportedTextPicker.SelectedValue = "vk";
                if (_variantPlatform != "vk" || CustomBodyInput.Text != "VK override" || !PreviewText.Text.Contains("VK override"))
                    throw new InvalidOperationException("Imported VK text unavailable for review");
                CustomBodyInput.Text = "Edited VK text";
                if (CurrentDraft.ForPlatform("vk").Text != "Edited VK text" || CurrentDraft.ForPlatform("vk-browser").Text != "VK override")
                    throw new InvalidOperationException("Editing an imported text changed another platform");
            }
            finally { LoadDraftTexts(originalText, configured); UpdatePreview(); }
            await CaptureWindowAsync("09-python-migration");
            MigrationReplace.IsChecked = true; MigrationTelegram.IsChecked = MigrationDiscord.IsChecked = MigrationBluesky.IsChecked = MigrationSignatures.IsChecked = MigrationHashtags.IsChecked = true;
            MigrationChannels.SelectedIndex = MigrationWebhooks.SelectedIndex = 0;
            await ApplyMigrationSettingsAsync(CancellationToken.None);
            if (!_options.Demo || _options.Chat != "-100123" || !_options.SendTelegramPngOriginals || !_discord.Demo || !_bluesky.Demo || _bluesky.Handle != "imported.bsky.social"
                || SecretVault.Load() != "123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" || !SecretVault.Load("discord").Contains("abcdefghijklmnopqrstuvwxyz")
                || TargetTelegram.IsChecked == true || TargetDiscord.IsChecked == true || TargetBluesky.IsChecked == true)
                throw new InvalidOperationException("Migration settings activation or demo guard failed");
            if (SignatureSafe.Text != "Импортированная подпись" ||
                !(new Draft("Тест", Signatures: _publicationSignatures)).ForPlatform("telegram").PlainText.EndsWith("Импортированная подпись"))
                throw new InvalidOperationException("Imported signature was not shown or rendered");
            if (ConstantHashtags.Text != "лиса" || DiscordHashtags.IsChecked != false ||
                !(new Draft("Импорт", HashtagSettings: _hashtagSettings)).ForPlatform("telegram").Text.EndsWith("#sfw #лиса", StringComparison.Ordinal))
                throw new InvalidOperationException("Imported hashtag settings were not shown or rendered");
            var imported = _destinations.Where(profile => !originalDestinations.Any(old => old.Id == profile.Id)).ToArray();
            if (imported.Length != 3 || imported.Any(profile => !profile.Options.Demo)
                || imported.Single(profile => profile.Options.TelegramTopicId == 17).Enabled
                || imported.Single(profile => profile.Options.Chat == "-100124").Options.RatingRule != "nsfw"
                || _extraSelected.Count != 0)
                throw new InvalidOperationException("Migration did not preserve demo-only channels and disabled forum topics");
            var webhook = imported.Single(profile => profile.Options.Platform == "discord");
            if (webhook.Options.RatingRule != "nsfw" || SecretVault.LoadDestination(webhook.Id) !=
                "https://discord.com/api/webhooks/987654321/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")
                throw new InvalidOperationException("Additional Discord webhook did not receive its own protected credential");
            // Direct smoke calls bypass RunOperation, which normally unlocks the form.
            MainContent.IsEnabled = true;
            SelectSettingsCategory("telegram");
            await CaptureWindowAsync("09b-telegram-channels");
            if (DestinationSettingsList.Items.Count != 3 || _editingDestination != null || !DestinationOverview.IsVisible ||
                DestinationForm.IsVisible || DestinationActions.IsVisible || BotDetails.IsVisible || TelegramAdvanced.IsExpanded ||
                !DestinationSettingsList.Items.Cast<ChannelCard>().All(card => card.NeedsSetup))
                throw new InvalidOperationException("Opening Telegram should show imported channels without editing the first one");
            ManageBotButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!BotDetails.IsVisible) throw new InvalidOperationException("Cannot edit shared bot settings");
            TokenInput.Password = "unsaved";
            ManageBotButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (BotDetails.IsVisible || TokenInput.Password != SecretVault.Load())
                throw new InvalidOperationException("Cancelling a bot change did not restore the saved token");
            OpenChannelCard("");
            if (DestinationAddress.Text != "-100123" || DestinationPngMode.SelectedIndex != 1 ||
                DestinationSecret.Password.Length != 0 || !ReconnectHint.IsVisible)
                throw new InvalidOperationException("Imported Telegram channels did not share one editor");
            await CaptureWindowAsync("09b-telegram-editor");
            if (ChannelAddressFields.ActualWidth >= 480 && (ChannelDeliveryFields.Columns != 2 ||
                DestinationPngMode.TranslatePoint(new Point(), SettingsContentScroll).Y + DestinationPngMode.ActualHeight > SettingsContentScroll.ActualHeight + 1))
                throw new InvalidOperationException("The Telegram delivery controls should fit beside the rating at the default size");
            var oldSize = (Width, Height);
            Width = 850; Height = 650;
            await CaptureWindowAsync("09b-telegram-compact");
            var buttonTop = SaveDestinationButton.TranslatePoint(new Point(), SettingsView).Y;
            SettingsContentScroll.ScrollToBottom();
            UpdateLayout();
            if (Math.Abs(SaveDestinationButton.TranslatePoint(new Point(), SettingsView).Y - buttonTop) > 1 ||
                buttonTop + SaveDestinationButton.ActualHeight > SettingsView.ActualHeight + 1)
                throw new InvalidOperationException("Destination actions scrolled off screen");
            (Width, Height) = oldSize;
            DestinationName.Text = "Галерея · SFW";
            await SaveDestinationAsync(CancellationToken.None);
            var edited = await _store.ReadDocumentAsync<AppOptions>("options");
            if (edited is not { DestinationId: "", Chat: "-100123", DestinationName: "Галерея · SFW", Demo: true } ||
                DestinationSettingsList.Items.Count != 3 || SecretVault.Load() != "123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
                throw new InvalidOperationException("Editing an old channel duplicated it or changed its bot");
            var topic = imported.Single(p => p.Options.TelegramTopicId == 17);
            OpenChannelCard(topic.Id);
            await CaptureWindowAsync("09b-telegram-topic");
            if (!TopicDetails.IsExpanded || DestinationTopic.Text != "17" || DestinationEnabled.IsChecked != false)
                throw new InvalidOperationException("Topic settings leaked from the first channel");
            if (PngDiscussionChoice.IsEnabled || !PngTopicHint.IsVisible)
                throw new InvalidOperationException("A forum topic offered PNG delivery to a discussion");
            DestinationTopic.Clear();
            if (!PngDiscussionChoice.IsEnabled) throw new InvalidOperationException("Clearing a forum topic did not restore PNG options");
            DestinationPngMode.SelectedIndex = 2;
            DestinationTopic.Text = "23";
            if (DestinationPngMode.SelectedIndex != -1 || PngDiscussionChoice.IsEnabled)
                throw new InvalidOperationException("Changing to a forum topic kept an incompatible PNG option");
            CancelDestinationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            OpenChannelCard(topic.Id);
            if (DestinationTopic.Text != "17" || DestinationPngMode.SelectedIndex == 2)
                throw new InvalidOperationException("Cancel changed the forum topic or PNG delivery");
            CancelDestinationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            AddDestinationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!DestinationForm.IsVisible || DestinationPngMode.SelectedIndex != 0 || DestinationAddress.Text.Length > 0 || DestinationTopic.Text.Length > 0 ||
                _editingDestination != null || DestinationPlatformKey != "telegram")
                throw new InvalidOperationException("Adding a channel reused an existing address");
            SelectSettingsCategory("discord");
            if (DestinationSettingsList.Items.Count != 2 || DestinationSecret.Password.Length != 0 || DestinationForm.IsVisible)
                throw new InvalidOperationException("Discord auto-opened a webhook or showed another service");
            OpenChannelCard("");
            if (DestinationSecret.Password != SecretVault.Load("discord"))
                throw new InvalidOperationException("First webhook did not use its own credential");
            CancelDestinationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            OpenChannelCard(webhook.Id);
            if (DestinationSecret.Password != SecretVault.LoadDestination(webhook.Id))
                throw new InvalidOperationException("Selecting a webhook loaded a different secret");
            SelectSettingsCategory("vk");
            if (!DestinationEmpty.IsVisible || DestinationSecret.Password.Length > 0 || DestinationForm.IsVisible)
                throw new InvalidOperationException("An empty platform reused webhook settings");
            AddDestinationButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (DestinationSecret.Password.Length > 0 || DestinationSettingsList.Items.Count > 0 ||
                DestinationTelegramPanel.IsVisible || !DestinationVkPanel.IsVisible || !VkRoute.IsVisible)
                throw new InvalidOperationException("Foreign channels or secrets leaked into VK");
            await CaptureWindowAsync("09c-vk-settings");
            SelectSettingsCategory("migration");
            // Simulate a process exit between vault replacement and SQLite commit.
            var before = SecretVault.Capture(["telegram"]); var journalPath = Path.Combine(App.DataFolder, "migration-settings-journal.json");
            await File.WriteAllTextAsync(journalPath, JsonSerializer.Serialize(new { Id = Guid.NewGuid(), Secrets = before }));
            SecretVault.Save("uncommitted-token");
            await MigrationSettingsCommit.RecoverAsync(_store);
            if (SecretVault.Load() != "123:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" || File.Exists(journalPath)) throw new InvalidOperationException("Interrupted credential migration did not recover");
            var committed = Guid.NewGuid(); await _store.SaveDocumentAsync("migration-settings-commit", committed);
            await File.WriteAllTextAsync(journalPath, JsonSerializer.Serialize(new { Id = committed, Secrets = before }));
            SecretVault.Save("committed-token"); await MigrationSettingsCommit.RecoverAsync(_store);
            if (SecretVault.Load() != "committed-token") throw new InvalidOperationException("Committed credentials were rolled back");
            await File.WriteAllTextAsync(Path.Combine(App.DataFolder, "migration-smoke-ready.txt"), "DPAPI profile archive, account choices, demo settings and crash recovery checked without network requests");
        }
        finally
        {
            SecretVault.Restore(credentials);
            foreach (var destination in _destinations.Where(profile => profile.Options.Platform == "discord" &&
                !originalDestinations.Any(old => old.Id == profile.Id)))
                SecretVault.DeleteDestination(destination.Id);
            await _store.SaveDocumentAsync("options", originalTelegram); await _store.SaveDocumentAsync("discord-options", originalDiscord); await _store.SaveDocumentAsync("bluesky-options", originalBluesky);
            await _store.SaveDocumentAsync("destinations", originalDestinations);
            await _store.SaveDocumentAsync("selected-destinations", originalSelection);
            await _store.SaveDocumentAsync("publication-signatures", originalSignatures);
            await InitializeSignaturesAsync();
            await _store.SaveDocumentAsync("publication-hashtags", originalHashtags);
            await InitializeHashtagsAsync();
            _options = originalTelegram; TokenInput.Password = SecretVault.Load();
            await InitializeDestinationsAsync();
            await InitializeDiscordAsync(); await InitializeBlueskyAsync(CurrentDraft);
            TargetTelegram.IsChecked = true; TargetDiscord.IsChecked = TargetBluesky.IsChecked = false;
            MigrationTelegram.IsChecked = MigrationDiscord.IsChecked = MigrationBluesky.IsChecked = false;
            ApplyMode(); SwitchView(ComposeView); Directory.Delete(source, true);
            MainContent.IsEnabled = true; SelectSettingsCategory("general");
        }
    }
}
