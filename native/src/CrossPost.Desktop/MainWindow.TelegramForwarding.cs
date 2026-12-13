using System.Windows;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private void UpdateTelegramForwardTargets()
    {
        var targets = SiteProfiles("telegram").Where(profile => profile.Enabled && Store.IsTelegramForwardTarget(profile.Options) &&
            _selected is { } post && DestinationRouting.Accepts(profile.Options.RatingRule, post.Draft.ContentLabel) &&
            (profile.Id.Length == 0
                ? SecretVault.Load().StartsWith(post.BotId + ":", StringComparison.Ordinal)
                : profile.CredentialId == post.BotId)).ToArray();
        TelegramForwardTarget.ItemsSource = targets;
        TelegramForwardPanel.Visibility = Store.CanForwardTelegramPost(_selected) && targets.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ForwardTelegramPost(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_selected is not { } source || !Store.CanForwardTelegramPost(source)) return;
        if (TelegramForwardTarget.SelectedItem is not DestinationProfile target)
            throw new InvalidOperationException("Выберите тему для пересылки.");
        if (MessageBox.Show(this, $"Переслать выбранный пост в тему «{target.Name}»?", "Telegram",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var result = await _store.ForwardTelegramPostAsync(_http, SecretVault.Load(), source.Id,
            target.Options with { DestinationName = target.Name }, ct, MtProfile.Bot());
        await LoadHistoryAsync();
        await OpenHistoryRecordAsync(result.Id);
        StatusLabel.Text = result.Delivery.State == DeliveryState.Sent ? "Пост переслан в тему." : result.Delivery.Error;
    });
}
