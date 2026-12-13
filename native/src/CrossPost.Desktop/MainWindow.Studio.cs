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
            ? "Галерея слева, инструменты справа. В персонализации можно вынести получателей в третью колонку."
            : "Галерея слева, текст с кратким предпросмотром справа.";
        ClassicPreviewCard.Visibility = RatingHint.Visibility = Visible(!studio);
        _postPreview = false;
        TextCard.Padding = new Thickness(14,12,14,12);
        UpdateMediaLayout();
        ArrangeDestinations();
        UpdateResponsiveLayout();
        RenderTargetSummary();
        UpdateStudioMedia();
    }

    private void ArrangeDestinations()
    {
        var scale = Math.Max(1, _prefs.Font / 100d);
        var bottom = !_wideStudio;
        var horizontal = bottom && !_dockRight;
        StudioLinks.Visibility = Visible(bottom);
        ClassicLinks.Visibility = Visible(!bottom);
        StudioMode.Visibility = Visible(!_dockRight);
        Grid.SetRow(PublicationSidebar, bottom ? 1 : 0);
        Grid.SetColumn(PublicationSidebar, _dockRight ? 2 : bottom ? 0 : 4);
        Grid.SetColumnSpan(PublicationSidebar, horizontal ? 3 : 1);
        PublicationSidebar.Padding = new Thickness(14,12,14,12);
        PublicationSidebar.Margin = bottom ? new Thickness(0,12,0,0) : new Thickness(0);
        PublishHeading.Margin = new Thickness(0,0,0,bottom ? 2 : 14);
        PublishTitle.Text = bottom ? "Получатели" : "Публикация";
        DockPanel.SetDock(SelectedDestinationCount, Dock.Left);
        SelectedDestinationCount.Margin = new Thickness(5,0,0,0);
        MainTargets.Columns = bottom ? 3 : 1;
        StudioActionsColumn.Width = new GridLength(horizontal ? 256 * scale : 0);
        Grid.SetColumn(ComposeActions, horizontal ? 1 : 0);
        Grid.SetRow(ComposeActions, horizontal ? 0 : _dockRight ? 2 : 1);
        Grid.SetRowSpan(ComposeActions, horizontal ? 3 : 1);
        Grid.SetRow(DestinationScroll, _dockRight ? 1 : 2);
        var rows = ((Grid)ComposeActions.Parent).RowDefinitions;
        rows[1].Height = _dockRight ? new(1,GridUnitType.Star) : GridLength.Auto;
        rows[2].Height = _dockRight ? GridLength.Auto : new(1,GridUnitType.Star);
        ComposeActions.Margin = new Thickness(horizontal ? 14 : 0,0,0,0);
        ComposeActions.VerticalAlignment = VerticalAlignment.Center;
        ScheduleFields.Orientation = bottom && !_dockRight ? Orientation.Horizontal : Orientation.Vertical;
        ScheduleDate.Width = horizontal ? 135 * scale : double.NaN;
        ScheduleClock.Width = horizontal ? 75 * scale : double.NaN;
        ScheduleClock.Margin = horizontal ? new Thickness(8,0,8,0) : new Thickness(0,0,0,8);
        ScheduleSubmit.VerticalAlignment = VerticalAlignment.Center;
        UpdateStudioBarHeight();
        DestinationScroll.ScrollToTop();
    }

    private void StudioSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reserve space for the caption even on a laptop with a short work area.
        StudioImage.MaxHeight = Math.Clamp(e.NewSize.Height * .40, 92, 270);
    }

    private void SizeGallery(object sender, SizeChangedEventArgs e)
    {
        var scale = Math.Max(1, _prefs.Font / 100d);
        var height = e.NewSize.Height / scale;
        ImageList.Resources["FilmstripHeight"] = height < 360 ? 44d : height < 570 ? 66d : 84d;
        UploadIcon.Height = Math.Clamp(height - 210, 0, 120);
        MoveImageUpButton.Visibility = MoveImageDownButton.Visibility = Visible(e.NewSize.Width >= 435 * scale);
    }

    private void UpdateMediaLayout()
    {
        var hasFiles = _images.Count > 0;
        LoadedMedia.Visibility = Visible(hasFiles);
        Gallery.Visibility = Visible(hasFiles && !_images.Any(Draft.IsVideo));
        ImageLabel.Visibility = Visible(!_studio && hasFiles);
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
        var bottom = !_wideStudio;
        var expanded = bottom && ExtraDestinations.Items.Count > 0 && _showAdditional;
        var scheduled = SchedulePanel.Visibility == Visibility.Visible;
        MoreStudioTargets.Visibility = Visible(bottom && ExtraDestinations.Items.Count > 0);
        MoreStudioTargets.Content = expanded ? "Свернуть ↑" : "Развернуть ↓";
        MoreStudioTargets.ToolTip = "Изменить высоту списка получателей";
        TargetSummary.Visibility = !bottom || expanded ? Visibility.Visible : Visibility.Collapsed;
        var scale = Math.Max(1, _prefs.Font / 100d);
        var height = _dockRight ? (expanded || scheduled ? 342 : 232) :
            expanded ? 244 : scheduled ? 202 : ReviewHint.Visibility == Visibility.Visible ? 152 : 128;
        if (!_dockRight && MainContent.ActualHeight < 490 * scale) height = Math.Min(height, 168);
        PublicationSidebar.Height = bottom ? height * scale : double.NaN;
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
        UpdateStudioBarHeight();
        var previous = StudioPicker.SelectedItem as StudioTarget;
        var all = SelectedDestinationCandidates(all: true).ToArray();
        var choices = all.Where(c => App.SmokeTest || !c.Options.Demo ||
                (c.Options.DestinationId.Length == 0 && !all.Any(other => other.Options.Platform == c.Options.Platform && !other.Options.Demo)))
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
        StudioImage.Source = PreviewImage.Source;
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
        if (StudioPicker.SelectedItem is not StudioTarget target) return;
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
