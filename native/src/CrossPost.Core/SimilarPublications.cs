using System.Numerics;

namespace CrossPost.Core;

public sealed record SimilarPublication(Publication Publication, int Distance);

public sealed record SimilarPublications(int DraftImages, int HistoryImages, IReadOnlyList<SimilarPublication> Matches)
{
    public static SimilarPublications Find(Draft draft, IReadOnlyList<Publication> history,
        Func<string, ulong?> readHash, CancellationToken cancellationToken)
    {
        var hashes = new Dictionary<string, ulong?>(StringComparer.OrdinalIgnoreCase);
        ulong? Hash(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!hashes.TryGetValue(path, out var hash)) hashes[path] = hash = readHash(path);
            return hash;
        }

        var source = draft.Images.Select(Hash).OfType<ulong>().ToArray();
        if (source.Length == 0) return new(0, 0, []);
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matches = new List<SimilarPublication>();
        foreach (var post in history)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (post.Demo || post.Delivery.State == DeliveryState.Refused) continue;
            var distance = 65;
            foreach (var path in post.Draft.Images)
            {
                if (Hash(path) is not { } hash) continue;
                checkedPaths.Add(path);
                distance = Math.Min(distance, source.Min(original => BitOperations.PopCount(original ^ hash)));
            }
            if (distance <= 6) matches.Add(new(post, distance));
        }
        return new(source.Length, checkedPaths.Count, matches.OrderBy(row => row.Distance)
            .ThenByDescending(row => row.Publication.Created).ToArray());
    }
}
