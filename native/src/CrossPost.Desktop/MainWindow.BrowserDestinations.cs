using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private sealed record BrowserLogin(string Platform, string Target, string Profile);
    private BrowserLogin? _browserLogin;

    private void LoadBrowserDestination(DestinationProfile? profile)
    {
        _browserLogin = null;
        DestinationBrowserTarget.Text = profile is not null && BrowserDestination.Supports(profile.Options.Platform) ? profile.Options.Chat : "";
        DestinationRedditFlair.Text = profile?.Options.BrowserFlair ?? "";
        DestinationJoyTags.Text = profile?.Options.BrowserTags ?? "";
        DestinationJoyMatureTags.Text = profile?.Options.BrowserMatureTags ?? "";
        if (profile is not null && BrowserDestination.Supports(profile.Options.Platform) && Guid.TryParseExact(profile.CredentialId, "N", out _))
            _browserLogin = new(profile.Options.Platform, profile.Options.Chat, profile.CredentialId);
        UpdateBrowserDestination();
    }

    private string? BrowserProfileFor(string platform, string target) => _browserLogin is { } login &&
        login.Platform == platform && login.Target == target && BrowserPublisher.HasProfile(App.DataFolder, login.Profile, platform) ? login.Profile : null;

    private void UpdateBrowserDestination()
    {
        if (DestinationBrowserStatus is null) return;
        var platform = DestinationPlatformKey;
        DestinationBrowserPanel.Visibility = BrowserDestination.Supports(platform) ? Visibility.Visible : Visibility.Collapsed;
        DestinationBrowserTargetPanel.Visibility = platform is "vk-browser" or "reddit" ? Visibility.Visible : Visibility.Collapsed;
        DestinationBrowserTargetLabel.Text = platform == "vk-browser" ? "Числовой ID сообщества ВКонтакте" : "Имя сообщества Reddit";
        DestinationRedditPanel.Visibility = platform == "reddit" ? Visibility.Visible : Visibility.Collapsed;
        DestinationJoyPanel.Visibility = platform == "joyreactor" ? Visibility.Visible : Visibility.Collapsed;
        if (!BrowserDestination.Supports(platform)) return;
        string? profile = null;
        try { profile = BrowserProfileFor(platform, BrowserDestination.Target(platform, DestinationBrowserTarget.Text)); }
        catch (InvalidOperationException) { }
        DestinationBrowserStatus.Text = profile != null ? "Вход сохранён для этого назначения."
            : platform == "vk-browser" ? "После входа откройте «Создать → Пост» на стене сообщества. Публиковать запись не нужно."
            : "Войдите в браузере перед реальной отправкой.";
    }

    private void DestinationBrowserTargetChanged(object sender, TextChangedEventArgs e) => UpdateBrowserDestination();

    private async void SignInBrowserDestination(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var platform = DestinationPlatformKey;
        var target = BrowserDestination.Target(platform, DestinationBrowserTarget.Text);
        MainContent.IsEnabled = false;
        var profile = Guid.NewGuid().ToString("N");
        DestinationBrowserStatus.Text = StatusLabel.Text = platform == "vk-browser"
            ? $"Войдите в ВК. В этом же браузере перейдите на vk.com/club{target} и откройте «Создать → Пост». Публиковать ничего не нужно."
            : "Войдите вручную в открывшемся браузере и откройте форму нового поста.";
        try { await BrowserPublisher.SignInAsync(App.DataFolder, profile, platform, target, ct); }
        catch (InvalidOperationException error)
        {
            DestinationBrowserStatus.Text = error.Message;
            throw;
        }
        _browserLogin = new(platform, target, profile);
        DestinationBrowserStatus.Text = StatusLabel.Text = "Вход подтверждён. Сохраните подключение.";
    });

    private async Task RunBrowserDestinationSmokeAsync(string image)
    {
        App.TraceSmoke("packaged Playwright driver and browser destinations in demo mode");
        using (var playwright = await Microsoft.Playwright.Playwright.CreateAsync())
        {
            if (playwright.Chromium.Name != "chromium")
                throw new InvalidOperationException("Packaged Playwright driver is not available");
        }
        var routes = new[] { ("vk-browser", "-4242"), ("reddit", "r/CrossPostFixture"), ("joyreactor", ""), ("x", "") };
        foreach (var (platform, address) in routes)
        {
            SelectSettingsCategory(PlatformKey(platform));
            ResetDestinationEditor();
            if (platform == "vk-browser") VkRoute.SelectedValue = platform;
            DestinationName.Text = "Browser demo " + platform;
            DestinationBrowserTarget.Text = address;
            DestinationRedditFlair.Text = "Fixture flair";
            DestinationJoyTags.Text = "test tag, ai art";
            if (DestinationBrowserPanel.Visibility != Visibility.Visible || DestinationSecretPanel.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Browser destination did not show its editor");
            await SaveDestinationAsync(CancellationToken.None);
        }
        var targets = _destinations.Where(profile => BrowserDestination.Supports(profile.Options.Platform))
            .Select(profile => new PublishTarget(profile.Options, "demo")).ToArray();
        if (targets.Length != routes.Length || targets.Any(target => !target.Options.Demo) ||
            targets.Single(target => target.Options.Platform == "vk-browser").Options.Chat != "4242" ||
            targets.Single(target => target.Options.Platform == "reddit").Options is not { Chat: "crosspostfixture", BrowserFlair: "Fixture flair" })
            throw new InvalidOperationException("Browser settings did not survive saving");
        var draft = new Draft("Browser check", "Local queue smoke", image);
        var jobs = await new QueuePlanner(_store).AddBatchAsync(draft, targets, DateTimeOffset.UtcNow.AddSeconds(20));
        await _store.SaveDocumentAsync("browser-worker-smoke-ids", jobs.Select(job => job.Id).ToArray());
    }
}
