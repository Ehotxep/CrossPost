using System.IO;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;
using Microsoft.Win32;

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
        ConfigureVkBrowser.Visibility = platform == "vk-browser" ? Visibility.Visible : Visibility.Collapsed;
        DestinationRedditPanel.Visibility = platform == "reddit" ? Visibility.Visible : Visibility.Collapsed;
        DestinationJoyPanel.Visibility = platform == "joyreactor" ? Visibility.Visible : Visibility.Collapsed;
        if (!BrowserDestination.Supports(platform)) return;
        string? profile = null;
        try { profile = BrowserProfileFor(platform, BrowserDestination.Target(platform, DestinationBrowserTarget.Text)); }
        catch (InvalidOperationException) { }
        DestinationBrowserStatus.Text = profile is null ? "Войдите в браузере перед реальной отправкой." : "Вход сохранён для этого назначения.";
    }

    private void DestinationBrowserTargetChanged(object sender, TextChangedEventArgs e) => UpdateBrowserDestination();

    private async void ConfigureBrowserRuntime(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var source = new OpenFolderDialog { Title = "Выберите папку исходников CrossPost на Python" };
        if (source.ShowDialog(this) != true) return;
        var python = new OpenFileDialog { Title = "Выберите python.exe с Playwright и Pillow", Filter = "Python|python.exe" };
        if (python.ShowDialog(this) != true) return;
        var runtime = new BrowserRuntime(python.FileName, source.FolderName);
        await runtime.CheckAsync(ct);
        await _store.SaveDocumentAsync(BrowserRuntime.SettingsKey, runtime);
        StatusLabel.Text = "Python для браузерной отправки ВКонтакте настроен.";
    });

    private async void SignInBrowserDestination(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var platform = DestinationPlatformKey;
        var target = BrowserDestination.Target(platform, DestinationBrowserTarget.Text);
        BrowserRuntime? runtime = null;
        if (platform == "vk-browser")
        {
            runtime = await _store.ReadDocumentAsync<BrowserRuntime>(BrowserRuntime.SettingsKey);
            if (runtime is not { Available: true }) throw new InvalidOperationException("Для ВК подключите Python и Playwright.");
        }
        MainContent.IsEnabled = false;
        var profile = Guid.NewGuid().ToString("N");
        StatusLabel.Text = "Войдите вручную в открывшемся браузере и откройте форму нового поста.";
        await BrowserPublisher.SignInAsync(runtime, App.DataFolder, profile, platform, target, ct);
        _browserLogin = new(platform, target, profile);
        UpdateBrowserDestination();
        StatusLabel.Text = "Вход выполнен. Сохраните назначение для отправки.";
    });

    private async Task RunBrowserDestinationSmokeAsync(string image)
    {
        App.TraceSmoke("packaged Playwright driver and browser destinations in demo mode");
        using (var playwright = await Microsoft.Playwright.Playwright.CreateAsync())
        {
            if (playwright.Chromium.Name != "chromium")
                throw new InvalidOperationException("Packaged Playwright driver is not available");
        }
        var routes = new[] { (7, "vk-browser", "-4242"), (8, "reddit", "r/CrossPostFixture"), (9, "joyreactor", ""), (10, "x", "") };
        foreach (var (index, platform, address) in routes)
        {
            ResetDestinationEditor();
            DestinationPlatform.SelectedIndex = index;
            DestinationName.Text = "Browser demo " + platform;
            DestinationBrowserTarget.Text = address;
            DestinationRedditFlair.Text = "Fixture flair";
            DestinationJoyTags.Text = "test tag, ai art";
            if (DestinationBrowserPanel.Visibility != Visibility.Visible || DestinationSecretPanel.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Browser destination did not show its editor");
            if ((ConfigureVkBrowser.Visibility == Visibility.Visible) != (platform == "vk-browser"))
                throw new InvalidOperationException("Python runtime selector must only be shown for VK");
            await SaveDestinationAsync(CancellationToken.None);
        }
        var targets = _destinations.Where(profile => BrowserDestination.Supports(profile.Options.Platform))
            .Select(profile => new PublishTarget(profile.Options, "demo")).ToArray();
        if (targets.Length != routes.Length || targets.Any(target => !target.Options.Demo) ||
            targets.Single(target => target.Options.Platform == "reddit").Options is not { Chat: "crosspostfixture", BrowserFlair: "Fixture flair" })
            throw new InvalidOperationException("Browser settings did not survive saving");
        var draft = new Draft("Browser check", "Local queue smoke", image);
        var jobs = await new QueuePlanner(_store).AddBatchAsync(draft, targets, DateTimeOffset.UtcNow.AddSeconds(20));
        await _store.SaveDocumentAsync("browser-worker-smoke-ids", jobs.Select(job => job.Id).ToArray());
    }
}
