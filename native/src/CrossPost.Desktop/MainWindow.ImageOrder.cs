using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private const string ImageDragFormat = "CrossPost.Native.ImageOrder";
    private (ImageRow Row, Point Start)? _imageDragStart;
    private ImageRow? _draggedImage;
    private ImageInsertionMarker? _imageInsertionMarker;
    private long _lastImageDragScroll;
    private AttachmentUndo? _attachmentUndo;

    private void ImageDragStart(object sender, MouseButtonEventArgs e)
    {
        _imageDragStart = !_busy && _images.Count > 1 && GetImageItem(e.OriginalSource) is { Content: ImageRow row }
            ? (row, e.GetPosition(ImageList)) : null;
    }

    private void ImageDragRelease(object sender, MouseButtonEventArgs e) => _imageDragStart = null;

    private void ImageDragMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { _imageDragStart = null; return; }
        if (_busy || _imageDragStart is not { } drag) return;
        var cursor = e.GetPosition(ImageList);
        if (Math.Abs(cursor.X - drag.Start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(cursor.Y - drag.Start.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _imageDragStart = null;
        _draggedImage = drag.Row;
        try { DragDrop.DoDragDrop(ImageList, new DataObject(ImageDragFormat, "move"), DragDropEffects.Move); }
        finally { _draggedImage = null; ClearImageInsertionMarker(); }
    }

    private ListBoxItem? GetImageItem(object source) => source is DependencyObject visual
        ? ItemsControl.ContainerFromElement(ImageList, visual) as ListBoxItem : null;

    private (ListBoxItem Item, int Target, bool After)? ImageDropSlot(DragEventArgs e)
    {
        if (GetImageItem(e.OriginalSource) is not { } item) return null;
        var index = ImageList.ItemContainerGenerator.IndexFromContainer(item);
        return index >= 0 ? (item, index, e.GetPosition(item).X >= item.ActualWidth / 2) : null;
    }

    private void ImageOrderDragOver(object sender, DragEventArgs e)
    {
        if (_draggedImage is null || !e.Data.GetDataPresent(ImageDragFormat, false)) return;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (_busy || ImageDropSlot(e) is not { } slot)
        {
            ClearImageInsertionMarker();
            return;
        }

        e.Effects = DragDropEffects.Move;
        ScrollImagesDuringDrag(slot.Item, e);
        if (_imageInsertionMarker?.AdornedElement == slot.Item && _imageInsertionMarker.After == slot.After) return;
        ClearImageInsertionMarker();
        if (AdornerLayer.GetAdornerLayer(slot.Item) is { } layer)
        {
            _imageInsertionMarker = new(slot.Item, slot.After);
            layer.Add(_imageInsertionMarker);
        }
    }

    private void ImageOrderDragLeave(object sender, DragEventArgs e) => ClearImageInsertionMarker();

    private void ScrollImagesDuringDrag(DependencyObject item, DragEventArgs e)
    {
        var now = Environment.TickCount64;
        if (now - _lastImageDragScroll < 250) return;
        DependencyObject? ancestor = item;
        while (ancestor is not null && ancestor is not ScrollViewer) ancestor = VisualTreeHelper.GetParent(ancestor);
        if (ancestor is not ScrollViewer scroll) return;
        var cursor = e.GetPosition(scroll);
        if (cursor.X < 20 && scroll.HorizontalOffset > 0) scroll.LineLeft();
        else if (cursor.X > scroll.ActualWidth - 20 && scroll.HorizontalOffset < scroll.ScrollableWidth) scroll.LineRight();
        else return;
        _lastImageDragScroll = now;
    }

    private async void ImageOrderDrop(object sender, DragEventArgs e)
    {
        if (_draggedImage is not { } row || !e.Data.GetDataPresent(ImageDragFormat, false)) return;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        ClearImageInsertionMarker();
        var source = _images.IndexOf(row.Path);
        if (_busy || source < 0 || ImageDropSlot(e) is not { } slot) return;
        e.Effects = DragDropEffects.Move;
        await RunOperation(_ => MoveImageToAsync(source, AttachmentOrder.Destination(source, slot.Target, slot.After)));
    }

    private async void ImageOrderKeyDown(object sender, KeyEventArgs e)
    {
        var from = ImageList.SelectedIndex;
        if (_busy || from < 0 || Keyboard.Modifiers != ModifierKeys.Alt) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var to = key switch { Key.Left => from - 1, Key.Right => from + 1, Key.Home => 0, Key.End => _images.Count - 1, _ => -1 };
        if (to < 0 || to >= _images.Count) return;
        e.Handled = true;
        await RunOperation(async _ =>
        {
            await MoveImageToAsync(from, to);
            if (ImageList.ItemContainerGenerator.ContainerFromIndex(to) is ListBoxItem item) item.Focus();
        });
    }

    private async Task MoveImageToAsync(int from, int to)
    {
        if (from < 0 || from >= _images.Count || to < 0 || to >= _images.Count || from == to) return;
        var before = CurrentDraft;
        var after = before.MoveImage(from, to);
        await CommitImageDraftAsync(before, after, to);
        RememberAttachmentUndo(before, after, "Отменить перестановку");
        StatusLabel.Text = $"Изображение перемещено на позицию {to + 1} из {_images.Count}.";
    }

    private void RememberAttachmentUndo(Draft before, Draft after, string label)
    {
        ClearImageReplacement();
        _attachmentUndo = new(before, after);
        UndoAttachmentEditButton.Content = label;
        UndoAttachmentEditButton.Visibility = Visibility.Visible;
    }

    private void ClearAttachmentUndo()
    {
        _attachmentUndo = null;
        UndoAttachmentEditButton.Visibility = Visibility.Collapsed;
    }

    private async void UndoAttachmentEdit(object sender, RoutedEventArgs e) => await RunOperation(async _ =>
    {
        if (_attachmentUndo is not { } undo) return;
        MainContent.IsEnabled = false;
        var current = CurrentDraft;
        var restored = undo.Apply(current);
        var restoredPaths = restored.Images;
        var restoredFile = restoredPaths.Except(current.Images, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (restoredFile is not null && !System.IO.File.Exists(restoredFile))
            throw new InvalidOperationException("Исходное изображение недоступно по сохранённому пути.");
        var selected = restoredFile is not null ? Array.IndexOf(restoredPaths, restoredFile)
            : ImageList.SelectedItem is ImageRow row ? Array.IndexOf(restoredPaths, row.Path) : 0;
        await CommitImageDraftAsync(current, restored, selected);
        ClearAttachmentUndo();
        StatusLabel.Text = "Изменение вложений отменено.";
    });

    private void ClearImageInsertionMarker()
    {
        if (_imageInsertionMarker is not { } marker) return;
        AdornerLayer.GetAdornerLayer(marker.AdornedElement)?.Remove(marker);
        _imageInsertionMarker = null;
    }

    private sealed class ImageInsertionMarker : Adorner
    {
        public bool After { get; }
        public ImageInsertionMarker(UIElement item, bool after) : base(item)
        {
            After = after;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var edge = After ? Math.Max(1.5, AdornedElement.RenderSize.Width - 1.5) : 1.5;
            drawingContext.DrawLine(new Pen(Brushes.LightSkyBlue, 3), new Point(edge, 0), new Point(edge, AdornedElement.RenderSize.Height));
        }
    }
}
