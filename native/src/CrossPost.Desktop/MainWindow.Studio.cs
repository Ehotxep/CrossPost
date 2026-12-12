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
            ? "Справа виден пост для выбранного канала. Получатели и отправка находятся внизу."
            : "Справа находятся получатели и отправка. Предпросмотр текста — под редактором.";
        ClassicPreviewCard.Visibility = ClassicLinks.Visibility = RatingHint.Visibility = MediaFormats.Visibility =
            studio ? Visibility.Collapsed : Visibility.Visible;
        StudioCard.Visibility = StudioLinks.Visibility = StudioMode.Visibility =
            studio ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(PublicationSidebar, studio ? 1 : 0);
        Grid.SetColumn(PublicationSidebar, studio ? 0 : 2);
        Grid.SetColumnSpan(PublicationSidebar, studio ? 3 : 1);
        PublicationSidebar.Padding = studio ? new Thickness(14,10,14,10) : new Thickness(20,18,20,18);
        PublicationSidebar.Margin = studio ? new Thickness(0,12,0,0) : new Thickness(0);
        PublishHeading.Margin = new Thickness(0,0,0,studio ? 2 : 14);
        PublishTitle.Text = studio ? "Получатели" : "Публикация";
        DockPanel.SetDock(SelectedDestinationCount, studio ? Dock.Left : Dock.Right);
        SelectedDestinationCount.Margin = new Thickness(0,0,studio ? 10 : 0,0);
        MainTargets.Columns = studio ? 3 : 1;
        StudioActionsColumn.Width = new GridLength(studio ? 254 : 0);
        Grid.SetColumn(ComposeActions, studio ? 1 : 0);
        Grid.SetRow(ComposeActions, studio ? 0 : 1);
        Grid.SetRowSpan(ComposeActions, studio ? 3 : 1);
        ComposeActions.Margin = new Thickness(studio ? 16 : 0,0,0,0);
        ComposeActions.VerticalAlignment = VerticalAlignment.Center;
        ScheduleFields.Orientation = studio ? Orientation.Horizontal : Orientation.Vertical;
        ScheduleDate.Width = studio ? 147 : double.NaN;
        ScheduleClock.Width = studio ? 78 : double.NaN;
        ScheduleClock.Margin = studio ? new Thickness(8,0,8,0) : new Thickness(0,0,0,8);
        ScheduleSubmit.VerticalAlignment = VerticalAlignment.Center;
        UpdateStudioBarHeight();
        DestinationScroll.ScrollToTop();
        UpdateResponsiveLayout();
        RenderTargetSummary();
        if (studio) UpdateStudioMedia();
    }

    private void StudioTargetsScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_studio) MoreStudioTargets.Content = DestinationScroll.VerticalOffset > 0 ? "Основные ↑" : "Другие каналы ↓";
    }

    private void ScrollStudioTargets(object sender, RoutedEventArgs e)
    {
        if (DestinationScroll.VerticalOffset > 0) DestinationScroll.ScrollToTop();
        else DestinationScroll.ScrollToVerticalOffset(ExtraDestinationHeading.TranslatePoint(new Point(), DestinationScroll).Y);
    }

    private void UpdateStudioBarHeight()
    {
        PublicationSidebar.Height = !_studio ? double.NaN :
            SchedulePanel.Visibility == Visibility.Visible ? 200 : 118;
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
        MoreStudioTargets.Visibility = _destinations.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var previous = StudioPicker.SelectedItem as StudioTarget;
        var choices = SelectedDestinationCandidates(all: true)
            .Select(candidate => new StudioTarget(candidate.Options, candidate.Enabled)).ToArray();
        var selected = SelectedDestinationCandidates().Select(c => c.Options).ToArray();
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
        StudioIndexBadge.Visibility = _images.Count > 1 && PreviewImage.Source != null ? Visibility.Visible : Visibility.Collapsed;
        StudioIndex.Text = $"{ImageList.SelectedIndex + 1} / {_images.Count}";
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
