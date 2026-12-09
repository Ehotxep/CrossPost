using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private async void FindSimilarPublications(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var draft = CurrentDraft;
        if (draft.Images.Length == 0) throw new InvalidOperationException("Добавьте изображения для поиска похожих публикаций.");
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Сравниваю изображения с историей…";
        var history = await _store.HistoryAsync();
        var result = await Task.Run(() => SimilarPublications.Find(draft, history, ReadImageHash, ct), ct);
        ct.ThrowIfCancellationRequested();
        var summary = $"Файлов черновика проверено: {result.DraftImages} из {draft.Images.Length}. Файлов истории: {result.HistoryImages}.";
        if (result.Matches.Count == 0)
        {
            StatusLabel.Text = summary + (result.HistoryImages > 0 ? " Похожих публикаций среди проверенных файлов нет." : "");
            return;
        }

        var rows = result.Matches.Take(15).Select(match =>
        {
            var row = new HistoryRow(match.Publication);
            return $"{row.CreatedText} · {row.Mode} · {row.Status}\n{row.Title}";
        });
        MessageBox.Show(this, summary + $"\nПохожих записей: {result.Matches.Count}.\n\n" + string.Join("\n\n", rows),
            "Похожие публикации", MessageBoxButton.OK, MessageBoxImage.Information);
        StatusLabel.Text = $"Найдено похожих записей: {result.Matches.Count}.";
    });

    private static ulong? ReadImageHash(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 64;
            bitmap.DecodePixelHeight = 64;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            var gray = new FormatConvertedBitmap(bitmap, PixelFormats.Gray8, null, 0);
            var width = gray.PixelWidth;
            var height = gray.PixelHeight;
            if (width < 2 || height < 2) return null;
            var pixels = new byte[checked(width * height)];
            gray.CopyPixels(pixels, width, 0);
            ulong hash = 0;
            for (var y = 0; y < 8; y++)
            for (var x = 0; x < 8; x++)
            {
                var row = ((2 * y + 1) * height / 16) * width;
                var left = row + (2 * x + 1) * width / 18;
                var right = row + (2 * x + 3) * width / 18;
                hash = (hash << 1) | (pixels[left] > pixels[right] ? 1UL : 0UL);
            }
            return hash;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException or FileFormatException)
        { return null; }
    }
}
