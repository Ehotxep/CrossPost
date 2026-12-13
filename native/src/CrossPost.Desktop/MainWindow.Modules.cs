using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private static readonly string[] Platforms =
        ["telegram","discord","vk","bluesky","deviantart","floofgens","blep.art","e621","reddit","joyreactor","x"];
    private static readonly (string Key, string Name)[] Modules =
    [
        ("crosspost","Редактор и отправка"), ("schedule","Отложенная отправка"),
        ("worker","Автозапуск очереди с программой"), ("statistics","Статистика"),
        ("forecast","Прогнозы"), ("tagger","Подбор тегов JTP"), ("translation","Перевод")
    ];

    private bool Feature(string key) => !_prefs.Disabled.Contains(key);
    private static string PlatformKey(string platform) => platform == "vk-browser" ? "vk" : platform;
    private bool PlatformOn(string platform) => Feature(PlatformKey(platform));
    private bool NavigationOn(string key) => PlatformOn(key);
    private int Rank(string site)
    {
        var key = PlatformKey(site);
        return _prefs.Order.IndexOf(key) - (_prefs.Pinned.Contains(key) ? Platforms.Length : 0);
    }

    private void ChangedModules()
    {
        InitModules();
        ApplyModules();
        SavePreferencesSoon();
    }

    private CheckBox Toggle(string key, string name)
    {
        var check = new CheckBox { Content = name, IsChecked = Feature(key), Margin = new(0,6,16,10) };
        check.Click += (_, _) =>
        {
            if (check.IsChecked == true) _prefs.Disabled.Remove(key);
            else _prefs.Disabled.Add(key);
            ChangedModules();
        };
        return check;
    }

    private void InitModules()
    {
        EditorBlocks.Children.Clear();
        foreach (var (key, title) in new[] { ("tags","Разметка"), ("hash","Хэштеги"), ("signature","Подпись"),
            ("options","Варианты текста") }) EditorBlocks.Children.Add(Toggle(key, title));
        ModuleChoices.Children.Clear();
        foreach (var (key, title) in Modules) ModuleChoices.Children.Add(Toggle(key, title));

        PresetChoices.Children.Clear();
        var custom = true;
        void Preset(string title, params string[] off)
        {
            var selected = Modules.All(m => Feature(m.Key) != off.Contains(m.Key));
            custom &= !selected;
            PresetChoices.Children.Add(Chip((selected ? "✓  " : "") + title, "Изменить только функции", () =>
            {
                foreach (var m in Modules) _prefs.Disabled.Remove(m.Key);
                _prefs.Disabled.UnionWith(off);
                ChangedModules();
            }));
        }
        Preset("Минимальный", "forecast", "statistics", "tagger", "translation", "schedule", "worker");
        Preset("Художник", "forecast", "worker");
        Preset("Расширенный");
        if (custom) PresetChoices.Children.Add(new TextBlock { Text = "Свой профиль", Margin = new(6) });

        SitesHeading.Text = $"Площадки · {Platforms.Count(PlatformOn)} из {Platforms.Length}";
        SiteChoices.Children.Clear();
        var sites = _prefs.Order.OrderBy(Rank).ToList();
        foreach (var site in sites)
        {
            var row = new DockPanel { AllowDrop = true, Background = System.Windows.Media.Brushes.Transparent };
            var index = sites.IndexOf(site);
            void Place(string source, int position)
            {
                if (position < 0 || position >= sites.Count || !sites.Contains(source)) return;
                if (_prefs.Pinned.Contains(sites[position])) _prefs.Pinned.Add(source);
                else _prefs.Pinned.Remove(source);
                sites.Remove(source);
                sites.Insert(position, source);
                _prefs.Order = sites;
                ChangedModules();
            }
            void Right(Button button)
            {
                DockPanel.SetDock(button, Dock.Right);
                row.Children.Add(button);
            }
            var down = Chip("↓","Ниже", () => Place(site, index + 1));
            var up = Chip("↑","Выше", () => Place(site, index - 1));
            up.IsEnabled = index > 0;
            down.IsEnabled = index < sites.Count - 1;
            Right(down);
            Right(up);
            var pinned = _prefs.Pinned.Contains(site);
            Right(Chip(pinned ? "★" : "☆", pinned ? "Открепить" : "Закрепить", () =>
            {
                if (!_prefs.Pinned.Remove(site)) _prefs.Pinned.Add(site);
                ChangedModules();
            }));
            row.Children.Add(Toggle(site, PublishLimits.Name(site)));
            Point? origin = null;
            const string format = "CrossPost.SiteOrder";
            row.PreviewMouseLeftButtonDown += (_, e) => origin = e.GetPosition(row);
            row.PreviewMouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || origin is not Point start ||
                    Math.Abs(e.GetPosition(row).Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                origin = null;
                DragDrop.DoDragDrop(row, new DataObject(format, site), DragDropEffects.Move);
            };
            row.Drop += (_, e) => { if (e.Data.GetData(format) is string source) Place(source, index); };
            SiteChoices.Children.Add(row);
        }
    }

    private void ApplyModules()
    {
        foreach (var (site, download) in _downloads.ToArray())
            if (!PlatformOn(site)) download.Cancel();
        NavCompose.Visibility = Visible(Feature("crosspost"));
        NavStats.Visibility = Visible(Feature("statistics"));
        if (!Feature("crosspost") && ComposeScreen.IsVisible) SwitchView(LibraryView);
        ScheduleToggle.Visibility = QueueButton.Visibility = Visible(Feature("schedule"));
        ScheduleColumn.Width = new GridLength(Feature("schedule") ? 46 : 0);
        ScheduleToggle.SetValue(Border.CornerRadiusProperty, new CornerRadius(0,10,10,0));
        SendButton.SetValue(Border.CornerRadiusProperty, Feature("schedule") ? new CornerRadius(10,0,0,10) : new CornerRadius(10));
        if (!Feature("schedule")) SchedulePanel.Visibility = Visibility.Collapsed;
        SignatureBar.Visibility = Visible(Feature("signature"));
        TextOptions.Visibility = Visible(Feature("options"));
        TranslationActions.Visibility = Visible(Feature("translation"));
        HashtagsCard.Visibility = Visible(Feature("hash"));
        SuggestHashButton.Visibility = Visible(Feature("tagger"));
        if (TagsView.Visibility == Visibility.Visible) ShowEditorText(this, new());
        MainTargets.Children.Clear();
        foreach (var (control, site) in new[] { (TargetTelegram,"telegram"), (TargetDiscord,"discord"), (TargetBluesky,"bluesky") }
            .OrderBy(t => Rank(t.Item2)))
        {
            control.Visibility = Visible(PlatformOn(site));
            MainTargets.Children.Add(control);
        }
        foreach (var item in DestinationPlatform.Items.OfType<ComboBoxItem>())
            item.Visibility = Visible(PlatformOn((string)item.Tag));
        var buttons = SettingsButtons.Where(b => Platforms.Contains((string)b.Tag)).ToArray();
        var first = SettingsLinks.Children.IndexOf(buttons[0]);
        foreach (var button in buttons) SettingsLinks.Children.Remove(button);
        foreach (var button in buttons.OrderBy(b => Rank((string)b.Tag)))
            SettingsLinks.Children.Insert(first++,button);
        RefreshDestinations();
        FilterSettings(this, null!);
        UpdateResponsiveLayout();
        RenderTargetSummary();
    }
}
