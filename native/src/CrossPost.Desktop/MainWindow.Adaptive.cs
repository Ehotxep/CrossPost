using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private bool _focus, _postPreview, _wideStudio, _dockRight;

    private void WorkspaceKey(object sender, KeyEventArgs e)
    {
        if (!ComposeScreen.IsVisible || e.Handled) return;
        if (e.Key == Key.F11 || e.Key == Key.Escape && _focus)
        {
            SetFocusMode(!_focus);
            e.Handled = true;
        }
        if (!_busy && Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.Left or Key.Right &&
            Gallery.IsVisible && Keyboard.FocusedElement is not (TextBoxBase or PasswordBox or Selector or Slider or GridSplitter))
        {
            SelectTagFile(FileIndex + (e.Key == Key.Right ? 1 : -1));
            e.Handled = true;
            return;
        }
        if (!TagsView.IsVisible || _busy || Keyboard.Modifiers != ModifierKeys.Control ||
            Keyboard.FocusedElement is TextBoxBase) return;
        if (e.Key == Key.Z && _beforePaste != null) UndoPaste(sender, e);
        else if (e.Key == Key.V) PasteTags(sender, e);
        else return;
        e.Handled = true;
    }

    private void ToggleFocus(object sender, RoutedEventArgs e) => SetFocusMode(!_focus);
    private void SetFocusMode(bool enabled)
    {
        _focus = enabled;
        TopBar.Visibility = DraftButtons.Visibility = Visible(!enabled);
        FocusMode.Content = enabled ? "Выйти  Esc" : "Фокус  F11";
    }

    private void OpenEditorPreview(object sender, RoutedEventArgs e)
    {
        TagsView.Visibility = Visibility.Collapsed;
        _postPreview = true;
        SyncStudioTargets();
        UpdateStudioMedia();
        UpdateResponsiveLayout();
    }

    private void ResetWidths(object sender, MouseButtonEventArgs e)
    {
        _prefs.PreviewWidth = _prefs.SidebarWidth = 0;
        UpdateResponsiveLayout();
        SavePreferencesSoon();
    }

    private void RememberWidth(object sender, DragCompletedEventArgs e)
    {
        if (e.Canceled) return;
        _prefs.PreviewWidth = PublicationColumn.ActualWidth;
        if (_wideStudio) _prefs.SidebarWidth = ReceiverColumn.ActualWidth;
        UpdateResponsiveLayout();
        SavePreferencesSoon();
    }

    private void FitColumns(double width, double sidebar)
    {
        if (ComposeColumns == null || width < 1 || FirstGrip.IsDragging || SecondGrip.IsDragging) return;
        var scale = Math.Max(1, _prefs.Font / 100d);
        var tags = TagsView.Visibility == Visibility.Visible;
        var wide = _studio && _prefs.Layout == 3 && width >= 1320 * scale && !tags;
        var side = wide ? Math.Clamp(_prefs.SidebarWidth > 0 ? _prefs.SidebarWidth : sidebar, 280 * scale, 390 * scale) : 0;
        var space = width - side - (wide ? 32 : 16);
        var minGallery = Math.Max(space * .35, 300 * scale);
        var minTools = Math.Max(space * .35, 396 * scale);
        var maxTools = Math.Max(minTools, space - minGallery);
        var defaultTools = space * .45;
        // Leave room for the scrollbar as well as both language columns on a desktop.
        if (space >= 1250 * scale) defaultTools = Math.Max(defaultTools, (BilingualMinWidth + 20) * scale);
        var tools = Math.Clamp(_prefs.PreviewWidth > 0 ? _prefs.PreviewWidth : defaultTools, minTools, maxTools);
        GalleryColumn.MinWidth = minGallery;
        PublicationColumn.MinWidth = minTools;
        PublicationColumn.MaxWidth = maxTools;
        PublicationColumn.Width = new(tools);
        SecondGrip.Visibility = Visible(wide);
        SecondGap.Width = new(wide ? 16 : 0);
        ReceiverColumn.MinWidth = wide ? 280 * scale : 0;
        ReceiverColumn.MaxWidth = wide ? 390 * scale : 0;
        ReceiverColumn.Width = new(side);
        var right = !wide && _prefs.Layout != 1 && tools >= 485 * scale && MainContent.ActualHeight >= 680 * scale;
        if (_wideStudio != wide || _dockRight != right)
        {
            _wideStudio = wide;
            _dockRight = right;
            ArrangeDestinations();
        }
        PublicationSidebar.Visibility = Visible(!tags);
        Grid.SetRowSpan(MediaCard, right || wide || tags ? 2 : 1);
        Grid.SetRowSpan(FirstGrip, Grid.GetRowSpan(MediaCard));
        StudioCard.Visibility = Visible(_postPreview && !tags);
        ComposeView.Visibility = Visible(!_postPreview && !tags);
        foreach (var tab in new[] { TextTab, TagsTab, PreviewTab })
        {
            var selected = tab == (tags ? TagsTab : _postPreview ? PreviewTab : TextTab);
            tab.Style = (Style)FindResource(selected ? "SelectedNavigationStyle" : "NavigationStyle");
            tab.SetResourceReference(BackgroundProperty, selected ? "AccentFillBrush" : "CanvasBrush");
            if (selected) tab.Foreground = System.Windows.Media.Brushes.White;
            else tab.SetResourceReference(ForegroundProperty, "MutedBrush");
        }
    }
}
