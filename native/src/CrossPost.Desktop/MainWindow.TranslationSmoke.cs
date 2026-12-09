using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async Task RunTranslationSmokeAsync()
    {
        SelectSettingsCategory("translation"); SwitchView(SettingsView);
        if (!SettingsTranslationPanel.IsVisible) throw new InvalidOperationException("Translation settings are missing");
        var originalOptions = _translationOptions;
        TranslationAddress.Text = "https://translator.example.test/v1/chat/completions";
        TranslationModel.Text = "smoke-model";
        TranslationKey.Password = "smoke-key";
        await SaveTranslationSettingsAsync(CancellationToken.None);
        if (TranslationKey.Password.Length != 0 || LoadTranslationKey(_translationOptions) != "smoke-key")
            throw new InvalidOperationException("The translation key was not moved to the Windows vault");
        if (LoadTranslationKey(_translationOptions with { Address = "https://new.example.test/v1" }).Length != 0)
            throw new InvalidOperationException("A different translation endpoint can read the old key");
        TranslationAddress.Text = originalOptions.Address;
        TranslationModel.Text = originalOptions.Model;
        TranslationStyle.Text = originalOptions.Style;
        ClearTranslationKey.IsChecked = true;
        await SaveTranslationSettingsAsync(CancellationToken.None);
        if (SecretVault.Exists(TranslationSecret)) throw new InvalidOperationException("The translation key was not removed");

        SwitchView(ComposeView); SelectSettingsCategory("general");
        var original = TranslationFields();
        var language = SelectedTextLanguage;
        await TranslateDraftAsync(true, (source, _) =>
        {
            if (source != original.Russian) throw new InvalidOperationException("The editor sent the wrong language to the translator");
            return Task.FromResult(new TranslationResult(new("Fox", "English description"), ["Проверьте ссылки."]));
        }, CancellationToken.None);
        var saved = await _store.ReadEditorDraftAsync();
        if (saved.Draft.EnglishTitle != "Fox" || saved.Draft.EnglishText != "English description"
            || TranslationFields().Russian != original.Russian || SelectedTextLanguage != language || TranslationNotice.Text != "Проверьте ссылки.")
            throw new InvalidOperationException("The translation did not update only the requested fields and save the draft");
        await TranslateDraftAsync(false, (_, _) =>
        {
            BodyInput.Text = "Правка во время перевода";
            return Task.FromResult(new TranslationResult(new("Старый ответ", "Устаревший ответ"), []));
        }, CancellationToken.None);
        if (TitleInput.Text != original.Russian.Title || BodyInput.Text != "Правка во время перевода")
            throw new InvalidOperationException("A stale translation overwrote an editor change");
        BodyInput.Text = original.Russian.Body;
        EnglishTitleInput.Text = original.English.Title;
        EnglishBodyInput.Text = original.English.Body;
        TranslationNotice.Text = "";
        _draftTimer.Stop();
        await SaveDraftAsync();
    }
}
