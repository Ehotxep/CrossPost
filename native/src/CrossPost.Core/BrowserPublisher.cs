using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CrossPost.Core;

public sealed record BrowserRuntime(string Python, string Source)
{
    public const string SettingsKey = "browser-runtime";

    public async Task CheckAsync(CancellationToken ct)
    {
        if (!Available) throw new InvalidOperationException("Проверьте путь к Python и исходникам браузерных адаптеров CrossPost.");
        await LocalMediaTool.CheckAsync(Python, ["-B", "-c", "from playwright.sync_api import sync_playwright; from PIL import Image, ImageOps"],
            "Выбранный Python не смог загрузить Playwright и Pillow. Проверьте окружение.", ct);
    }

    public bool Available => Path.IsPathFullyQualified(Python) && File.Exists(Python) && Path.IsPathFullyQualified(Source) &&
        File.Exists(Path.Combine(Source, "app", "publish", "social_web.py")) && File.Exists(Path.Combine(Source, "app", "publish", "vk_web.py"));
}

internal sealed record BrowserRequest(string Action, string Platform, string Target, string Title, string Text,
    string[] Files, string Flair, bool Mature, string[] Tags);
internal sealed record BrowserReply(string State, string? Link = null, string? Message = null);

public sealed class BrowserPublisher : IPublisher
{
    private const string Unknown = "Браузер не подтвердил публикацию. Проверьте площадку перед повтором.";
    private readonly AppOptions _options;
    private readonly Func<BrowserRequest, Func<Task>, CancellationToken, Task<BrowserReply>> _run;

    public BrowserPublisher(AppOptions options, BrowserRuntime? runtime = null, string? data = null, string? profile = null,
        Func<string[], string, string, CancellationToken, Task<string[]>>? prepare = null)
        : this(options, (request, beforePublish, ct) => BrowserDestination.Native(request.Platform)
            ? NativeBrowser.RunAsync(Profile(data!, profile!), request, beforePublish, prepare, ct)
            : RunVkAsync(runtime, Profile(data!, profile!), request, beforePublish, ct)) { }

    internal BrowserPublisher(AppOptions options, Func<BrowserRequest, Func<Task>, CancellationToken, Task<BrowserReply>> run)
    { _options = options; _run = run; }

    public static string Profile(string data, string profile)
    {
        if (!Guid.TryParseExact(profile, "N", out var id)) throw new InvalidOperationException("Профиль браузера не подтверждён.");
        return Path.Combine(data, "browser-accounts", id.ToString("N"));
    }

    public static bool HasProfile(string data, string profile, string platform)
    {
        if (!Guid.TryParseExact(profile, "N", out _) || !BrowserDestination.Supports(platform)) return false;
        var site = platform == "vk-browser" ? "vk" : platform;
        return Directory.Exists(Path.Combine(Profile(data, profile), "browser_profiles", site));
    }

    public static async Task SignInAsync(BrowserRuntime? runtime, string data, string profile, string platform, string target, CancellationToken ct)
    {
        var request = new BrowserRequest("login", platform, target, "", "", [], "", false, []);
        var root = Profile(data, profile);
        static Task CannotPublish() => throw new InvalidOperationException("При входе публикация недоступна.");
        var reply = BrowserDestination.Native(platform)
            ? await NativeBrowser.RunAsync(root, request, CannotPublish, null, ct)
            : await RunVkAsync(runtime, root, request, CannotPublish, ct);
        if (reply.State != "signed-in") throw new InvalidOperationException(reply.Message ?? "Вход в браузере не подтверждён.");
    }

    public Task<string> CheckAsync(CancellationToken ct) => Task.FromResult(PublishLimits.Name(_options.Platform) + (_options.Demo ? " · ДЕМО" : " · браузер"));

