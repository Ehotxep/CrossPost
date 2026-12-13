using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private IEnumerable<Button> SettingsButtons => SettingsLinks.Children.OfType<Button>();

    private string? _destinationShortcut;
    private static bool MatchesPlatform(string platform, string category) =>
        platform == category || (category == "vk" && platform == "vk-browser");

    private sealed record SettingsPlatform(string Name, string Status, bool Configured)
    {
        public override string ToString() => Name;
    }

    private void RefreshSettingsConnections()
    {
        if (SettingsLinks == null) return;
        var primary = new[] { _options, _discord.PublishOptions, _bluesky.PublishOptions };
        foreach (var button in SettingsButtons)
        {
            var key = (string)button.Tag;
            var main = primary.FirstOrDefault(o => o.Platform == key);
            if (main == null && !IsDestinationShortcut(key)) continue;
            var saved = _destinations.Where(p => MatchesPlatform(p.Options.Platform, key)).ToArray();
            var configured = saved.Count(p => p.Enabled && !p.Options.Demo) + (main is { Demo: false } ? 1 : 0);
            var status = configured > 0 ? $"Настроено: {configured}" :
                saved.Any(p => !p.Options.Demo) ? "Отключено" :
                main != null || saved.Length > 0 ? (App.SmokeTest ? "Режим демо" : "Требуется настройка") : "Не настроено";
            var label = new SettingsPlatform(button.Content.ToString()!, status, configured > 0);
            if (label.Equals(button.Content)) continue;
            button.Content = label;
            button.ContentTemplate = (DataTemplate)FindResource("SettingsPlatformTemplate");
            button.ToolTip = "Состояние по сохранённым настройкам. Доступность площадки не проверялась.";
        }
    }

    private bool IsDestinationShortcut(string key) => key is not ("telegram" or "discord") &&
        DestinationPlatform.Items.OfType<ComboBoxItem>().Any(item => (string)item.Tag == key);

    private void SelectSettingsCategory(string category)
    {
        if (!NavigationOn(category)) category = "modules";
        var shortcut = IsDestinationShortcut(category);
        _destinationShortcut = shortcut ? category : null;
        var page = (shortcut ? "destinations" : category) switch
        {
            "personal" => PersonalPanel, "modules" => ModulesPanel, "catalog" => CatalogPanel,
            "general" => SettingsGeneralPanel, "start" => SettingsStartPanel, "worker" => SettingsWorkerPanel,
            "journal" => SettingsJournalPanel, "migration" => SettingsMigrationPanel,
            "destinations" => SettingsDestinationsPanel, "texts" => SettingsTextsPanel,
            "translation" => SettingsTranslationPanel, "signatures" => SettingsSignaturesPanel,
            "hashtags" => SettingsHashtagsPanel, "tagger" => SettingsTaggerPanel,
            "telegram" => SettingsTelegramPanel, "discord" => SettingsDiscordPanel, "bluesky" => SettingsBlueskyPanel,
            _ => throw new ArgumentException("Неизвестный раздел настроек.", nameof(category))
        };
        foreach (var panel in SettingsPages.Children.OfType<Border>())
            panel.Visibility = panel == page ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in SettingsButtons)
        {
            var active = category == (string)button.Tag;
            button.Style = (Style)FindResource(active ? "SettingsSelectedNavigationStyle" : "SettingsNavigationStyle");
            if (active && button.IsVisible) button.BringIntoView();
        }
        if (shortcut && !MatchesPlatform(DestinationPlatformKey, category))
        {
            var saved = _destinations.FirstOrDefault(p => MatchesPlatform(p.Options.Platform, category));
            if (saved != null) DestinationSettingsList.SelectedItem = saved;
            else ResetDestinationEditor();
        }
        if (category == "catalog") RenderCatalogSettings();
        SettingsContentScroll.ScrollToTop();
    }

    private async void ShowSettingsCategory(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { Tag: string category }) return;
        await Guard(async () =>
        {
            SelectSettingsCategory(category);
            if (category == "journal") await LoadPublicationJournalAsync(0);
        });
    }

    private void OpenSettingsSection(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SettingsSearch.Clear();
        SwitchView(SettingsView);
        ShowSettingsCategory(sender, e);
    }

    private void FilterSettings(object sender, TextChangedEventArgs e)
    {
        if (SettingsLinks == null) return;
        var words = SettingsSearch.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var found = 0;
        TextBlock? heading = null;
        foreach (var child in SettingsLinks.Children)
        {
            if (child is TextBlock label && label != NoSettingsFound)
            {
                heading = label;
                label.Visibility = Visibility.Collapsed;
            }
            if (child is not Button button) continue;
            var key = (string)button.Tag;
            var keywords = key switch
            {
                "general" => "дизайн оформление вид интерфейс редактор классика студия studio classic автозапуск вход windows обновления zip папка данные",
                "personal" => "цвет тема размер масштаб шрифт текст интерфейс плотность анимации фокус",
                "catalog" => "алиасы теги словари обновление частота",
                "modules" => "включить отключить видимость функции модули",
                "worker" => "очередь расписание процесс",
                "journal" => "ошибки диагностика история отчёт",
                "migration" => "импорт перенос профиль архив расписание база",
                "destinations" => "назначения получатели подключение группы",
                "telegram" => "бот канал токен mtproto статистика png телеграм",
                "discord" => "webhook вебхук дискорд",
                "bluesky" => "пароль приложения bluesky",
                "vk" => "вк api стена группа браузер",
                "deviantart" => "подписки цена доступ продажи галерея",
                "translation" => "английский модель api ключ",
                "texts" => "язык описание заголовок",
                "tagger" => "метки модель теги directml gpu",
                _ => ""
            };
            var text = $"{heading?.Text} {button.Content} {key} {keywords}";
            var matches = NavigationOn(key) && words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
            button.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
            if (!matches) continue;
            found++;
            if (heading != null) heading.Visibility = Visibility.Visible;
        }
        NoSettingsFound.Visibility = found == 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsRail.ScrollToTop();
    }

    private void SettingsSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { SettingsSearch.Clear(); e.Handled = true; }
        if (e.Key == Key.Enter && SettingsButtons.FirstOrDefault(b => b.IsVisible) is { } first)
        {
            ShowSettingsCategory(first, e);
            e.Handled = true;
        }
    }

    private void ShowTaggerSettings(object sender, RoutedEventArgs e) => OpenSettingsSection(SettingsTaggerNav, e);

    private void DisplayTaggerState(TaggerSettings? settings)
    {
        TaggerLamp.Fill = settings == null ? Brushes.IndianRed : (Brush)FindResource("GoodBrush");
        TaggerStatus.Text = settings == null ? "Для подбора тегов и хэштегов установите JTP или подключите папку с моделью."
            : $"Модель подключена. Предпочтительное устройство — {(settings.UseGpu ? "DirectML" : "процессор")}.";
        TaggerBadge.ToolTip = TaggerStatus.Text;
    }
}
