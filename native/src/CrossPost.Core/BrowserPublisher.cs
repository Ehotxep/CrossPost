namespace CrossPost.Core;

internal sealed record BrowserRequest(string Action, string Platform, string Target, string Title, string Text,
    string[] Files, string Flair, bool Mature, string[] Tags);
internal sealed record BrowserReply(string State, string? Link = null, string? Message = null);

public sealed class BrowserPublisher : IPublisher
{
    private const string Unknown = "Браузер не подтвердил публикацию. Проверьте площадку перед повтором.";
    private readonly AppOptions _options;
    private readonly Func<BrowserRequest, Func<Task>, CancellationToken, Task<BrowserReply>> _run;

    public BrowserPublisher(AppOptions options, string? data = null, string? profile = null,
        Func<string[], string, string, CancellationToken, Task<string[]>>? prepare = null)
        : this(options, (request, beforePublish, ct) =>
            NativeBrowser.RunAsync(Profile(data!, profile!), request, beforePublish, prepare, ct)) { }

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
        var site = BrowserDestination.ProfileSite(platform);
        return Directory.Exists(Path.Combine(Profile(data, profile), "browser_profiles", site));
    }

    public static async Task SignInAsync(string data, string profile, string platform, string target, CancellationToken ct)
    {
        var request = new BrowserRequest("login", platform, target, "", "", [], "", false, []);
        var root = Profile(data, profile);
        static Task CannotPublish() => throw new InvalidOperationException("При входе публикация недоступна.");
        var reply = await NativeBrowser.RunAsync(root, request, CannotPublish, null, ct);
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
}
