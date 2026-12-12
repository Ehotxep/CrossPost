using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;
public partial class MainWindow
{
    private readonly Dictionary<string, PlatformText> _platformTexts = new();
    private HashSet<string> _customTextPlatforms = [];
    private bool _settingTexts;
    private string _variantPlatform = "telegram";
    private string SelectedTextLanguage => MainLanguageBoth?.IsChecked == true ? "both" : MainLanguageEnglish?.IsChecked == true ? "en" : "ru";
    private async Task InitializeTextsAsync(Draft draft) => LoadDraftTexts(draft, await ConfiguredTextPlatformsAsync());
    private async Task<string[]> ConfiguredTextPlatformsAsync() =>
        await _store.ReadDocumentAsync<string[]>("custom-text-platforms") ?? [];

    private void LoadDraftTexts(Draft draft, string[] configuredPlatforms)
    {
        _settingTexts = true;
        try
        {
            AddSignature.IsChecked = draft.IncludeSignature;
            LoadDraftHashtags(draft.Hashtags);
            EnglishTitleInput.Text = draft.EnglishTitle; EnglishBodyInput.Text = draft.EnglishText;
            MainLanguageRu.IsChecked = draft.Language == "ru"; MainLanguageBoth.IsChecked = draft.Language == "both"; MainLanguageEnglish.IsChecked = draft.Language == "en";
            EnglishEditor.IsExpanded = true;
            _platformTexts.Clear(); foreach (var pair in draft.PlatformTexts ?? []) _platformTexts[pair.Key] = pair.Value;
            var extra = _platformTexts.Keys.Where(IsExtraPlatform).ToDictionary(key => key, PublishLimits.Name);
            ImportedTextPicker.ItemsSource = new Dictionary<string, string> { [""] = "Текст выбранной площадки" }.Concat(extra).ToArray();
            ImportedTextPicker.SelectedIndex = 0;
            ImportedTextPicker.Visibility = extra.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            // Restore availability from the draft too, so saved custom text is never silently discarded.
            _customTextPlatforms = configuredPlatforms.ToHashSet();
            foreach (var pair in _platformTexts.Where(pair => pair.Value.Enabled)) _customTextPlatforms.Add(pair.Key);
            CustomTelegram.IsChecked = _customTextPlatforms.Contains("telegram"); CustomDiscord.IsChecked = _customTextPlatforms.Contains("discord"); CustomBluesky.IsChecked = _customTextPlatforms.Contains("bluesky");
        }
        finally { _settingTexts = false; }
        LoadPlatformTextEditor();
    }
    private static bool IsExtraPlatform(string platform) => platform is not ("telegram" or "discord" or "bluesky");
    private void ImportedTextChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingTexts || !_loaded) return;
        LoadPlatformTextEditor();
        UpdatePreview();
    }
    private void LoadPlatformTextEditor()
    {
        if (PlatformLanguage is null) return;
        _settingTexts = true;
        try
        {
            _variantPlatform = ImportedTextPicker.SelectedValue is string { Length: > 0 } extra ? extra : CurrentOptions.Platform;
            var rule = _platformTexts.GetValueOrDefault(_variantPlatform) ?? new();
            PlatformTextHeading.Text = "Текст для " + PublishLimits.Name(_variantPlatform);
            PlatformLanguage.SelectedIndex = rule.Language switch { "ru" => 1, "both" => 2, "en" => 3, _ => 0 };
            CustomTextToggle.Visibility = IsExtraPlatform(_variantPlatform) || _customTextPlatforms.Contains(_variantPlatform) ? Visibility.Visible : Visibility.Collapsed;
            CustomTextToggle.IsChecked = rule.Enabled;
            CustomTitleInput.Text = rule.Title; CustomBodyInput.Text = rule.Text;
            CustomEnglishTitleInput.Text = rule.EnglishTitle; CustomEnglishBodyInput.Text = rule.EnglishText;
            CustomTextFields.Visibility = rule.Enabled ? Visibility.Visible : Visibility.Collapsed;
            PlatformTextEditor.Visibility = rule.Enabled ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _settingTexts = false; }
    }
    private void TextLanguageChanged(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _settingTexts) return;
        if (SelectedTextLanguage != "ru") EnglishEditor.IsExpanded = true;
        TextsChanged();
    }
    private void PlatformLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _settingTexts) return;
        var rule = _platformTexts.GetValueOrDefault(_variantPlatform) ?? new();
        var language = PlatformLanguage.SelectedIndex switch { 1 => "ru", 2 => "both", 3 => "en", _ => "inherit" };
        _platformTexts[_variantPlatform] = rule with { Language = language }; TextsChanged();
    }
    private void CustomTextToggled(object sender, RoutedEventArgs e)
    {
        if (!_loaded || _settingTexts) return;
        var enabled = CustomTextToggle.IsChecked == true;
        var existing = _platformTexts.GetValueOrDefault(_variantPlatform);
        var rule = existing ?? new();
        if (enabled && !rule.Initialized)
            rule = rule with { Title = TitleInput.Text, Text = BodyInput.Text, EnglishTitle = EnglishTitleInput.Text, EnglishText = EnglishBodyInput.Text, Initialized = true };
        _platformTexts[_variantPlatform] = rule with { Enabled = enabled };
        LoadPlatformTextEditor(); PlatformTextEditor.IsExpanded = enabled; TextsChanged();
    }
    private void CustomTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded || _settingTexts) return;
        var rule = _platformTexts.GetValueOrDefault(_variantPlatform) ?? new();
        _platformTexts[_variantPlatform] = rule with { Title = CustomTitleInput.Text, Text = CustomBodyInput.Text,
            EnglishTitle = CustomEnglishTitleInput.Text, EnglishText = CustomEnglishBodyInput.Text, Initialized = true };
        TextsChanged();
    }
    private void TextsChanged()
    { UpdatePreview(); RenderTargetSummary(); _draftTimer.Stop(); _draftTimer.Start(); }
    private async void SaveCustomTextSettings(object sender, RoutedEventArgs e) => await RunOperation(SaveCustomTextSettingsAsync);
    private async Task SaveCustomTextSettingsAsync(CancellationToken _)
    {
        _customTextPlatforms = new[] { (CustomTelegram.IsChecked == true,"telegram"), (CustomDiscord.IsChecked == true,"discord"), (CustomBluesky.IsChecked == true,"bluesky") }
            .Where(pair => pair.Item1).Select(pair => pair.Item2).ToHashSet();
        foreach (var platform in _platformTexts.Keys.ToArray())
            if (!IsExtraPlatform(platform) && !_customTextPlatforms.Contains(platform)) _platformTexts[platform] = _platformTexts[platform] with { Enabled = false };
        await _store.SaveDocumentAsync("custom-text-platforms", _customTextPlatforms.ToArray());
        LoadPlatformTextEditor(); await SaveDraftAsync(); UpdatePreview(); RenderTargetSummary();
        StatusLabel.Text = "Отдельные тексты настроены. Уже созданные задания очереди не меняются.";
    }
}
