using System.Text.Json;
using System.Globalization;

namespace CrossPost.Core;

public sealed record TaggerSettings(string Python, string Source, string Data, bool Isolated = false);

public static class Tagger
{
    private const string Script = """
        import json, os, sys
        os.environ['CROSSPOST_DATA'] = sys.argv[1]
        from app.tagger.jtp import predict
        print('CROSSPOST_TAGS=' + json.dumps(predict(sys.argv[2], min_prob=float(sys.argv[3]), top=40)))
        """;

    public static Task<string[]> SuggestAsync(TaggerSettings settings, string path, CancellationToken ct) => SuggestAsync(settings, path, 0.2, ct);

    internal static async Task<string[]> SuggestAsync(TaggerSettings settings, string path, double threshold, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "crosspost-tagger-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (Draft.IsVideo(path))
            {
                Directory.CreateDirectory(folder);
                var frame = Path.Combine(folder, "frame.png");
                await LocalMediaTool.RunAsync("ffmpeg", ["-hide_banner", "-loglevel", "error", "-nostdin", "-protocol_whitelist", "file", "-i", path,
                    "-map", "0:v:0", "-frames:v", "1", "-update", "1", frame], ct);
                path = frame;
            }
            var probability = threshold.ToString(CultureInfo.InvariantCulture);
            string[] arguments = settings.Isolated
                ? ["-I", "-c", "import sys; sys.path.insert(0, sys.argv.pop(1))\n" + Script, settings.Source, settings.Data, path, probability]
                : ["-c", Script, settings.Data, path, probability];
            var output = await LocalMediaTool.RunAsync(settings.Python, arguments, ct, settings.Source);
            return Parse(output);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    public static string[] Parse(string output)
    {
        const string prefix = "CROSSPOST_TAGS=";
        var line = output.Split('\n').LastOrDefault(item => item.StartsWith(prefix, StringComparison.Ordinal));
        if (line is null) throw new InvalidOperationException("Теггер не вернул список тегов.");
        try
        {
            using var json = JsonDocument.Parse(line[prefix.Length..]);
            return BooruClient.Tags("", string.Join(" ", json.RootElement.EnumerateArray().Select(item =>
                (item[0].GetString() ?? "").Replace(' ', '_'))));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or IndexOutOfRangeException)
        { throw new InvalidOperationException("Теггер вернул некорректные теги."); }
    }
}
