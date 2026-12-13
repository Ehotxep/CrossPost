using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async Task RunWorkspaceSmokeAsync()
    {
        App.TraceSmoke("per-image tag cloud, adaptive layout, module filtering and themes");
        var draft = CurrentDraft;
        var index = ImageList.SelectedIndex;
        var selected = _extraSelected.ToHashSet();
        // Hosted Windows runners may cap HWNDs at 1024 pixels. Measure and render the
        // actual WPF content at the requested workspace size inside the scroll viewer.
        async Task CaptureDesktop(string name, int width = 1400)
        {
            WorkspaceScroll.HorizontalScrollBarVisibility = WorkspaceScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            Workspace.Width = width;
            Workspace.Height = width == 1600 ? 1120 : 950;
            await CaptureWindowAsync(name, fullWorkspace:true);
        }
        try
        {
            LoadBooruImageTags(draft with { BooruImageTags = null, SiteTags = null });
            ImageList.SelectedIndex = 0;
            _extraSelected.Clear();
            RefreshDestinations();
            RenderTargetSummary();
            if (TagsTab.IsVisible || Reviews(CurrentDraft).Length != 0)
                throw new InvalidOperationException("Unselected sites requested tag review");
            // Render the full workspace even if the Windows runner has a small virtual display.
            await CaptureDesktop("23a-two-columns", 1600);
            if (Grid.GetRow(EnglishEditor) != 0 || !EnglishEditor.IsVisible || !RussianEditor.IsVisible ||
                Grid.GetColumn(PublicationSidebar) != 2 || MediaCard.ActualHeight < ComposeColumns.ActualHeight - 1)
                throw new InvalidOperationException("Wide desktop lost the side-by-side editors or full-height media");
            foreach (var toggle in MainTargets.Children.OfType<CheckBox>().Where(t =>
                t.Tag is DestinationProfile { Options.Platform: "floofgens" or "e621" }).ToArray())
            {
                if (!toggle.IsEnabled || toggle.IsChecked == true) throw new InvalidOperationException("Wrong initial recipient state");
                toggle.IsChecked = true;
                toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            }
            var queued = (await _store.QueueAsync()).Count();
            await CaptureDesktop("23b-before-tagging");
            if (Grid.GetColumn(PublicationSidebar) != 2 || !SendButton.IsVisible || !ReviewHint.IsVisible ||
                SendButton.TranslatePoint(new Point(), PublicationSidebar).Y + SendButton.ActualHeight > PublicationSidebar.ActualHeight)
                throw new InvalidOperationException("The review action was clipped in the two-column layout");
            await EnqueueTargetsAsync(DateTimeOffset.UtcNow, true);
            if (!TagsView.IsVisible || !Gallery.IsVisible || ComposeView.IsVisible ||
                TagSite.Items.Count != 2 || (await _store.QueueAsync()).Count() != queued)
                throw new InvalidOperationException("Mixed batch bypassed the review screen");
            ShowEditorText(this, new());
            await EnqueueAsync(DateTimeOffset.UtcNow.AddHours(1));
            if (!TagsView.IsVisible || (await _store.QueueAsync()).Count() != queued)
                throw new InvalidOperationException("Schedule bypassed tag review");
            TagSite.SelectedValue = "floofgens";
            _scores[_images[0]] =
            [
                new("sunset",.99f), new("sky",.97f), new("mountain",.94f), new("cloud",.90f),
                new("outdoors",.86f), new("orange_sky",.82f), new("landscape",.79f), new("horizon",.76f),
                new("dusk",.71f), new("valley",.68f), new("nature",.66f), new("scenery",.61f),
                new("sunlight",.48f), new("forest",.38f), new("snow",.22f)
            ];
            AddInput("mountain sky landscape");
            ((Button)Cloud.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (ChosenTags.Children.Count != 4 || Cloud.Children.Count != 10)
                throw new InvalidOperationException("Tag cloud failed to filter assigned or low confidence tags");
            StatusLabel.Text = "Тестовый альбом · Предложения JTP заданы для проверки интерфейса.";
            await CaptureDesktop("24-tags");
            Gallery.ZoomButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            if (!Gallery.Map.IsVisible || Gallery.Region.Width <= 0 || Gallery.Region.Height <= 0 ||
                Gallery.Region.Width > Gallery.Overview.Width || Gallery.Region.Height > Gallery.Overview.Height)
                throw new InvalidOperationException("Zoom minimap has no viewport or extends beyond the image");
            Gallery.ScaleLabel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Gallery.Map.IsVisible) throw new InvalidOperationException("Fit did not dismiss the minimap");
            TagChecked.IsChecked = true;
            ReviewTags(this, new());
            if (!Reviews(CurrentDraft).Single(r => r.Site == Site && r.Index == 0).Approved ||
                (ImageList.Items[0] as ImageRow)?.Progress != "✓")
                throw new InvalidOperationException("Reviewed file was not marked on the filmstrip");
            // Confirmation rebuilds the chip controls. Wait for WPF to instantiate their templates.
            await CaptureDesktop("24b-reviewed");
            if (!DesignChildren<TextBlock>(Cloud).Any(label => label.Text.Contains("orange_sky")))
                throw new InvalidOperationException("The WPF suggestion label lost a literal underscore");
            AddInput("water water", true, true);
            if (CurrentDraft.TagsAt(Site,1).Text != "water" || CurrentDraft.TagsAt(Site,0).Names.Length != 4)
                throw new InvalidOperationException("Paste changed an existing set");
            UndoPaste(this, new());
            TagSite.SelectedValue = "e621";
            if (ChosenTags.Children.Count != 0 || CurrentDraft.TagsAt("floofgens",1).Names.Length > 0)
                throw new InvalidOperationException("Undo or platform isolation failed");
            Gallery.Following.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (ImageList.SelectedIndex != 1 || Gallery.Picture.Source == null)
                throw new InvalidOperationException("Tagging navigation did not move the gallery");
            Gallery.Previous.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (ImageList.SelectedIndex != 0) throw new InvalidOperationException("Previous file unavailable");
            ShowEditorText(this, new());
            _extraSelected = selected;
            TargetTelegram.IsChecked = false;
            OpenEditorPreview(PreviewTab, new());
            if (!StudioCard.IsVisible || StudioPicker.Items.Count == 0 || !Gallery.IsVisible)
                throw new InvalidOperationException("Preview without recipients failed");
            TargetTelegram.IsChecked = true;
            ShowEditorText(this, new());
            ApplyComposerLayout(true);
            _prefs.Layout = 3;
            StatusLabel.Text = "Тестовый альбом · Студия";
            await CaptureDesktop("25-studio-wide", 1700);
            if (!_wideStudio || Grid.GetColumn(PublicationSidebar) != 4)
                throw new InvalidOperationException("Wide studio did not dock the destinations");
            _prefs.PreviewWidth = 99999;
            UpdateResponsiveLayout();
            UpdateLayout();
            if (MediaCard.ActualWidth < GalleryColumn.MinWidth - 1 || ComposeView.ActualWidth > PublicationColumn.MaxWidth + 1)
                throw new InvalidOperationException("Saved splitter width hid a panel");
            _prefs.PreviewWidth = 0;
            ResizeWorkspace();
            SwitchView(SettingsView);
            StatusLabel.Text = "Настройки сохраняются автоматически.";
            _prefs.Disabled.Add("crosspost");
            ShowCompose(this, new());
            if (!ModulesPanel.IsVisible || LibraryView.IsVisible)
                throw new InvalidOperationException("Disabled editor shortcut did not explain how to enable it");
            _prefs.Disabled.Remove("crosspost");
            ShowCompose(this, new());
            if (!ComposeView.IsVisible || !MediaCard.IsVisible) throw new InvalidOperationException("Editor shortcut failed");
            SwitchView(SettingsView);
            SelectSettingsCategory("modules");
            _prefs.Disabled.Add("discord");
            _prefs.Pinned.Add("telegram");
            ChangedModules();
            if (SelectedDestinationCandidates(true).Any(c => c.Options.Platform == "discord") || TargetDiscord.Visibility != Visibility.Collapsed ||
                SettingsDiscordNav.IsVisible) throw new InvalidOperationException("Disabled recipient is still visible");
            await CaptureDesktop("26-modules");
            SelectSettingsCategory("catalog");
            await CaptureDesktop("27-catalogs");
            SelectSettingsCategory("personal");
            _prefs.Theme = "Светлая";
            _prefs.Font = 110;
            LoadLook();
            await CaptureDesktop("28-personal");
            Readable(TitleInput.Foreground,TitleInput.Background,"light editor");
            if (FontSize < 15) throw new InvalidOperationException("Font scale did not apply");
        }
        finally
        {
            _extraSelected = selected;
            _prefs.Disabled.Clear();
            _prefs.Pinned.Clear();
            _prefs.Theme = "Тёмная";
            _prefs.Layout = 0;
            _prefs.Font = 100;
            LoadLook();
            ChangedModules();
            LoadBooruImageTags(draft);
            ImageList.SelectedIndex = index;
            SelectSettingsCategory("general");
            SwitchView(ComposeView);
            ShowEditorText(this, new());
            ApplyComposerLayout(false);
        }
    }
}
