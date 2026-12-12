using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class SendStop : Button
{
    private static readonly Brush Warning = new SolidColorBrush(Color.FromRgb(255, 196, 105));
    private static readonly Brush Failure = new SolidColorBrush(Color.FromRgb(255, 132, 139));
    private bool _pulsing;
    internal Guid JobId { get; }
    internal QueueState? State { get; private set; }

    internal SendStop(Guid id)
    {
        InitializeComponent();
        JobId = id;
    }

    internal void Update(QueueRow row, bool motion, bool justAdded)
    {
        var state = row.Record.State;
        var platform = row.Record.Options.Platform;
        Code.Text = PublicationBadge.For(platform).Code;
        Caption.Text = PublishLimits.Name(platform);
        ToolTip = $"{row.Destination} · {row.Status}\n{row.Progress}{row.Record.Error}".TrimEnd();
        AutomationProperties.SetName(this, $"{row.Destination} · {row.Status}");
        var pulse = motion && state == QueueState.Running;
        if (_pulsing != pulse)
        {
            var animation = (Storyboard)Resources["Pulse"];
            if (pulse) animation.Begin(this, true);
            else animation.Remove(this);
            _pulsing = pulse;
        }
        if (State == state) return;
        var previous = State;
        State = state;
        (Symbol.Text, Code.Foreground) = state switch
        {
            QueueState.Completed => ("✓", (Brush)FindResource("GoodBrush")),
            QueueState.Unknown => ("?", Warning),
            QueueState.Partial => ("!", Warning),
            QueueState.Refused => ("×", Failure),
            QueueState.Cancelled => ("–", (Brush)FindResource("MutedBrush")),
            QueueState.Paused => ("Ⅱ", (Brush)FindResource("MutedBrush")),
            QueueState.Running => ("", (Brush)FindResource("AccentInkBrush")),
            _ => ("", (Brush)FindResource("MutedBrush"))
        };
        Caption.Foreground = state == QueueState.Pending ? (Brush)FindResource("TextBrush") : Code.Foreground;
        Mark.Visibility = Symbol.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!motion || (!justAdded && previous is not (QueueState.Pending or QueueState.Running))) return;
        if (state is QueueState.Completed or QueueState.Refused or QueueState.Partial or QueueState.Unknown)
        {
            ((Storyboard)Resources["Burst"]).Begin(this);
            ((Storyboard)Resources[state == QueueState.Completed ? "Sparkle" : "Shake"]).Begin(this);
        }
    }
}
