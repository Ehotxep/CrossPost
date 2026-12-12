using System.Diagnostics;
using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private DeviantArtLogin? _deviantArtLogin;
    private (string Profile, string User)? _paidLogin;

    private async void SignInDeviantArtPaid(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_editingDestination is not { } id || WorkerProcess.ReadDeviantArtSession(id) is not { } session)
            throw new InvalidOperationException("Сначала сохраните вход DeviantArt через API.");
        MainContent.IsEnabled = false;
        var profile = Guid.NewGuid().ToString("N");
        StatusLabel.Text = $"Войдите как {session.Username} и откройте редактор DeviantArt.";
        await DeviantArtPaid.SignInAsync(App.DataFolder, profile, session.Username, ct);
        _paidLogin = (profile, session.Username);
        StatusLabel.Text = "Вход подтверждён. Укажите цену или уровни и сохраните назначение.";
    });

    private DeviantArtAccess? ReadPaidAccess(string username)
    {
        if (string.IsNullOrWhiteSpace(DaPrice.Text) && string.IsNullOrWhiteSpace(DaTiers.Text)) return null;
        if (_paidLogin is not { } saved || !saved.User.Equals(username, StringComparison.OrdinalIgnoreCase) ||
            !DeviantArtPaid.Available(App.DataFolder, saved.Profile))
            throw new InvalidOperationException("Войдите в платный редактор DeviantArt для этого аккаунта.");
        return DeviantArtAccess.Create(saved.Profile, username, DaPrice.Text, DaTiers.Text);
    }

    private void LoadDeviantArtDestination(DestinationProfile? profile)
    {
        _deviantArtLogin = null;
        DeviantArtCallbackAddress.Clear();
        var session = profile is null ? null : WorkerProcess.ReadDeviantArtSession(profile.Id);
        DeviantArtClientId.Text = session?.ClientId ?? "";
        DeviantArtAiGenerated.IsChecked = profile?.Options.DeviantArtAiGenerated ?? true;
        DeviantArtNoAi.IsChecked = profile?.Options.DeviantArtNoAi ?? true;
        var access = profile?.Options.DeviantArtAccess;
        _paidLogin = access == null ? null : (access.Profile, access.Username);
        DaPrice.Text = access?.Price ?? "";
        DaTiers.Text = access?.Tiers ?? "";
        var saved = profile?.Options.DeviantArtGalleryId;
        var folders = string.IsNullOrEmpty(saved) ? Array.Empty<DeviantArtGallery>() : [new(saved, saved)];
        SetDeviantArtGalleries(folders, saved ?? "");
        if (profile is not null) DestinationSecret.Password = session?.ClientSecret ?? "";
    }

    private void SetDeviantArtGalleries(DeviantArtGallery[] folders, string selected)
    {
        DeviantArtGallery[] choices = [new("", "Основная галерея"), .. folders];
        DeviantArtGalleryPicker.ItemsSource = choices;
        DeviantArtGalleryPicker.SelectedItem = choices.FirstOrDefault(folder => folder.Id == selected) ?? choices[0];
    }

    private async void LoadDeviantArtGalleries(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (DestinationDemo.IsChecked != false || _editingDestination is not { } id)
            throw new InvalidOperationException("Сохраните подключённое назначение DeviantArt, затем обновите список папок.");
        using var credentialLock = SecretVault.LockDestination(id);
        var saved = WorkerProcess.ReadDeviantArtSession(id) ?? throw new InvalidOperationException("Подключите аккаунт DeviantArt.");
        var renewed = await new DeviantArtClient(_http, saved).RefreshAsync(ct);
        if (renewed != saved)
            SecretVault.Save(System.Text.Json.JsonSerializer.Serialize(renewed), "destination:" + id);
        var folders = await new DeviantArtClient(_http, renewed).GalleriesAsync(ct);
        SetDeviantArtGalleries(folders, (DeviantArtGalleryPicker.SelectedItem as DeviantArtGallery)?.Id ?? "");
        StatusLabel.Text = $"Папок DeviantArt: {folders.Length}. Выберите папку и сохраните назначение.";
    });

    private async void StartDeviantArtLogin(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        if (_busy) return Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(DestinationSecret.Password))
            throw new InvalidOperationException("Укажите Client Secret приложения DeviantArt.");
        var login = new DeviantArtLogin(DeviantArtClientId.Text.Trim());
        Process.Start(new ProcessStartInfo(login.AuthorizationUrl.AbsoluteUri) { UseShellExecute = true });
        _deviantArtLogin = login;
        DeviantArtCallbackAddress.Clear();
        StatusLabel.Text = "После входа вставьте адрес возврата и сохраните назначение DeviantArt.";
        return Task.CompletedTask;
    });

    private async Task<DeviantArtSession?> ReadDeviantArtDestinationAsync(string id, bool demo, string secret, CancellationToken ct)
    {
        var previous = WorkerProcess.ReadDeviantArtSession(id);
        if (demo) return previous;
        var clientId = DeviantArtClientId.Text.Trim();
        if (!string.IsNullOrWhiteSpace(DeviantArtCallbackAddress.Password))
        {
            if (_deviantArtLogin is null) throw new InvalidOperationException("Сначала откройте вход DeviantArt.");
            var session = await _deviantArtLogin.CompleteAsync(_http, clientId, secret, DeviantArtCallbackAddress.Password, ct);
            _deviantArtLogin = null;
            DeviantArtCallbackAddress.Clear();
            return session;
        }
        if (previous is not null && previous.ClientId == clientId && previous.ClientSecret == secret)
            return previous;
        throw new InvalidOperationException("Войдите через DeviantArt и вставьте адрес возврата или включите деморежим.");
    }
}
