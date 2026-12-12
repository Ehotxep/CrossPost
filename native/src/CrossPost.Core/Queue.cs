using System.Globalization;

namespace CrossPost.Core;

public enum QueueState { Pending, Paused, Running, Completed, Refused, Partial, Unknown, Cancelled }
public record ScheduledPost(Guid Id, DateTimeOffset Created, DateTimeOffset Due, Draft Draft,
    AppOptions Options, string BotId, QueueState State = QueueState.Pending, string Error = "", Guid? WorkId = null, bool SendNow = false,
    Guid? EditToken = null, DateTimeOffset? StartedAt = null, DateTimeOffset? FinishedAt = null,
    DateTimeOffset? RequestStartedAt = null, string? NetworkResult = null);
public sealed class QueuePausedException(string message) : Exception(message);

public static class ScheduleTime
{
    public static DateTimeOffset FromLocal(DateTime date, string time, TimeZoneInfo zone)
    {
        if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
            throw new InvalidOperationException("Введите время в формате ЧЧ:ММ.");
        var local = DateTime.SpecifyKind(date.Date.Add(clock.ToTimeSpan()), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
            throw new InvalidOperationException("Время попало на перевод часов. Выберите другое время.");
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
    }
}

public record PublishTarget(AppOptions Options, string CredentialId)
{
    public void ValidateConnection()
    {
        if (BrowserDestination.Supports(Options.Platform) && (Options.DestinationId.Length == 0 ||
            BrowserDestination.Target(Options.Platform, Options.Chat) != Options.Chat || !Options.Demo && !Guid.TryParseExact(CredentialId, "N", out _)))
            throw new InvalidOperationException($"Сохраните назначение и войдите в отдельный браузер {PublishLimits.Name(Options.Platform)}.");
        if (BooruClient.Supports(Options.Platform) && (Options.DestinationId.Length == 0 || BooruClient.NormalizeUsername(Options.Chat) != Options.Chat))
            throw new InvalidOperationException($"Сохраните назначение {PublishLimits.Name(Options.Platform)} с именем аккаунта.");
        if (Options.Platform == "vk" && (Options.DestinationId.Length == 0 || VkClient.NormalizeGroup(Options.Chat) != Options.Chat))
            throw new InvalidOperationException("Сохраните назначение ВКонтакте с числовым ID сообщества.");
        if (Options.Platform == "deviantart" && (Options.DestinationId.Length == 0 ||
            !Options.Demo && (!Guid.TryParseExact(Options.Chat, "D", out _) || Options.Chat != CredentialId)))
            throw new InvalidOperationException("Сохраните подтверждённое назначение DeviantArt.");
        if (!Options.Demo && (string.IsNullOrWhiteSpace(Options.Chat) || string.IsNullOrWhiteSpace(CredentialId)))
            throw new InvalidOperationException($"{PublishLimits.Name(Options.Platform)}: сохраните настройки назначения.");
    }
}

public sealed class QueuePlanner(Store store)
{
    public async Task<ScheduledPost> AddAsync(Draft draft, AppOptions options, string botId, DateTimeOffset due)
    {
        var jobs = await AddBatchAsync(draft, [new(options, botId)], due);
        return jobs[0];
    }
    public Task<ScheduledPost[]> AddBatchAsync(Draft draft, PublishTarget[] targets, DateTimeOffset due, CancellationToken ct = default) =>
        AddBatchCoreAsync(draft, targets, due, null, ct);

    public async Task<ScheduledPost> ImportPausedAsync(MigrationRecord source, MigrationItem item, PublishTarget target, CancellationToken ct = default)
    {
        if (!source.Items.Contains(item) || item.Kind != "Расписание" || !item.Key.StartsWith("scheduled:", StringComparison.Ordinal) ||
            item.ScheduledAt is not { } due || item.Incomplete)
            throw new InvalidOperationException("Выберите ожидающее или пропущенное задание с датой и полным набором файлов.");
        var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Source));
        if (OperatingSystem.IsWindows()) profile = profile.ToUpperInvariant();
        var key = Library.Key($"import-schedule|{profile}|{item.Key}|{DestinationRouting.Key(target.Options)}");
        return (await AddBatchCoreAsync(item.Draft, [target], due, key, ct))[0];
    }

    private async Task<ScheduledPost[]> AddBatchCoreAsync(Draft draft, PublishTarget[] targets, DateTimeOffset due, Guid? importKey, CancellationToken ct)
    {
        if (targets.Length == 0) throw new InvalidOperationException("Выберите назначения публикации.");
        if (targets.Select(target => DestinationRouting.Key(target.Options)).Distinct().Count() != targets.Length)
            throw new InvalidOperationException("Назначение выбрано несколько раз.");
        foreach (var target in targets)
        {
            DestinationRouting.ValidateDraft(target.Options, draft);
            if (!DestinationRouting.Accepts(target.Options.RatingRule, draft.ContentLabel)) throw new InvalidOperationException("Рейтинг поста не подходит выбранному назначению.");
            target.ValidateConnection();
        }
        var workId = Guid.NewGuid(); var jobs = new List<ScheduledPost>(); var folders = new List<string>();
        try
        {
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                var id = Guid.NewGuid(); var folder = Path.Combine(store.Folder, "queue-media", id.ToString("N")); folders.Add(folder);
                var copies = new List<string>();
                for (var index = 0; index < draft.Images.Length; index++)
                {
                    var path = draft.Images[index];
                    var preserveName = target.Options.DeviantArtAccess is not null || BooruClient.Supports(target.Options.Platform) || Draft.IsVideo(path) ||
                        target.Options is { Platform: "telegram", SendTelegramPngOriginals: true } && Draft.IsPng(path);
                    var copy = preserveName
                        ? Path.Combine(folder, index.ToString(System.Globalization.CultureInfo.InvariantCulture), Path.GetFileName(path))
                        : Path.Combine(folder, index + Path.GetExtension(path).ToLowerInvariant());
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    await using (var input = File.OpenRead(path))
                    await using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        await input.CopyToAsync(output, ct);
                        output.Flush(flushToDisk: true);
                    }
                    copies.Add(copy);
                }
                var snapshot = draft.ForPlatform(target.Options.Platform) with { ImagePath = copies.FirstOrDefault(), AdditionalImagePaths = copies.Skip(1).ToArray() };
                snapshot.Validate(target.Options.Platform);
                jobs.Add(new(id, DateTimeOffset.UtcNow, due.ToUniversalTime(), snapshot, target.Options with { TextLanguage = draft.LanguageFor(target.Options.Platform) }, target.CredentialId,
                    State: importKey is null ? QueueState.Pending : QueueState.Paused,
                    Error: importKey is null ? "" : "Из Python. Отключите исходное задание и проверьте текст, файлы, назначение и время.",
                    WorkId: workId));
            }
            ct.ThrowIfCancellationRequested();
            await store.InsertQueueBatchAsync(jobs, importKey); return jobs.ToArray();
        }
        catch
        {
            foreach (var folder in folders) if (Directory.Exists(folder)) Directory.Delete(folder, true);
            throw;
        }
    }
}

