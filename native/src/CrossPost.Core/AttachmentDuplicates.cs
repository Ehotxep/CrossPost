using System.Security.Cryptography;

namespace CrossPost.Core;

public static class AttachmentDuplicates
{
    public static async Task<string[]> NewFilesAsync(IEnumerable<string> existing, IEnumerable<string> selected, CancellationToken ct)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filesBySize = new Dictionary<long, List<FileFingerprint>>();
        foreach (var path in existing)
        {
            ct.ThrowIfCancellationRequested();
            if (paths.Add(path) && Bucket(path) is { } bucket) bucket.Add(new(path));
        }

        var accepted = new List<string>();
        foreach (var path in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (!paths.Add(path)) continue;
            var bucket = Bucket(path);
            var file = new FileFingerprint(path);
            if (bucket is not null)
            {
                if (await HasMatchAsync(file, bucket, ct)) continue;
                bucket.Add(file);
            }
            accepted.Add(path);
        }
        return accepted.ToArray();

        List<FileFingerprint>? Bucket(string path)
        {
            try
            {
                var length = new FileInfo(path).Length;
                // Larger inputs are left for the editor's existing size validation.
                if (length > PublishLimits.DiscordImage) return null;
                if (!filesBySize.TryGetValue(length, out var bucket)) filesBySize[length] = bucket = [];
                return bucket;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { return null; }
        }
    }

    private static async Task<bool> HasMatchAsync(FileFingerprint file, List<FileFingerprint> bucket, CancellationToken ct)
    {
        if (bucket.Count == 0 || await file.HashAsync(ct) is not { } digest) return false;
        foreach (var other in bucket)
            if (await other.HashAsync(ct) is { } candidate && digest.AsSpan().SequenceEqual(candidate)) return true;
        return false;
    }

    private sealed class FileFingerprint(string path)
    {
        private byte[]? _digest;
        private bool _attempted;

        public async Task<byte[]?> HashAsync(CancellationToken ct)
        {
            if (_attempted) return _digest;
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                if (stream.Length <= PublishLimits.DiscordImage) _digest = await SHA256.HashDataAsync(stream, ct);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            _attempted = true;
            return _digest;
        }
    }
}
