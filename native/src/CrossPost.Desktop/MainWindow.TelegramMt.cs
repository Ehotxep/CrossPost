using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;
using Microsoft.Win32;

namespace CrossPost.Desktop;

internal static class MtProfile
{
    internal static string Folder => Path.Combine(App.DataFolder, "telegram-sessions");
    internal static TelegramMtSettings? Read()
    {
        var json = SecretVault.Load("mtproto");
        return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<TelegramMtSettings>(json);
    }

    internal static TelegramMt? Bot() => Read() is { } settings && (settings.Originals || settings.Posts) ? new(settings, Folder) : null;
}

public partial class MainWindow
{
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "CrossPost.Native";

    private void LoadExtraSettings()
    {
        TelegramMtSettings? mt = null;
        var unavailable = false;
        try { mt = MtProfile.Read(); }
        catch (Exception ex) when (ex is JsonException or CryptographicException or IOException or UnauthorizedAccessException)
        { unavailable = true; }
        MtId.Text = mt?.ApiId.ToString() ?? "";
        MtHash.Password = mt?.ApiHash ?? "";
        MtOriginals.IsChecked = mt?.Originals == true;
        MtPosts.IsChecked = mt?.Posts == true;
        MtStatus.Text = unavailable ? "Не удалось прочитать защищённые настройки MTProto." : mt is null ? "MTProto выключен." : mt.UserId > 0 ? "Вход для статистики сохранён." : "Для статистики нужен вход.";
        LaunchAtLogin.IsEnabled = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CROSSPOST_NATIVE_DATA"));
        if (!LaunchAtLogin.IsEnabled) return;
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(StartupKey);
            LaunchAtLogin.IsChecked = run?.GetValue(StartupName) as string == $"\"{Environment.ProcessPath}\"";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        { LaunchAtLogin.IsEnabled = false; }
    }

    private async void SetLaunchAtLogin(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        if (!LaunchAtLogin.IsEnabled) return Task.CompletedTask;
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(StartupKey);
            if (LaunchAtLogin.IsChecked == true) run.SetValue(StartupName, $"\"{Environment.ProcessPath}\"");
            else run.DeleteValue(StartupName, false);
        }
        catch { LaunchAtLogin.IsChecked = LaunchAtLogin.IsChecked != true; throw; }
        return Task.CompletedTask;
    });

    private async void SaveMt(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        var old = MtProfile.Read();
        var hash = MtHash.Password.Trim();
        if (!int.TryParse(MtId.Text, out var id) || id <= 0 || hash.Length != 32 || !hash.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Проверьте API ID и API hash Telegram.");
        var current = old is not null && old.ApiId == id && old.ApiHash == hash ? old :
            new TelegramMtSettings(id, hash, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Guid.NewGuid().ToString("N"), false);
        SecretVault.Save(JsonSerializer.Serialize(current with { Originals = MtOriginals.IsChecked == true, Posts = MtPosts.IsChecked == true }), "mtproto");
        LoadExtraSettings();
        StatusLabel.Text = "Настройки MTProto сохранены.";
        return Task.CompletedTask;
    });

    private async void PreloadMt(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var files = CurrentDraft.Images.Where(Draft.IsPng).ToArray();
        if (files.Length is < 1 or > 10) throw new InvalidOperationException("Выберите от 1 до 10 PNG в редакторе.");
        if (MtProfile.Read() is not { Originals: true } saved) throw new InvalidOperationException("Сохраните настройки досылки через MTProto.");
        var mt = new TelegramMt(saved, MtProfile.Folder);
        if (App.SmokeTest || !SiteProfiles("telegram").Any(p => p.Enabled && !p.Options.Demo)) throw new InvalidOperationException("Сначала сохраните подключение Telegram.");
        var token = SecretVault.Load();
        var bot = TelegramClient.BotId(token);
        if (MessageBox.Show(this, $"Загрузить PNG из черновика в Telegram через бота {bot}? Файлов — {files.Length}. Сообщений в чате не будет.",
            "Предзагрузка PNG", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        MainContent.IsEnabled = false;
        StatusLabel.Text = "Предзагрузка PNG в Telegram…";
        try { await mt.PreloadAsync(token, files, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new InvalidOperationException("Предзагрузка не завершена. Проверьте подключение Telegram."); }
        StatusLabel.Text = "PNG загружены. Используйте эти файлы в течение 30 минут. Пост не отправлялся.";
    });

    private async void DisableMt(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        SecretVault.Save("", "mtproto");
        LoadExtraSettings();
        StatusLabel.Text = "Ключ локальных сеансов удалён. Завершить сеанс на сервере можно в Telegram → Устройства.";
        return Task.CompletedTask;
    });

    private string? MtPrompt(string key)
    {
        var label = key switch
        {
            "phone_number" => "Номер телефона с кодом страны",
            "password" => "Пароль двухэтапной проверки",
            "email_verification_code" => "Код из электронной почты",
            _ => "Код входа из Telegram"
        };
        var dialog = new Window { Owner = this, Title = "Telegram", Width = 390, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var value = new PasswordBox();
        var ok = new Button { IsDefault = true, Content = "Продолжить" };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Content = new StackPanel { Margin = new Thickness(16), Children = { new TextBlock { Text = label }, value, ok } };
        dialog.Loaded += (_, _) => value.Focus();
        return dialog.ShowDialog() == true && value.Password.Length > 0 ? value.Password : null;
    }

    private async void SignInMt(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        var settings = MtProfile.Read() ?? throw new InvalidOperationException("Сначала сохраните параметры MTProto.");
        MainContent.IsEnabled = false;
        try
        {
            var mt = new TelegramMt(settings, MtProfile.Folder);
            var id = await Task.Run(() => mt.SignInAsync(key => Dispatcher.Invoke(() => ct.IsCancellationRequested ? null : MtPrompt(key)), ct), ct);
            ct.ThrowIfCancellationRequested();
            SecretVault.Save(JsonSerializer.Serialize(settings with { UserId = id }), "mtproto");
            LoadExtraSettings();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new InvalidOperationException("Вход Telegram не подтверждён. Проверьте API ID, номер и код входа."); }
    });

    private async void RefreshTelegramMetrics(object sender, RoutedEventArgs e) => await RunOperation(async ct =>
    {
        if (MtProfile.Read() is not { UserId: > 0 } settings)
            throw new InvalidOperationException("Войдите для статистики в Настройки → Telegram → MTProto.");
        MainContent.IsEnabled = false;
        var posts = Library.Representatives(await _store.LibraryAsync()).Where(p => p.Platform == "telegram").ToArray();
        if (posts.Length == 0) { StatusLabel.Text = "Нет публикаций Telegram для замера."; return; }
        StatusLabel.Text = "Получаю замеры каналов Telegram…";
        Dictionary<Guid, MetricValues> samples;
        try { samples = await new TelegramMt(settings, MtProfile.Folder).MeasureAsync(posts, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new InvalidOperationException("Не удалось получить замеры Telegram. Проверьте вход и доступ к каналам."); }
        await _store.SaveTelegramMetricsAsync(samples, DateTimeOffset.UtcNow, ct);
        await LoadLibraryAsync();
        StatusLabel.Text = $"Telegram · получено замеров {samples.Count} из {posts.Length}.";
    });
}
