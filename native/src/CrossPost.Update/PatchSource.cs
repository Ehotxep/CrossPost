using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace CrossPost.Update;

// The self-contained updater is large and often shifts by just a few bytes.
// Each offset copies a block from the installed updater, -1 consumes literal bytes.
public record PatchManifest(int Format, string From, int[]? UpdaterOffsets)
{
    public const int BlockSize = 16384;
    public const string Name = "native-patch.json";
    public const string Updater = "CrossPost.Updater.exe";
    public static string Archive(string from, string to) => $"CrossPost-Native-Patch-{from}-to-{to}-win-x64.zip";
}

internal sealed class PatchSource(string install, Dictionary<string, PackageFile> files, int[]? offsets)
{
    public const string Name = PatchManifest.Name;

    public static async Task<PatchSource> OpenAsync(Dictionary<string, ZipArchiveEntry> entries, string from,
        string version, string install, CancellationToken ct)
    {
        if (NativeVersion.Parse(from).UpgradeTo(NativeVersion.Parse(version)) == UpdateKind.Major ||
            !entries.Remove(Name, out var entry) || entry.Length > 1024 * 1024)
            throw new InvalidOperationException("Неподходящий формат патча.");
        using var input = entry.Open();
        var patch = await JsonSerializer.DeserializeAsync<PatchManifest>(input, cancellationToken: ct);
        if (patch is not { Format: 1 } || patch.From != from)
            throw new InvalidOperationException("Патч предназначен для другой версии.");
        using var source = OpenFile(install, UpdatePackage.ManifestName);
        if (source.Length > 1024 * 1024) throw new InvalidOperationException("Слишком большой манифест установки.");
        var local = await JsonSerializer.DeserializeAsync<PackageManifest>(source, cancellationToken: ct);
        if (local is not { Product: "CrossPost.Native", Rid: "win-x64", Files.Length: <= 2999 } || local.Version != from)
            throw new InvalidOperationException("Версия установки не совпадает с базой патча.");
        var files = new Dictionary<string, PackageFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in local.Files)
            if (file?.Path is null || !UpdatePackage.SafePath(file.Path) || !files.TryAdd(file.Path, file))
                throw new InvalidOperationException("Повреждён манифест установки.");
        return new(install, files, patch.UpdaterOffsets);
    }

    private static FileStream OpenFile(string root, string name)
    {
        var path = root;
        foreach (var part in name.Split('/'))
        {
            path = Path.Combine(path, part);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Файлы по ссылкам нельзя использовать для патча.");
        }
        return File.OpenRead(path);
    }

    public bool UsesBlocks(PackageFile file) => offsets is not null && file.Path == PatchManifest.Updater;

    public async Task RestoreAsync(PackageFile file, ZipArchiveEntry? entry, string? target, CancellationToken ct)
    {
        if (!files.TryGetValue(file.Path, out var old) || old.Length is < 0 or > UpdatePackage.MaxExpanded)
            throw new InvalidOperationException("Нет исходного файла для патча: " + file.Path);
        using var source = OpenFile(install, file.Path);
        if (source.Length != old.Length || !Matches(await SHA256.HashDataAsync(source, ct), old))
            throw new InvalidOperationException("Изменён исходный файл: " + file.Path);
        if (!UsesBlocks(file))
        {
            if (old.Length != file.Length || !string.Equals(old.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Патч не содержит изменения файла: " + file.Path);
            // Reuse immutable binaries across the transaction's new and rollback directories.
            if (target is not null && !(OperatingSystem.IsWindows() && CreateHardLinkW(target, source.Name, IntPtr.Zero)))
            {
                source.Position = 0;
                await using var copy = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                await source.CopyToAsync(copy, ct);
            }
            return;
        }
        const int block = PatchManifest.BlockSize;
        if (entry is null || entry.Length > file.Length || offsets!.Length != (file.Length + block - 1) / block)
            throw new InvalidOperationException("Неверное число блоков патча.");
        using var literal = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = target is null ? null : new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        var buffer = new byte[block];
        long remaining = file.Length;
        foreach (var offset in offsets)
        {
            ct.ThrowIfCancellationRequested();
            var length = (int)Math.Min(block, remaining);
            if (offset < -1 || offset >= 0 && offset > old.Length - length)
                throw new InvalidOperationException("Блок выходит за границы исходного файла.");
            if (offset >= 0) source.Position = offset;
            Stream part = offset < 0 ? literal : source;
            await part.ReadExactlyAsync(buffer.AsMemory(0, length), ct);
            hash.AppendData(buffer, 0, length);
            if (output is not null) await output.WriteAsync(buffer.AsMemory(0, length), ct);
            remaining -= length;
        }
        if (literal.ReadByte() != -1 || !Matches(hash.GetHashAndReset(), file))
            throw new InvalidOperationException("Не удалось восстановить обновлятор.");
    }

    private static bool Matches(byte[] hash, PackageFile file) =>
        Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr securityAttributes);
}
