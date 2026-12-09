using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private const string TranslationSettingsKey = "translation-options";
    private const string TranslationSecret = "translation";
    private TranslationOptions _translationOptions = new();

    private sealed record TranslationCredential(string Endpoint, string Key);

    private static string EncodeTranslationCredential(TranslationOptions options, string key) => key.Length == 0 ? ""
        : JsonSerializer.Serialize(new TranslationCredential(options.Endpoint().AbsoluteUri, key));

    private async Task InitializeTranslationAsync()
    {
        _translationOptions = await _store.ReadDocumentAsync<TranslationOptions>(TranslationSettingsKey) ?? new();
        TranslationAddress.Text = _translationOptions.Address;
        TranslationModel.Text = _translationOptions.Model;
        TranslationStyle.Text = _translationOptions.Style;
        RefreshTranslationKeyStatus();
    }

    private static string LoadTranslationKey(TranslationOptions options)
    {
        var json = SecretVault.Load(TranslationSecret);
        if (json.Length == 0) return "";
        try
        {
            var credential = JsonSerializer.Deserialize<TranslationCredential>(json);
            return credential?.Endpoint == options.Endpoint().AbsoluteUri ? credential.Key : "";
        }
        catch (JsonException) { return ""; }
    }

    private void RefreshTranslationKeyStatus() => TranslationKeyStatus.Text = LoadTranslationKey(_translationOptions).Length == 0
        ? "Ключ не сохранён. Для локального сервиса можно оставить поле пустым."
        : "Ключ сохранён для текущего адреса. Оставьте поле пустым, чтобы использовать его снова.";

    private async void SaveTranslationSettings(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (!_loaded) return;
        MainContent.IsEnabled = false;
        await SaveTranslationSettingsAsync(ct);
    });

    private async Task SaveTranslationSettingsAsync(CancellationToken ct)
    {
        var options = new TranslationOptions(TranslationAddress.Text, TranslationModel.Text, TranslationStyle.Text).Normalize();
        var key = TranslationKey.Password.Trim();
        if (ClearTranslationKey.IsChecked == true && key.Length > 0)
            throw new InvalidOperationException("Введите новый ключ или выберите удаление старого.");
        if (ClearTranslationKey.IsChecked != true && key.Length == 0) key = LoadTranslationKey(options);
        TranslationClient.ValidateKey(key);
        var secret = EncodeTranslationCredential(options, key);
        ct.ThrowIfCancellationRequested();
        await MigrationSettingsCommit.ApplyAsync(_store, new() { [TranslationSettingsKey] = options }, new() { [TranslationSecret] = secret });
        _translationOptions = options;
        TranslationAddress.Text = options.Address;
        TranslationModel.Text = options.Model;
        TranslationStyle.Text = options.Style;
        TranslationKey.Clear();
        ClearTranslationKey.IsChecked = false;
        RefreshTranslationKeyStatus();
        StatusLabel.Text = "Настройки перевода сохранены.";
    }

    private async void CheckTranslation(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (!_loaded) return;
        StatusLabel.Text = "Отправляю пробную фразу в сервис перевода…";
        var result = await RequestTranslationAsync(new("", "Привет, это проверка."), true, ct);
        StatusLabel.Text = "Сервис перевёл пробную фразу. " + result.Text.Body;
    });

    private Task<TranslationResult> RequestTranslationAsync(TranslationText text, bool toEnglish, CancellationToken ct) =>
        new TranslationClient(_http).TranslateAsync(_translationOptions, LoadTranslationKey(_translationOptions), text, toEnglish, ct);

    private (TranslationText Russian, TranslationText English) TranslationFields() =>
        (new(TitleInput.Text, BodyInput.Text), new(EnglishTitleInput.Text, EnglishBodyInput.Text));

    private async void TranslateDraft(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (!_loaded || sender is not Button { Tag: string direction }) return;
        var toEnglish = direction == "en";
        var (russian, english) = TranslationFields();
        var source = toEnglish ? russian : english;
        if (source.IsEmpty) throw new InvalidOperationException(toEnglish ? "Введите русский текст для перевода." : "Введите английский текст для перевода.");
        var target = toEnglish ? english : russian;
        if (!target.IsEmpty && MessageBox.Show(this, toEnglish ? "Заменить английский заголовок и описание переводом?"
                : "Заменить русский заголовок и описание переводом?", "Перевод", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await TranslateDraftAsync(toEnglish, (text, token) => RequestTranslationAsync(text, toEnglish, token), ct);
    });

    private async Task TranslateDraftAsync(bool toEnglish, Func<TranslationText, CancellationToken, Task<TranslationResult>> translate, CancellationToken ct)
    {
        var before = TranslationFields();
        TranslationNotice.Text = "";
        StatusLabel.Text = "Перевожу заголовок и описание…";
        TranslationActions.IsEnabled = false;
        try
        {
            var result = await translate(toEnglish ? before.Russian : before.English, ct);
            ct.ThrowIfCancellationRequested();
            if (before != TranslationFields())
            {
                TranslationNotice.Text = "Поля изменились во время перевода. Повторите перевод с текущим текстом.";
                StatusLabel.Text = TranslationNotice.Text;
                return;
            }

            if (toEnglish)
            {
                EnglishTitleInput.Text = result.Text.Title;
                EnglishBodyInput.Text = result.Text.Body;
                EnglishEditor.IsExpanded = true;
            }
            else
            {
                TitleInput.Text = result.Text.Title;
                BodyInput.Text = result.Text.Body;
            }
            _draftTimer.Stop();
            await SaveDraftAsync();
            StatusLabel.Text = "Черновик с переводом сохранён.";
            TranslationNotice.Text = result.Warnings.Count == 0 ? "Перевод готов." : string.Join("\n", result.Warnings);
        }
        finally { TranslationActions.IsEnabled = true; }
    }
}
