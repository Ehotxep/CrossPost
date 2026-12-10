using System.Diagnostics;
using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private DeviantArtLogin? _deviantArtLogin;

    private void LoadDeviantArtDestination(DestinationProfile? profile)
    {
        _deviantArtLogin = null;
        DeviantArtCallbackAddress.Clear();
        var session = profile is null ? null : WorkerProcess.ReadDeviantArtSession(profile.Id);
        DeviantArtClientId.Text = session?.ClientId ?? "";
        DeviantArtAiGenerated.IsChecked = profile?.Options.DeviantArtAiGenerated ?? true;
        DeviantArtNoAi.IsChecked = profile?.Options.DeviantArtNoAi ?? true;
        if (profile is not null) DestinationSecret.Password = session?.ClientSecret ?? "";
    }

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
