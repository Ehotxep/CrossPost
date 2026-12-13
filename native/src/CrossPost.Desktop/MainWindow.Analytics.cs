using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async void RefreshVkMetrics(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        MainContent.IsEnabled = false;
        var data = await _store.LibraryAsync();
        var samples = new Dictionary<Guid, MetricValues>();
        var incomplete = false;
        foreach (var profile in _destinations.Where(p => p.Enabled && !p.Options.Demo && p.Options.Platform == "vk"))
        {
            var group = profile.Options.Chat;
            var posts = Library.Representatives(data).Where(p => p.Platform == "vk" && p.Target == "-" + group).ToArray();
            if (posts.Length == 0) continue;
            try
            {
                var client = await WorkerProcess.VkConnectionAsync(_http, profile.Id, group, profile.CredentialId, ct);
                await client.InspectAsync(ct);
                foreach (var post in posts)
                {
                    var id = post.ExternalIds.FirstOrDefault(s => s.Length > 0 && s.All(char.IsAsciiDigit));
                    if (id is null) continue;
                    if (await client.ReadMetricsAsync(id, ct) is { } counters) samples.Add(post.Id, counters);
                    await Task.Delay(400, ct);
                }
            }
            catch (InvalidOperationException) { incomplete = true; break; }
        }
        await _store.SaveVkMetricsAsync(samples, DateTimeOffset.UtcNow, ct);
        await LoadLibraryAsync();
        StatusLabel.Text = $"ВКонтакте · получено замеров {samples.Count}." + (incomplete ? " Сбор остановлен. Проверьте доступ и лимиты запросов." : "");
    });

    private async void ShowAnalytics(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var data = await _store.LibraryAsync();
        var rows = await Task.Run(() => PublicationAnalytics.Build(data, DateTimeOffset.UtcNow), ct);
        if (rows.Length == 0) { StatusLabel.Text = "Сначала обновите замеры или импортируйте статистику."; return; }
        var picker = new ComboBox { ItemsSource = rows, DisplayMemberPath = "Name" };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 18, 0, 16) };
        var graph = new Canvas { Width = 600, Height = 180, Background = new SolidColorBrush(Color.FromRgb(28, 32, 46)) };
        var legend = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 8) };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not PerformanceRow row) return;
            summary.Text = $"{row.Metric} · {row.Score:N0}     Медиана · {row.Baseline?.ToString("N0") ?? "—"}     Индекс · {row.Index?.ToString("0.00×") ?? "—"}" +
                (Feature("forecast") && row.Estimate is double estimate ? $"\nПрогноз за неделю · {estimate:N0}. Индекс предварительный." : "");
            graph.Children.Clear();
            var line = new Polyline { Stroke = Brushes.DeepSkyBlue, StrokeThickness = 2 };
            foreach (var p in row.Curve)
            {
                var x = 12 + p.Hours / 168 * 576;
                var y = 164 - 148 * p.Fraction;
                line.Points.Add(new Point(x, y));
                var dot = new Ellipse { Width = 8, Height = 8, Fill = p.Samples >= 5 && p.Hours < 168 ? Brushes.LightGreen : Brushes.White,
                    ToolTip = $"{p.Hours} ч · {p.Fraction:P1} · замеров {p.Samples}" };
                Canvas.SetLeft(dot, x - 4); Canvas.SetTop(dot, y - 4);
                graph.Children.Add(dot);
            }
            graph.Children.Insert(0, line);
            legend.Text = "Доля недельного результата по времени · от 1 до 168 часов. Зелёные точки рассчитаны по замерам назначения, белые используют стандартную кривую. Наведите курсор на точку для подробностей.";
        };
        picker.SelectedIndex = 0;
        new Window { Owner = this, Title = "Индекс успеха и рост публикаций", Width = 680, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new StackPanel
            { Margin = new Thickness(20), Children = { picker, summary, new Viewbox { Child = graph }, legend } } }.ShowDialog();
    });
}
