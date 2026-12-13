using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CrossPost.Desktop;
public partial class MainWindow
{
    private static Color OpaqueColor(Brush? brush) => brush is SolidColorBrush { Color.A: 255 } solid ? solid.Color : throw new InvalidOperationException("Expected an opaque UI color");
    private static double Luminance(Color color)
    {
        static double Linear(byte value) { var v = value / 255d; return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4); }
        return .2126 * Linear(color.R) + .7152 * Linear(color.G) + .0722 * Linear(color.B);
    }
    private static void Readable(Brush? foreground, Brush? background, string element)
    {
        var fg = Luminance(OpaqueColor(foreground)); var bg = Luminance(OpaqueColor(background));
        if ((Math.Max(fg,bg)+.05)/(Math.Min(fg,bg)+.05) < 4.5) throw new InvalidOperationException("Insufficient text contrast: " + element);
    }
    private async Task CaptureWindowAsync(string name, bool fullWorkspace = false)
    {
        // Let pending HWND size/visibility changes settle before measuring the responsive editor.
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        UpdateResponsiveLayout();
        await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.Render);
        if (fullWorkspace)
        {
            WorkspaceScroll.ScrollToHome();
            await Dispatcher.InvokeAsync(UpdateLayout, DispatcherPriority.ApplicationIdle);
        }
        var root = fullWorkspace ? Workspace : (FrameworkElement)Content;
        var width = (int)Math.Ceiling(root.ActualWidth+root.Margin.Left+root.Margin.Right);
        var height = (int)Math.Ceiling(root.ActualHeight+root.Margin.Top+root.Margin.Bottom);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            // HWND backgrounds are not guaranteed to participate in RenderTargetBitmap.
            drawing.DrawRectangle(Background,null,new Rect(0,0,width,height));
            drawing.DrawRectangle(new VisualBrush(root) { ViewboxUnits=BrushMappingMode.Absolute, Viewbox=new Rect(0,0,root.ActualWidth,root.ActualHeight) },null,new Rect(root.Margin.Left,root.Margin.Top,root.ActualWidth,root.ActualHeight));
        }
        var bitmap = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32); bitmap.Render(visual);
        var corner = new byte[4]; bitmap.CopyPixels(new Int32Rect(2,2,1,1),corner,4,0);
        var expected = OpaqueColor(Background);
        if (corner[3]!=255 || corner[0]!=expected.B || corner[1]!=expected.G || corner[2]!=expected.R)
            throw new InvalidOperationException("UI screenshot did not preserve the actual opaque window background");
        if (name=="01-compose-empty-1100x800")
        {
            var sample=ComposeView.TranslatePoint(new Point(-8,40),root);
            bitmap.CopyPixels(new Int32Rect((int)(sample.X+root.Margin.Left),(int)(sample.Y+root.Margin.Top),1,1),corner,4,0);
            if (corner[0]!=expected.B || corner[1]!=expected.G || corner[2]!=expected.R)
                throw new InvalidOperationException("The gap between the editor and publication sidebar has the wrong background");
        }
        var folder = Path.Combine(App.DataFolder,"screenshots"); Directory.CreateDirectory(folder);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder,name+".png")); encoder.Save(output);
    }
    private async Task RunAppearanceSmokeAsync()
    {
        Width=1100; Height=800; SwitchView(ComposeView);
        await CaptureWindowAsync("01-compose-empty-1100x800");
        if (Style != FindResource("AppWindowStyle") || OpaqueColor(Background) != OpaqueColor((Brush)FindResource("CanvasBrush")) || FontSize < 14)
            throw new InvalidOperationException("MainWindow did not receive its explicit dark window style");
        var typeface=new Typeface(FontFamily,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal);
        if (!typeface.TryGetGlyphTypeface(out var glyph) || !glyph.FamilyNames.Values.Any(name=>name.Contains("Inter",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Embedded Inter font failed to load");
        if (!FileDropButton.IsVisible || LoadedMedia.IsVisible || !PublicationSidebar.IsVisible ||
            MediaCard.TranslatePoint(new Point(),this).X + MediaCard.ActualWidth > ComposeView.TranslatePoint(new Point(),this).X ||
            MediaCard.ActualWidth < 295 || ComposeView.ActualWidth < 390)
            throw new InvalidOperationException("Upload zone must be on the left with room for the editor on the right");
        Readable(Foreground,Background,"window"); Readable(TitleInput.Foreground,TitleInput.Background,"title input");
        Readable(BodyInput.Foreground,BodyInput.Background,"body input");
        Readable(StatusLabel.Foreground,(Brush)FindResource("Panel"),"status footer");
        Readable(PreviewText.Foreground,(Brush)FindResource("Panel"),"preview");
        Readable(TargetTelegram.Foreground,(Brush)FindResource("Panel"),"target checkbox");
        Readable(MainLanguageRu.Foreground,Background,"language radio button");
        Readable(SendButton.Foreground,SendButton.Background,"primary publish action");
        Readable(PlatformPicker.Foreground,PlatformPicker.Background,"platform combo");
        if (PreviewImage.Visibility != Visibility.Collapsed || ImageList.Visibility != Visibility.Collapsed || RemoveImageButton.IsEnabled)
            throw new InvalidOperationException("Empty media still reserves space or exposes active image actions");
        if (EnglishEditor.IsVisible || TitleInput.ActualWidth < TextCard.ActualWidth - 50)
            throw new InvalidOperationException("The empty Russian-only draft lost its full-width input");
        if (!TargetTelegram.IsVisible || SendButton.IsEnabled ||
            SendButton.TranslatePoint(new Point(), this).Y + SendButton.ActualHeight > ActualHeight)
            throw new InvalidOperationException("Empty post must have visible recipients and disabled publish button");
        ScheduleToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); UpdateLayout();
        if (!ScheduleDate.IsVisible || !SendButton.IsVisible) throw new InvalidOperationException("Schedule action failed");
        ScheduleToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (AdvancedPost.IsExpanded || TextOptions.IsExpanded || SignatureBar.IsVisible || PlatformPicker.IsVisible)
            throw new InvalidOperationException("Advanced options must start collapsed");
        AdvancedPost.IsExpanded = TextOptions.IsExpanded = true; UpdateLayout();
        PlatformPicker.IsDropDownOpen=true; UpdateLayout();
        if (PlatformPicker.Template.FindName("PART_Popup",PlatformPicker) is not Popup { Child: Border popup })
            throw new InvalidOperationException("Platform selector popup template is missing");
        Readable(PlatformPicker.Foreground,popup.Background,"platform dropdown");
        PlatformPicker.SelectedIndex=1; PlatformPicker.IsDropDownOpen=false;
        if (CurrentOptions.Platform!="discord") throw new InvalidOperationException("Themed combo stopped changing platform");
        PlatformPicker.SelectedIndex=0;
        AdvancedPost.IsExpanded = TextOptions.IsExpanded = false; ComposeView.ScrollToTop();
        SwitchView(LibraryStatsView);
        await LoadLibraryAsync();
        if (!StatsEmpty.IsVisible || StatsContent.IsVisible) throw new InvalidOperationException("Empty statistics screen missing");
        await CaptureWindowAsync("15-statistics-empty");
        foreach (var (view,name) in new[] {((UIElement)QueueView,"02-queue-empty"), (HistoryView,"03-history-empty"), (SettingsView,"04-settings")})
        { SwitchView(view); await CaptureWindowAsync(name); if (ComposeActions.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Publish footer leaked into another screen"); }
        SwitchView(SettingsView);
        SettingsSearch.Text = "вк"; UpdateLayout();
        if (!SettingsVkNav.IsVisible || SettingsGeneralNav.IsVisible) throw new InvalidOperationException("Settings search failed");
        SettingsVkNav.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!SettingsDestinationsPanel.IsVisible || DestinationPlatformKey != "vk")
            throw new InvalidOperationException("VK shortcut did not open the platform editor");
        NewDestination(this, new RoutedEventArgs());
        if (DestinationPlatformKey != "vk") throw new InvalidOperationException("New VK destination reset to another platform");
        var previous = _destinations;
        try
        {
            SelectSettingsCategory("reddit");
            _destinations = [new("browser-test", "VK demo", new(Platform: "vk-browser", Chat: "42"), "demo")];
            RefreshDestinations();
            SelectSettingsCategory("vk");
            OpenChannelCard("browser-test");
            if (DestinationPlatformKey != "vk-browser" || _editingDestination != "browser-test" ||
                SettingsVkNav.Content is not SettingsPlatform { Configured: false, Status: "Требуется настройка" })
                throw new InvalidOperationException("VK navigation lost the browser profile or mislabelled a demonstration");
        }
        finally
        {
            _destinations = previous;
            SelectSettingsCategory("general");
            RefreshDestinations();
        }
        SettingsSearch.Text = "несуществующая настройка";
        if (!NoSettingsFound.IsVisible) throw new InvalidOperationException("Missing no-results notice");
        SettingsSearch.Clear(); ResetDestinationEditor();
        foreach (var (category,panel) in new[] { ("telegram",SettingsTelegramPanel), ("discord",SettingsDiscordPanel), ("bluesky",SettingsBlueskyPanel), ("texts",SettingsTextsPanel), ("migration",SettingsMigrationPanel) })
        {
            SelectSettingsCategory(category);
            if (category == "discord") NewDestination(this, new());
            UpdateLayout();
            if (!panel.IsVisible || SettingsGeneralPanel.IsVisible) throw new InvalidOperationException("Settings category navigation failed");
            await CaptureWindowAsync("settings-"+category);
        }
        SelectSettingsCategory("general");
        MainLanguageBoth.IsChecked = true;
        Width=850; Height=650; SwitchView(ComposeView); await CaptureWindowAsync("05-compose-minimum-850x650");
        var before=SendButton.TranslatePoint(new Point(),this);
        ComposeView.ScrollToEnd(); UpdateLayout(); var after=SendButton.TranslatePoint(new Point(),this);
        if (Math.Abs(before.Y-after.Y)>.1 || before.Y<0 || after.Y+SendButton.ActualHeight>ActualHeight || !SendButton.IsVisible)
            throw new InvalidOperationException("Publish action is clipped or scrolls away at minimum window size");
        if (PublicationSidebar.TranslatePoint(new Point(), this).X < MediaCard.TranslatePoint(new Point(), this).X + MediaCard.ActualWidth - 1 ||
            !ReviewButton.IsVisible || !ScheduleToggle.IsVisible || MediaCard.ActualHeight < ComposeColumns.ActualHeight - 1)
            throw new InvalidOperationException("Small window lost the two columns or the fixed actions");
        if (Grid.GetRow(EnglishEditor)!=1) throw new InvalidOperationException("Bilingual editor did not stack in a narrow window");
        ComposeView.ScrollToTop(); Width=1400; Height=900; await CaptureWindowAsync("06-compose-wide-1400x900");
        MainLanguageRu.IsChecked = true;
        Width=1100;Height=800;SwitchView(ComposeView);
        // Exercise the image paste path without reading or overwriting the OS clipboard.
        var beforePaste = CurrentDraft;
        var bitmap = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgr32, null, new byte[64*64*4], 64*4);
        await AddPastedImageAsync(bitmap, CancellationToken.None);
        var pasted = CurrentDraft.Images.Single();
        await CaptureWindowAsync("05b-single-attachment");
        if (!Gallery.IsVisible || Gallery.Counter.IsVisible || Gallery.Previous.IsVisible || Gallery.Following.IsVisible ||
            MoveImageUpButton.IsVisible || MoveImageDownButton.IsVisible || !AddFiles.IsVisible || !RemoveImageButton.IsVisible || !ReplaceImageButton.IsVisible)
            throw new InvalidOperationException("Single image must keep media actions without paging controls");
        await AddPastedImageAsync(bitmap, CancellationToken.None);
        if (CurrentDraft.Images.Single() != pasted ||
            Directory.GetFiles(Path.Combine(App.DataFolder, "pasted-media")).Single() != pasted)
            throw new InvalidOperationException("Pasting a duplicate leaked a PNG or changed the draft");
        await CommitImageDraftAsync(CurrentDraft, beforePaste with { AltTexts = [] }, -1);
        File.Delete(pasted);
    }
    private async Task CapturePopulatedViewsAsync()
    {
        await CaptureWindowAsync("10-compose-with-files");
        SwitchView(LibraryView); await CaptureWindowAsync("07-publications-with-data");
        SwitchView(LibraryStatsView); await CaptureWindowAsync("08-statistics-with-data");
        SwitchView(HistoryView); await CaptureWindowAsync("09-history-with-data");
        SwitchView(ComposeView);
    }
}
