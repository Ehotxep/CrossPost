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
        // Hosted Windows runners may cap HWNDs at 1024 pixels. Measure and render the
        // actual WPF content at the requested workspace size inside the scroll viewer.
        async Task CaptureDesktop(string name, int width = 1400)
        {
            WorkspaceScroll.HorizontalScrollBarVisibility = WorkspaceScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            Workspace.Width = width;
            Workspace.Height = 950;
            await CaptureWindowAsync(name, fullWorkspace:true);
        }
        try
        {
            LoadBooruImageTags(draft with { BooruImageTags = null, SiteTags = null });
            ImageList.SelectedIndex = 0;
            OpenTags(TagsTab, new());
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
            if (!DesignChildren<TextBlock>(Cloud).Any(label => label.Text.Contains("orange_sky")))
                throw new InvalidOperationException("The WPF suggestion label lost a literal underscore");
            AddInput("water water", true, true);
            if (CurrentDraft.TagsAt(Site,1).Text != "water" || CurrentDraft.TagsAt(Site,0).Names.Length != 4)
                throw new InvalidOperationException("Paste changed an existing set");
            UndoPaste(this, new());
            TagSite.SelectedValue = "e621";
            if (ChosenTags.Children.Count != 0 || CurrentDraft.TagsAt("floofgens",1).Names.Length > 0)
                throw new InvalidOperationException("Undo or platform isolation failed");
            ShowEditorText(this, new());
            ApplyComposerLayout(true);
            _prefs.Layout = 3;
            StatusLabel.Text = "Тестовый альбом · Студия";
            await CaptureDesktop("25-studio-wide", 1700);
            if (!_wideStudio || Grid.GetColumn(PublicationSidebar) != 4)
                throw new InvalidOperationException("Wide studio did not dock the destinations");
            ResizeWorkspace();
            SwitchView(SettingsView);
            StatusLabel.Text = "Настройки сохраняются автоматически.";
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
