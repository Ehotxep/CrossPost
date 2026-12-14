using Microsoft.Playwright;

namespace CrossPost.Core;

// A separate persistent browser profile per saved destination. No default browser profile or cookie exports.
internal static class NativeBrowser
{
    internal static string Address(string platform, string target) => platform switch
    {
        "vk-browser" => $"https://vk.com/club{BrowserDestination.Target(platform, target)}",
        "reddit" => $"https://www.reddit.com/r/{BrowserDestination.Target(platform, target)}/submit/",
        "joyreactor" => "https://joyreactor.cc/post/add",
        "x" => "https://x.com/compose/post",
        _ => throw new InvalidOperationException("Неизвестная браузерная площадка.")
    };

    internal static bool IsEditor(string address, BrowserRequest request)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var actual) || actual.Scheme != "https" ||
            actual.Port != 443 || actual.UserInfo.Length != 0) return false;
        var expected = new Uri(Address(request.Platform, request.Target));
        return (actual.Host == expected.Host || request.Platform == "reddit" && actual.Host == "reddit.com")
            && actual.AbsolutePath.TrimEnd('/').Equals(expected.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<IBrowserContext> OpenAsync(IPlaywright playwright, string profile, CancellationToken ct)
    {
        foreach (var channel in new string?[] { "msedge", "chrome", null })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await playwright.Chromium.LaunchPersistentContextAsync(profile, new()
                {
                    Headless = false, Channel = channel, AcceptDownloads = false, Locale = "ru-RU",
                    ViewportSize = new() { Width = 1280, Height = 900 }, Timeout = 20000
                });
            }
            catch (PlaywrightException) { }
        }
        throw new BrowserFormException("Не удалось открыть браузер. Установите Edge или Chrome и закройте другие окна этого профиля CrossPost.");
    }

    internal static async Task<BrowserReply> RunAsync(string root, BrowserRequest request, Func<Task> beforePublish,
        Func<string[], string, string, CancellationToken, Task<string[]>>? prepare, CancellationToken ct)
    {
        var login = request.Action == "login";
        var profile = Path.Combine(root, "browser_profiles", BrowserDestination.ProfileSite(request.Platform));
        if (!login && !Directory.Exists(profile))
            return new("refused", Message: "Профиль браузера недоступен. Войдите в настройках назначения.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(login ? 10 : 35));
        var token = deadline.Token;
        DirectoryInfo? temporary = null;
        var stage = login ? "открытие браузера" : "подготовка изображений";
        BrowserReply? result = null;
        var submitted = false;
        try
        {
            if (!login && request.Platform != "vk-browser")
            {
                if (prepare is null) throw new BrowserFormException("Подготовка изображений для браузера недоступна.");
                temporary = Directory.CreateTempSubdirectory("CrossPost-upload-");
                request = request with { Files = await prepare(request.Files, request.Platform, temporary.FullName, token) };
            }
            token.ThrowIfCancellationRequested();
            stage = "запуск Playwright";
            using var playwright = await Playwright.CreateAsync();
            await using var context = await OpenAsync(playwright, profile, token);
            using var registration = token.Register(() => _ = CloseAsync(context));
            var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            page.SetDefaultTimeout(10000);
            stage = "открытие страницы публикации";
            await page.GotoAsync(Address(request.Platform, request.Target), new() { WaitUntil = WaitUntilState.Commit, Timeout = 20000 });
            var composer = new BrowserComposer(page, request, token);
            if (login)
            {
                stage = "ожидание входа";
                await composer.WaitForSignInAsync();
                result = new("signed-in");
            }
            else
            {
                stage = "заполнение формы и загрузка вложений";
                result = await composer.PublishAsync(async () =>
                {
                    await beforePublish();
                    submitted = true;
                });
            }
            return result;
        }
        catch (Exception error)
        {
            // Playwright exceptions may contain private form values. Never write them to the journal.
            if (result is { State: "sent" }) return result;
            if (submitted) return new("unknown");
            if (login)
            {
                var message = ct.IsCancellationRequested ? "Вход через браузер отменён."
                    : token.IsCancellationRequested ? "За 10 минут вход не подтверждён. Войдите снова и откройте форму нового поста."
                    : error is BrowserFormException ? error.Message
                    : $"Не удалось подтвердить вход в {PublishLimits.Name(request.Platform)}. Этап «{stage}» ({error.GetType().Name}). Откройте вход заново.";
                return new("refused", Message: message);
            }
            return new("refused", Message: token.IsCancellationRequested ? "Браузерная операция отменена или истекло время ожидания."
                : error is BrowserFormException ? error.Message
                : $"Сбой на этапе «{stage}». Проверьте вложения, вход и форму сайта.");
        }
        finally
        {
            try { temporary?.Delete(true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task CloseAsync(IBrowserContext context)
    {
        try { await context.CloseAsync(); }
        catch (Exception error) when (error is PlaywrightException or ObjectDisposedException) { }
    }
}

internal sealed class BrowserFormException(string message) : Exception(message);
