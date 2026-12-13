using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;
using Microsoft.Win32;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private const string TaggerSettingsKey = "jtp-tagger";

    private async void InstallTagger(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var allowCpu = MessageBox.Show(this, "Модель JTP PILOT² занимает 1,8 ГБ. Разрешить работу на процессоре, если DirectML недоступен?",
            "Установка JTP", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Готовлю установку JTP…";
        var progress = new Progress<string>(message => StatusLabel.Text = message);
        // The model host redirects to its CDN. Keep this client separate from publication credentials.
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var result = await ManagedTagger.InstallAsync(http, Path.Combine(App.DataFolder, "tagger-runtime"), allowCpu, progress, ct);
        ct.ThrowIfCancellationRequested();
        await _store.SaveDocumentAsync(TaggerSettingsKey, result.Settings);
        DisplayTaggerState(result.Settings);
        StatusLabel.Text = result.Device == "GPU" ? "Теггер JTP установлен и проверен на видеокарте." : "Теггер JTP установлен и проверен на процессоре.";
    });

    private async void ConfigureTagger(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var data = new OpenFolderDialog { Title = "Выберите папку данных CrossPost с models/jtp_pilot2" };
        if (data.ShowDialog(this) != true) return;
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Проверяю веса и запуск JTP…";
        var settings = new TaggerSettings(data.FolderName);
        var device = await Tagger.CheckAsync(settings, ct);
        ct.ThrowIfCancellationRequested();
        await _store.SaveDocumentAsync(TaggerSettingsKey, settings with { UseGpu = device == "GPU" });
        DisplayTaggerState(settings with { UseGpu = device == "GPU" });
        StatusLabel.Text = $"Теггер JTP подключён · {device}.";
    });

}
