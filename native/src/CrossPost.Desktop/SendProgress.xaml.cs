using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class SendProgress : UserControl
{
    private int _arrival = -1;
    private double _fraction;
    private int _active = -1;
    private bool _motion;
    private bool _hovering;
    internal event Action<Guid>? Selected;

    public SendProgress()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) Reset();
        };
    }

    private void Reset()
    {
        _arrival = -1;
        Plane.BeginAnimation(OpacityProperty, null);
        _fraction = 0;
        Fraction.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        Fraction.ScaleX = 0;
        _active = -1;
        SetHover(false);
        Flight.BeginAnimation(TranslateTransform.XProperty, null);
        Flight.X = 0;
        Stops.Children.Clear();
    }

    internal void ShowBatch(IReadOnlyList<QueueRow> queue, ScheduledPost? selected, bool motion,
        IReadOnlySet<Guid>? added = null, bool reduced = false)
    {
        // Use the work identity even for a single destination. Old jobs without a work ID stand alone.
        var work = selected?.WorkId ?? selected?.Id;
        var rows = queue.Where(r => !r.Retried && (r.Record.WorkId ?? r.Record.Id) == work)
            .OrderBy(r => r.Record.Created).ToArray();
        if (rows.Length == 0)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        Visibility = Visibility.Visible;
        _motion = motion && IsVisible;
        if (!Stops.Children.Cast<SendStop>().Select(s => s.JobId).SequenceEqual(rows.Select(r => r.Record.Id)))
        {
            Reset();
            Track.MinWidth = rows.Length * 94;
            Track.MaxWidth = rows.Length * 190;
            foreach (var row in rows)
            {
                var stop = new SendStop(row.Record.Id);
                stop.Click += (_, _) => Selected?.Invoke(stop.JobId);
                Stops.Children.Add(stop);
            }
            UpdateLine();
            Viewport.ScrollToLeftEnd();
        }

        var arrival = -1;
        var confirmed = 0;
        var running = 0;
        var next = -1;
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            var stop = (SendStop)Stops.Children[i];
            var fresh = added?.Contains(row.Record.Id) == true;
            if (row.Record.State == QueueState.Completed && (fresh || stop.State is QueueState.Pending or QueueState.Running))
                arrival = i;
            stop.Update(row, _motion, fresh);
            if (row.Record.State == QueueState.Completed) confirmed++;
            if (row.Record.State != QueueState.Running) continue;
            if (running++ == 0) next = i;
        }

        var demo = rows.All(r => r.Record.Options.Demo);
        Heading.Text = (demo ? "Демо · " : "Отправлено · ") + $"{confirmed} из {rows.Length}";
        Detail.Text = running switch
        {
            > 1 => $"Отправляется · {running}",
            1 => "Ждём " + PublishLimits.Name(rows[next].Record.Options.Platform),
            _ when confirmed == rows.Length => demo ? "Демо завершено" : "Все отправки подтверждены",
            _ when rows.Any(r => r.Record.State is QueueState.Unknown or QueueState.Partial) => "Проверьте площадку",
            _ when rows.Any(r => r.Record.State == QueueState.Refused) => "Есть ошибки отправки",
            _ when rows.Any(r => r.Record.State == QueueState.Pending) => "В очереди",
            _ when rows.Any(r => r.Record.State == QueueState.Paused) => "На паузе",
            _ => "Есть отменённые задания"
        };
        Detail.Foreground = (Brush)FindResource(confirmed == rows.Length ? "GoodBrush" : "AccentInkBrush");
        var fraction = (double)confirmed / rows.Length;
        if (_fraction != fraction)
        {
            var from = Fraction.ScaleX;
            _fraction = Fraction.ScaleX = fraction;
            Fraction.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            if ((_motion || reduced && IsVisible) && arrival >= 0 && fraction > from)
                Fraction.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(from, fraction,
                    TimeSpan.FromMilliseconds(350)) { FillBehavior = FillBehavior.Stop });
        }

        var moved = _active != next;
        _active = next;
        SetHover(_motion && next >= 0);
        // A quick send can go from pending to completed between two worker snapshots.
        if (_motion && next < 0 && arrival >= 0)
        {
            _arrival = arrival;
            Plane.Visibility = Visibility.Visible;
            Plane.Opacity = 0;
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(600))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }, FillBehavior = FillBehavior.Stop };
            fade.Completed += (_, _) =>
            {
                if (_active >= 0) return;
                _arrival = -1;
                Plane.Visibility = Visibility.Collapsed;
            };
            Plane.BeginAnimation(OpacityProperty, fade);
            PositionPlane(true);
        }
        else if (moved || !_motion || _arrival < 0)
        {
            _arrival = -1;
            Plane.BeginAnimation(OpacityProperty, null);
            Plane.Opacity = 1;
            Plane.Visibility = next >= 0 ? Visibility.Visible : Visibility.Collapsed;
            if (moved) PositionPlane(_motion);
        }
    }

    private void SetHover(bool on)
    {
        if (_hovering == on) return;
        var hover = (Storyboard)Resources["Hover"];
        if (on) hover.Begin(this, true);
        else hover.Remove(this);
        _hovering = on;
    }

    private void ResizeTrack(object sender, SizeChangedEventArgs e)
    {
        if (Stops.Children.Count == 0) return;
        UpdateLine();
        PositionPlane(_arrival >= 0);
    }

    private void UpdateLine()
    {
        var inset = Track.ActualWidth / (2 * Stops.Children.Count);
        Line.Margin = new Thickness(inset, 42, inset, 0);
    }

    private void PositionPlane(bool animate)
    {
        var index = _active >= 0 ? _active : _arrival;
        if (index < 0 || Track.ActualWidth == 0) return;
        var stop = (SendStop)Stops.Children[index];
        var x = Track.ActualWidth * (index + .5) / Stops.Children.Count - Plane.Width / 2;
        var from = Flight.X;
        Flight.X = x;
        Flight.BeginAnimation(TranslateTransform.XProperty, animate
            ? new DoubleAnimation(from, x, TimeSpan.FromMilliseconds(350))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop }
            : null);
        stop.BringIntoView();
    }
}
