using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CrossPost.Core;

// Data also deserializes from existing jtp-tagger settings. Old executable paths are ignored.
public sealed record TaggerSettings(string Data, bool AllowCpu = true, bool UseGpu = true)
{
    [JsonIgnore]
    internal string Folder => Path.Combine(Data, "models", "jtp_pilot2");
}

public record TagScore(string Name, float Score);

public static class Tagger
{
    public static async Task<string> CheckAsync(TaggerSettings settings, CancellationToken ct)
    {
        var result = await PredictAsync(settings, [new float[3 * JtpGraph.Size * JtpGraph.Size]], ct);
        return result.Device;
    }

    public static async Task<string[]> SuggestAsync(TaggerSettings settings, string path, CancellationToken ct)
    {
        var result = await PredictAsync(settings, [await PrepareAsync(path, ct)], ct);
        return Ranked(result.Labels, result.Scores.Single());
    }

    public static async Task<TagScore[][]> ScoreFilesAsync(TaggerSettings settings, string[] paths, CancellationToken ct)
    {
        var inputs = new List<float[]>();
        foreach (var path in paths) inputs.Add(await PrepareAsync(path, ct));
        var output = await PredictAsync(settings, inputs.ToArray(), ct);
        return output.Scores.Select(scores => scores.Select((score, i) =>
                new TagScore(output.Labels[i].Replace(' ', '_').ToLowerInvariant(), score))
            .Where(t => t.Score >= .2f && t.Name.Length > 0)
            .OrderByDescending(t => t.Score).DistinctBy(t => t.Name).Take(40).ToArray()).ToArray();
    }

    public static async Task<string> SuggestHashtagsAsync(TaggerSettings settings, Draft draft, CancellationToken ct)
    {
        var tensors = new List<float[]>();
        foreach (var file in draft.Images) tensors.Add(await PrepareAsync(file, ct));
        var tags = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (tensors.Count > 0)
        {
            var output = await PredictAsync(settings, tensors.ToArray(), ct);
            for (var i = 0; i < output.Labels.Length; i++)
                tags[output.Labels[i].Replace(' ', '_')] = output.Scores.Max(row => row[i]);
        }
        return HashtagSuggestions.Build(draft, tags, HashtagSuggestions.Categories(settings.Data));
    }

    private static async Task<float[]> PrepareAsync(string path, CancellationToken ct)
    {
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
            return await Task.Run(() => JtpImage.Prepare(path, ct), ct);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    internal static string[] Ranked(string[] labels, float[] scores) =>
        BooruClient.Tags("", string.Join(" ", Enumerable.Range(0, scores.Length)
            .OrderByDescending(i => scores[i]).Take(40).Where(i => scores[i] >= 0.2 && labels[i].Length > 0)
            .Select(i => labels[i].Replace(' ', '_'))));

    internal static string[] ReadLabels(Stream stream)
    {
        using var json = JsonDocument.Parse(stream);
        var root = json.RootElement;
        return root.ValueKind == JsonValueKind.Object
            ? root.EnumerateObject().Select(p => p.Name).ToArray()
            : root.EnumerateArray().Select(p => p.GetString() ?? "").ToArray();
    }

    internal sealed record Prediction(string Device, string[] Labels, float[][] Scores);

    internal static Task<Prediction> PredictAsync(TaggerSettings settings, float[][] inputs, CancellationToken ct) =>
        Task.Run(async () =>
        {
            if (!Path.IsPathFullyQualified(settings.Data) || !File.Exists(Path.Combine(settings.Folder, ManagedTagger.Weights)) ||
                !File.Exists(Path.Combine(settings.Folder, ManagedTagger.Labels.Name)))
                throw new InvalidOperationException("Не найдены веса или словарь JTP. Установите модель или выберите папку данных.");
            using var words = File.OpenRead(Path.Combine(settings.Folder, ManagedTagger.Labels.Name));
            using var weights = File.OpenRead(Path.Combine(settings.Folder, ManagedTagger.Weights));
            if (!await ManagedTagger.MatchesAsync(words, ManagedTagger.Labels, ct) ||
                !await ManagedTagger.MatchesAsync(weights, ManagedTagger.Model, ct))
                throw new InvalidDataException("Веса или словарь не соответствуют JTP PILOT². Повторите установку.");
            words.Position = weights.Position = 0;
            var labels = ReadLabels(words);
            if (labels.Length != JtpGraph.Labels) throw new InvalidDataException("Неверный размер словаря JTP.");
            var graph = JtpGraph.Build(weights);
            ct.ThrowIfCancellationRequested();
            if (settings.UseGpu && OperatingSystem.IsWindows())
            {
                try { return new Prediction("GPU", labels, Run(graph, settings.Folder, inputs, true, ct)); }
                catch (Exception ex) when (ex is OnnxRuntimeException or EntryPointNotFoundException or DllNotFoundException)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!settings.AllowCpu)
                        throw new InvalidOperationException("Не удалось запустить JTP через DirectML. Проверьте драйвер или разрешите работу на процессоре.", ex);
                }
            }
            if (!settings.AllowCpu) throw new InvalidOperationException("Для работы JTP разрешите использование процессора.");
            return new Prediction("CPU", labels, Run(graph, settings.Folder, inputs, false, ct));
        }, ct);

    internal static float[][] Run(byte[] graph, string folder, float[][] inputs, bool gpu, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var options = new SessionOptions { ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, EnableMemoryPattern = !gpu };
        options.AddSessionConfigEntry("session.model_external_initializers_file_folder_path", folder);
        if (gpu) options.AppendExecutionProvider_DML(0);
        using var session = new InferenceSession(graph, options);
        using var run = new RunOptions();
        using var registration = ct.Register(() => run.Terminate = true);
        var results = new List<float[]>();
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            var tensor = new DenseTensor<float>(input, [1, 3, JtpGraph.Size, JtpGraph.Size]);
            var values = new[] { NamedOnnxValue.CreateFromTensor("image", tensor) };
            try
            {
                using var result = session.Run(values, session.OutputMetadata.Keys.ToArray(), run);
                var scores = result.Single().AsTensor<float>().ToArray();
                if (scores.Length != JtpGraph.Labels || scores.Any(x => !float.IsFinite(x) || x is < 0 or > 1))
                    throw new InvalidDataException("JTP вернул некорректные оценки.");
                results.Add(scores);
            }
            catch (OnnxRuntimeException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }
        return results.ToArray();
    }
}
