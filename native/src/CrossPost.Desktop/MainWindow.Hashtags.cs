using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private PublicationHashtags _hashtagSettings = new();

    private async Task InitializeHashtagsAsync()
    {
        _hashtagSettings = await _store.ReadDocumentAsync<PublicationHashtags>("publication-hashtags") ?? new();
        EnableHashtags.IsChecked = _hashtagSettings.Enabled;
        HashtagsAtEnd.IsChecked = _hashtagSettings.AtEnd;
        ConstantHashtags.Text = _hashtagSettings.Constant;
        SfwHashtag.Text = _hashtagSettings.Safe;
        EroticHashtag.Text = _hashtagSettings.Erotic;
        ExplicitHashtag.Text = _hashtagSettings.Explicit;
        TelegramHashtags.IsChecked = _hashtagSettings.Telegram;
        DiscordHashtags.IsChecked = _hashtagSettings.Discord;
        BlueskyHashtags.IsChecked = _hashtagSettings.Bluesky;
    }

    private void LoadDraftHashtags(string? tags)
    {
        ManualHashtags.IsChecked = tags is not null;
        DraftHashtags.Text = tags ?? "";
        DrawCommonTags();
    }

    private void DraftHashtagsModeChanged(object sender, RoutedEventArgs e)
    {
        DrawCommonTags();
        if (ManualHashtags.IsChecked == true) DraftHashtags.Focus();
        if (_loaded) TextsChanged();
    }

    private void DraftHashtagsChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded || _settingTexts) return;
        ManualHashtags.IsChecked = true;
        DrawCommonTags();
        TextsChanged();
    }

    private void DrawCommonTags()
    {
        CommonChips.Children.Clear();
        if (ManualHashtags.IsChecked != true) return;
        var names = BooruClient.Tags("", DraftHashtags.Text);
        foreach (var name in names)
            CommonChips.Children.Add(TagPill(name + "  ×", "Удалить общий тег",
                () => DraftHashtags.Text = string.Join(" ", names.Where(n => n != name)), .24));
    }

    private async void SuggestHashtags(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (!_hashtagSettings.Enabled) throw new InvalidOperationException("Сначала включите хэштеги в настройках.");
        var settings = await _store.ReadDocumentAsync<TaggerSettings>(TaggerSettingsKey) ??
            throw new InvalidOperationException("Сначала установите или подключите JTP.");
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Подбираю хэштеги для публикации…";
        var tags = await Tagger.SuggestHashtagsAsync(settings, CurrentDraft, ct);
        ct.ThrowIfCancellationRequested();
        if (tags.Length == 0) { StatusLabel.Text = "Подходящих хэштегов не найдено."; return; }
        if (ManualHashtags.IsChecked == true && DraftHashtags.Text.Length > 0 &&
            MessageBox.Show(this, tags, "Заменить введённые хэштеги?", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes) return;
        LoadDraftHashtags(tags);
        TextsChanged();
        StatusLabel.Text = "Проверьте предложенные хэштеги в редакторе.";
    });

    private async void SavePublicationHashtags(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var settings = new PublicationHashtags(EnableHashtags.IsChecked == true, HashtagsAtEnd.IsChecked == true,
            ConstantHashtags.Text, SfwHashtag.Text, EroticHashtag.Text, ExplicitHashtag.Text,
            TelegramHashtags.IsChecked == true, DiscordHashtags.IsChecked == true, BlueskyHashtags.IsChecked == true);
        ct.ThrowIfCancellationRequested();
        await _store.SaveDocumentAsync("publication-hashtags", settings);
        _hashtagSettings = settings;
        UpdatePreview();
        StatusLabel.Text = "Правила хэштегов сохранены.";
    });
}
