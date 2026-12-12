using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async Task RunSendRouteSmokeAsync()
    {
        var width = Width;
        var height = Height;
        var status = StatusLabel.Text;
        var work = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var platforms = new[] { "telegram", "discord", "vk", "floofgens" };
        var jobs = platforms.Select((p, i) => new ScheduledPost(Guid.NewGuid(), now.AddTicks(i), now,
            new Draft("Вечерний свет"), new AppOptions(Platform: p, Chat: "demo"), "demo", WorkId: work)).ToArray();
        var frame = 0;

        void Display(bool motion = true)
        {
            _refreshingQueue = true;
            Queue.Clear();
            foreach (var job in jobs) Queue.Add(new(job));
            var active = Array.FindIndex(jobs, job => job.State == QueueState.Running);
            QueueList.SelectedIndex = Math.Max(0, active);
            SetQueueTime(jobs[0]);
            _refreshingQueue = false;
            SendRoute.ShowBatch(Queue, jobs[0], motion);
            UpdateLayout();
        }

        async Task Frames()
        {
            for (var i = 0; i < 7; i++)
            {
                await Task.Delay(75);
                var bitmap = new RenderTargetBitmap((int)SendRoute.ActualWidth, (int)SendRoute.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(SendRoute);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(App.DataFolder, "screenshots", $"route-{frame++:D2}.png"));
                encoder.Save(file);
            }
        }

        _loaded = false; // The polling timer must not replace the in-memory fixtures.
        try
        {
            Width = 1100; Height = 800;
            SwitchView(QueueView);
            WorkerLabel.Text = "Демонстрация отправки на четыре площадки без подключения к сети.";
            StatusLabel.Text = "Демо · Вечерний свет";
            Display();
            var first = (SendStop)SendRoute.Stops.Children[0];
            for (var i = 0; i < jobs.Length; i++)
            {
                jobs[i] = jobs[i] with { State = QueueState.Running, StartedAt = DateTimeOffset.UtcNow };
                Display();
                if (!SendRoute.Plane.IsVisible || !SendRoute.Bob.HasAnimatedProperties ||
                    first != SendRoute.Stops.Children[0] || SendRoute.Heading.Text != $"Демо · {i} из 4")
                    throw new InvalidOperationException("Missing flight or queue refresh recreated the route");
                await Frames();
                jobs[i] = jobs[i] with { State = QueueState.Completed };
            }
            await CaptureWindowAsync("21-send-route");
            jobs[3] = jobs[3] with { State = QueueState.Unknown, Error = "Время ожидания истекло. Проверьте площадку перед повтором." };
            Display();
            await Frames();
            var last = (SendStop)SendRoute.Stops.Children[3];
            last.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (SelectedJob?.Id != jobs[3].Id || !RetryJobButton.IsEnabled || last.Symbol.Text != "?" ||
                SendRoute.Plane.IsVisible || SendRoute.Heading.Text != "Демо · 3 из 4")
                throw new InvalidOperationException("Unknown send was confirmed or failed to select the correct retry");
            await CaptureWindowAsync("22-send-unknown");

            var retry = jobs[3] with { Id = Guid.NewGuid(), State = QueueState.Running, Error = "" };
            Queue[3] = new(jobs[3], Retried: true);
            Queue.Add(new(retry));
            SendRoute.ShowBatch(Queue, retry, false);
            if (SendRoute.Stops.Children.Count != 4 || SendRoute.Bob.HasAnimatedProperties ||
                ((SendStop)SendRoute.Stops.Children[3]).JobId != retry.Id)
                throw new InvalidOperationException("Duplicate retry or motion enabled against preferences");
            SendRoute.ShowBatch(Queue, retry, true);
            await Frames();
            Queue[4] = new(retry with { State = QueueState.Completed });
            SendRoute.ShowBatch(Queue, retry, true);
            if (SendRoute.Heading.Text != "Демо · 4 из 4" || !((SendStop)SendRoute.Stops.Children[3]).Spark.HasAnimatedProperties)
                throw new InvalidOperationException("Quick success did not animate");
            await Frames();
            await Task.Delay(120);
            SendRoute.ShowBatch(Queue, retry, true);
            if (SendRoute.Plane.IsVisible || SendRoute.Fraction.ScaleX != 1)
                throw new InvalidOperationException("Polling replayed the arrival or did not reach full progress");

            Width = MinWidth; Height = MinHeight;
            Display(false);
            SelectQueueJob(jobs[3].Id);
            await CaptureWindowAsync("23-send-unknown-minimum");
            if (QueueList.ActualHeight < 114) throw new InvalidOperationException("Route obscured the queue at minimum size");

            jobs[0] = jobs[0] with { State = QueueState.Running };
            jobs[1] = jobs[1] with { State = QueueState.Running };
            Display();
            jobs[0] = jobs[0] with { State = QueueState.Partial };
            jobs[1] = jobs[1] with { State = QueueState.Refused };
            Display();
            if (((SendStop)SendRoute.Stops.Children[0]).Symbol.Text != "!" ||
                !((SendStop)SendRoute.Stops.Children[1]).Nudge.HasAnimatedProperties || SendRoute.Heading.Text != "Демо · 1 из 4")
                throw new InvalidOperationException("Partial or refused send showed as successful");
            SwitchView(ComposeView);
            if (SendRoute.Stops.Children.Count != 0) throw new InvalidOperationException("Hidden route retained animations");
        }
        finally
        {
            _refreshingQueue = false;
            StatusLabel.Text = status;
            Width = width; Height = height;
            SwitchView(ComposeView);
            await LoadQueueAsync();
            _loaded = true;
        }
    }
}
