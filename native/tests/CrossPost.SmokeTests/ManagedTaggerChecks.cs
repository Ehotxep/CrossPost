using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using CrossPost.Core;
using Google.Protobuf;
using Onnx;
using SkiaSharp;

internal static class ManagedTaggerChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        await run("JTP resumes only matching ranges and never replaces a model with invalid bytes", async () =>
        {
            var root = Directory.CreateTempSubdirectory("crosspost-jtp-download-");
            try
            {
                var bytes = "complete"u8.ToArray();
                var asset = new ManagedTagger.Asset("model", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
                var path = Path.Combine(root.FullName, asset.Name);
                await File.WriteAllTextAsync(path, "previous");
                await File.WriteAllTextAsync(path + ".part", "com");
                var handler = new ScriptedHandler(
                    (r, _) => Partial(r, 2), (r, _) => Partial(r, 3),
                    (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("bad-data") }));
                Task<HttpResponseMessage> Partial(HttpRequestMessage request, long from)
                {
                    Check(request.Headers.Range?.Ranges.Single().From == 3 && request.RequestUri?.Host == "huggingface.co", "Bad resume request");
                    var content = new ByteArrayContent(bytes[3..]);
                    content.Headers.ContentRange = new ContentRangeHeaderValue(from, 7, 8);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
                }
                using var http = new HttpClient(handler);
                Task Download() => ManagedTagger.DownloadAsync(http, root.FullName, asset, null, CancellationToken.None);
                try { await Download(); throw new Exception("Invalid range accepted"); } catch (InvalidDataException) { }
                Check(File.ReadAllText(path) == "previous" && File.ReadAllText(path + ".part") == "com", "Invalid resume modified files");
                await Download();
                await Download();
                Check(handler.Calls == 2 && File.ReadAllText(path) == "complete" && !File.Exists(path + ".part"), "Verified model not reused");
                File.WriteAllText(path, "previous");
                try { await Download(); throw new Exception("Invalid digest accepted"); } catch (InvalidDataException) { }
                Check(File.ReadAllText(path) == "previous" && !File.Exists(path + ".part"), "Bad hash overwrote model");
                File.WriteAllBytes(path + ".part", bytes);
                await Download();
                Check(File.ReadAllText(path) == "complete" && handler.Calls == 3, "Completed partial file was downloaded again");
            }
            finally { root.Delete(true); }
        });
        await run("JTP reads legacy settings and preserves dictionary order and top 40", () =>
        {
            var settings = JsonSerializer.Deserialize<TaggerSettings>("""{"Python":"old","Source":"unused","Data":"existing","Isolated":true}""")!;
            Check(settings.Data == "existing" && settings.AllowCpu && settings.UseGpu && !JsonSerializer.Serialize(settings).Contains("Python"),
                "Legacy settings lost or executable retained");
            using var stream = new MemoryStream("""{"z":2,"a":0}"""u8.ToArray());
            Check(Tagger.ReadLabels(stream).SequenceEqual(["z", "a"]), "Label indexes changed");
            var ranked = Tagger.Ranked(Enumerable.Range(0, 50).Select(x => $"tag {x}").ToArray(), Enumerable.Range(0, 50).Select(x => x / 50f).ToArray());
            Check(ranked.Length == 40 && ranked[0] == "tag_49" && ranked[^1] == "tag_10", "Wrong tag order or threshold");
            using var broken = new MemoryStream(BitConverter.GetBytes(long.MaxValue));
            try { JtpGraph.Build(broken); throw new Exception("Damaged header accepted"); } catch (InvalidDataException) { }
            return Task.CompletedTask;
        });
        await run("JTP orientation, centered padding and transparency", () =>
        {
            var tensor = JtpImage.Prepare([255, 0, 0, 255, 0, 0, 255, 0], 2, 1, SKEncodedOrigin.RightTop, CancellationToken.None);
            Check(tensor.Length == 3 * 384 * 384 && tensor[0] == 0 && tensor[192] == 1 && tensor[384 * 384 + 192] == -1 &&
                tensor[383 * 384 + 192] == 0, "EXIF orientation or alpha changed");
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(path, Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAGmVYSWZNTQAqAAAACAABARIAAwAAAAEABgAAAAAAANZnS2kAAAARSURBVHicY/jPwPCfgeE/AwAO+gL+4uqVTAAAAABJRU5ErkJggg=="));
                Check(JtpImage.Prepare(path, CancellationToken.None).SequenceEqual(tensor), "PNG eXIf orientation ignored");
            }
            finally { File.Delete(path); }
            return Task.CompletedTask;
        });
        await run("JTP runtime opens external tensor offsets in a local directory", () =>
        {
            var folder = Directory.CreateTempSubdirectory("тест JTP ");
            try
            {
                var bytes = new byte[16 + 4 * JtpGraph.Labels];
                BitConverter.GetBytes(0.75f).CopyTo(bytes, 16);
                File.WriteAllBytes(Path.Combine(folder.FullName, ManagedTagger.Weights), bytes);
                var data = new TensorProto
                {
                    Name = "test", DataType = 1, Dims = { 1, JtpGraph.Labels }, DataLocation = TensorProto.Types.DataLocation.External,
                    ExternalData =
                    {
                        new StringStringEntryProto { Key = "location", Value = ManagedTagger.Weights },
                        new StringStringEntryProto { Key = "offset", Value = "16" },
                        new StringStringEntryProto { Key = "length", Value = (4 * JtpGraph.Labels).ToString() }
                    }
                };
                var graph = new GraphProto { Name = "test", Initializer = { data } };
                graph.Input.Add(JtpGraph.Value("image", 1, 3, 384, 384));
                graph.Node.Add(new NodeProto { OpType = "Identity", Input = { "test" }, Output = { "result" } });
                graph.Output.Add(JtpGraph.Value("result", 1, JtpGraph.Labels));
                var model = new ModelProto { IrVersion = 9, Graph = graph, OpsetImport = { new OperatorSetIdProto { Version = 20 } } };
                var scores = Tagger.Run(model.ToByteArray(), folder.FullName, [new float[3 * 384 * 384]], false, CancellationToken.None);
                Check(scores.Single()[0] == 0.75f, "Incorrect external tensor offset");
            }
            finally { folder.Delete(true); }
            return Task.CompletedTask;
        });
    }

    public static async Task InstallAsync(string directory)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var result = await ManagedTagger.InstallAsync(http, directory, true, new ConsoleProgress(), CancellationToken.None);
        Console.WriteLine($"PASS installed and ran JTP PILOT² on {result.Device}");
    }

    private sealed class ConsoleProgress : IProgress<string>
    {
        public void Report(string value) => Console.WriteLine(value);
    }

    public static async Task CompareAsync(string data)
    {
        var images = new[] { "landscape", "portrait", "large", "rotated" }.Select(name => Path.Combine(data, name + ".png")).ToArray();
        var tensors = images.Select(path => JtpImage.Prepare(path, CancellationToken.None)).ToArray();
        var output = await Tagger.PredictAsync(new TaggerSettings(data, UseGpu: false), tensors, CancellationToken.None);
        var albumScores = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < images.Length; i++)
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.ChangeExtension(images[i], ".json")));
            var root = json.RootElement;
            var expected = root.GetProperty("scores").EnumerateArray().Select(e => e.GetSingle()).ToArray();
            for (var j = 0; j < expected.Length; j++)
            {
                var label = output.Labels[j].Replace(' ', '_');
                albumScores[label] = Math.Max(albumScores.GetValueOrDefault(label), expected[j]);
            }
            var tags = BooruClient.Tags("", string.Join(" ", root.GetProperty("tags").EnumerateArray().Select(e => e.GetString())));
            var scores = output.Scores[i];
            var error = expected.Zip(scores, (a, b) => Math.Abs(a - b)).Max();
            var matched = Tagger.Ranked(output.Labels, scores).SequenceEqual(tags);
            var sameTop = Enumerable.Range(0, scores.Length).OrderByDescending(n => scores[n]).Take(40)
                .SequenceEqual(root.GetProperty("top").EnumerateArray().Select(n => n.GetInt32()));
            if (i == 0)
            {
                var suggestions = await Tagger.SuggestAsync(new TaggerSettings(data, UseGpu: false), images[i], CancellationToken.None);
                Check(suggestions.SequenceEqual(tags), "Suggestions returned to the editor differ from Python");
            }
            var summary = $"JTP {Path.GetFileName(images[i])} CPU max error {error:G5}, top 40 identical {sameTop}, tags identical {matched} ({tags.Length})";
            Console.WriteLine("::notice::" + summary);
            Check(expected.Length == scores.Length && error < 0.001f && matched && sameTop, summary);
        }
        var album = new Draft(ImagePath: images[0], AdditionalImagePaths: images[1..], HashtagSettings: new(Safe: "safe", Constant: "art"));
        var hashtags = await Tagger.SuggestHashtagsAsync(new TaggerSettings(data, UseGpu: false), album, CancellationToken.None);
        Check(hashtags == HashtagSuggestions.Build(album, albumScores, new()), "Album hashtags differ from Python reference scores");
        Console.WriteLine("PASS JTP album hashtags match Python reference scores");
    }
}
