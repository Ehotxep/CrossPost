namespace CrossPost.Core;

public sealed class QueueTextEdit
{
    public ScheduledPost Job { get; }
    internal Guid Token { get; }

    internal QueueTextEdit(ScheduledPost job, Guid token) => (Job, Token) = (job, token);

    public static bool CanOpen(ScheduledPost job) => (job.State is QueueState.Pending or QueueState.Paused) && !job.SendNow;
}

public sealed record QueuedText(string Title, string Body)
{
    public Draft ApplyTo(ScheduledPost job)
    {
        var draft = job.Draft with { Title = Title.Trim(), Text = Body.Trim() };
        draft.Validate(job.Options.Platform);
        return draft;
    }
}

public sealed partial class Store
{
    public async Task<QueueTextEdit?> BeginQueueTextEditAsync(Guid id)
    {
        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        var job = await ReadQueueRowAsync(connection, transaction, id);
        if (job is null || !QueueTextEdit.CanOpen(job)) return null;
        var token = Guid.NewGuid();
        await UpdateQueueRowAsync(connection, transaction, job with { State = QueueState.Paused, EditToken = token });
        transaction.Commit();
        return new(job, token);
    }

    public async Task<ScheduledPost?> FinishQueueTextEditAsync(QueueTextEdit edit, QueuedText? text, DateTimeOffset now)
    {
        using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction(deferred: false);
        var job = await ReadQueueRowAsync(connection, transaction, edit.Job.Id);
        if (job is not { State: QueueState.Paused } || job.EditToken != edit.Token) return null;

        var draft = text is null ? job.Draft : text.ApplyTo(job);
        var missed = edit.Job.State == QueueState.Pending && job.Due <= now;
        var updated = job with
        {
            Draft = draft, State = missed ? QueueState.Paused : edit.Job.State, EditToken = null,
            Error = missed ? "Время отправки прошло во время редактирования. Выберите новое время или опубликуйте сейчас." : job.Error
        };
        await UpdateQueueRowAsync(connection, transaction, updated);
        transaction.Commit();
        return updated;
    }
}
