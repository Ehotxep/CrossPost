using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CrossPost.Core;

namespace CrossPost.Desktop;

public record WorkerInfo(int ProcessId, DateTimeOffset Started, int ProtocolVersion = 1);
internal static class WorkerProcess
{
    private const int ProtocolVersion = 28;
    private static readonly string ProtocolCommand = $"protocol|{ProtocolVersion}";

    private static string LockPath => Path.Combine(App.DataFolder, "worker.lock");
    private static string PipeName => "CrossPost.Native.v1." + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(App.DataFolder.ToUpperInvariant())))[..24];
    private static FileStream Acquire()
    {
        Directory.CreateDirectory(App.DataFolder);
        return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public static bool IsRunning
    {
        get
        {
            try { using var probe = Acquire(); return false; }
            catch (IOException) { return true; }
        }
    }
    public static void Start()
    {
        if (IsRunning) return;
        if (CrossPost.Update.UpdateGate.IsHeld(App.DataFolder)) throw new InvalidOperationException("Устанавливается обновление. Дождитесь перезапуска.");
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Не найден исполняемый файл приложения.");
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(App).Assembly.Location);
        start.ArgumentList.Add("--worker");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить фоновую очередь.");
    }
    public static async Task EnsureStartedAsync()
    {
        var nextLaunch = DateTimeOffset.MinValue;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            // A previous process may finish stopping while we are waiting for readiness.
            if (!IsRunning && DateTimeOffset.UtcNow >= nextLaunch)
            {
                Start(); nextLaunch = DateTimeOffset.UtcNow.AddSeconds(2);
            }
            var reply = await RequestAsync(ProtocolCommand, 1000);
            if (reply == "ok") return;
            if (reply == "error")
                throw new InvalidOperationException("Работает Worker предыдущей версии. Остановите очередь на вкладке «Очередь», затем нажмите «Запустить очередь». Новое задание ещё не добавлено.");
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Фоновый процесс не подтвердил запуск. Проверьте worker-error.log в папке данных.");
    }
    public static async Task RequireCompatibleIfRunningAsync(string incompatibleMessage = "Остановите прежний фоновый процесс на вкладке «Очередь» перед изменением темы Telegram.")
    {
        if (IsRunning && await RequestAsync(ProtocolCommand, 1000) != "ok" && IsRunning)
            throw new InvalidOperationException(incompatibleMessage);
    }

    public static async Task ResumeAfterFailedUpdateAsync()
    {
        // The worker may already have committed to exiting when the UI cancels.
        for (var attempt = 0; attempt < 50 && IsRunning; attempt++)
        {
            if (await CommandAsync("resume", 500)) return;
            await Task.Delay(100);
        }
        if (IsRunning || CrossPost.Update.UpdateGate.IsHeld(App.DataFolder))
            throw new InvalidOperationException("Проверьте состояние фоновой очереди после прерванного обновления.");
        await EnsureStartedAsync();
    }

    public static async Task<bool> CommandAsync(string command, int timeoutMilliseconds = 2000) =>
        await RequestAsync(command, timeoutMilliseconds) == "ok";
    private static async Task<string?> RequestAsync(string command, int timeoutMilliseconds)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMilliseconds));
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            using var writer = new StreamWriter(pipe, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(("v1|" + command).AsMemory(), timeout.Token);
            return await reader.ReadLineAsync(timeout.Token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or UnauthorizedAccessException)
        { return null; }
    }
    public static async Task VerifyLegacyRefusalAsync()
    {
        using var owner = Acquire(); using var stopping = new CancellationTokenSource();
        var server = ServeAsync(stopping.Token, command => command == "ping");
        var refused = false;
        try
        {
            try { await EnsureStartedAsync(); }
            catch (InvalidOperationException error) when (error.Message.Contains("предыдущей версии")) { refused = true; }
            if (!refused) throw new InvalidOperationException("Legacy Worker compatibility guard did not reject an explicit unsupported protocol");
        }
        finally { stopping.Cancel(); await server; }
    }
    public static async Task<int> RunAsync()
    {
        FileStream? owner = null;
        // Status probes briefly open the same file. Retry acquisition rather than
        // mistaking a short-lived probe for a persistent second worker.
        for (var attempt = 0; attempt < 20 && owner is null; attempt++)
        {
            try { owner = Acquire(); }
            catch (IOException) { await Task.Delay(50); }
        }
        if (owner is null) return 0;
        using (owner)
        using (var stopping = new CancellationTokenSource())
        {
            var gate = new object();
            var draining = false;
            var exiting = false;
            var active = new Dictionary<Guid, CancellationTokenSource>();
            var server = ServeAsync(stopping.Token, command =>
            {
                if (command == "stop") { stopping.Cancel(); return true; }
                lock (gate)
                {
                    if (command == "resume" && !exiting) { draining = false; return true; }
                    if (command == "drain") { draining = true; return true; }
                    if (command.StartsWith("cancel|", StringComparison.Ordinal) && Guid.TryParse(command[7..], out var id) && active.TryGetValue(id, out var operation))
                    { operation.Cancel(); return true; }
                }
                return command == "ping" || command == ProtocolCommand;
            });
            try
            {
                var store = new Store(App.DataFolder); await store.InitializeAsync(recoverUnfinished: false);
                await store.RecoverQueueAsync();
                await store.SaveDocumentAsync("worker-info", new WorkerInfo(Environment.ProcessId, DateTimeOffset.UtcNow, ProtocolVersion));
                var runner = new QueueRunner(store);
                async Task<IPublisher> CreatePublisherAsync(ScheduledPost job, HttpClient http, CancellationToken ct)
                {
                    if (job.Options.DestinationId.Length > 0)
                    {
                        var profiles = await store.ReadDocumentAsync<DestinationProfile[]>("destinations") ?? [];
                        DestinationRouting.RequireForJob(job, profiles);
                        if (BrowserDestination.Supports(job.Options.Platform))
                        {
                            if (job.Options.Demo) return new BrowserPublisher(job.Options);
                            if (!BrowserPublisher.HasProfile(App.DataFolder, job.BotId, job.Options.Platform))
                                throw new QueuePausedException("Войдите в браузер для этого назначения.");
                            return new BrowserPublisher(job.Options, data: App.DataFolder, profile: job.BotId, prepare: BlueskyMedia.PrepareBrowserAsync);
                        }
                        if (BooruClient.Supports(job.Options.Platform))
                        {
                            if (job.Options.Demo) return new DemoBooru(job.Options.Platform);
                            var key = SecretVault.LoadDestination(job.Options.DestinationId);
                            if (string.IsNullOrWhiteSpace(key) || job.BotId != job.Options.Chat)
                                throw new QueuePausedException($"Проверьте сохранённое подключение {PublishLimits.Name(job.Options.Platform)}.");
                            var sources = job.Options.BooruUseLinkedSources && job.WorkId is { } workId
                                ? await store.ReadBooruSourcesAsync(workId, job.Options.Platform) : [];
                            return new BooruClient(http, job.Options.Platform, job.Options.Chat, key, job.Options.BooruTags, sources);
                        }
                        if (job.Options.Platform == "deviantart")
                        {
                            if (job.Options.Demo) return new DemoDeviantArt();
                            try
                            {
                                using var credentialLock = SecretVault.LockDestination(job.Options.DestinationId);
                                var session = ReadDeviantArtSession(job.Options.DestinationId);
                                if (session is null || session.UserId != job.BotId || session.UserId != job.Options.Chat)
                                    throw new InvalidOperationException("Подключение DeviantArt изменилось. Проверьте назначение.");
                                var client = new DeviantArtClient(http, session, job.Options.DeviantArtAiGenerated, job.Options.DeviantArtNoAi, job.Options.DeviantArtGalleryId);
                                var renewed = await client.RefreshAsync(ct);
                                if (renewed != session) SecretVault.Save(JsonSerializer.Serialize(renewed), "destination:" + job.Options.DestinationId);
                                if (job.Options.DeviantArtAccess is { } access)
                                {
                                    if (!access.Username.Equals(renewed.Username, StringComparison.OrdinalIgnoreCase) ||
                                        !DeviantArtPaid.Available(App.DataFolder, access.Profile))
                                        throw new InvalidOperationException("Повторите вход в платный редактор DeviantArt.");
                                    return new DeviantArtPaid(App.DataFolder, job.Options, BlueskyMedia.PrepareBrowserAsync);
                                }
                                if (renewed == session) return client;
                                return new DeviantArtClient(http, renewed, job.Options.DeviantArtAiGenerated, job.Options.DeviantArtNoAi, job.Options.DeviantArtGalleryId);
                            }
                            catch (InvalidOperationException error) { throw new QueuePausedException(error.Message); }
                        }
                        if (job.Options.Platform == "vk")
                        {
                            if (job.Options.Demo) return new DemoVk();
                            try
                            {
                                return await VkConnectionAsync(http, job.Options.DestinationId, job.Options.Chat, job.BotId, ct);
                            }
                            catch (InvalidOperationException error) { throw new QueuePausedException(error.Message); }
                        }
                        if (job.Options.Platform == "discord")
                        {
                            if (job.Options.Demo) return (IPublisher)new DemoDiscord();
                            var endpoint = DiscordEndpoint.Parse(SecretVault.LoadDestination(job.Options.DestinationId));
                            if (endpoint.Id != job.BotId) throw new QueuePausedException("Webhook назначения изменился.");
                            return new DiscordClient(http, endpoint, job.Options.Chat, job.Options.Spoiler, job.Options.SuppressEmbeds);
                        }
                        if (job.Options.Platform != "telegram") throw new QueuePausedException("Неизвестный тип назначения.");
                        if (job.Options.Demo) return new DemoTelegram(job.Options.SendTelegramPngOriginals);
                        var secret = SecretVault.Load();
                        if (TelegramClient.BotId(secret) != job.BotId) throw new QueuePausedException("Изменился бот Telegram. Проверьте назначение.");
                        return new TelegramClient(http, secret, job.Options.TelegramTopicId, job.Options.SendTelegramPngOriginals, job.Options.Spoiler, job.Options.TelegramPngInDiscussion, MtProfile.Bot());
                    }
                    if (job.Options.Platform == "bluesky")
                    {
                        if (job.Options.Demo) return (IPublisher)new DemoBluesky();
                        var bluesky = await store.ReadDocumentAsync<BlueskyOptions>("bluesky-options") ?? new();
                        if (bluesky.Demo) throw new QueuePausedException("Включён деморежим Bluesky. Задание приостановлено.");
                        if (bluesky.Did != job.BotId || bluesky.Did != job.Options.Chat) throw new QueuePausedException("Выбран другой аккаунт Bluesky. Проверьте задание вручную.");
                        return new BlueskyClient(http, bluesky.Handle, SecretVault.Load("bluesky"), job.Options.Chat, job.Options.ContentLabel, job.Options.BlueskyLanguages, BlueskyMedia.ImageSize);
                    }
                    if (job.Options.Platform == "discord")
                    {
                        var discord = await store.ReadDocumentAsync<DiscordOptions>("discord-options") ?? new();
                        if (!DestinationRouting.Accepts(discord.RatingRule, job.Draft.ContentLabel)) throw new QueuePausedException("Рейтинг не подходит Discord.");
                        if (job.Options.Demo) return (IPublisher)new DemoDiscord();
                        DestinationSettings.CheckExistingJob(job, discord.PublishOptions);
                        if (discord.Demo) throw new QueuePausedException("Включён деморежим Discord. Задание приостановлено.");
                        var endpoint = DiscordEndpoint.Parse(SecretVault.Load("discord"));
                        if (endpoint.Id != job.BotId) throw new QueuePausedException("Выбран другой webhook Discord. Проверьте задание вручную.");
                        return new DiscordClient(http, endpoint, job.Options.Chat, job.Options.Spoiler, job.Options.SuppressEmbeds);
                    }
                    if (job.Options.Platform != "telegram") throw new QueuePausedException("Площадка задания не поддерживается этой версией.");
                    var options = await store.ReadDocumentAsync<AppOptions>("options") ?? new();
                    if (!DestinationRouting.Accepts(options.RatingRule, job.Draft.ContentLabel)) throw new QueuePausedException("Рейтинг не подходит каналу Telegram.");
                    if (job.Options.Demo) return new DemoTelegram(job.Options.SendTelegramPngOriginals);
                    DestinationSettings.CheckExistingJob(job, options);
                    if (options.Demo) throw new QueuePausedException("Включён деморежим. Реальное задание приостановлено.");
                    var token = SecretVault.Load();
                    if (TelegramClient.BotId(token) != job.BotId)
                        throw new QueuePausedException("Выбран другой бот. Верните нужного бота и включите задание вручную.");
                    return (IPublisher)new TelegramClient(http, token, job.Options.TelegramTopicId, job.Options.SendTelegramPngOriginals, job.Options.Spoiler, job.Options.TelegramPngInDiscussion, MtProfile.Bot());
                }

                async Task DeliverAsync(ScheduledPost job, CancellationTokenSource operation)
                {
                    try
                    {
                        using var http = new HttpClient(new QueueRequestHandler(store, job.Id,
                            new HttpClientHandler { AllowAutoRedirect = false }))
                        {
                            Timeout = BooruClient.Supports(job.Options.Platform) ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(90)
                        };
                        await runner.RunClaimedAsync(job, row => CreatePublisherAsync(row, http, operation.Token), operation.Token);
                    }
                    finally
                    {
                        lock (gate) active.Remove(job.Id);
                        operation.Dispose();
                    }
                }

                const int parallelism = 4;
                var running = new List<Task>();
                try
                {
                    while (!stopping.IsCancellationRequested)
                    {
                        foreach (var finished in running.Where(task => task.IsCompleted).ToArray())
                        {
                            running.Remove(finished);
                            await finished;
                        }
                        bool accept;
                        lock (gate)
                        {
                            if (draining && running.Count == 0) { exiting = true; break; }
                            accept = !draining && running.Count < parallelism;
                        }
                        if (accept)
                        {
                            var job = await runner.ClaimAsync(DateTimeOffset.UtcNow);
                            if (job is not null)
                            {
                                var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                                lock (gate) active.Add(job.Id, operation);
                                running.Add(Task.Run(() => DeliverAsync(job, operation)));
                                continue;
                            }
                            if (running.Count == 0) runner.EndBusyPeriod();
                        }
                        await Task.WhenAny(running.Append(Task.Delay(1000, stopping.Token)));
                    }
                }
                finally
                {
                    stopping.Cancel();
                    await Task.WhenAll(running);
                }
                return 0;
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return 0; }
            catch (Exception error)
            {
                await File.AppendAllTextAsync(Path.Combine(App.DataFolder, "worker-error.log"),
                    $"{DateTimeOffset.UtcNow:O} {error.GetType().Name}\n");
                return 1;
            }
            finally
            {
                stopping.Cancel();
                await server;
            }
        }
    }
    internal static async Task<VkClient> VkConnectionAsync(HttpClient http, string id, string group, string account, CancellationToken ct)
    {
        using var credentialLock = SecretVault.LockDestination(id);
        var vkToken = SecretVault.LoadDestination(id);
        if (string.IsNullOrWhiteSpace(vkToken))
            throw new InvalidOperationException("Укажите токен ВКонтакте для этого назначения.");
        var session = ParseVkIdSession(vkToken);
        if (session is null) return new VkClient(http, vkToken, group, account);
        if (session.UserId != account)
            throw new InvalidOperationException("Подключение VK ID принадлежит другому аккаунту.");
        var renewed = await session.RefreshAsync(http, ct);
        if (renewed != session)
            SecretVault.Save(JsonSerializer.Serialize(renewed), "destination:" + id);
        return new VkClient(http, renewed.AccessToken, group, account);
    }

    internal static VkIdSession? ParseVkIdSession(string value)
    {
        if (!value.StartsWith('{')) return null;
        try { return JsonSerializer.Deserialize<VkIdSession>(value); }
        catch (JsonException) { throw new InvalidOperationException("Сохранённое подключение VK ID повреждено. Подключите аккаунт заново."); }
    }

    internal static DeviantArtSession? ReadDeviantArtSession(string id)
    {
        var stored = SecretVault.LoadDestination(id);
        if (stored.Length == 0) return null;
        try { return JsonSerializer.Deserialize<DeviantArtSession>(stored); }
        catch (JsonException) { return null; }
    }

    public static async Task<int> VerifySmokeAsync()
    {
        try
        {
            var store = new Store(App.DataFolder);
            var closingDraft = JsonSerializer.Deserialize<Draft>(await File.ReadAllTextAsync(Path.Combine(App.DataFolder,"close-smoke-expected.json")))
                ?? throw new InvalidOperationException("No expected closing draft");
            var savedDraft = await store.ReadDocumentAsync<Draft>("draft");
            if (!File.Exists(Path.Combine(App.DataFolder,"close-smoke-ready.txt")) || savedDraft is null || !savedDraft.SameContent(closingDraft)
                || savedDraft.EnglishTitle != "Unsaved English title at close")
                throw new InvalidOperationException("Single-request close lost pending draft edits");
            var jobId = await store.ReadDocumentAsync<Guid?>("worker-smoke-id") ?? throw new InvalidOperationException("No isolated smoke job");
            var job = (await store.QueueAsync()).Single(value => value.Id == jobId);
            if (!job.Options.Demo) throw new InvalidOperationException("Worker smoke job must be demo");
            async Task<Publication> WaitFor(Guid id)
            {
                for (var attempt = 0; attempt < 500; attempt++)
                {
                    var publication = await store.PublicationAsync(id);
                    if (publication?.Delivery.State == DeliveryState.Sent) return publication;
                    await Task.Delay(100);
                }
                throw new InvalidOperationException("Scheduled demo job did not finish");
            }
            var sent = await WaitFor(jobId);
            var closed = File.GetLastWriteTimeUtc(Path.Combine(App.DataFolder, "window-closed.txt"));
            if (sent.Created.UtcDateTime < closed || sent.Delivery.AllMediaMessageIds.Length != 2)
                throw new InvalidOperationException("Job did not execute after the window closed");
            var videoId = await store.ReadDocumentAsync<Guid?>("telegram-video-smoke-id")
                ?? throw new InvalidOperationException("Telegram MP4 job missing");
            var video = await WaitFor(videoId);
            if (video.Platform != "telegram" || video.Delivery.AllMediaMessageIds.Length != 1 ||
                !Draft.IsMp4(video.Draft.Images.Single()) || video.Created.UtcDateTime < closed)
                throw new InvalidOperationException("Telegram MP4 did not complete in the worker after window exit");
            var discordVideoId = await store.ReadDocumentAsync<Guid?>("discord-video-smoke-id")
                ?? throw new InvalidOperationException("Discord WebM job missing");
            var discordVideo = await WaitFor(discordVideoId);
            if (discordVideo.Platform != "discord" || discordVideo.Delivery.AttachmentIds?.Length != 1 ||
                !Draft.IsWebM(discordVideo.Draft.Images.Single()) || discordVideo.Created.UtcDateTime < closed)
                throw new InvalidOperationException("Discord WebM did not complete in the worker after window exit");
            var discordId = await store.ReadDocumentAsync<Guid?>("discord-worker-smoke-id") ?? throw new InvalidOperationException("Discord smoke queue job missing");
            var discord = await WaitFor(discordId);
            if (discord.Platform != "discord" || discord.Delivery.Kind != "discord" || discord.Created.UtcDateTime < closed || discord.Delivery.AttachmentIds?.Length != 2)
                throw new InvalidOperationException("Discord queue was routed incorrectly or did not run after window exit");
            var blueskyId = await store.ReadDocumentAsync<Guid?>("bluesky-worker-smoke-id") ?? throw new InvalidOperationException("Bluesky smoke queue job missing");
            var bluesky = await WaitFor(blueskyId);
            if (bluesky.Platform != "bluesky" || bluesky.Delivery.Kind != "bluesky" || bluesky.Created.UtcDateTime < closed
                || bluesky.Delivery.AttachmentIds?.Length != 2 || bluesky.Draft.ContentLabel != "explicit"
                || bluesky.Draft.AltFor(0) != "Поворот" || bluesky.Draft.AltFor(1) != "Прозрачность")
                throw new InvalidOperationException("Bluesky background routing, ALT or rating snapshot failed");
            var additional = await store.ReadDocumentAsync<Guid[]>("destination-worker-smoke-ids") ?? throw new InvalidOperationException("Destination batch missing");
            foreach (var id in additional)
            {
                var post = await WaitFor(id);
                if (post.Options?.DestinationId.Length is not > 0 || post.Draft.ContentLabel != "explicit")
                    throw new InvalidOperationException("Worker lost destination identity or rating");
                if (post.Platform == "vk" && (post.Delivery.Kind != "vk" || post.Delivery.ChatId != "42" ||
                    post.Created.UtcDateTime < closed))
                    throw new InvalidOperationException("VK demo job was not handled by the background worker");
                if (post.Platform == "telegram")
                {
                    if (post.Options.TelegramTopicId != 77 || !post.Options.SendTelegramPngOriginals)
                        throw new InvalidOperationException("Worker lost the queued Telegram topic or originals setting");
                    var expected = post.Draft.Images.Count(path => Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase));
                    if (expected > 0 && (post.Delivery.TelegramOriginals?.State != TelegramOriginalsState.Sent ||
                        post.Delivery.TelegramOriginals.MessageIds.Length != expected))
                        throw new InvalidOperationException("Worker did not confirm the demo PNG replies");
                }
            }
            var daId = await store.ReadDocumentAsync<Guid?>("deviantart-worker-smoke-id") ?? throw new InvalidOperationException("DeviantArt queue job missing");
            var da = await WaitFor(daId);
            if (da.Platform != "deviantart" || da.Delivery.Kind != "deviantart" || da.Options?.DeviantArtAiGenerated != false ||
                da.Created.UtcDateTime < closed)
                throw new InvalidOperationException("DeviantArt demo job did not preserve the saved options in the background worker");
            var floofgensId = await store.ReadDocumentAsync<Guid?>("floofgens-worker-smoke-id") ?? throw new InvalidOperationException("floofgens queue job missing");
            var floofgens = await WaitFor(floofgensId);
            if (floofgens.Platform != "floofgens" || floofgens.Delivery.Kind != "floofgens" ||
                floofgens.Options is not { BooruTags: "tag_one tag_two tag_three", BooruUseLinkedSources: true } ||
                floofgens.Draft.Hashtags != "tag_four" || floofgens.Draft.BooruImageTags?.Contains("file_tag") != true ||
                !floofgens.Draft.Images.Any(Draft.IsGif) ||
                floofgens.Created.UtcDateTime < closed)
                throw new InvalidOperationException("floofgens demo job did not preserve tags in the background worker");
            foreach (var platform in new[] { "blep.art", "e621" })
            {
                var id = await store.ReadDocumentAsync<Guid?>(platform + "-worker-smoke-id")
                    ?? throw new InvalidOperationException("Booru demo job missing");
                var post = await WaitFor(id);
                if (post.Platform != platform || post.Delivery.Kind != platform ||
                    post.Options?.BooruTags != "first second third" || post.Created.UtcDateTime < closed)
                    throw new InvalidOperationException("Booru job changed its platform or settings");
            }
            var booruVideoIds = await store.ReadDocumentAsync<Guid[]>("booru-video-smoke-ids")
                ?? throw new InvalidOperationException("Booru video jobs missing");
            var videoPlatforms = new HashSet<string>();
            foreach (var id in booruVideoIds)
            {
                var post = await WaitFor(id);
                if (!BooruClient.Supports(post.Platform) || post.Delivery.Kind != post.Platform || !videoPlatforms.Add(post.Platform) ||
                    !Draft.IsWebM(post.Draft.Images.Single()) || post.Draft.BooruTagsFor(0) != "video_tag" || post.Created.UtcDateTime < closed)
                    throw new InvalidOperationException("Booru video job changed its file, tags or destination");
            }
            if (videoPlatforms.Count != 3) throw new InvalidOperationException("Not all Booru destinations processed WebM");
            var otherVideoIds = await store.ReadDocumentAsync<Guid[]>("bluesky-vk-video-smoke-ids")
                ?? throw new InvalidOperationException("Bluesky and VK video jobs missing");
            var otherVideoPlatforms = new HashSet<string>();
            foreach (var id in otherVideoIds)
            {
                var post = await WaitFor(id);
                if (post.Platform is not ("vk" or "bluesky") || post.Delivery.Kind != post.Platform || !otherVideoPlatforms.Add(post.Platform) ||
                    !Draft.IsMp4(post.Draft.Images.Single()) || post.Draft.AltFor(0) != "Video ALT" || post.Created.UtcDateTime < closed)
                    throw new InvalidOperationException("Bluesky or VK video lost its file, ALT or destination");
            }
            if (otherVideoPlatforms.Count != 2) throw new InvalidOperationException("Bluesky and VK did not both process MP4");
            var browserIds = await store.ReadDocumentAsync<Guid[]>("browser-worker-smoke-ids")
                ?? throw new InvalidOperationException("Browser demo jobs missing");
            var browserPlatforms = new HashSet<string>();
            foreach (var id in browserIds)
            {
                var post = await WaitFor(id);
                if (!post.Demo || !BrowserDestination.Supports(post.Platform) || !browserPlatforms.Add(post.Platform) ||
                    post.Draft.Images.Length != 1 || post.Delivery.Kind != post.Platform || post.Created.UtcDateTime < closed)
                    throw new InvalidOperationException("Browser demo job did not preserve its destination and file in the worker");
            }
            if (browserPlatforms.Count != 4) throw new InvalidOperationException("Not all browser destinations ran after window exit");
            var batch = await store.ReadDocumentAsync<Guid[]>("batch-worker-smoke-ids") ?? throw new InvalidOperationException("Linked batch missing");
            var expectedTexts = await store.ReadDocumentAsync<Dictionary<string,string>>("batch-worker-smoke-texts") ?? throw new InvalidOperationException("Expected text variants missing");
            foreach (var id in batch)
            {
                var post = await WaitFor(id);
                if (post.Created.UtcDateTime < closed) throw new InvalidOperationException("Batch sent before window exit");
                if (post.EditText != expectedTexts[post.Platform] || post.Options?.TextLanguage != (post.Platform == "telegram" ? "ru" : post.Platform == "discord" ? "both" : "en"))
                    throw new InvalidOperationException("Worker changed frozen language/custom text: " + post.Platform);
            }
            var linked = (await store.LibraryAsync()).Posts.Where(post => post.NativeId is { } id && batch.Contains(id)).ToArray();
            if (linked.Length != 3 || linked.Select(post => post.WorkId).Distinct().Count() != 1) throw new InvalidOperationException("Background crosspost did not form one work");
            var info = await store.ReadDocumentAsync<WorkerInfo>("worker-info");
            if (info?.ProcessId == Environment.ProcessId || !await CommandAsync("ping"))
                throw new InvalidOperationException("Independent worker IPC failed");
            if (!await CommandAsync("drain")) throw new InvalidOperationException("Worker did not accept update preparation");
            await ResumeAfterFailedUpdateAsync();
            var resumed = await new QueuePlanner(store).AddAsync(new("Cancelled update"), new(), "demo", DateTimeOffset.UtcNow);
            await WaitFor(resumed.Id);
            var pending = await new QueuePlanner(store).AddAsync(new("Restart demo"), new(), "demo", DateTimeOffset.UtcNow.AddHours(1));
            async Task Stop()
            {
                if (!await CommandAsync("stop")) throw new InvalidOperationException("Worker did not acknowledge stop");
                for (var attempt = 0; attempt < 100 && IsRunning; attempt++) await Task.Delay(100);
                if (IsRunning) throw new InvalidOperationException("Worker did not stop");
            }
            await Stop();
            if ((await store.QueueAsync()).Single(value => value.Id == pending.Id).State != QueueState.Pending)
                throw new InvalidOperationException("Stopping worker lost a pending job");

            var now = DateTimeOffset.UtcNow;
            var interrupted = await new QueuePlanner(store).AddAsync(new("Interrupted demo album",
                ImagePath: sent.Draft.ImagePath, AdditionalImagePaths: sent.Draft.AdditionalImagePaths),
                new(), "demo", now);
            // Leave the durable state a stopped process would leave after starting an album request.
            if ((await store.ClaimDueAsync(now))?.Id != interrupted.Id)
                throw new InvalidOperationException("Could not prepare the interrupted job");
            await store.SavePublicationAsync(new Publication(interrupted.Id, now, interrupted.Draft, true, "demo",
                new(DeliveryState.Sending, "demo"), interrupted.Draft.PlainText, QueueId: interrupted.Id));

            await store.ChangeQueueAsync(pending.Id, QueueState.Pending, DateTimeOffset.UtcNow);
            await ResumeAfterFailedUpdateAsync();
            await WaitFor(pending.Id);
            await Stop();
            var recovered = (await store.QueueAsync()).Single(value => value.Id == interrupted.Id);
            var problem = (await store.PublicationJournalAsync(problemsOnly: true)).Items.Single(value => value.Id == interrupted.Id);
            var steps = await store.PublicationEventsAsync(interrupted.Id);
            if (recovered.State != QueueState.Unknown || new QueueRow(recovered).Status != "Проверьте канал" ||
                problem.Delivery.State != DeliveryState.Unknown ||
                steps.Count != 2 || steps[^1].Message != "Результат отправки неизвестен. Проверьте площадку." ||
                (await store.RetriedQueueIdsAsync()).Contains(interrupted.Id))
                throw new InvalidOperationException("Restart lost the interrupted album diagnosis or retried it");
            await File.WriteAllTextAsync(Path.Combine(App.DataFolder, "worker-smoke-ready.txt"),
                "Scheduled album sent after window exit; user-only IPC; restart completed pending work and kept interrupted delivery unknown");
            return 0;
        }
        catch (Exception error)
        {
            await File.AppendAllTextAsync(Path.Combine(App.DataFolder, "worker-smoke-error.log"), error + Environment.NewLine);
            return 1;
        }
        finally { if (IsRunning) await CommandAsync("stop"); }
    }
    private static async Task ServeAsync(CancellationToken ct, Func<string, bool> handle)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                // Fixed-size byte reads bound control messages before allocating strings.
                var bytes = new byte[256]; var count = 0;
                while (count < bytes.Length)
                {
                    var read = await pipe.ReadAsync(bytes.AsMemory(count, 1), timeout.Token).ConfigureAwait(false);
                    if (read == 0 || bytes[count++] == '\n') break;
                }
                var request = Encoding.UTF8.GetString(bytes, 0, count).Trim('\uFEFF', '\r', '\n');
                var ok = count < bytes.Length && request.StartsWith("v1|", StringComparison.Ordinal) && handle(request[3..]);
                // A stop command cancels the listener, but its acknowledgement must still reach the caller.
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(ok ? "ok\n" : "error\n")).ConfigureAwait(false);
                await pipe.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                if (ct.IsCancellationRequested) break;
                // A client may still hold the previous pipe instance. Yield so its
                // continuation can close it; a tight retry loop can starve WPF.
                await Task.Delay(25).ConfigureAwait(false);
            }
        }
    }
}
