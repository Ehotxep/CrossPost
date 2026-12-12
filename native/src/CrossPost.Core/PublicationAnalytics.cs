namespace CrossPost.Core;

public record GrowthPoint(double Hours, double Fraction, int Samples);
public record PerformanceRow(LibraryPost Post, bool ByViews, long Score, double? Baseline, double? Index, double? Estimate,
    GrowthPoint[] Curve)
{
    public string Name => $"{Post.Published?.ToLocalTime():dd.MM.yyyy} · {PublishLimits.Name(Post.Platform)} · {Post.Target} · {Post.Title}";
    public string Metric => ByViews ? "Просмотры" : "Реакции";
}

public static class PublicationAnalytics
{
    private static readonly int[] Hours = [1, 3, 6, 12, 24, 48, 72, 120, 168];
    private static readonly double[] Default = [.15, .30, .42, .55, .68, .82, .89, .96, 1];

    private static double Median(IEnumerable<double> values)
    {
        var v = values.Order().ToArray();
        return (v[(v.Length - 1) / 2] + v[v.Length / 2]) / 2;
    }

    internal static double Fraction(GrowthPoint[] curve, double hours)
    {
        if (hours <= 1) return Math.Max(.02, curve[0].Fraction * hours);
        for (int i = 1; i < curve.Length; i++)
        {
            var a = curve[i - 1];
            var b = curve[i];
            if (hours <= b.Hours)
                return a.Fraction + (b.Fraction - a.Fraction) * Math.Log(hours / a.Hours) / Math.Log(b.Hours / a.Hours);
        }
        return 1;
    }

    public static PerformanceRow[] Build(LibraryData data, DateTimeOffset now)
    {
        var history = data.Metrics.Where(m => m.Observed <= now).ToLookup(m => m.PostId);
        var rows = new List<PerformanceRow>();
        foreach (var group in Library.Representatives(data).Where(p => p.Published <= now).GroupBy(p => (p.Platform, p.Target)))
        {
            var views = group.Count(p => Library.Latest(data, p.Id)?.Values.Views is not null) * 2 > group.Count();
            long? Score(MetricValues m) => views ? m.Views : m.Reactions;
            var points = Hours.Select(_ => new List<double>()).ToArray();
            var measured = group.Select(post => (Post: post, Last: Library.Latest(data, post.Id)))
                .Where(p => p.Last != null && Score(p.Last.Values) >= 0)
                .Select(p => (p.Post, Date: p.Post.Published!.Value, Score: Score(p.Last!.Values)!.Value, p.Last.Observed))
                .OrderBy(p => p.Date).ToArray();
            foreach (var p in measured.Where(p => p.Score > 0 && p.Observed >= p.Date.AddDays(6.5)))
                foreach (var sample in history[p.Post.Id])
                {
                    if (Score(sample.Values) is not long n || n < 0) continue;
                    var age = (sample.Observed!.Value - p.Date).TotalHours;
                    for (var i = 0; i < Hours.Length; i++)
                        if (age >= Hours[i] * .75 && age <= Hours[i] * 1.33) points[i].Add(Math.Min(1, (double)n / p.Score));
                }
            double running = 0;
            var curve = Hours.Select((hour, i) =>
            {
                running = Math.Max(running, points[i].Count >= 5 && hour != 168 ? Median(points[i]) : Default[i]);
                return new GrowthPoint(hour, Math.Round(running, 3), points[i].Count);
            }).ToArray();
            var mature = measured.Where(p => p.Date <= now.AddDays(-7)).ToArray();
            var recent = mature.Where(p => p.Date >= now.AddDays(-42)).ToArray();
            if (recent.Length < 3) recent = mature.TakeLast(15).ToArray();
            var left = 0;
            var right = 0;
            foreach (var p in measured)
            {
                while (left < measured.Length && measured[left].Date < p.Date.AddDays(-28)) left++;
                while (right < measured.Length && measured[right].Date <= p.Date.AddDays(28)) right++;
                double? baseline = null, estimate = null;
                if (now - p.Date < TimeSpan.FromDays(7))
                {
                    estimate = p.Score / Fraction(curve, Math.Max(.25, (now - p.Date).TotalHours));
                    if (recent.Length > 0) baseline = Median(recent.Select(t => (double)t.Score));
                }
                else if (right - left >= 3)
                    baseline = Median(measured[left..right].Select(t => (double)t.Score));
                var k = views ? 0 : 1;
                double? index = baseline + k > 0 && (!views || p.Score > 0) ? ((estimate ?? p.Score) + k) / (baseline + k) : null;
                rows.Add(new(p.Post, views, p.Score, baseline, index, estimate, curve));
            }
        }
        return rows.OrderByDescending(p => p.Post.Published).ToArray();
    }
}
