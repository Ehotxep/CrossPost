using System.Diagnostics;
using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private VkIdLogin? _vkIdLogin;

    private void LoadVkIdDestination(DestinationProfile? profile)
    {
        _vkIdLogin = null;
        DestinationVkCallback.Clear();
        var session = profile is null ? null : WorkerProcess.ParseVkIdSession(SecretVault.LoadDestination(profile.Id));
        DestinationVkAppId.Text = session?.AppId ?? "";
        DestinationVkRedirect.Text = session?.Redirect ?? "https://localhost/callback";
        DestinationVkOAuth.IsChecked = session is not null;
        if (session is not null) DestinationSecret.Clear();
    }

    private void DestinationVkOAuthChanged(object sender, RoutedEventArgs e) => UpdateDestinationEditorVisibility();

    private async void StartVkIdLogin(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        if (_busy) return Task.CompletedTask;
        var login = new VkIdLogin(DestinationVkAppId.Text.Trim(), DestinationVkRedirect.Text.Trim());
        Process.Start(new ProcessStartInfo(login.AuthorizationUrl.AbsoluteUri) { UseShellExecute = true });
        _vkIdLogin = login;
        DestinationVkCallback.Clear();
        StatusLabel.Text = "После входа вставьте адрес возврата и сохраните назначение ВКонтакте.";
        return Task.CompletedTask;
    });

    private async Task<VkIdSession?> ReadVkIdDestinationAsync(string id, bool demo, CancellationToken ct)
    {
        var previous = WorkerProcess.ParseVkIdSession(SecretVault.LoadDestination(id));
        if (demo) return previous;
        var appId = DestinationVkAppId.Text.Trim();
        if (!string.IsNullOrWhiteSpace(DestinationVkCallback.Password))
        {
            if (_vkIdLogin is null) throw new InvalidOperationException("Сначала откройте вход VK ID.");
            var connected = await _vkIdLogin.CompleteAsync(_http, appId, DestinationVkRedirect.Text.Trim(),
                DestinationVkCallback.Password, ct);
            _vkIdLogin = null;
            DestinationVkCallback.Clear();
            return connected;
        }
        if (previous is not null && previous.AppId == appId)
        {
            var renewed = await previous.RefreshAsync(_http, ct);
            if (renewed != previous)
                SecretVault.Save(System.Text.Json.JsonSerializer.Serialize(renewed), "destination:" + id);
            return renewed;
        }
        throw new InvalidOperationException("Войдите через VK ID и вставьте адрес возврата или укажите токен вручную.");
    }
}
