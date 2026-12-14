using System.IO.Compression;
using System.Text.Json;
using CrossPost.Update;

public static class PatchBuilder
{
    public static async Task CreateAsync(string source, PackageManifest before, string target, PackageManifest after, string output)
    {
        if (NativeVersion.Parse(before.Version).UpgradeTo(NativeVersion.Parse(after.Version)) == UpdateKind.Major)
            throw new InvalidOperationException("Major upgrades require a full package.");
        var files = before.Files.ToDictionary(f => f.Path);
        using var input = ZipFile.OpenRead(target);
        using var zip = ZipFile.Open(output, ZipArchiveMode.Create);
        int[]? offsets = null;
        foreach (var file in after.Files)
        {
            var old = files.GetValueOrDefault(file.Path);
            if (old == file) continue;
            using var data = input.GetEntry(file.Path)!.Open();
            using var dest = zip.CreateEntry(file.Path, CompressionLevel.Fastest).Open();
            if (file.Path == PatchManifest.Updater && old is { Length: <= 128 * 1024 * 1024 } && file.Length <= 128 * 1024 * 1024)
            {
                var original = await File.ReadAllBytesAsync(Path.Combine(source, file.Path));
                var bytes = new byte[file.Length];
                await data.ReadExactlyAsync(bytes);
                offsets = WriteBlocks(original, bytes, dest);
            }
            else await data.CopyToAsync(dest);
        }
        using (var entry = zip.CreateEntry(UpdatePackage.ManifestName).Open())
            await JsonSerializer.SerializeAsync(entry, after);
        using (var entry = zip.CreateEntry(PatchManifest.Name).Open())
            await JsonSerializer.SerializeAsync(entry, new PatchManifest(1, before.Version, offsets));
    }

    private static int[] WriteBlocks(byte[] original, byte[] bytes, Stream dest)
    {
        const int block = PatchManifest.BlockSize, radius = 1024 * 1024;
        var offsets = new int[(bytes.Length + block - 1) / block];
        var shift = 0;
        for (var i = 0; i < bytes.Length; i += block)
        {
            var chunk = bytes.AsSpan(i, Math.Min(block, bytes.Length - i));
            var offset = i + shift;
            if (offset > original.Length - chunk.Length || !original.AsSpan(offset, chunk.Length).SequenceEqual(chunk))
            {
                var start = Math.Clamp(i - radius, 0, original.Length);
                var end = Math.Min(original.Length, i + radius + chunk.Length);
                offset = original.AsSpan(start, end - start).IndexOf(chunk);
                if (offset < 0) dest.Write(chunk);
                else { offset += start; shift = offset - i; }
            }
            offsets[i / block] = offset;
        }
        return offsets;
    }
}
