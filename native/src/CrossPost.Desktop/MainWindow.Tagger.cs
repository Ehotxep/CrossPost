using System.IO;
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
        var python = new OpenFileDialog { Title = "Выберите установленный python.exe (рекомендуется Python 3.12)", Filter = "Python|python.exe" };
        if (python.ShowDialog(this) != true) return;
        var allowCpu = MessageBox.Show(this, "Разрешить установку JTP для процессора, если подходящей видеокарты NVIDIA нет?",
            "Установка JTP", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Готовлю установку JTP…";
        var progress = new Progress<string>(message => StatusLabel.Text = message);
        var result = await ManagedTagger.InstallAsync(_http, python.FileName, Path.Combine(App.DataFolder, "tagger-runtime"), allowCpu, progress, ct);
        ct.ThrowIfCancellationRequested();
        await _store.SaveDocumentAsync(TaggerSettingsKey, result.Settings);
        StatusLabel.Text = result.Device == "GPU" ? "Теггер JTP установлен и проверен на видеокарте." : "Теггер JTP установлен и проверен на процессоре.";
    });

    private async void ConfigureTagger(object sender, RoutedEventArgs e) => await RunOperation(async _ =>
    {
        var source = new OpenFolderDialog { Title = "Выберите папку программы CrossPost на Python" };
        if (source.ShowDialog(this) != true) return;
        if (!File.Exists(Path.Combine(source.FolderName, "app", "tagger", "jtp.py")))
            throw new InvalidOperationException("В выбранной папке нет app/tagger/jtp.py.");
        var python = new OpenFileDialog { Title = "Выберите python.exe с установленным JTP", Filter = "Python|python.exe" };
        if (python.ShowDialog(this) != true) return;
        var data = new OpenFolderDialog { Title = "Выберите папку данных Python-версии с models/jtp_pilot2" };
        if (data.ShowDialog(this) != true) return;
        var model = Path.Combine(data.FolderName, "models", "jtp_pilot2");
        if (!File.Exists(Path.Combine(model, "tags.json")) || !File.Exists(Path.Combine(model, "JTP_PILOT2-e3-vit_so400m_patch14_siglip_384.safetensors")))
            throw new InvalidOperationException("Модель JTP ещё не установлена в выбранном профиле.");
        await _store.SaveDocumentAsync(TaggerSettingsKey, new TaggerSettings(python.FileName, source.FolderName, data.FolderName));
        StatusLabel.Text = "Теггер JTP подключён.";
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