    public async Task<Delivery> SendAsync(string chat, Draft draft, CancellationToken ct, Func<Delivery, Task>? checkpoint = null)
    {
        var platform = _options.Platform;
        if (chat != _options.Chat || BrowserDestination.Target(platform, chat) != chat)
            throw new InvalidOperationException("Браузерное назначение изменилось.");
        draft = draft.ForPlatform(platform);
        DestinationRouting.ValidateDraft(_options, draft);
        ct.ThrowIfCancellationRequested();
        var delivery = new Delivery(DeliveryState.Sending, chat, Kind: platform);
        if (_options.Demo) return delivery with { State = DeliveryState.Sent, RemoteMessageId = "demo-" + Guid.NewGuid().ToString("N") };

        var armed = false;
        var mature = draft.ContentLabel != "sfw";
        var tags = BrowserDestination.Tags(mature ? _options.BrowserTags + "," + _options.BrowserMatureTags : _options.BrowserTags);
        var reply = await _run(new("publish", platform, chat, draft.Title, draft.Text, draft.Images, _options.BrowserFlair, mature, tags), async () =>
        {
            if (armed) throw new InvalidOperationException("Очередь не разрешила повторное нажатие.");
            if (checkpoint is not null) await checkpoint(delivery with { Progress = "Браузер готов отправить запись. Ожидаю подтверждение публикации…" });
            armed = true;
        }, ct);
        if (armed && reply.State == "sent" && BrowserDestination.ConfirmedLink(platform, chat, reply.Link) is { } link)
            return delivery with { State = DeliveryState.Sent, Link = link };
        if (!armed && reply.State == "refused")
            return delivery with { State = DeliveryState.Refused, Error = reply.Message ?? "Браузер остановился до отправки записи." };
        return delivery with { State = DeliveryState.Unknown, Error = Unknown };
    }

    public Task<EditResult> EditAsync(Publication publication, string text, CancellationToken ct) =>
        Task.FromResult(new EditResult(false, Error: "Изменение браузерных публикаций пока недоступно."));

    private static async Task<BrowserReply> RunVkAsync(BrowserRuntime? runtime, string data, BrowserRequest request, Func<Task> beforePublish, CancellationToken ct)
    {
        if (request.Platform != "vk-browser" || runtime is null)
            return new("refused", Message: "Проверьте настройки браузерного подключения ВКонтакте.");
        try { await runtime.CheckAsync(ct); }
        catch (InvalidOperationException error) { return new("refused", Message: error.Message); }
        catch (OperationCanceledException) { return new("refused", Message: "Проверка браузера отменена до отправки."); }
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(runtime.Python)
        {
            WorkingDirectory = runtime.Source, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false)
        };
        start.Environment["CROSSPOST_DATA"] = data;
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        start.Environment.Remove("CROSSPOST_VK_BASE");
        start.Environment.Remove("CROSSPOST_BROWSER_EXE");
        start.Environment.Remove("CROSSPOST_BROWSER_HEADLESS");
        start.Environment.Remove("PYTHONPATH");
        start.Environment.Remove("PYTHONHOME");
        using (var resource = typeof(BrowserPublisher).Assembly.GetManifestResourceStream("BrowserBridge.py")!)
        using (var reader = new StreamReader(resource))
        {
            start.ArgumentList.Add("-u");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(await reader.ReadToEndAsync(ct));
        }
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception) { return new("refused", Message: "Не удалось запустить Python. Проверьте настройку браузерной отправки."); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(35));
        var token = deadline.Token;
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        const string prefix = "CROSSPOST_BROWSER=";
        var accepted = false;
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web)).AsMemory(), token);
            await process.StandardInput.FlushAsync(token);
            BrowserReply? reply = null;
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
                using var document = JsonDocument.Parse(line[prefix.Length..]);
                var root = document.RootElement;
                if (root.GetProperty("kind").GetString() == "commit")
                {
                    if (request.Action != "publish" || accepted || reply is not null) throw new InvalidOperationException("Неверное подтверждение браузерной отправки.");
                    await beforePublish();
                    token.ThrowIfCancellationRequested();
                    accepted = true;
                    await process.StandardInput.WriteLineAsync("commit".AsMemory(), token);
                    await process.StandardInput.FlushAsync(token);
                }
                else if (root.GetProperty("kind").GetString() == "result" && reply is null)
                {
                    reply = new(root.GetProperty("state").GetString() ?? "unknown",
                        root.TryGetProperty("link", out var link) ? link.GetString() : null,
                        root.TryGetProperty("message", out var message) ? message.GetString() : null);
                }
                else throw new JsonException();
            }
            await process.WaitForExitAsync(token);
            await errors;
            if (process.ExitCode == 0 && reply is not null) return reply;
            return accepted ? new("unknown") : new("refused", Message: "Адаптер не запустился. Проверьте Playwright и исходники CrossPost.");
        }
        catch (OperationCanceledException)
        { return accepted ? new("unknown") : new("refused", Message: "Браузерная операция остановлена до отправки."); }
        catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        { return accepted ? new("unknown") : new("refused", Message: "Браузер не получил подтверждение очереди."); }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            try { await errors; } catch (OperationCanceledException) { }
        }
    }
}
