using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class AlbumViewer : UserControl
{
    private double _zoom = 1, _left, _top;
    private Point _anchor, _start;
    private bool _dragged, _fullscreen;
    private int _index, _count;
    public event Action<int>? Selected;
    public event Action? ExpandRequested;

    public AlbumViewer()
    {
        InitializeComponent();
        Previous.SetValue(Border.CornerRadiusProperty, new CornerRadius(18));
        Following.SetValue(Border.CornerRadiusProperty, new CornerRadius(18));
    }

    public static BitmapSource? LoadImage(string path, int limit)
    {
        if (Draft.IsVideo(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            var w = frame.PixelWidth;
            var h = frame.PixelHeight;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (Math.Max(w, h) > limit)
            {
                if (w >= h) bitmap.DecodePixelWidth = limit;
                else bitmap.DecodePixelHeight = limit;
            }
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException) { return null; }
    }

    public void Display(string path, BitmapSource? bitmap, int index, int count)
    {
        _index = index;
        _count = count;
        Picture.Source = bitmap;
        Filename.Text = Path.GetFileName(path);
        Filename.ToolTip = Filename.Text;
        Counter.Text = $"{index + 1} из {count}";
        Counter.Visibility = Previous.Visibility = Following.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        Previous.IsEnabled = index > 0;
        Following.IsEnabled = index + 1 < count;
        Missing.Text = bitmap != null ? "" : Draft.IsVideo(path) ? "Видео" : "Нет предпросмотра";
        _zoom = 1;
        ArrangeImage();
    }

    public void ShowAlbum(Window owner, IReadOnlyList<string> paths, int index, Action<int>? select = null)
    {
        if (index < 0 || index >= paths.Count) return;
        var viewer = new AlbumViewer { _fullscreen = true, Margin = new(14) };
        var window = new Window
        {
            Owner = owner, WindowStyle = WindowStyle.None, WindowState = WindowState.Maximized,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Style = (Style)FindResource("AppWindowStyle"), Content = viewer, Title = "Просмотр изображений"
        };
        viewer.Expand.Content = "✕";
        viewer.Expand.ToolTip = "Закрыть (Esc)";
        viewer.ExpandRequested += window.Close;
        window.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == window) window.Close();
        };
        void Show(int i)
        {
            viewer.Display(paths[i], LoadImage(paths[i], 6144), i, paths.Count);
            index = i;
        }
        viewer.Selected += Show;
        Show(index);
        window.Loaded += (_, _) => viewer.Focus();
        window.ShowDialog();
        select?.Invoke(index);
    }

    private void Move(int delta)
    {
        var next = _index + delta;
        if (next >= 0 && next < _count) Selected?.Invoke(next);
    }

    private void Back(object sender, RoutedEventArgs e) => Move(-1);
    private void Forward(object sender, RoutedEventArgs e) => Move(1);
    private void Toggle(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();
    private void Navigate(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Left: Move(-1); break;
            case Key.Right: Move(1); break;
            case Key.Escape when _fullscreen: Toggle(sender, e); break;
            case Key.Add or Key.OemPlus: ZoomIn(sender, e); break;
            case Key.Subtract or Key.OemMinus: ZoomOut(sender, e); break;
            case Key.D0 or Key.NumPad0: Fit(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Resized(object sender, SizeChangedEventArgs e)
    {
        // Keep the centre of the selected detail in view when the editor changes size.
        if (e.PreviousSize.Width > 0 && e.PreviousSize.Height > 0 && Picture.Source is BitmapSource source)
        {
            var ratio = Math.Min(e.NewSize.Width / source.PixelWidth, e.NewSize.Height / source.PixelHeight) /
                        Math.Min(e.PreviousSize.Width / source.PixelWidth, e.PreviousSize.Height / source.PixelHeight);
            _left = e.NewSize.Width / 2 - (e.PreviousSize.Width / 2 - _left) * ratio;
            _top = e.NewSize.Height / 2 - (e.PreviousSize.Height / 2 - _top) * ratio;
        }
        ArrangeImage();
    }

    private void ZoomIn(object sender, RoutedEventArgs e) => Zoom(1.25);
    private void ZoomOut(object sender, RoutedEventArgs e) => Zoom(.8);
    private void Fit(object sender, RoutedEventArgs e) => Zoom(1 / _zoom);
    private void Wheel(object sender, MouseWheelEventArgs e)
    {
        Zoom(e.Delta > 0 ? 1.25 : .8, e.GetPosition(Viewport));
        e.Handled = true;
    }

    private void Zoom(double factor, Point? center = null)
    {
        var p = center ?? new Point(Viewport.ActualWidth / 2, Viewport.ActualHeight / 2);
        var next = Math.Clamp(_zoom * factor, 1, 16);
        _left = p.X - (p.X - _left) * next / _zoom;
        _top = p.Y - (p.Y - _top) * next / _zoom;
        _zoom = next;
        ArrangeImage();
    }

    private void ArrangeImage()
    {
        var w = Viewport.ActualWidth;
        var h = Viewport.ActualHeight;
        Map.Visibility = Visibility.Collapsed;
        ScaleLabel.Content = _zoom <= 1 ? "Вписать" : $"{_zoom * 100:0}%";
        if (Picture.Source is not BitmapSource source || w <= 0 || h <= 0) return;
        var fit = Math.Min(w / source.PixelWidth, h / source.PixelHeight);
        var pw = Picture.Width = source.PixelWidth * fit * _zoom;
        var ph = Picture.Height = source.PixelHeight * fit * _zoom;
        Canvas.SetLeft(Picture, _left = pw <= w ? (w - pw) / 2 : Math.Clamp(_left, w - pw, 0));
        Canvas.SetTop(Picture, _top = ph <= h ? (h - ph) / 2 : Math.Clamp(_top, h - ph, 0));
        if (_zoom <= 1) return;
        var scale = Math.Min(Math.Min(w * .3, 184) / pw, Math.Min(h * .28, 142) / ph);
        Overview.Width = pw * scale;
        Overview.Height = ph * scale;
        Region.Width = Math.Min(w, pw) * scale;
        Region.Height = Math.Min(h, ph) * scale;
        Canvas.SetLeft(Region, Math.Max(0, -_left) * scale);
        Canvas.SetTop(Region, Math.Max(0, -_top) * scale);
        Map.Visibility = Visibility.Visible;
    }

    private void StartPan(object sender, MouseButtonEventArgs e)
    {
        Focus();
        if (e.OriginalSource != Picture)
        {
            if (_fullscreen) Toggle(sender, e);
            return;
        }
        _anchor = e.GetPosition(Viewport);
        _start = new(_left, _top);
        _dragged = false;
        Viewport.CaptureMouse();
    }

    private void Pan(object sender, MouseEventArgs e)
    {
        if (!Viewport.IsMouseCaptured) return;
        var delta = e.GetPosition(Viewport) - _anchor;
        if (!_dragged && delta.Length < SystemParameters.MinimumHorizontalDragDistance) return;
        _dragged = true;
        _left = _start.X + delta.X;
        _top = _start.Y + delta.Y;
        ArrangeImage();
    }

    private void EndPan(object sender, MouseButtonEventArgs e)
    {
        if (!Viewport.IsMouseCaptured) return;
        Viewport.ReleaseMouseCapture();
        if (!_dragged && !_fullscreen) Toggle(sender, e);
    }

    private void MapDown(object sender, MouseButtonEventArgs e) { Overview.CaptureMouse(); MapMove(sender, e); }
    private void MapUp(object sender, MouseButtonEventArgs e) => Overview.ReleaseMouseCapture();
    private void MapMove(object sender, MouseEventArgs e)
    {
        if (!Overview.IsMouseCaptured || Overview.Width <= 0 || Overview.Height <= 0) return;
        var p = e.GetPosition(Overview);
        _left = Viewport.ActualWidth / 2 - p.X / Overview.Width * Picture.Width;
        _top = Viewport.ActualHeight / 2 - p.Y / Overview.Height * Picture.Height;
        ArrangeImage();
    }
}
