using System.IO;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;
using Microsoft.Win32;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private void RefreshReplacePublishedButton()
    {
        var canReplace = Workflow.CanReplaceMedia(_selected);
        ReplacePublishedButton.Visibility = canReplace ? Visibility.Visible : Visibility.Collapsed;
        ReplacePublishedButton.IsEnabled = canReplace && !_busy;
        var pending = _selected?.PendingMediaPath is not null;
        ConfirmUnchangedMediaButton.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        ConfirmUnchangedMediaButton.IsEnabled = pending && !_busy;
    }

    private async void ConfirmUnchangedMedia(object sender, RoutedEventArgs e) => await RunOperation(async _ =>
    {
        if (_selected is not { PendingMediaPath: not null } post) return;
        if (MessageBox.Show(this, "Вы открыли исходное сообщение и убедились, что вложение осталось прежним?",
                "Проверка вложения", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await new Workflow(_store).ConfirmMediaUnchangedAsync(post);
        await LoadHistoryAsync();
        StatusLabel.Text = "Вложение сверено. Замена снова доступна.";
    });

    private async void ReplacePublishedMedia(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (_selected is not { } post || !Workflow.CanReplaceMedia(post)) return;
        var paths = post.Draft.Images;
        var index = 0;
        if (paths.Length > 1)
        {
            var list = new ListBox { ItemsSource = paths.Select((path, order) => $"{order + 1}. {Path.GetFileName(path)}").ToArray(),
                SelectedIndex = 0, Margin = new Thickness(12) };
            var picker = new Window { Owner = this, Title = "Какое вложение заменить?", Width = 380, Height = 310,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new DockPanel();
            var next = new Button { Content = "Выбрать файл…", IsDefault = true, Margin = new Thickness(12) };
            next.Click += (_, _) => picker.DialogResult = true;
            DockPanel.SetDock(next, Dock.Bottom);
            panel.Children.Add(next); panel.Children.Add(list); picker.Content = panel;
            if (picker.ShowDialog() != true || list.SelectedIndex < 0) return;
            index = list.SelectedIndex;
        }
        var file = new OpenFileDialog { Title = "Новый файл для опубликованного сообщения", Filter = EditorMediaFilter };
        if (file.ShowDialog(this) != true) return;
        ValidateImages(new Draft(ImagePath: file.FileName));
        if (!post.Demo && MessageBox.Show(this, $"Заменить вложение {index + 1} в сообщении {PublishLimits.Name(post.Platform)}?",
                "Заменить вложение", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var client = Client(post.Demo, post.Platform, post.Delivery.ChatId, destinationId: post.Options?.DestinationId ?? "");
        var result = await new Workflow(_store).ReplaceMediaAsync(client, post, index, file.FileName, ct);
        await LoadHistoryAsync();
        StatusLabel.Text = result.Confirmed ? "Вложение заменено." : result.Error;
    });
}
