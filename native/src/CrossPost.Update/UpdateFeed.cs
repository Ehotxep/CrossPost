using System.Net;
using System.Text.Json;

namespace CrossPost.Update;
public record NativePatch(string From, Uri Archive, Uri Checksum, long Size, string Digest);
public record NativeRelease(string Version, string Tag, string Notes, Uri Archive, Uri Checksum, long Size,
    UpdateKind Kind = UpdateKind.Patch, NativePatch? Patch = null, string? Digest = null);
public record VerifiedDownload(string Path, string Sha256, string? PatchFrom);

public sealed class UpdateFeed(HttpClient http, string? publicKey = null)
{
    public const string Repository = "Ehotxep/CrossPost";
    public const string ReleasesUrl = "https://api.github.com/repos/" + Repository + "/releases?per_page=100";
    public static Uri Asset(string url, string tag, string name)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "github.com"
            || uri.Port != 443 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || uri.AbsolutePath != $"/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}")
            throw new InvalidOperationException("Ссылка обновления не принадлежит нативным выпускам CrossPost.");
        return uri;
    }
    private static string? Digest(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is { Length: 71 } && text.StartsWith("sha256:", StringComparison.Ordinal) ? text[7..] : null;
    }

    private static NativePatch? FindPatch(JsonElement[] assets, string tag, string current, string version, long fullSize)
    {
        var name = PatchManifest.Archive(current, version);
        var archive = assets.FirstOrDefault(a => a.GetProperty("name").GetString() == name);
        var checksum = assets.FirstOrDefault(a => a.GetProperty("name").GetString() == name + ".sha256");
        if (archive.ValueKind == JsonValueKind.Undefined || checksum.ValueKind == JsonValueKind.Undefined ||
            Digest(archive) is not { } digest || !archive.TryGetProperty("size", out var bytes) ||
            bytes.ValueKind != JsonValueKind.Number || !bytes.TryGetInt64(out var size) || size <= 0 || size >= fullSize) return null;
        try
        {
            return new(current, Asset(archive.GetProperty("browser_download_url").GetString()!, tag, name),
                Asset(checksum.GetProperty("browser_download_url").GetString()!, tag, name + ".sha256"), size, digest);
        }
        catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException) { return null; }
    }

    public static NativeRelease? Select(string json, string current, bool preview, UpdateKind maximum = UpdateKind.Major)
    {
        var installed = NativeVersion.Parse(current); using var document = JsonDocument.Parse(json);
        var choices = new List<NativeRelease>();
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || (!preview && release.GetProperty("prerelease").GetBoolean())) continue;
            var tag = release.GetProperty("tag_name").GetString() ?? "";
            if (!tag.StartsWith("native-v", StringComparison.Ordinal)) continue;
            var version = tag[8..];
            // Before the prototype numbering reset these were separate native builds.
            // They must not appear as upgrades for the new 0.0.x prototype series.
            if (version is "0.1.0" or "0.2.0-dev" or "0.3.0-dev" or "0.4.0-dev" or "0.5.0-dev" or "0.6.0-dev" or "0.7.0-dev") continue;
            NativeVersion parsed;
            try { parsed = NativeVersion.Parse(version); } catch (Exception e) when (e is FormatException or OverflowException) { continue; }
            if ((!preview && parsed.Pre.Length > 0) || parsed.CompareTo(installed) <= 0) continue;
            var kind = installed.UpgradeTo(parsed);
            if (kind > maximum) continue;
            var name = $"CrossPost-Native-Prototype-{version}-win-x64.zip";
            var assets = release.GetProperty("assets").EnumerateArray().ToArray();
            var archive = assets.FirstOrDefault(asset => asset.GetProperty("name").GetString() == name);
            var checksum = assets.FirstOrDefault(asset => asset.GetProperty("name").GetString() == name + ".sha256");
            if (archive.ValueKind == JsonValueKind.Undefined || checksum.ValueKind == JsonValueKind.Undefined) continue;
            var size = archive.GetProperty("size").GetInt64(); if (size is <= 0 or > UpdatePackage.MaxArchive) continue;
            choices.Add(new(version, tag, release.TryGetProperty("body", out var notes) ? notes.GetString() ?? "" : "",
                Asset(archive.GetProperty("browser_download_url").GetString()!, tag, name),
                Asset(checksum.GetProperty("browser_download_url").GetString()!, tag, name + ".sha256"), size, kind,
                kind == UpdateKind.Major ? null : FindPatch(assets, tag, current, version, size), Digest(archive)));
        }
        return choices.OrderByDescending(release => NativeVersion.Parse(release.Version)).FirstOrDefault();
    }
    public async Task<NativeRelease?> CheckAsync(string current, bool preview, CancellationToken ct, UpdateKind maximum = UpdateKind.Major)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesUrl);
        request.Headers.UserAgent.ParseAdd("CrossPost-Native/" + current); request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, ct); response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(ct); if (text.Length > 8 * 1024 * 1024) throw new InvalidOperationException("Слишком большой ответ обновлений.");
        return Select(text, current, preview, maximum);
    }
    private async Task<HttpResponseMessage> DownloadResponseAsync(Uri uri, CancellationToken ct)
    {
        for (var count = 0; count < 6; count++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri); request.Headers.UserAgent.ParseAdd("CrossPost-Native-Updater");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect or HttpStatusCode.SeeOther)
            {
                var next = response.Headers.Location; response.Dispose();
                if (next is null) throw new InvalidOperationException("Нет адреса скачивания.");
                uri = new Uri(uri, next);
                if (uri.Scheme != "https" || uri.Port != 443 || uri.UserInfo.Length > 0
                    || uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidOperationException("Недопустимое перенаправление обновления.");
                continue;
            }
            try { response.EnsureSuccessStatusCode(); return response; } catch { response.Dispose(); throw; }
        }
        throw new InvalidOperationException("Слишком много перенаправлений скачивания.");
    }
    private async Task<byte[]> ReadSmallAsync(Uri uri, CancellationToken ct)
    {
        using var response = await DownloadResponseAsync(uri, ct);
        using var input = await response.Content.ReadAsStreamAsync(ct);
        var bytes = new byte[1025];
        var count = await input.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
        if (count > 1024) throw new InvalidOperationException("Превышен размер контрольной суммы или подписи.");
        return bytes[..count];
    }

    public async Task<VerifiedDownload> DownloadBestAsync(NativeRelease release, string install, string folder,
        IProgress<double>? progress, Action? onFallback, CancellationToken ct)
    {
        if (release.Kind != UpdateKind.Major && release.Patch is { } patch)
        {
            try
            {
                var delta = release with { Archive = patch.Archive, Checksum = patch.Checksum, Size = patch.Size, Digest = patch.Digest };
                return await FetchAsync(delta, folder, progress, ct, install);
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is IOException or InvalidDataException
                or UnauthorizedAccessException or InvalidOperationException or HttpRequestException or JsonException
                or OperationCanceledException or FormatException or OverflowException)
            {
                ct.ThrowIfCancellationRequested();
                onFallback?.Invoke();
            }
        }
        return await DownloadAsync(release, folder, progress, ct);
    }

    public Task<VerifiedDownload> DownloadAsync(NativeRelease release, string folder, IProgress<double>? progress, CancellationToken ct)
        => FetchAsync(release, folder, progress, ct, null);

    private async Task<VerifiedDownload> FetchAsync(NativeRelease release, string folder, IProgress<double>? progress,
        CancellationToken ct, string? install)
    {
        Directory.CreateDirectory(folder); var path = Path.Combine(folder, "package.zip");
        try
        {
            var checksum = await ReadSmallAsync(release.Checksum, ct);
            var sum = System.Text.Encoding.UTF8.GetString(checksum).Trim().TrimStart('\uFEFF');
            if (publicKey is not null)
            {
                var signature = await ReadSmallAsync(new Uri(release.Archive.AbsoluteUri + ".sig"), ct);
                UpdatePackage.VerifySignature(publicKey, sum, signature);
            }
            if (release.Digest is { } digest && !digest.Equals(sum, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SHA-256 расходится с данными GitHub.");
            using var response = await DownloadResponseAsync(release.Archive, ct);
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920]; long count = 0; int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    count += read; if (count > release.Size || count > UpdatePackage.MaxArchive) throw new InvalidOperationException("Размер скачивания превышен.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct); progress?.Report(100d * count / release.Size);
                }
                if (count != release.Size) throw new InvalidOperationException("Пакет скачан не полностью.");
            }
            if (install is null)
                await Task.Run(() => UpdatePackage.VerifyAsync(path, sum, release.Version, ct: ct), ct);
            else
                await Task.Run(() => UpdatePackage.VerifyPatchAsync(path, sum, release.Version, release.Patch!.From, install, ct: ct), ct);
            return new(path, sum, install is null ? null : release.Patch!.From);
        }
        catch { if (File.Exists(path)) File.Delete(path); throw; }
    }
}
