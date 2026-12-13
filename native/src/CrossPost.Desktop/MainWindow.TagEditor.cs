using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private static readonly string[] TagSites = ["floofgens", "blep.art", "e621"];
    private Dictionary<string, ImageTags?[]>? _siteTags;
    private Draft? _beforePaste;
    private readonly Dictionary<string, TagScore[]> _scores = new(StringComparer.OrdinalIgnoreCase);
    private string Site => TagSite.SelectedValue as string ?? "floofgens";
    private int FileIndex => ImageList.SelectedIndex;
    private TagCatalog Catalog(string site) => new(Path.Combine(App.DataFolder, "catalogs"), site);

    private void ShowEditorText(object sender, RoutedEventArgs e)
    {
        TagsView.Visibility = Visibility.Collapsed;
        ComposeColumns.Visibility = Visibility.Visible;
        _compactPreview = false;
        UpdateResponsiveLayout();
        UpdatePreview();
        RenderTargetSummary();
    }

    private void OpenTags(object sender, RoutedEventArgs e)
    {
        if (_images.Count == 0) { StatusLabel.Text = "Сначала добавьте файл."; return; }
        var sites = TagSites.Where(PlatformOn).ToArray();
        if (sites.Length == 0) { StatusLabel.Text = "Включите booru-площадку в «Площадки и функции»."; return; }
        var preferred = SelectedDestinationCandidates().Select(c => c.Options.Platform).FirstOrDefault(sites.Contains);
        var previous = Site;
        TagSite.Items.Clear();
        foreach (var site in sites) TagSite.Items.Add(new ComboBoxItem { Content = PublishLimits.Name(site), Tag = site });
        TagSite.SelectedValue = preferred ?? (sites.Contains(previous) ? previous : sites[0]);
        if (FileIndex < 0) ImageList.SelectedIndex = 0;
        if (sender == TagsTab && CurrentDraft.TagsAt(Site, FileIndex).Reviewed)
        {
            var draft = CurrentDraft;
            var first = Enumerable.Range(0, _images.Count).FirstOrDefault(i => !draft.TagsAt(Site, i).Reviewed, FileIndex);
            ImageList.SelectedIndex = first;
        }
        ComposeColumns.Visibility = Visibility.Collapsed;
        TagsView.Visibility = Visibility.Visible;
        TagEntry.Clear();
        RenderTags();
        UpdateResponsiveLayout();
    }

    private void SizeTags(object sender, SizeChangedEventArgs e) => FitTags();
    private void FitTags()
    {
        var tileWidth = Math.Clamp((AlbumStrip.ActualWidth - 4) / Math.Max(1,_images.Count) - 7, 157, 345);
        foreach (Button tile in TagFilmstrip.Children) tile.Width = tileWidth;
        var narrow = TagsView.ActualWidth < 950 * Math.Max(1, _prefs.Font / 100d) || !Feature("tagger");
        TagRight.Width = new GridLength(narrow ? 0 : 1, GridUnitType.Star);
        Grid.SetColumn(ChosenCard, narrow ? 0 : 1);
        Grid.SetRow(SuggestionsCard, narrow ? 1 : 0);
        SuggestionsCard.Margin = new(0, 0, narrow ? 0 : 14, 16);
        SuggestionsCard.Visibility = Visible(Feature("tagger"));
    }

    private void TagSiteChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TagsView?.IsVisible != true || TagSite.SelectedItem == null) return;
        TagEntry.Clear();
        RenderTags();
    }

    private void SelectTagFile(int index)
    {
        ImageList.SelectedIndex = index;
        TagEntry.Clear();
        RenderTags();
    }

    private void NextFile(object sender, RoutedEventArgs e)
    {
        if (FileIndex + 1 >= _images.Count) ShowEditorText(sender, e);
        else SelectTagFile(FileIndex + 1);
    }

    private void RefreshTagCount()
    {
        if (TagsTab == null) return;
        var count = _siteTags?.GetValueOrDefault(Site)?.Count(t => t?.Reviewed == true) ?? 0;
        TagsTab.Content = _images.Count == 0 ? "Теги" : $"Теги · {count}/{_images.Count}";
        TagsTab.ToolTip = $"Проверено файлов для {PublishLimits.Name(Site)}";
        ReviewCount.Text = $"Проверено · {count} из {_images.Count}";
    }

    private Button Chip(string title, string hint, Action action, string color = "FieldBrush")
    {
        var chip = new Button
        {
            // A string in a WPF button treats the first underscore as an access key.
            Style = (Style)FindResource("CompactButtonStyle"), Content = new TextBlock { Text = title }, ToolTip = hint,
            Margin = new Thickness(0, 0, 6, 6), MinHeight = 32
        };
        chip.SetResourceReference(BackgroundProperty, color);
        chip.Click += (_, _) => action();
        return chip;
    }

    private Button TagPill(string text, string hint, Action action, double strength)
    {
        var pill = Chip(text, hint, action);
        pill.SetResourceReference(FontSizeProperty, "Type140");
        pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(24));
        pill.Padding = new Thickness(13,7,13,7);
        pill.Margin = new Thickness(0,0,8,8);
        var field = ((SolidColorBrush)FindResource("FieldBrush")).Color;
        var accent = ((SolidColorBrush)FindResource("AccentFillBrush")).Color;
        var ink = ((SolidColorBrush)FindResource("AccentInkBrush")).Color;
        var fill = Blend(field, accent, strength);
        pill.Background = new SolidColorBrush(fill);
        pill.BorderBrush = new SolidColorBrush(Blend(field, ink, .55));
        pill.Foreground = Luminance(fill) < .18 ? Brushes.White : Brushes.Black;
        return pill;
    }

    private void RenderTags()
    {
        if (FileIndex < 0 || FileIndex >= _images.Count) return;
        FitTags();
        RefreshTagCount();
        var draft = CurrentDraft;
        TagFilmstrip.Children.Clear();
        var empty = new List<int>();
        for (var i = 0; i < _images.Count; i++)
        {
            var position = i;
            var tags = draft.TagsAt(Site, i);
            var n = tags.Names.Length;
            if (n == 0) empty.Add(i + 1);
            var file = _images[i];
            var item = Chip("", Path.GetFileName(file), () => SelectTagFile(position));
            item.BorderBrush = (Brush)FindResource(FileIndex == i ? "AccentBrush" : "LineBrush");
            item.BorderThickness = new Thickness(2);
            item.Padding = new Thickness(4);
            var content = new Grid { Height = 100, ClipToBounds = true };
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var thumb = ThumbnailFor(file);
            if (thumb != null) content.Background = new ImageBrush(thumb) { Stretch = Stretch.UniformToFill };
            else content.Children.Add(new TextBlock { Text = Path.GetFileName(file), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(8) });
            var label = n == 0 ? "Без тегов" : $"Тегов · {n}";
            var badge = new TextBlock { Text = $"{i+1}   {label}" + (tags.Reviewed ? "  ✓" : ""), Foreground = Brushes.White };
            badge.SetResourceReference(FontSizeProperty, "Type120");
            content.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(220,18,19,28)),
                CornerRadius = new(12), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
                Padding = new(9,4,9,4), Margin = new(6), Child = badge });
            item.Content = content;
            TagFilmstrip.Children.Add(item);
        }
        FitTags();
        ((Button)TagFilmstrip.Children[FileIndex]).BringIntoView();
        var current = draft.TagsAt(Site, FileIndex);
        ChosenHeading.Text = $"Теги рисунка · {current.Names.Length}";
        ChosenTags.Children.Clear();
        var generated = BooruClient.Tags("", current.Generated);
        foreach (var name in current.Names)
        {
            var ai = generated.Contains(name);
            var chip = TagPill(name + "  ×", (ai ? "JTP" : "Вручную") + " · Удалить тег",
                () => EditTags(t => t.Remove(name)), ai ? .41 : .20);
            ChosenTags.Children.Add(chip);
        }
        TagChecked.IsChecked = current.Reviewed;
        TagChecked.IsEnabled = current.Names.Length > 0;
        PasteEmpty.IsEnabled = empty.Count > 0;
        PasteEmpty.Content = $"Вставить всем без тегов ({empty.Count})";
        TagHint.Text = empty.Count == 0 ? "Все файлы размечены." : "Без тегов · " + string.Join(", ", empty);
        UndoTags.Visibility = Visible(_beforePaste != null);
        NextFileButton.Content = FileIndex + 1 < _images.Count ? "Следующий файл →" : "К посту →";
        var destinations = SelectedDestinationCandidates().Where(c => c.Options.Platform == Site && c.Matches(draft));
        FinalTags.Text = string.Join("\n", destinations.Select(c => DestinationHeading(c.Options) + "\n" +
            string.Join(" ", BooruClient.FileTags(Site, c.Options.BooruTags, draft, FileIndex))));
        if (FinalTags.Text.Length == 0) FinalTags.Text = "Площадка не выбрана для отправки. Теги останутся в черновике.";
        DrawCloud();
    }

    private void EditTags(Func<ImageTags, ImageTags> edit, bool paste = false, bool onlyEmpty = false)
    {
        if (FileIndex < 0) return;
        var draft = CurrentDraft;
        var updated = draft.EditTags(Site, FileIndex, edit, onlyEmpty);
        if (updated.SameTags(draft)) return;
        _beforePaste = paste ? draft : null;
        _siteTags = updated.SiteTags;
        TagsChanged();
    }

    private void TagsChanged()
    {
        _draftTimer.Stop(); _draftTimer.Start();
        RenderTags();
    }

    private void ReviewTags(object sender, RoutedEventArgs e) => EditTags(t => t with { Reviewed = TagChecked.IsChecked == true });
    private void UndoPaste(object sender, RoutedEventArgs e)
    {
        if (_beforePaste == null) return;
        _siteTags = _beforePaste.SiteTags;
        _beforePaste = null;
        TagsChanged();
    }

    private async void CopyTags(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        var names = CurrentDraft.TagsAt(Site, FileIndex).Names;
        if (names.Length > 0) Clipboard.SetText(string.Join(' ', names));
        TagHint.Text = names.Length == 0 ? "Нет тегов для копирования." : $"Скопировано тегов · {names.Length}";
        return Task.CompletedTask;
    });

    private async void PasteTags(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        AddInput(Clipboard.GetText(), true, sender == PasteEmpty);
        return Task.CompletedTask;
    });

    private void EnterTag(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; AddTypedTags(sender, e); }
    }
    private void AddTypedTags(object sender, RoutedEventArgs e) => AddInput(TagEntry.Text);
    private void AddInput(string raw, bool paste = false, bool onlyEmpty = false)
    {
        if (raw.Length > 32000) { TagHint.Text = "Слишком большой список тегов."; return; }
        var names = BooruClient.Tags("", raw);
        if (names.Length is 0 or > 512) { TagHint.Text = "Укажите от 1 до 512 тегов."; return; }
        var info = ReadTags(names);
        var canonical = string.Join(" ", names.Select(n => info.GetValueOrDefault(n)?.Name ?? n));
        EditTags(t => t.Add(canonical), paste, onlyEmpty);
        if (!paste) TagEntry.Clear();
    }

    private Dictionary<string, CatalogTag> ReadTags(string[] names)
    {
        try { return Catalog(Site).Lookup(names); }
        catch (Exception error) { StatusLabel.Text = "Словарь недоступен. " + error.Message; return []; }
    }

    private void CompleteTag(object sender, TextChangedEventArgs e)
    {
        MatchesPanel.Children.Clear();
        var key = TagEntry.Text.Trim().ToLowerInvariant();
        if (key.Length is < 2 or > 80 || key.Contains(' ')) return;
        try
        {
            var names = Catalog(Site).Search(key);
            var info = ReadTags(names);
            foreach (var n in names)
            {
                var name = info.GetValueOrDefault(n)?.Name ?? n;
                MatchesPanel.Children.Add(Chip(n == name ? n : n + " → " + name, "Добавить", () => AddInput(name)));
            }
        }
        catch (Exception error) { StatusLabel.Text = error.Message; }
    }

    private async void SuggestBooruTags(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (!Feature("tagger") || FileIndex < 0) return;
        var settings = await _store.ReadDocumentAsync<TaggerSettings>(TaggerSettingsKey)
            ?? throw new InvalidOperationException("Сначала подключите JTP в настройках Теггера.");
        MainContent.IsEnabled = false;
        var files = sender == TagAlbum ? _images.ToArray() : [_images[FileIndex]];
        StatusLabel.Text = "Размечаю файлы локально…";
        var scores = await Tagger.ScoreFilesAsync(settings, files, ct);
        ct.ThrowIfCancellationRequested();
        for (var i = 0; i < files.Length; i++) _scores[files[i]] = scores[i];
        DrawCloud();
        StatusLabel.Text = $"Обработано файлов · {files.Length}. Выберите подходящие теги.";
    });

    private void FilterCloud(object sender, RoutedEventArgs e)
    {
        if (!_loaded || !TagsView.IsVisible) return;
        _prefs.Threshold = (int)Threshold.Value;
        _prefs.Sort = TagSort.SelectedIndex;
        SavePreferencesSoon();
        DrawCloud();
    }

    private void ShowIgnored(object sender, RoutedEventArgs e) =>
        IgnoredTags.Visibility = Visible(IgnoredTags.Visibility != Visibility.Visible);

    private void DrawCloud()
    {
        if (!Feature("tagger") || FileIndex < 0) return;
        TagThresholdLabel.Text = $"Порог · {Threshold.Value:0}%";
        Cloud.Children.Clear();
        IgnoredTags.Children.Clear();
        foreach (var name in _prefs.HiddenTags)
            IgnoredTags.Children.Add(Chip(name + "  ×", "Вернуть подсказку", () =>
            { _prefs.HiddenTags.Remove(name); SavePreferencesSoon(); DrawCloud(); }));
        if (!_scores.TryGetValue(_images[FileIndex], out var raw))
        {
            CloudHint.Text = "Разметьте рисунок или весь альбом. Выбранные теги сохранятся.";
            return;
        }
        var existing = CurrentDraft.TagsAt(Site, FileIndex).Names;
        var info = ReadTags(raw.Select(t => t.Name).Concat(existing).ToArray());
        var excluded = existing.SelectMany(n => info.GetValueOrDefault(n)?.Implied ?? [])
            .Concat(existing.Select(n => info.GetValueOrDefault(n)?.Name ?? n)).ToHashSet();
        var items = raw.Where(t => t.Score >= Threshold.Value / 100f)
            .Select(t => (Score: t, Info: info.GetValueOrDefault(t.Name) ?? new CatalogTag(t.Name, -1, [])))
            .Where(t => !excluded.Contains(t.Info.Name) && !_prefs.HiddenTags.Contains(t.Info.Name))
            .DistinctBy(t => t.Info.Name);
        items = TagSort.SelectedIndex switch
        {
            1 => items.OrderBy(t => t.Info.Name),
            2 => items.OrderBy(t => t.Info.Category).ThenByDescending(t => t.Score.Score),
            _ => items.OrderByDescending(t => t.Score.Score)
        };
        foreach (var (score, tag) in items)
        {
            var name = tag.Name;
            var hint = score.Name == name ? "Добавить" : score.Name + " → " + name;
            var chip = TagPill($"+ {name}   {score.Score:P0}", hint + " · ПКМ — скрыть",
                () => EditTags(t => t.Add(name, true)), score.Score * score.Score);
            var hide = new MenuItem { Header = "Больше не предлагать" };
            hide.Click += (_, _) => { _prefs.HiddenTags.Add(name); SavePreferencesSoon(); DrawCloud(); };
            chip.ContextMenu = new ContextMenu();
            chip.ContextMenu.Items.Add(hide);
            Cloud.Children.Add(chip);
        }
        CloudHint.Text = Cloud.Children.Count == 0 ? "Нет новых подсказок. Попробуйте снизить порог." :
            "Нажмите, чтобы добавить. Правой кнопкой можно скрыть подсказку.";
    }
}
