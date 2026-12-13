using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public record QueueRow(ScheduledPost Record, bool Retried = false, string Progress = "")
{
    public bool CanRetry => (Record.State is QueueState.Refused or QueueState.Unknown) && !Retried;
    public bool CanSendNow => (Record.State is QueueState.Pending or QueueState.Paused) && !Record.SendNow;
    public string DueText => Record.Due.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string Title => Record.Draft.Title.Length > 0 ? Record.Draft.Title : (Record.Draft.PlainText.Length > 0 ? Record.Draft.PlainText.Split('\n')[0] : "Изображения");
    public string Destination => (PublishLimits.Name(Record.Options.Platform) + " • ") + (Record.Options.DestinationName.Length > 0 ? Record.Options.DestinationName + " • " : "") + DestinationRouting.Address(Record.Options);
    public string Status => Record.State switch
    {
        QueueState.Pending => Record.SendNow ? "Приоритетная отправка" : "Ожидает",
        QueueState.Paused => "Приостановлено", QueueState.Running => "Отправляется " + (Record.StartedAt is { } start ? Store.Elapsed(start, DateTimeOffset.UtcNow) : ""),
        QueueState.Completed => "Отправлено", QueueState.Refused => "Не отправлено", QueueState.Partial => "Частично отправлено",
        QueueState.Cancelled => "Отменено", _ => "Проверьте канал"
    };
}
public partial class MainWindow
{
    public ObservableCollection<QueueRow> Queue { get; } = [];
    private QueueRow? SelectedQueueRow => QueueList.SelectedItem as QueueRow;
    private ScheduledPost? SelectedJob => SelectedQueueRow?.Record;
    private bool _refreshingQueue;
    private readonly SendProgress SendRoute = new() { Visibility = Visibility.Collapsed };
    private void InitializeQueueUi()
    {
        SendRouteHost.Content = SendRoute;
        SendRoute.Selected += SelectQueueJob;
        var initial = DateTime.Now.AddHours(1);
        ScheduleDate.SelectedDate = initial.Date; ScheduleClock.Text = initial.ToString("HH:mm");
        ScheduleZoneLabel.Text = "По расписанию • часовой пояс компьютера: " + TimeZoneInfo.Local.DisplayName;
    }
    private void QueueListResized(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged && e.NewSize.Height < e.PreviousSize.Height && SelectedQueueRow is { } row)
            QueueList.ScrollIntoView(row);
    }

    private void SelectQueueJob(Guid id)
    {
        if (Queue.FirstOrDefault(row => row.Record.Id == id) is not { } row) return;
        QueueList.SelectedItem = row;
        QueueList.ScrollIntoView(row);
    }

    private void UpdateSendRoute(IReadOnlySet<Guid>? added = null)
    {
        if (!QueueView.IsVisible) return;
        var job = SelectedJob ?? Queue.FirstOrDefault(row => row.Record.State == QueueState.Running)?.Record;
        SendRoute.ShowBatch(Queue, job, FullMotion, added, _prefs.Motion == 1 && SystemParameters.ClientAreaAnimation);
    }

    private Task _queueLoad = Task.CompletedTask;
    private Task LoadQueueAsync() => _queueLoad.IsCompleted ? _queueLoad = RefreshQueueRowsAsync(null) : _queueLoad;
    private async Task ShowNewJobsAsync(ScheduledPost[] added)
    {
        // A poll started before the insert cannot select the new jobs.
        if (!_queueLoad.IsCompleted) await _queueLoad;
        await (_queueLoad = RefreshQueueRowsAsync(added));
    }

    private async Task RefreshQueueRowsAsync(ScheduledPost[]? added)
    {
        _refreshingQueue = true;
        try
        {
            RefreshWorkerBadge();
            var retried = await _store.RetriedQueueIdsAsync();
            var jobs = await _store.QueueAsync();
            var rows = new List<QueueRow>();
            var running = WorkerProcess.IsRunning;
            var busyPlatforms = jobs.Where(job => job.State == QueueState.Running)
                .Select(job => DestinationRouting.Key(job.Options).Platform).ToHashSet();
            var now = DateTimeOffset.UtcNow;
            foreach (var job in jobs)
            {
                var progress = await _store.QueueProgressAsync(job, now);
                if (job.State == QueueState.Pending && job.Due <= now)
                {
                    if (!running) progress = "Очередь остановлена";
                    else if (busyPlatforms.Contains(DestinationRouting.Key(job.Options).Platform))
                        progress = "Ожидание предыдущей отправки на эту площадку";
                    else if (job.Options.BooruUseLinkedSources && job.WorkId != null && jobs.Any(other =>
                        other.WorkId == job.WorkId && (other.State == QueueState.Running ||
                            other.State == QueueState.Pending && !other.Options.BooruUseLinkedSources && other.Due <= now)))
                        progress = "Ожидание ссылок на публикации этой работы";
                    else progress = "Ожидание свободного места в очереди";
                    progress += " · " + Store.Elapsed(job.Due, now);
                }
                rows.Add(new(job, retried.Contains(job.Id), progress));
            }
            var selected = SelectedJob?.Id;
            Queue.Clear();
            foreach (var row in rows) Queue.Add(row);
            if (added is not null)
            {
                SelectQueueJob(added[0].Id);
                SetQueueTime(added[0]);
            }
            else if (selected is not null) QueueList.SelectedItem = Queue.FirstOrDefault(row => row.Record.Id == selected);
            UpdateSendRoute(added?.Select(job => job.Id).ToHashSet());
            WorkerLabel.Text = running ? "Очередь работает в отдельном процессе и продолжит работу после закрытия окна."
                : "Фоновая очередь остановлена. Задания сохраняются; для выполнения нажмите «Запустить очередь».";
        }
        finally { _refreshingQueue = false; }
    }
    private async void ShowQueue(object sender, RoutedEventArgs e)
    { SwitchView(QueueView); await Guard(LoadQueueAsync); }
    private async void RefreshQueue(object sender, RoutedEventArgs e) => await Guard(LoadQueueAsync);
    private async void StartWorker(object sender, RoutedEventArgs e) => await Guard(async () =>
    { await WorkerProcess.EnsureStartedAsync(); StatusLabel.Text = "Запущен фоновый процесс очереди."; await LoadQueueAsync(); });
    private async void StopWorker(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (WorkerProcess.IsRunning && MessageBox.Show(
            "Остановка может прервать отправку с неизвестным результатом. Остановить очередь?", "Очередь", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        StatusLabel.Text = await WorkerProcess.CommandAsync("stop") ? "Очередь останавливается. Ожидающие задания сохранены."
            : "Процесс недоступен. Если он прервался, при запуске результат будет проверен по истории.";
        await LoadQueueAsync();
    });
    private async void QueueNow(object sender, RoutedEventArgs e) => await EnqueueAsync(DateTimeOffset.UtcNow);
    private async void SchedulePost(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (ScheduleDate.SelectedDate is not { } date) throw new InvalidOperationException("Выберите дату публикации.");
        var due = ScheduleTime.FromLocal(date, ScheduleClock.Text, TimeZoneInfo.Local);
        if (due <= DateTimeOffset.UtcNow) throw new InvalidOperationException("Выберите время в будущем.");
        await EnqueueAsync(due);
    });
    private Task EnqueueAsync(DateTimeOffset due) => EnqueueTargetsAsync(due, false);
    private void QueueSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingQueue) UpdateSendRoute();
        var job = SelectedJob;
        PauseJobButton.IsEnabled = job?.State == QueueState.Pending;
        ResumeJobButton.IsEnabled = job?.State is QueueState.Pending or QueueState.Paused;
        SendQueuedJobNowButton.IsEnabled = SelectedQueueRow?.CanSendNow == true;
        EditQueuedTextButton.IsEnabled = job is not null && QueueTextEdit.CanOpen(job);
        CancelJobButton.IsEnabled = job?.State is QueueState.Pending or QueueState.Paused or QueueState.Running;
        RetryJobButton.IsEnabled = SelectedQueueRow?.CanRetry == true;
        RetryJobButton.Content = job?.State == QueueState.Unknown ? "Повторить после проверки…" : "Повторить отправку";
        JobHistoryButton.IsEnabled = job?.State is QueueState.Completed or QueueState.Refused or QueueState.Partial or QueueState.Unknown;
        QueueDetails.Text = SelectedQueueRow is { } row
            ? $"{row.Title} • {row.Destination} • {Draft.LanguageName(row.Record.Options.TextLanguage)}\n{row.Progress}{row.Record.Error}"
                + (row.Retried ? "\nДля этой записи уже создана новая попытка." : "")
            : "Выберите задание.";
        if (job is not null && !_refreshingQueue) SetQueueTime(job);
    }
    private void SetQueueTime(ScheduledPost job)
    {
        var due = job.Due.ToLocalTime();
        QueueDate.SelectedDate = due.Date;
        QueueClock.Text = due.ToString("HH:mm");
    }
    private async void PauseJob(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (SelectedJob is not { } job) return;
        if (!await _store.ChangeQueueAsync(job.Id, QueueState.Paused)) StatusLabel.Text = "Задание уже начало выполняться.";
        await LoadQueueAsync();
    });
    private async void ResumeJob(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (SelectedJob is not { } job || QueueDate.SelectedDate is not { } date) return;
        var due = ScheduleTime.FromLocal(date, QueueClock.Text, TimeZoneInfo.Local);
        if (due <= DateTimeOffset.UtcNow) throw new InvalidOperationException("Для продолжения выберите новое время в будущем.");
        await WorkerProcess.EnsureStartedAsync();
        await _store.ChangeQueueAsync(job.Id, QueueState.Pending, due);
        await LoadQueueAsync();
    });
    private async void CancelJob(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (SelectedJob is not { } job) return;
        if (job.State == QueueState.Running && MessageBox.Show("Отменить выполняемую отправку? Уже опубликованные сообщения останутся в канале; результат может быть неизвестен.",
            "Отмена", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var cancelled = await _store.ChangeQueueAsync(job.Id, QueueState.Cancelled);
        if (!cancelled) cancelled = await WorkerProcess.CommandAsync("cancel|" + job.Id);
        StatusLabel.Text = cancelled ? "Запрошена отмена задания." : "Задание уже завершилось или процесс недоступен. Обновите список.";
        await LoadQueueAsync();
    });
    private async void SendQueuedJobNow(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (SelectedQueueRow is not { CanSendNow: true } row) return;
        if (!row.Record.Options.Demo && MessageBox.Show(this,
                $"Опубликовать выбранное задание?\n{row.Destination}\n\nЕсли уже идёт отправка, задание дождётся её завершения.",
                "Публикация из очереди", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await WorkerProcess.RequireCompatibleIfRunningAsync("Остановите фоновый процесс предыдущей версии перед немедленной отправкой.");
        ct.ThrowIfCancellationRequested();
        if (!await _store.RequestQueueSendNowAsync(row.Record.Id, DateTimeOffset.UtcNow))
        {
            await LoadQueueAsync();
            StatusLabel.Text = "Состояние задания изменилось. Проверьте очередь.";
            return;
        }

        try
        {
            await WorkerProcess.EnsureStartedAsync();
            StatusLabel.Text = "Выбранное задание будет отправлено при первой возможности.";
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or Win32Exception)
        {
            StatusLabel.Text = "Приоритет задания сохранён. Запустите очередь вручную.";
        }
        finally { await LoadQueueAsync(); }
    });
    private async void RetryJob(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (SelectedQueueRow is not { CanRetry: true } row) return;
        var unknown = row.Record.State == QueueState.Unknown;
        if (unknown)
        {
            var publication = await _store.PublicationAsync(row.Record.Id);
            if (!Store.CanRetryUnknownAfterVerification(publication))
            {
                await OpenHistoryRecordAsync(row.Record.Id);
                StatusLabel.Text = "Повтор всего поста недоступен. Проверьте сохранённый результат и подтверждённые сообщения.";
                return;
            }
            if (MessageBox.Show(this, $"{row.Destination}\n\nВы проверили площадку и убедились, что поста там нет? Если публикация появится позже, повтор может создать дубликат.",
                    "Повтор после проверки", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        else if (!row.Record.Options.Demo && MessageBox.Show(this,
                $"Повторить отправку: {row.Destination}? Будут использованы сохранённый текст и вложения.",
                "Повтор отправки", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await WorkerProcess.EnsureStartedAsync();
        var now = DateTimeOffset.UtcNow;
        var attempt = unknown ? await _store.RetryUnknownQueueAfterVerificationAsync(row.Record.Id, now, ct)
            : await _store.RetryRefusedQueueAsync(row.Record.Id, now, ct);
        if (attempt is null)
        {
            await LoadQueueAsync();
            StatusLabel.Text = "Повтор недоступен. Проверьте состояние задания и его запись в истории.";
            return;
        }
        await ShowNewJobsAsync([attempt]);
        StatusLabel.Text = "Повтор поставлен в очередь. Сведения о предыдущей попытке сохранены.";
    });
    private async void EditQueuedText(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (SelectedJob is not { } selected) return;
        ct.ThrowIfCancellationRequested();
        var edit = await _store.BeginQueueTextEditAsync(selected.Id);
        if (edit is null)
        {
            StatusLabel.Text = "Текст задания больше недоступен для редактирования. Проверьте очередь.";
            await LoadQueueAsync();
            return;
        }

        try
        {
            await LoadQueueAsync();
            var dialog = new QueueTextEditWindow(edit.Job) { Owner = this };
            var text = dialog.ShowDialog() == true ? dialog.Result : null;
            var saved = await _store.FinishQueueTextEditAsync(edit, text, DateTimeOffset.UtcNow);
            StatusLabel.Text = saved is null ? "Задание изменилось. Проверьте очередь."
                : saved.State != edit.Job.State ? saved.Error
                : text is null ? "Сохранён прежний текст задания." : "Текст задания сохранён.";
        }
        finally { await LoadQueueAsync(); }
    });
    private async void OpenJobHistory(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (SelectedJob is not { } job) return;
        if (!await OpenHistoryRecordAsync(job.Id))
            StatusLabel.Text = "Отправка не подтверждена: записи в истории нет. Проверьте канал перед повтором.";
    });
}
