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

    public static async Task CheckAsync(TaggerSettings settings, CancellationToken ct)
    {
        if (!File.Exists(Path.Combine(settings.Source, "app", "tagger", "jtp.py")))
            throw new InvalidOperationException("Проверьте папку исходников JTP.");
        var model = Path.Combine(settings.Data, "models", "jtp_pilot2");
        if (!File.Exists(Path.Combine(model, "tags.json")) ||
            !File.Exists(Path.Combine(model, "JTP_PILOT2-e3-vit_so400m_patch14_siglip_384.safetensors")))
            throw new InvalidOperationException("Отсутствуют веса или словарь JTP. Проверьте профиль или установите модель.");
        const string probe = """
            import importlib.util, sys
            sys.exit(0 if all(importlib.util.find_spec(name) for name in ('torch','torchvision','timm','safetensors','PIL')) else 1)
            """;
        await LocalMediaTool.CheckAsync(settings.Python, settings.Isolated ? ["-I", "-c", probe] : ["-c", probe],
            "Проверьте Python и зависимости JTP (PyTorch, torchvision, timm, safetensors, Pillow).", ct);
    }

    public static Task<string[]> SuggestAsync(TaggerSettings settings, string path, CancellationToken ct) => SuggestAsync(settings, path, 0.2, ct);

    internal static async Task<string[]> SuggestAsync(TaggerSettings settings, string path, double threshold, CancellationToken ct)
    {
        await CheckAsync(settings, ct);
        var folder = Path.Combine(Path.GetTempPath(), "crosspost-tagger-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (Draft.IsVideo(path))
            {
                await LocalMediaTool.CheckAsync("ffmpeg", ["-version"], "Для тегов видео нужен FFmpeg в PATH.", ct);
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