public sealed class QueueRunner(Store store)
{
    // Only batches admitted by this uninterrupted worker run may finish late.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Work, DateTimeOffset Due), byte> _startedBatches = new();
    public static readonly TimeSpan OverdueGrace = TimeSpan.FromMinutes(15);
    public async Task<bool> RunNextAsync(DateTimeOffset now, Func<ScheduledPost, Task<IPublisher>> client,
        CancellationToken ct, Action<Guid?>? active = null)
    {
        ct.ThrowIfCancellationRequested();
        var job = await ClaimAsync(now);
        if (job is null)
        {
            EndBusyPeriod();
            return false;
        }
        active?.Invoke(job.Id);
        try { await RunClaimedAsync(job, client, ct); }
        finally { active?.Invoke(null); }
        return true;
    }

    // Claims are serialized by the dispatcher. Only delivery runs concurrently.
    public async Task<ScheduledPost?> ClaimAsync(DateTimeOffset now)
    {
        var job = await store.ClaimDueAsync(now);
        if (job?.WorkId is { } work && now - job.Due <= OverdueGrace)
            _startedBatches.TryAdd((work, job.Due), 0);
        return job;
    }

    public void EndBusyPeriod() => _startedBatches.Clear();

    public async Task RunClaimedAsync(ScheduledPost job, Func<ScheduledPost, Task<IPublisher>> client, CancellationToken ct)
    {
        try
        {
            if (job.StartedAt - job.Due > OverdueGrace &&
                (job.WorkId is not { } work || !_startedBatches.ContainsKey((work, job.Due))))
            {
                await store.FinishQueueAsync(job with { State = QueueState.Paused, Error = "Время пропущено более чем на 15 минут. Перенесите задание и включите его вручную." });
                return;
            }
            ct.ThrowIfCancellationRequested();
            DestinationRouting.ValidateDraft(job.Options, job.Draft);
            var publisher = await client(job);
            ct.ThrowIfCancellationRequested();
            var sent = await new Workflow(store).SendAsync(publisher, job.BotId, job.Options, job.Draft, ct, job.Id, job.WorkId);
            await store.FinishQueueAsync(job with { State = StateFor(sent.Delivery.State), Error = sent.Delivery.Error });
        }
        catch (QueuePausedException error)
        { await store.FinishQueueAsync(job with { State = QueueState.Paused, Error = error.Message }); }
        catch (OperationCanceledException)
        { await store.FinishQueueAsync(job with { State = QueueState.Cancelled, Error = "Отменено до начала отправки." }); }
        catch (Exception)
        {
            // If a publication exists, a request may have left this process. Never retry automatically.
            var sent = await store.PublicationAsync(job.Id);
            if (sent?.Delivery.State == DeliveryState.Sending)
            {
                sent = sent with { Delivery = sent.Delivery.Interrupted("Результат не подтверждён. Проверьте площадку перед повтором.") };
                await store.SavePublicationAsync(sent);
            }
            await store.FinishQueueAsync(job with
            {
                State = sent is null ? QueueState.Refused : StateFor(sent.Delivery.State),
                Error = sent?.Delivery.Error ?? "Задание не отправлено. Проверьте файлы и подключение площадки."
            });
        }
    }
    public static QueueState StateFor(DeliveryState state) => state switch
    {
        DeliveryState.Sent => QueueState.Completed, DeliveryState.Refused => QueueState.Refused,
        DeliveryState.Partial => QueueState.Partial, _ => QueueState.Unknown
    };
}
