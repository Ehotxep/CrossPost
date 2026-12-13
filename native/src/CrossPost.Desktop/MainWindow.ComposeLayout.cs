using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private void ShowDraftActions(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void ToggleSchedule(object sender, RoutedEventArgs e)
    {
        SchedulePanel.Visibility = SchedulePanel.IsVisible ? Visibility.Collapsed : Visibility.Visible;
        UpdateStudioBarHeight();
        DestinationScroll.ScrollToTop();
        if (SchedulePanel.IsVisible) ScheduleDate.Focus();
    }

    private async void PasteMedia(object sender, KeyEventArgs e)
    {
        if (!ComposeScreen.IsVisible || TagsView.IsVisible || _busy || e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control) return;
        await PasteClipboardAsync(e);
    }

    private async void PasteFromClipboard(object sender, RoutedEventArgs e)
    {
        if (!_busy) await PasteClipboardAsync(null);
    }

    private async Task PasteClipboardAsync(KeyEventArgs? e)
    {
        try
        {
            if (e != null && Clipboard.ContainsText() && Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
            if (Clipboard.ContainsFileDropList())
            {
                var paths = Clipboard.GetFileDropList().Cast<string>().ToArray();
                if (paths.Length == 0 || !paths.All(Draft.IsEditorMedia)) return;
                if (e != null) e.Handled = true;
                await RunOperation(ct => AddImagePathsAsync(paths, ct));
            }
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } bitmap)
            {
                if (e != null) e.Handled = true;
                await RunOperation(ct => AddPastedImageAsync(bitmap, ct));
            }
            else if (e == null) StatusLabel.Text = "В буфере нет изображения или файлов.";
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        { StatusLabel.Text = "Не удалось прочитать буфер обмена. Повторите вставку."; }
    }

    private async Task AddPastedImageAsync(BitmapSource bitmap, CancellationToken ct)
    {
        var folder = Directory.CreateDirectory(Path.Combine(App.DataFolder, "pasted-media"));
        var path = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N") + ".png");
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(path)) encoder.Save(file);
            await AddImagePathsAsync([path], ct);
        }
        finally { if (!_images.Contains(path)) File.Delete(path); }
    }
}
