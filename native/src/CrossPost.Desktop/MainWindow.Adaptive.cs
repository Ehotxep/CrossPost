using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private bool _focus, _compactPreview, _wideStudio, _compactStudio;

    private void WorkspaceKey(object sender, KeyEventArgs e)
    {
        if (!ComposeScreen.IsVisible || e.Handled) return;
        if (e.Key == Key.F11 || e.Key == Key.Escape && _focus)
        {
            SetFocusMode(!_focus);
            e.Handled = true;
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
        if (TagsView.IsVisible) ShowEditorText(sender, e);
        if (!_compactStudio) { ShowPublicationPreview(sender, e); return; }
        _compactPreview = true;
        UpdateResponsiveLayout();
    }

    private void RememberWidth(object sender, DragCompletedEventArgs e)
    {
        if (e.Canceled) return;
        if (_studio) _prefs.PreviewWidth = PublicationColumn.ActualWidth;
        if (_wideStudio) _prefs.SidebarWidth = ReceiverColumn.ActualWidth;
        if (!_studio) _prefs.SidebarWidth = PublicationColumn.ActualWidth;
        UpdateResponsiveLayout();
        SavePreferencesSoon();
    }

    private void FitColumns(double width, double sidebar)
    {
        if (ComposeColumns == null || width < 1 || FirstGrip.IsDragging || SecondGrip.IsDragging) return;
        var scale = Math.Max(1, _prefs.Font / 100d);
        var available = width / scale;
        var wide = _studio && available >= (_prefs.Layout == 3 ? 1250 : 1550) && _prefs.Layout is 0 or 3;
        if (_wideStudio != wide)
        {
            _wideStudio = wide;
            ApplyComposerLayout(_studio);
            return;
        }
        _compactStudio = _studio && (_prefs.Layout == 1 || available < (_prefs.Layout == 0 ? 950 : 810));
        if (!_compactStudio) _compactPreview = false;
        var tags = TagsView.Visibility == Visibility.Visible;
        foreach (var tab in new[] { TextTab, TagsTab, PreviewTab })
        {
            var selected = tab == (tags ? TagsTab : _compactPreview ? PreviewTab : TextTab);
            tab.Style = (Style)FindResource(selected ? "SelectedNavigationStyle" : "NavigationStyle");
            tab.SetResourceReference(BackgroundProperty, selected ? "AccentFillBrush" : "CanvasBrush");
            if (selected) tab.Foreground = System.Windows.Media.Brushes.White;
            else tab.SetResourceReference(ForegroundProperty, "MutedBrush");
        }

        if (_studio && !wide)
        {
            StudioActionsColumn.Width = new(254 * scale);
            ScheduleDate.Width = 147 * scale;
            ScheduleClock.Width = 78 * scale;
        }
        FirstGrip.Visibility = Visible(!_compactStudio);
        FirstGap.Width = new(_compactStudio ? 0 : 16);
        SecondGrip.Visibility = Visible(wide);
        SecondGap.Width = new(wide ? 16 : 0);
        var side = Math.Clamp(_prefs.SidebarWidth > 0 ? _prefs.SidebarWidth : sidebar, 268 * scale, 415 * scale);
        ReceiverColumn.Width = new(wide ? side : 0);
        var max = Math.Max(325 * scale, width - 440 * scale - (wide ? side + 32 : 16));
        var preview = _prefs.PreviewWidth > 0 ? _prefs.PreviewWidth : Math.Min(width * .43, 560 * scale);
        PublicationColumn.Width = new(_compactStudio ? 0 : _studio ? Math.Clamp(preview, 325 * scale, max) :
            Math.Min(side, Math.Max(268 * scale, width - 460 * scale)));
        Grid.SetColumn(StudioCard, _compactStudio ? 0 : 2);
        StudioCard.Visibility = !_studio ? Visibility.Collapsed :
            _compactStudio && !_compactPreview ? Visibility.Hidden : Visibility.Visible;
        ComposeView.Visibility = _compactPreview ? Visibility.Hidden : Visibility.Visible;
    }
}
