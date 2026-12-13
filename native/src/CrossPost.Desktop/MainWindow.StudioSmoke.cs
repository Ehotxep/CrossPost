using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async Task RunStudioSmokeAsync()
    {
        App.TraceSmoke("composer styles, live preview and settings persistence");
        var draft = System.Text.Json.JsonSerializer.Serialize(ReadEditorDraft());
        async Task ChooseAsync(RadioButton button)
        {
            SwitchView(SettingsView);
            SelectSettingsCategory("general");
            button.IsChecked = true;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 100 && !LayoutChoices.IsEnabled; i++) await Task.Delay(10);
            if (!LayoutChoices.IsEnabled || button.IsChecked != true)
                throw new InvalidOperationException("Layout preference was not saved: " + StatusLabel.Text);
        }

        if (_studio || ClassicChoice.IsChecked != true) throw new InvalidOperationException("Default layout must be Classic");
        await ChooseAsync(StudioChoice);
        await CaptureWindowAsync("18-layout-settings");
        ApplyComposerLayout(false);
        await LoadComposerLayoutAsync();
        SwitchView(ComposeView);
        StudioPicker.SelectedIndex = 0;
        ComposeView.ScrollToTop();
        ImageList.SelectedIndex = 0;
        await CaptureWindowAsync("19-studio");
        if (!Gallery.IsVisible || !ComposeView.IsVisible || StudioCard.IsVisible || Gallery.Picture.Source == null)
            throw new InvalidOperationException("Studio did not keep gallery beside the text");
        OpenEditorPreview(PreviewTab, new());
        await CaptureWindowAsync("19b-studio-preview");
        if (!_studio || !StudioCard.IsVisible || ClassicPreviewCard.IsVisible || StudioImage.Source == null ||
            StudioCard.TranslatePoint(new Point(), this).X <= MediaCard.TranslatePoint(new Point(), this).X ||
            PublicationSidebar.TranslatePoint(new Point(), this).Y + 1 < StudioCard.TranslatePoint(new Point(), this).Y + StudioCard.ActualHeight)
            throw new InvalidOperationException("Studio panels did not restore beside and below the draft");
        var title = TitleInput.Text;
        TitleInput.Text = "Студия · живое обновление";
        if (!StudioText.Text.Contains(TitleInput.Text)) throw new InvalidOperationException("Studio text did not follow typing");
        TitleInput.Text = title;
        // Additional Telegram channels can precede Discord in the user-defined site order.
        StudioPicker.SelectedItem = StudioPicker.Items.Cast<StudioTarget>()
            .Single(t => t.Options.Platform == "discord" && t.Options.DestinationId.Length == 0);
        ImageList.SelectedIndex = 1;
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        if (StudioCode.Text != "DS" || StudioIndex.Text != "2 / 2" || StudioImage.Source != PreviewImage.Source ||
            System.Text.Json.JsonSerializer.Serialize(ReadEditorDraft()) != draft)
            throw new InvalidOperationException("Preview selection changed draft, destinations or media order");
        Width = 850; Height = 650;
        await CaptureWindowAsync("20-studio-minimum");
        if (!ExtraGroup.IsVisible || !ExtraDestinations.IsVisible || !MoreStudioTargets.IsVisible || StudioImage.ActualHeight > StudioCard.ActualHeight / 2)
            throw new InvalidOperationException("Studio failed to compact the preview or destination list");
        MoreStudioTargets.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UpdateLayout();
        if (!ExtraDestinations.IsVisible || !SendButton.IsVisible)
            throw new InvalidOperationException("Extra destinations are inaccessible from Studio");
        MoreStudioTargets.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ScheduleToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UpdateLayout();
        if (!ScheduleDate.IsVisible || !SendButton.IsVisible || !TargetBluesky.IsVisible ||
            ScheduleSubmit.TranslatePoint(new Point(), DestinationScroll).X + ScheduleSubmit.ActualWidth > DestinationScroll.ActualWidth ||
            SendButton.TranslatePoint(new Point(), this).Y + SendButton.ActualHeight > ActualHeight)
            throw new InvalidOperationException("Studio publish or schedule controls are clipped");
        ScheduleToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await ChooseAsync(ClassicChoice);
        SwitchView(ComposeView);
        Width = 1400; Height = 1000;
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        if (_studio || StudioCard.IsVisible || !ClassicPreviewCard.IsVisible || Grid.GetRow(PublicationSidebar) != 1 || !ComposeView.IsVisible || !MediaCard.IsVisible ||
            await _store.ReadDocumentAsync<string>(ComposerLayoutKey) != "classic" ||
            System.Text.Json.JsonSerializer.Serialize(ReadEditorDraft()) != draft)
            throw new InvalidOperationException("Classic did not restore the same draft and recipients");
    }
}
