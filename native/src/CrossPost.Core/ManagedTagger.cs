using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace CrossPost.Core;

public static class ManagedTagger
{
    internal const string Weights = "JTP_PILOT2-e3-vit_so400m_patch14_siglip_384.safetensors";
    private const string Repository = "https://huggingface.co/RedRocket/JointTaggerProject/resolve/main/JTP_PILOT2/";
    internal sealed record Asset(string Name, long Length, string Sha256);
    internal static readonly Asset Model = new(Weights, 1796716928, "565cbd6d3f453940c12d73aa2496bab102caf9f1c9a2a85433533c768df03555");
    internal static readonly Asset Labels = new("tags.json", 194836, "d436a8d4e98c42906a65616cc6bc1a47e155bc3b79d22f48093178ce98980fb7");

    public static async Task<(TaggerSettings Settings, string Device)> InstallAsync(HttpClient http, string directory,
        bool allowCpu, IProgress<string>? progress, CancellationToken ct)
    {
        var settings = new TaggerSettings(Path.Combine(Path.GetFullPath(directory), "data"), allowCpu);
        Directory.CreateDirectory(settings.Folder);
        using var installLock = OpenInstallLock(directory);
        foreach (var asset in new[] { Labels, Model })
            await DownloadAsync(http, settings.Folder, asset, progress, ct).ConfigureAwait(false);
        progress?.Report("Проверяю запуск JTP на тестовом изображении…");
        var device = await Tagger.CheckAsync(settings, ct).ConfigureAwait(false);
        return (settings with { UseGpu = device == "GPU" }, device);
    }

    private static FileStream OpenInstallLock(string directory)
    {
        try { return new FileStream(Path.Combine(directory, "install.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException error) { throw new InvalidOperationException("Дождитесь завершения другой установки JTP.", error); }
    }

    internal static async Task<bool> MatchesAsync(Stream input, Asset asset, CancellationToken ct) =>
        input.Length == asset.Length && Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false))
            .Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> VerifiedAsync(string path, Asset asset, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var input = File.OpenRead(path);
        return await MatchesAsync(input, asset, ct).ConfigureAwait(false);
    }

    internal static async Task DownloadAsync(HttpClient http, string folder, Asset asset, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(folder, asset.Name);
        progress?.Report($"Проверяю {asset.Name}…");
        if (await VerifiedAsync(path, asset, ct).ConfigureAwait(false)) return;
        var part = path + ".part";
        if (await VerifiedAsync(part, asset, ct).ConfigureAwait(false))
        {
            File.Move(part, path, true);
            return;
        }
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have >= asset.Length) have = 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, Repository + asset.Name);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.OK) have = 0;
        else if (response.StatusCode != HttpStatusCode.PartialContent ||
                 response.Content.Headers.ContentRange is not { Unit: "bytes" } range ||
                 range.From != have || range.To != asset.Length - 1 || range.Length != asset.Length)
            throw new InvalidDataException("Сервер вернул неверный диапазон файла JTP.");
        if (response.Content.Headers.ContentLength is long length && length != asset.Length - have)
            throw new InvalidDataException("Размер файла JTP не совпал с ожидаемым.");
        await using (var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var output = new FileStream(part, have == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write,
                         FileShare.None, 65536, FileOptions.Asynchronous))
        {
            var buffer = new byte[1024 * 1024];
            var last = -1;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(90));
                var read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (output.Position + read > asset.Length) throw new InvalidDataException("Файл JTP слишком большой.");
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                var percent = (int)(100 * output.Position / asset.Length);
                if (percent != last) progress?.Report($"Загружаю {asset.Name} · {percent}%");
                last = percent;
            }
        }
        if (new FileInfo(part).Length != asset.Length)
            throw new InvalidDataException("Загрузка прервалась. Повторите установку JTP для продолжения.");
        if (!await VerifiedAsync(part, asset, ct).ConfigureAwait(false))
        {
            File.Delete(part);
            throw new InvalidDataException("Контрольная сумма JTP не совпала. Повторите установку.");
        }
        ct.ThrowIfCancellationRequested();
        File.Move(part, path, true);
    }
}
