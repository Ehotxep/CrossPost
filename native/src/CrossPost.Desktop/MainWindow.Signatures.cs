using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private Dictionary<string, PublicationSignature> _publicationSignatures = [];
    private string SignaturePlatformKey => (SignaturePlatform.SelectedItem as ComboBoxItem)?.Tag as string ?? "telegram";

    private async Task InitializeSignaturesAsync()
    {
        _publicationSignatures = await _store.ReadDocumentAsync<Dictionary<string, PublicationSignature>>("publication-signatures") ?? [];
        LoadSignatureEditor();
    }

    private void SignaturePlatformChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded) LoadSignatureEditor();
    }

    private void LoadSignatureEditor()
    {
        var signature = _publicationSignatures.GetValueOrDefault(SignaturePlatformKey) ?? new();
        SignatureEnabled.IsChecked = signature.Enabled;
        SignatureSafe.Text = signature.Safe;
        SignatureMature.Text = signature.Mature;
        SignatureEnglishSafe.Text = signature.EnglishSafe;
        SignatureEnglishMature.Text = signature.EnglishMature;
    }

    private void DraftSignatureChanged(object sender, RoutedEventArgs e)
    {
        if (_loaded) TextsChanged();
    }

    private async void SavePublicationSignature(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var signatures = new Dictionary<string, PublicationSignature>(_publicationSignatures)
        {
            [SignaturePlatformKey] = new(SignatureEnabled.IsChecked == true, SignatureSafe.Text, SignatureMature.Text,
                SignatureEnglishSafe.Text, SignatureEnglishMature.Text)
        };
        ct.ThrowIfCancellationRequested();
        await _store.SaveDocumentAsync("publication-signatures", signatures);
        _publicationSignatures = signatures;
        UpdatePreview();
        StatusLabel.Text = "Подпись сохранена.";
    });
}
