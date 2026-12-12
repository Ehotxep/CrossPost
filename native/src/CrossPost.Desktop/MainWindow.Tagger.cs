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

    private async void SuggestBooruTags(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var index = ImageList.SelectedIndex;
        var draft = CurrentDraft;
        if (index < 0 || index >= draft.Images.Length) return;
        var settings = await _store.ReadDocumentAsync<TaggerSettings>(TaggerSettingsKey)
            ?? throw new InvalidOperationException("Сначала установите или подключите JTP.");
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Подбираю теги JTP…";
        var tags = await Tagger.SuggestAsync(settings, draft.Images[index], ct);
        ct.ThrowIfCancellationRequested();
        if (tags.Length == 0) { StatusLabel.Text = "JTP не предложил тегов для этого файла."; return; }

        var choices = new ListBox { SelectionMode = SelectionMode.Multiple, ItemsSource = tags, Margin = new Thickness(12) };
        var dialog = new Window { Owner = this, Title = "Выберите теги для файла", Width = 340, Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new DockPanel();
        var add = new Button { Content = "Добавить выбранные", IsDefault = true, Margin = new Thickness(12) };
        add.Click += (_, _) => dialog.DialogResult = true;
        DockPanel.SetDock(add, Dock.Bottom);
        panel.Children.Add(add); panel.Children.Add(choices); dialog.Content = panel;
        if (dialog.ShowDialog() != true || choices.SelectedItems.Count == 0) return;

        var merged = BooruClient.Tags(draft.BooruTagsFor(index), string.Join(" ", choices.SelectedItems.Cast<string>()));
        var perFile = Enumerable.Range(0, draft.Images.Length).Select(draft.BooruTagsFor).ToArray();
        perFile[index] = string.Join(" ", merged);
        await CommitImageDraftAsync(draft, draft with { BooruImageTags = perFile }, index);
        StatusLabel.Text = "Выбранные теги сохранены для этого файла.";
    });
}
