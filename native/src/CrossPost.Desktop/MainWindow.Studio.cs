using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private const string ComposerLayoutKey = "composer-layout";
    private bool _studio;

    private async Task LoadComposerLayoutAsync()
    {
        var layout = await _store.ReadDocumentAsync<string>(ComposerLayoutKey);
        ApplyComposerLayout(layout == "studio");
    }

    private async void ChangeComposerLayout(object sender, RoutedEventArgs e)
    {
        var studio = sender == StudioChoice;
        if (!_loaded || _busy || studio == _studio)
        {
            SelectLayoutChoice();
            return;
        }
        LayoutChoices.IsEnabled = false;
        try
        {
            await _store.SaveDocumentAsync(ComposerLayoutKey, studio ? "studio" : "classic");
            ApplyComposerLayout(studio);
            StatusLabel.Text = studio ? "Выбран редактор «Студия»." : "Выбран редактор «Классика».";
        }
        catch (Exception error)
        {
            SelectLayoutChoice();
            StatusLabel.Text = "Не удалось сменить вид редактора. " + error.Message;
        }
        finally { LayoutChoices.IsEnabled = true; }
    }

    private void SelectLayoutChoice()
    {
        ClassicChoice.IsChecked = !_studio;
        StudioChoice.IsChecked = _studio;
    }

    // Both layouts keep the same input controls, handlers and draft, including unsaved fields.
    private void ApplyComposerLayout(bool studio)
    {
        _studio = studio;
        SelectLayoutChoice();
        LayoutHint.Text = studio
            ? "Предпросмотр и получатели подстраиваются под ширину окна. Раскладку можно выбрать в персонализации."
            : "Справа находятся получатели и отправка. Предпросмотр текста — под редактором.";
        ClassicPreviewCard.Visibility = ClassicLinks.Visibility = RatingHint.Visibility = MediaFormats.Visibility =
            studio ? Visibility.Collapsed : Visibility.Visible;
        StudioCard.Visibility = StudioLinks.Visibility = StudioMode.Visibility =
            studio ? Visibility.Visible : Visibility.Collapsed;
        var bottom = studio && !_wideStudio;
        StudioLinks.Visibility = Visible(bottom);
        ClassicLinks.Visibility = Visible(!bottom);
        Grid.SetRow(PublicationSidebar, bottom ? 1 : 0);
        Grid.SetColumn(PublicationSidebar, bottom ? 0 : _wideStudio ? 4 : 2);
        Grid.SetColumnSpan(PublicationSidebar, bottom ? 3 : 1);
        PublicationSidebar.Padding = bottom ? new Thickness(14,10,14,10) : new Thickness(20,18,20,18);
        PublicationSidebar.Margin = bottom ? new Thickness(0,12,0,0) : new Thickness(0);
        PublishHeading.Margin = new Thickness(0,0,0,bottom ? 2 : 14);
        PublishTitle.Text = bottom ? "Получатели" : "Публикация";
        DockPanel.SetDock(SelectedDestinationCount, bottom ? Dock.Left : Dock.Right);
        SelectedDestinationCount.Margin = new Thickness(bottom ? 5 : 0,0,0,0);
        MediaCard.Padding = TextCard.Padding = bottom ? new Thickness(14,12,14,12) : new Thickness(20,18,20,18);
        MediaCard.Margin = new Thickness(0,0,0,bottom ? 10 : 16);
        MediaTitleBar.Margin = new Thickness(0,0,0,bottom ? 5 : 14);
        RatingPanel.Margin = new Thickness(0,bottom ? 7 : 14,0,0);
        AddFiles.Content = bottom ? "Добавить" : "Добавить файлы";
        FileDropButton.Height = bottom ? 110 : 150;
        UpdateMediaLayout();
        MainTargets.Columns = bottom ? 3 : 1;
        StudioActionsColumn.Width = new GridLength(bottom ? 254 : 0);
        Grid.SetColumn(ComposeActions, bottom ? 1 : 0);
        Grid.SetRow(ComposeActions, bottom ? 0 : 1);
        Grid.SetRowSpan(ComposeActions, bottom ? 3 : 1);
        ComposeActions.Margin = new Thickness(bottom ? 16 : 0,0,0,0);
        ComposeActions.VerticalAlignment = VerticalAlignment.Center;
        ScheduleFields.Orientation = bottom ? Orientation.Horizontal : Orientation.Vertical;
        ScheduleDate.Width = bottom ? 147 : double.NaN;
        ScheduleClock.Width = bottom ? 78 : double.NaN;
        ScheduleClock.Margin = bottom ? new Thickness(8,0,8,0) : new Thickness(0,0,0,8);
        ScheduleSubmit.VerticalAlignment = VerticalAlignment.Center;
        UpdateStudioBarHeight();
        DestinationScroll.ScrollToTop();
        UpdateResponsiveLayout();
        RenderTargetSummary();
        if (studio) UpdateStudioMedia();
    }

    private void StudioSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reserve space for the caption even on a laptop with a short work area.
        StudioImage.MaxHeight = Math.Clamp(e.NewSize.Height * .40, 92, 270);
    }

    private void UpdateMediaLayout()
    {
        var hasFiles = _images.Count > 0;
        MediaTitle.Text = _studio && hasFiles ? $"Файлы · {_images.Count}" : "Файлы";
        ImageLabel.Visibility = !_studio && hasFiles ? Visibility.Visible : Visibility.Collapsed;
        MediaPreviewExpander.Visibility = hasFiles && (!_studio || _images.Any(Draft.IsVideo))
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _showAdditional;
    private void ToggleStudioTargets(object sender, RoutedEventArgs e)
    {
        _showAdditional = !_showAdditional;
        UpdateStudioBarHeight();
        DestinationScroll.ScrollToTop();
    }

    private void UpdateStudioBarHeight()
    {
        var bottom = _studio && !_wideStudio;
        var expanded = bottom && ExtraDestinations.Items.Count > 0 && _showAdditional;
        var scheduled = SchedulePanel.Visibility == Visibility.Visible;
        MoreStudioTargets.Visibility = ExtraDestinations.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        MoreStudioTargets.Content = expanded ? "Свернуть ↑" : $"Ещё {ExtraDestinations.Items.Count} ↓";
        MoreStudioTargets.ToolTip = "Дополнительные каналы публикации";
        ExtraGroup.Visibility = !bottom || expanded ? Visibility.Visible : Visibility.Collapsed;
        TargetSummary.Visibility = !bottom || expanded ? Visibility.Visible : Visibility.Collapsed;
        PublicationSidebar.Height = !bottom ? double.NaN : (expanded ? 244 : scheduled ? 202 : 118) * Math.Max(1, _prefs.Font / 100d);
    }

    private sealed record StudioTarget(AppOptions Options, bool Enabled)
    {
        public string Label => PublishLimits.Name(Options.Platform)
            + (Options.DestinationName.Length == 0 ? "" : " · " + Options.DestinationName);
        public bool SameAs(AppOptions other) =>
            Options.Platform == other.Platform && Options.DestinationId == other.DestinationId;
    }

    private void SyncStudioTargets()
    {
        if (!_studio) return;
        UpdateStudioBarHeight();
        var previous = StudioPicker.SelectedItem as StudioTarget;
        var choices = SelectedDestinationCandidates(all: true)
            .Select(candidate => new StudioTarget(candidate.Options, candidate.Enabled)).ToArray();
        if (StudioPicker.ItemsSource is StudioTarget[] current && current.SequenceEqual(choices))
        {
            UpdateStudioPreview();
            return;
        }
        var selected = SelectedDestinationCandidates().Select(c => c.Options).ToArray();
        if (choices.Length == 0)
        {
            StudioPicker.ItemsSource = choices;
            StudioAccount.Text = "Нет активных площадок";
            StudioCount.Text = "";
            StudioState.Text = StudioText.Text = StudioNote.Text = StudioCode.Text = "";
            return;
        }
        var preferred = choices.FirstOrDefault(t => previous != null && t.SameAs(previous.Options))
            ?? choices.FirstOrDefault(t => selected.Any(t.SameAs)) ?? choices[0];
        StudioPicker.ItemsSource = choices;
        StudioPicker.SelectedItem = preferred;
    }

    private void StudioDestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StudioPicker.SelectedItem == null) return;
        StudioScroll.ScrollToTop();
        UpdateStudioPreview();
    }

    private void UpdateStudioMedia()
    {
        if (!_studio) return;
        var file = ImageList.SelectedItem as ImageRow;
        StudioMedia.Visibility = file == null ? Visibility.Collapsed : Visibility.Visible;
        if (file == null) return;
        StudioFile.Visibility = PreviewImage.Source == null ? Visibility.Visible : Visibility.Collapsed;
        StudioFile.Text = Draft.IsVideo(file.Path) ? "Видео · " + file.Label : "Нет превью · " + file.Label;
        var gif = Draft.IsGif(file.Path);
        StudioIndexBadge.Visibility = (_images.Count > 1 || gif) && PreviewImage.Source != null ? Visibility.Visible : Visibility.Collapsed;
        StudioIndex.Text = (gif ? "Первый кадр GIF · " : "") + $"{ImageList.SelectedIndex + 1} / {_images.Count}";
    }

    private void UpdateStudioPreview()
    {
        if (!_studio || StudioPicker.SelectedItem is not StudioTarget target) return;
        var options = target.Options;
        var draft = CurrentDraft;
        var preview = PublicationPreview.ForEditor(draft, options);
        var included = SelectedDestinationCandidates().Any(c => target.SameAs(c.Options));
        var state = !target.Enabled ? "Назначение выключено" :
            !DestinationRouting.Accepts(options, draft.ContentLabel) ? "Не подходит рейтингу" :
            included ? "В списке получателей" : "Только просмотр";
        StudioAccount.Text = DestinationHeading(options);
        StudioNote.Foreground = (Brush)FindResource(preview.Error != null ? "TextBrush" : "MutedBrush");
        StudioState.Text = state;
        (StudioCode.Text, StudioBadge.Background) = options.Platform switch
        {
            "telegram" => ("TG", Brushes.SteelBlue), "discord" => ("DS", Brushes.SlateBlue),
            "bluesky" => ("BS", Brushes.RoyalBlue), "vk" or "vk-browser" => ("VK", Brushes.DodgerBlue),
            "deviantart" => ("DA", Brushes.SeaGreen), "reddit" => ("R", Brushes.OrangeRed),
            "joyreactor" => ("JR", Brushes.DarkOrange), "x" => ("X", Brushes.Black),
            "blep.art" => ("BA", Brushes.Teal), "floofgens" => ("FG", Brushes.Teal),
            _ => ("E6", Brushes.Teal)
        };
        StudioText.Text = preview.Text.Length > 0 ? preview.Text : preview.ImageCount == 0 ? "Добавьте текст или файлы" : "";
        StudioText.Visibility = StudioText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        StudioCount.Text = $"{preview.TextCount} / {preview.TextLimit} · {preview.Language}";
        var overLimit = preview.TextCount > preview.TextLimit ||
            (options.Platform == "bluesky" && System.Text.Encoding.UTF8.GetByteCount(preview.Text) > 3000);
        StudioCount.Foreground = overLimit ? Brushes.Salmon : (Brush)FindResource("MutedBrush");
        StudioNote.Text = string.Join(" ", new[] { preview.Error, overLimit ? "Превышен лимит текста." : null,
            preview.Media }.Where(t => !string.IsNullOrWhiteSpace(t)));
    }
}
